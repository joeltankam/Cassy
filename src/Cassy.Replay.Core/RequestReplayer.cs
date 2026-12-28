using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using Cassy.Replay.Authentication;
using Microsoft.Extensions.Logging;

namespace Cassy.Replay;

/// <summary>
/// Replays captured HTTP requests against a target server,
/// optionally reproducing the original timeline between requests.
/// </summary>
public sealed class RequestReplayer : IDisposable
{
    /// <summary>
    /// Custom header added to every replayed request to indicate it originated from the Cassy replay engine.
    /// </summary>
    public const string ReplayHeader = "X-Cassy-Replay";

    private readonly HttpClient _httpClient;
    private readonly Uri? _target;
    private readonly ReplayOptions _options;
    private readonly JsonResponseComparison? _json;
    private readonly HttpClient? _baselineClient;
    private readonly Uri? _baselineOrigin;
    private readonly ILogger<RequestReplayer> _logger;
    private OAuthClientCredentialsProvider? _oauthProvider;
    private object? _oauthLock;

    /// <summary>
    /// Creates a replayer using the caller's HTTP client. The caller retains ownership of the client.
    /// </summary>
    public RequestReplayer(HttpClient httpClient, ReplayOptions options, ILogger<RequestReplayer> logger)
    {
        options.Validate();
        var target = options.TargetBaseUrl ?? httpClient.BaseAddress?.AbsoluteUri;
        if (target is not null || !options.DryRun)
        {
            if (!ReplayHttp.TryOrigin(target, out var origin))
            {
                throw new ArgumentException("Live replay requires an HTTP(S) origin in TargetBaseUrl or HttpClient.BaseAddress.");
            }

            if (httpClient.BaseAddress is { } address && address.AbsoluteUri != origin.AbsoluteUri)
            {
                throw new ArgumentException("TargetBaseUrl must match HttpClient.BaseAddress.");
            }

            _target = origin;
        }

        _baselineClient = options.BaselineClient;
        _baselineOrigin = _baselineClient?.BaseAddress;
        if (_baselineClient is not null && (ReferenceEquals(_baselineClient, httpClient) || _baselineOrigin == _target))
            throw new ArgumentException("Use separate clients with distinct baseline and target origins.");

        _httpClient = httpClient;
        _options = options;
        _json = options.CompareJson ? new JsonResponseComparison(options.IgnoreFields) : null;
        _logger = logger;
    }

    /// <summary>
    /// Replays in timestamp order by default, or in source order when streaming. Equal timestamps preserve source order.
    /// With multiple workers, requests can complete in a different order.
    /// </summary>
    /// <param name="requests">An async stream of captured requests to replay.</param>
    /// <param name="onOutcome">Optional callback invoked after each request is replayed (or skipped in dry-run mode).</param>
    /// <param name="cancellationToken">A token to cancel the replay.</param>
    /// <returns>A summary of the replay session.</returns>
    public async Task<ReplayResult> ReplayAsync(
        IAsyncEnumerable<RecordedRequest> requests,
        Action<ReplayOutcome>? onOutcome,
        CancellationToken cancellationToken)
    {
        var selected = SelectAsync(requests, _options.MaxRequests, _options.DeduplicateById, _options.StreamInSourceOrder, cancellationToken);
        var relative = _options.Mode == TimelineMode.Relative;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = relative ? 1 : _options.Parallelism,
            CancellationToken = cancellationToken
        };

        // MoveNextAsync is serialized. With one worker a relative delay begins only
        // after the preceding response, while fixed delays pace concurrent dispatches.
        var total = 0;
        var failed = 0;
        var paced = PaceAsync(selected, relative, _options.DelayMs, cancellationToken);
        await Parallel.ForEachAsync(paced, parallelOptions, async (request, token) =>
        {
            var outcome = await ReplaySingleAsync(request, token).ConfigureAwait(false);
            Interlocked.Increment(ref total);
            if (!outcome.Success)
            {
                Interlocked.Increment(ref failed);
            }

            onOutcome?.Invoke(outcome);
        }).ConfigureAwait(false);

        return new ReplayResult(total, total - failed, failed);
    }

    public void Dispose()
    {
        _oauthProvider?.Dispose();
    }

    private static async IAsyncEnumerable<RecordedRequest> SelectAsync(
        IAsyncEnumerable<RecordedRequest> requests,
        int? maxRequests,
        bool deduplicate,
        bool stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxRequests is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRequests));
        }

        if (maxRequests == 0)
        {
            yield break;
        }

        var selected = stream ? null : new List<RecordedRequest>();
        var seen = deduplicate ? new HashSet<Guid>() : null;
        var ordered = true;
        var read = 0;
        await foreach (var request in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen is null || seen.Add(request.Id))
            {
                if (selected is null)
                {
                    yield return request;
                }
                else
                {
                    ordered = ordered && (selected.Count == 0 || selected[^1].CapturedAtUtc <= request.CapturedAtUtc);
                    selected.Add(request);
                }
            }

            // The read limit applies before deduplication and sorting.
            if (++read == maxRequests)
            {
                break;
            }
        }

        // Skip the extra sort and allocation for already chronological sources.
        // OrderBy is stable, so simultaneous captures retain their source order.
        if (selected is null) yield break;
        IEnumerable<RecordedRequest> sorted = ordered ? selected : selected.OrderBy(static request => request.CapturedAtUtc);
        foreach (var request in sorted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return request;
        }
    }

    private async IAsyncEnumerable<RecordedRequest> PaceAsync(
        IAsyncEnumerable<RecordedRequest> requests,
        bool relative,
        int delayMs,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var fixedDelay = TimeSpan.FromMilliseconds(delayMs);
        DateTimeOffset? previous = null;
        await foreach (var request in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (previous is { } timestamp)
            {
                var delay = relative ? request.CapturedAtUtc - timestamp : fixedDelay;
                if (delay > TimeSpan.Zero)
                {
                    _logger.LogDebug("Timeline delay: {Delay}ms before request {RequestId}", delay.TotalMilliseconds, request.Id);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }

            previous = request.CapturedAtUtc;
            yield return request;
        }
    }

    private async Task<ReplayOutcome> ReplaySingleAsync(RecordedRequest request, CancellationToken cancellationToken)
    {
        var stage = ReplayFailureKind.InvalidRecording;
        try
        {
            using var message = new HttpRequestMessage();
            var error = ReplayRequestBuilder.Prepare(message, request, _options);
            if (error is not null)
            {
                return Failure(ReplayFailureKind.InvalidRecording, error);
            }

            int? expectedStatus = request.Response?.StatusCode;
            ReadOnlyMemory<byte>? expectedJson = null;
            if (_baselineClient is null && _json is not null)
            {
                expectedJson = _json.ReadBaseline(request.Response?.Body);
                if (expectedJson is null)
                    return Failure(ReplayFailureKind.InvalidRecording, "Expected a complete, unredacted JSON response within 1 MiB.");
            }

            if (_options.DryRun)
            {
                _logger.LogInformation("[DRY-RUN] {Method} {Path}", request.Method, request.Path);
                return new ReplayOutcome(request, true, null, null);
            }

            if (_baselineClient is not null)
            {
                // Use a separate message and client. Never apply candidate credentials or reuse consumed content.
                using var baseline = new HttpRequestMessage();
                var baselineError = ReplayRequestBuilder.Prepare(baseline, request, _options);
                if (baselineError is not null) return Failure(ReplayFailureKind.InvalidRecording, baselineError);
                baseline.RequestUri = new Uri(_baselineOrigin!, baseline.RequestUri!);
                stage = ReplayFailureKind.Baseline;
                using var original = await _baselineClient.SendAsync(baseline, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                expectedStatus = (int)original.StatusCode;
                if (_json is not null)
                {
                    var (json, readError) = await _json.ReadAsync(original.Content, _baselineClient.Timeout, cancellationToken).ConfigureAwait(false);
                    if (readError is not null) return Failure(stage, $"Baseline: {readError}");
                    expectedJson = json;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            message.RequestUri = new Uri(_target!, message.RequestUri!);
            stage = ReplayFailureKind.Authentication;
            await ApplyAuthenticationAsync(message, cancellationToken).ConfigureAwait(false);
            stage = ReplayFailureKind.Transport;
            using var response = await _httpClient.SendAsync(
                message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (_options.CompareStatus && expectedStatus is int expected && expected != (int)response.StatusCode)
            {
                return Failure(ReplayFailureKind.StatusMismatch, $"Expected HTTP {expected}, received HTTP {(int)response.StatusCode}.",
                    (int)response.StatusCode) with
                {
                    ExpectedStatusCode = expected
                };
            }

            if (_json is not null)
            {
                stage = ReplayFailureKind.JsonComparison;
                var (actual, readError) = await _json.ReadAsync(response.Content, _httpClient.Timeout, cancellationToken).ConfigureAwait(false);
                if (readError is not null) return Failure(stage, readError, (int)response.StatusCode);
                if (!expectedJson!.Value.Span.SequenceEqual(actual!.Value.Span))
                    return Failure(stage, "JSON response differs from the baseline.", (int)response.StatusCode);
            }

            _logger.LogDebug("Replayed {Method} {Path} → {StatusCode}", request.Method, request.Path, (int)response.StatusCode);
            return new ReplayOutcome(request, true, (int)response.StatusCode, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Parser, handler and credential provider exceptions can include sensitive request data.
            _logger.LogWarning("Replay failed for {RequestId} during {Stage} ({FailureType})", request.Id, stage, ex.GetType().Name);
            return Failure(stage, stage switch
            {
                ReplayFailureKind.InvalidRecording => "Invalid recorded request.",
                ReplayFailureKind.Baseline => "Baseline HTTP request failed.",
                ReplayFailureKind.Authentication => "Replay target authentication failed.",
                ReplayFailureKind.JsonComparison => "Could not compare JSON response.",
                _ => "Replay HTTP request failed."
            });
        }

        ReplayOutcome Failure(ReplayFailureKind kind, string error, int? status = null)
        {
            return new ReplayOutcome(request, false, status, error) { FailureKind = kind };
        }
    }

    private async ValueTask ApplyAuthenticationAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var auth = _options.Authentication;
        if (auth is null)
        {
            return;
        }

        if (auth.Provider is not null)
        {
            await auth.Provider.AuthenticateAsync(message, cancellationToken).ConfigureAwait(false);
        }
        else if (auth.OAuthClientCredentials is not null)
        {
            var provider = GetOrCreateOAuthProvider(auth.OAuthClientCredentials);
            await provider.AuthenticateAsync(message, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrEmpty(auth.BearerToken))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.BearerToken);
        }
        else if (!string.IsNullOrEmpty(auth.HeaderName) && !string.IsNullOrEmpty(auth.HeaderValue))
        {
            StaticHeaderProvider.SetHeader(message, auth.HeaderName, auth.HeaderValue);
        }

        auth.ConfigureRequest?.Invoke(message);
    }

    private OAuthClientCredentialsProvider GetOrCreateOAuthProvider(OAuthClientCredentialsOptions options)
    {
        return _oauthProvider ?? LazyInitializer.EnsureInitialized(ref _oauthProvider, ref _oauthLock,
            () => new OAuthClientCredentialsProvider(options, _httpClient));
    }
}
