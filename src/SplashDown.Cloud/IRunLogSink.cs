namespace SplashDown.Cloud;

/// <summary>
/// Append-only diagnostics sink used by the cloud planner layer. The
/// Orchestration layer extends this contract with its own <c>IRunLog</c> and
/// the App layer supplies the file-backed implementation. Implementations must
/// never persist or display API key material.
/// </summary>
public interface IRunLogSink
{
    /// <summary>
    /// Registers a secret value (for example an API key) that must be redacted
    /// from every future log line, raw response and error summary.
    /// </summary>
    void RegisterSecret(string? secret);

    /// <summary>Appends one timestamped line for a pipeline phase.</summary>
    void Log(string phase, string message);

    /// <summary>
    /// Appends an exception with its type and message (including inner
    /// exceptions). Context is optional structured text such as provider/model.
    /// </summary>
    void LogException(string phase, Exception exception, string? context = null);

    /// <summary>
    /// Records the latest provider raw response, truncated to roughly 2000
    /// characters, and appends a log line for it.
    /// </summary>
    void LogRawResponse(string provider, string model, string? rawText);

    /// <summary>Returns the last <paramref name="maxLines"/> log lines.</summary>
    string ReadTail(int maxLines = 50);

    /// <summary>Last raw provider response (truncated), if any.</summary>
    string? LastRawResponse { get; }

    /// <summary>Last logged error summary, if any.</summary>
    string? LastError { get; }
}
