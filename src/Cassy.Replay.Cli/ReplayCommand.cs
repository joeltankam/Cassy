using System.CommandLine;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cassy.Replay.Cli;

internal static class ReplayCommand
{
    public static Command Create(IReplaySourceProvider provider, bool send)
    {
        var failEmpty = new Option<bool>("--fail-empty") { Description = "Fail when the selection contains no recordings." };
        var junit = new Option<string>("--junit") { Description = "Write JUnit XML results to a new file." };
        var baseline = new Option<string>("--baseline") { Description = "Compare against a second isolated HTTP(S) origin instead of stored responses." };
        var selection = new SelectionOptions(send);
        var destination = send ? new DestinationOptions() : null;
        var command = SourceCommand.Create(provider, (parse, token) =>
        {
            var options = destination?.Parse(parse) ?? new ReplayOptions { DryRun = true };
            var query = selection.Parse(parse, options);
            Uri? origin = null;
            if (send && parse.GetValue(baseline) is { } url)
            {
                if (!ReplayHttp.TryOrigin(url, out origin) || origin.AbsoluteUri == options.TargetBaseUrl)
                    throw new UsageException("--baseline must be a distinct HTTP(S) origin without path, credentials, query or fragment.");
                if (!options.CompareStatus && !options.CompareJson)
                    throw new UsageException("--baseline requires --compare-status or --compare-json.");
            }
            return ExecuteAsync(provider, parse, query, options, parse.GetValue(junit), origin, parse.GetValue(failEmpty), token);
        });

        selection.AddTo(command);
        command.Add(junit);
        command.Add(failEmpty);
        if (send) command.Add(baseline);
        destination?.AddTo(command);
        return command;
    }

    private static async Task<int> ExecuteAsync(
        IReplaySourceProvider provider, ParseResult parse, RequestQuery query, ReplayOptions options,
        string? reportPath, Uri? baselineOrigin, bool failEmpty, CancellationToken token)
    {
        using var report = reportPath is null ? null : new JUnitReport(reportPath);
        var reader = provider.CreateReader(parse);
        using var lifetime = reader as IDisposable;
        using var client = new HttpClient(ReplayHttp.CreateHandler());

        using var baseline = baselineOrigin is null ? null : new HttpClient(ReplayHttp.CreateHandler()) { BaseAddress = baselineOrigin };
        options.BaselineClient = baseline;
        var console = parse.InvocationConfiguration;
        using var replayer = new RequestReplayer(client, options, NullLogger<RequestReplayer>.Instance);
        var result = await replayer.ReplayAsync(reader.ReadAsync(query, token), outcome =>
        {
            report?.Add(outcome);
            PrintOutcome(console, outcome);
        }, token).ConfigureAwait(false);
        var emptyFailure = failEmpty && result.Total == 0;
        report?.Publish(result, options.DryRun, emptyFailure, token);
        if (emptyFailure)
        {
            await console.Error.WriteLineAsync("No recordings matched the selection (--fail-empty).").ConfigureAwait(false);
        }

        var heading = options.DryRun ? "Preview" : "Replay";
        await console.Output.WriteLineAsync($"{heading} complete: {result.Total} total, {result.Succeeded} succeeded, {result.Failed} failed")
            .ConfigureAwait(false);
        return result.Failed == 0 && !emptyFailure ? 0 : 1;
    }

    private static void PrintOutcome(InvocationConfiguration console, ReplayOutcome outcome)
    {
        var request = outcome.Request;
        if (!outcome.Success)
        {
            console.Error.WriteLine($"[FAIL] {request.Method} {request.Path} ({request.Id}): {outcome.Error}");
        }
        else if (outcome.StatusCode is int status)
        {
            console.Output.WriteLine($"[HTTP {status}] {request.Method} {request.Path} ({request.Id})");
        }
        else
        {
            console.Output.WriteLine($"[PREVIEW] {request.Method} {request.Path}");
        }
    }
}
