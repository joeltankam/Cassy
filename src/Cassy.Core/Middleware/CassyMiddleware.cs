using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cassy.Internal;

/// <summary>
/// ASP.NET Core middleware that captures HTTP requests and delivers them to registered writers.
/// </summary>
internal sealed class CassyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IRequestPipeline _pipeline;
    private readonly ILogger<CassyMiddleware> _logger;
    private readonly IOptionsMonitor<CassyOptions> _optionsMonitor;

    public CassyMiddleware(
        RequestDelegate next,
        IRequestPipeline pipeline,
        ILogger<CassyMiddleware> logger,
        IOptionsMonitor<CassyOptions> optionsMonitor)
    {
        _next = next;
        _pipeline = pipeline;
        _logger = logger;
        _optionsMonitor = optionsMonitor;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var options = _optionsMonitor.CurrentValue;
        if (!options.Enabled)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var request = context.Request;
        var path = request.Path.Value ?? "/";
        var method = request.Method;
        if (!ShouldCapture(path, method, options))
        {
            CassyDiagnostics.RequestsSkipped.Add(1);
            await _next(context).ConfigureAwait(false);
            return;
        }

        using var activity = CassyDiagnostics.ActivitySource.StartActivity("cassy.capture");
        var requestId = Guid.NewGuid();
        var capturedAt = DateTimeOffset.UtcNow;
        var capture = options.Capture;
        var correlationId = CaptureMetadata.GetCorrelationId(request.Headers, options);
        activity?.SetTag("cassy.request.id", requestId.ToString());
        activity?.SetTag("http.method", method);
        activity?.SetTag("http.path", path);
        if (correlationId is not null)
        {
            activity?.SetTag("cassy.correlation_id", correlationId);
        }

        var excludeBodies = GlobMatcher.IsMatchAny(path, capture.BodyExcludePathPatterns);
        RecordedBody? body = null;
        try
        {
            if (capture.IncludeBody && !excludeBodies && request.ContentLength != 0 &&
                context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody != false)
            {
                body = await BodyCapture.ReadRequestAsync(request, request.ContentLength, capture).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to capture request body for {RequestId}", requestId);
        }

        var headers = capture.IncludeHeaders ? CaptureMetadata.GetHeaders(request.Headers, capture) : null;

        var filters = options.Filters;
        var captureResponse = capture.IncludeResponse && filters.Exceptions != ExceptionCaptureMode.Only;
        Stream? originalBody = null;
        using var wrapper = captureResponse && capture.IncludeResponseBody && !excludeBodies
            ? TryWrapResponse(context.Response, capture.MaxResponseBodySizeBytes, out originalBody)
            : null;

        var started = captureResponse ? Stopwatch.GetTimestamp() : 0;
        try
        {
            try
            {
                await _next(context).ConfigureAwait(false);
            }
            finally
            {
                if (originalBody is not null)
                {
                    context.Response.Body = originalBody;
                }
            }
        }
        catch (Exception) when (filters.Exceptions != ExceptionCaptureMode.Exclude && !context.RequestAborted.IsCancellationRequested)
        {
            try
            {
                await SubmitAsync(null, unhandledException: true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Capture and delivery failures, including cancellation, must never replace the application exception.
            }

            throw;
        }

        if (filters.Exceptions == ExceptionCaptureMode.Only ||
            (filters.StatusCodes.Count > 0 && !filters.StatusCodes.Contains(context.Response.StatusCode)))
        {
            CassyDiagnostics.RequestsSkipped.Add(1);
            return;
        }

        var response = captureResponse ? new RecordedResponse
        {
            StatusCode = context.Response.StatusCode,
            ElapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Headers = capture.IncludeHeaders ? CaptureMetadata.GetHeaders(context.Response.Headers, capture) : new Dictionary<string, string[]>(),
            Body = wrapper is null ? null : BodyCapture.ReadResponse(wrapper, context.Response.ContentType, capture)
        } : null;
        await SubmitAsync(response, unhandledException: false).ConfigureAwait(false);

        ValueTask SubmitAsync(RecordedResponse? response, bool unhandledException)
        {
            var recording = new RecordedRequest
            {
                Id = requestId,
                CapturedAtUtc = capturedAt,
                CorrelationId = correlationId,
                Method = method,
                Scheme = request.Scheme,
                Host = request.Host.Value ?? string.Empty,
                PathBase = request.PathBase.Value,
                Path = path,
                QueryString = CaptureMetadata.GetQueryString(request.QueryString.Value, capture),
                Protocol = request.Protocol,
                RouteValues = capture.IncludeRouteValues ? CaptureMetadata.GetRouteValues(context) : null,
                Headers = headers,
                ClientIp = capture.IncludeClientIp ? context.Connection.RemoteIpAddress?.ToString() : null,
                Body = body,
                Response = response,
                UnhandledException = unhandledException
            };

            return SubmitRecordingAsync(recording, context.RequestAborted);
        }
    }

    private async ValueTask SubmitRecordingAsync(RecordedRequest recording, CancellationToken cancellationToken)
    {
        CassyDiagnostics.RequestsCaptured.Add(1);
        try
        {
            await _pipeline.SubmitAsync(recording, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to submit captured request {RequestId} to pipeline", recording.Id);
        }
    }

    private static bool ShouldCapture(string path, string method, CassyOptions options)
    {
        var filters = options.Filters;
        if (!GlobMatcher.ShouldInclude(path, filters.PathIncludePatterns, filters.PathExcludePatterns))
        {
            return false;
        }

        if (filters.Methods.Count > 0 && !filters.Methods.Contains(method, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        // Excluded paths and methods do not consume the sampling budget.
        if (options.Sampling.Rate < 1.0 && Random.Shared.NextDouble() >= options.Sampling.Rate)
        {
            return false;
        }

        return true;
    }

    private ResponseCaptureStream? TryWrapResponse(HttpResponse response, int maxBytes, out Stream? originalBody)
    {
        ResponseCaptureStream? wrapper = null;
        try
        {
            originalBody = response.Body;
            wrapper = new ResponseCaptureStream(originalBody, maxBytes);
            response.Body = wrapper;
            return wrapper;
        }
        catch (Exception ex)
        {
            wrapper?.Dispose();
            originalBody = null;
            _logger.LogWarning(ex, "Failed to set up response body capture");
            return null;
        }
    }
}
