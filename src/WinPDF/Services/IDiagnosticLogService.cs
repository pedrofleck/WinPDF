namespace WinPDF.Services;

/// <summary>
/// Local, privacy-preserving diagnostic and crash logging service.
/// </summary>
/// <remarks>
/// Logs always exist locally under <c>%LocalAppData%\WinPDF\logs</c> with strict size caps
/// (bounded file rotation and automatic retention pruning) and automatic scrubbing of personal data
/// (file paths, usernames, machine names, emails, and URLs). Zero idle CPU/GPU overhead.
/// </remarks>
public interface IDiagnosticLogService
{
    /// <summary>
    /// Gets the absolute path to the local logs directory (<c>%LocalAppData%\WinPDF\logs</c>).
    /// </summary>
    string LogDirectoryPath { get; }

    /// <summary>
    /// Gets the absolute path to the active log file (<c>winpdf.log</c>).
    /// </summary>
    string CurrentLogFilePath { get; }

    /// <summary>
    /// Gets the clean application version string (without build metadata hash).
    /// </summary>
    string AppVersion { get; }

    /// <summary>
    /// Gets a value indicating whether the current build is an alpha or beta pre-release.
    /// </summary>
    bool IsPreReleaseBuild { get; }

    /// <summary>
    /// Gets a value indicating whether the previous session recorded an unhandled crash.
    /// </summary>
    bool PreviousSessionCrashed { get; }

    /// <summary>
    /// Gets a value indicating whether a crash occurred in the previous or current session
    /// (remains <see langword="true"/> for the session until <see cref="ClearLogs"/> is called).
    /// </summary>
    bool HasRecordedCrash { get; }

    /// <summary>
    /// Initializes the local log directory, applies size/age retention limits, and writes
    /// an anonymous environment header for the current session.
    /// </summary>
    /// <param name="hasTouchDigitizer">Whether a touch digitizer is detected on this device.</param>
    /// <param name="hasPenDigitizer">Whether a pen/stylus digitizer is detected on this device.</param>
    void InitializeSession(bool hasTouchDigitizer, bool hasPenDigitizer);

    /// <summary>
    /// Consumes and clears the previous-session crash marker so the user is notified at most once.
    /// </summary>
    /// <returns><see langword="true"/> if a previous unhandled crash was pending notification; otherwise <see langword="false"/>.</returns>
    bool ConsumePreviousCrashFlag();

    /// <summary>
    /// Records an anonymous, in-memory navigation or action breadcrumb (zero disk I/O until an error or report export).
    /// Never pass file paths, file names, document contents, or user text.
    /// </summary>
    /// <param name="category">Short subsystem tag (e.g. <c>Document</c>, <c>Save</c>, <c>Print</c>).</param>
    /// <param name="action">Anonymous technical summary (e.g. <c>Opened (pages=42, size=1-5MB)</c>).</param>
    void RecordBreadcrumb(string category, string action);

    /// <summary>
    /// Writes a sanitized warning entry to the local log file.
    /// </summary>
    /// <param name="source">Originating component or subsystem.</param>
    /// <param name="message">Short technical description (automatically sanitized).</param>
    /// <param name="ex">Optional exception details (automatically sanitized).</param>
    void LogWarning(string source, string message, Exception? ex = null);

    /// <summary>
    /// Writes a sanitized operational error entry (including recent breadcrumbs and memory snapshot) to the local log file.
    /// </summary>
    /// <param name="source">Originating component or subsystem.</param>
    /// <param name="message">Short technical description (automatically sanitized).</param>
    /// <param name="ex">Optional exception details (automatically sanitized).</param>
    void LogError(string source, string message, Exception? ex = null);

    /// <summary>
    /// Writes a full sanitized crash report (including breadcrumbs, process memory, and exception chain)
    /// and persists a marker so the next launch can detect the crash.
    /// </summary>
    /// <param name="source">Crash handler source (e.g. <c>XamlUnhandledException</c>).</param>
    /// <param name="ex">Unhandled exception instance, if available.</param>
    /// <param name="message">Optional supplemental message (automatically sanitized).</param>
    /// <param name="isTerminating">Whether the runtime indicated the process is terminating.</param>
    void LogCrash(string source, Exception? ex, string? message = null, bool isTerminating = false);

    /// <summary>
    /// Builds a single self-contained, privacy-sanitized diagnostic report suitable for attaching to a bug report.
    /// </summary>
    /// <returns>The formatted plain-text diagnostic report.</returns>
    string BuildBugReportText();

    /// <summary>
    /// Writes a single self-contained, privacy-sanitized bug report to <paramref name="targetFilePath"/>.
    /// </summary>
    /// <param name="targetFilePath">Destination <c>.txt</c> file path.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    Task ExportBugReportAsync(string targetFilePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculates the total disk space currently occupied by log files in <see cref="LogDirectoryPath"/>.
    /// </summary>
    /// <returns>Total size in bytes.</returns>
    long GetLogDirectorySizeBytes();

    /// <summary>
    /// Deletes rotated logs and resets the active log file to a fresh session header.
    /// </summary>
    void ClearLogs();

    /// <summary>
    /// Builds a GitHub New Issue URL pre-populated with anonymous environment details (version, OS, architecture).
    /// </summary>
    /// <returns>An HTTPS URL targeting the WinPDF GitHub issue tracker.</returns>
    string BuildGitHubIssueUrl();
}
