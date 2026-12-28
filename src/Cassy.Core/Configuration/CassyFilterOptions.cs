namespace Cassy;

/// <summary>
/// Configures request/response filtering for the Cassy middleware.
/// </summary>
public sealed class CassyFilterOptions
{
    /// <summary>
    /// Glob patterns for paths to include. Default: all paths.
    /// </summary>
    public List<string> PathIncludePatterns { get; set; } = ["/**"];

    /// <summary>
    /// Glob patterns for paths to exclude. Evaluated after include patterns.
    /// </summary>
    public List<string> PathExcludePatterns { get; set; } =
    [
        "/health*",
        "/metrics*",
        "/favicon.ico"
    ];

    /// <summary>HTTP status codes to keep after downstream handling. An empty list accepts every completed response.</summary>
    public List<int> StatusCodes { get; set; } = [];

    /// <summary>Whether to record requests when downstream exceptions escape. Defaults to exclusion.</summary>
    public ExceptionCaptureMode Exceptions { get; set; }

    /// <summary>
    /// HTTP methods to capture. Default: common methods.
    /// </summary>
    public List<string> Methods { get; set; } =
    [
        "GET",
        "POST",
        "PUT",
        "PATCH",
        "DELETE"
    ];
}
