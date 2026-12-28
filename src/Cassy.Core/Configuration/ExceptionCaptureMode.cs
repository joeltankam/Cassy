namespace Cassy;

/// <summary>Controls capture of eligible requests when downstream code throws.</summary>
public enum ExceptionCaptureMode
{
    /// <summary>Record only completed responses that pass the status filter.</summary>
    Exclude,

    /// <summary>Also record requests that end in an unhandled exception.</summary>
    Include,

    /// <summary>Record only requests that end in an unhandled exception.</summary>
    Only
}
