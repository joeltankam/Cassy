namespace Cassy.Replay;

/// <summary>
/// Outcome of replaying a single captured request.
/// </summary>
public sealed record ReplayOutcome(RecordedRequest Request, bool Success, int? StatusCode, string? Error)
{
    /// <summary>Stable failure category for reports. Null on success.</summary>
    public ReplayFailureKind? FailureKind { get; init; }
}

/// <summary>Reason a recording failed validation or replay.</summary>
public enum ReplayFailureKind
{
    /// <summary>The request or required recorded response could not be used.</summary>
    InvalidRecording,

    /// <summary>Preparing target credentials failed.</summary>
    Authentication,

    /// <summary>The HTTP exchange failed before a response was received.</summary>
    Transport,

    /// <summary>The recorded and live statuses differed.</summary>
    StatusMismatch,

    /// <summary>The live JSON body was unreadable, invalid, oversized or different.</summary>
    JsonComparison
}
