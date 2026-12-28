using System.CommandLine;

namespace Cassy.Replay.Cli;

/// <summary>Selection and validation are identical for preview and live replay.</summary>
internal sealed class SelectionOptions(bool send)
{
    private readonly Option<int?> _take = new("--take") { Description = "Maximum matches to read before sorting." };
    private readonly Option<DateTimeOffset?> _from = new("--from") { Description = "Inclusive start timestamp." };
    private readonly Option<DateTimeOffset?> _to = new("--to") { Description = "Inclusive end timestamp." };
    private readonly Option<string[]> _methods = new("--methods")
    {
        Description = "HTTP methods, separated by spaces.",
        AllowMultipleArgumentsPerToken = true,
        Arity = ArgumentArity.OneOrMore
    };
    private readonly Option<string> _path = new("--path") { Description = "Request path glob." };
    private readonly Option<bool> _stream = new("--stream") { Description = "Process in source order without buffering and sorting the selection." };
    private readonly Option<bool> _deduplicate = new("--deduplicate") { Description = "Keep the first recording of each request ID." };
    private readonly Option<bool> _compareStatus = new("--compare-status")
    {
        Description = send ? "Fail on missing or mismatched status codes."
                           : "Check every selection has a recorded response status."
    };

    private readonly Option<bool> _compareJson = new("--compare-json")
    {
        Description = send ? "Compare JSON responses against recorded bodies or a live baseline." : "Check every selection has a complete JSON response."
    };
    private readonly Option<string[]> _ignoreFields = new("--ignore-fields")
    {
        Description = "Case-sensitive JSON property names to ignore at any depth, separated by spaces.",
        AllowMultipleArgumentsPerToken = true,
        Arity = ArgumentArity.OneOrMore
    };

    public void AddTo(Command command)
    {
        command.Add(_take);
        command.Add(_stream);
        command.Add(_from);
        command.Add(_to);
        command.Add(_methods);
        command.Add(_path);
        command.Add(_deduplicate);
        command.Add(_compareStatus);
        command.Add(_compareJson);
        command.Add(_ignoreFields);
    }

    public RequestQuery Parse(ParseResult parse, ReplayOptions options)
    {
        var query = new RequestQuery
        {
            Take = parse.GetValue(_take),
            From = parse.GetValue(_from),
            To = parse.GetValue(_to),
            Methods = parse.GetValue(_methods),
            PathPattern = parse.GetValue(_path)
        };

        if (query.Take is < 0)
        {
            throw new UsageException("--take must be non-negative.");
        }

        if (query.From > query.To)
        {
            throw new UsageException("--from must precede or equal --to.");
        }

        options.StreamInSourceOrder = parse.GetValue(_stream);
        if (options.StreamInSourceOrder && options.Mode == TimelineMode.Relative)
        {
            throw new UsageException("--stream cannot be combined with relative timing.");
        }

        options.MaxRequests = query.Take;
        options.DeduplicateById = parse.GetValue(_deduplicate);
        options.CompareStatus = parse.GetValue(_compareStatus);
        options.CompareJson = parse.GetValue(_compareJson);
        options.IgnoreFields = parse.GetValue(_ignoreFields) ?? [];
        if (options.IgnoreFields.Any(string.IsNullOrWhiteSpace) || (!options.CompareJson && options.IgnoreFields.Length > 0))
        {
            throw new UsageException("--ignore-fields requires --compare-json and non-empty property names.");
        }

        return query;
    }
}
