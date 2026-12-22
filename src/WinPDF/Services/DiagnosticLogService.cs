using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WinPDF.Services;

/// <summary>
/// Thread-safe, zero-idle-cost local diagnostic and crash logger with strict PII sanitization
/// and bounded disk storage (<c>&lt;= 2 MB</c> total across active and rotated logs).
/// </summary>
public sealed partial class DiagnosticLogService : IDiagnosticLogService
{
    private const long MaxSingleFileBytes = 512 * 1024;          // 512 KB per file
    private const int MaxArchivedFiles = 3;                      // winpdf.1.log .. winpdf.3.log
    private const long MaxTotalDirectoryBytes = 2 * 1024 * 1024; // 2 MB hard cap across logs dir
    private const int MaxLogAgeDays = 14;
    private const int MaxBreadcrumbs = 30;
    private const int MaxReportTailChars = 192 * 1024;           // Cap single exported report tail
    private const string GitHubIssuesBaseUrl = "https://github.com/fluentifyapps/WinPDF/issues/new";

    private readonly object _syncLock = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N")[..8];
    private readonly Queue<string> _breadcrumbs = new(MaxBreadcrumbs);
    private readonly string _crashMarkerPath;
    private readonly string _userProfilePath;
    private readonly string _localAppDataPath;
    private readonly string _roamingAppDataPath;
    private readonly string _appBaseDir;
    private readonly string _userName;
    private readonly string _machineName;

    private bool _initialized;
    private bool _hasTouchDigitizer;
    private bool _hasPenDigitizer;
    private bool _previousSessionCrashed;
    private bool _hasRecordedCrash;

    /// <summary>
    /// Gets the process-wide singleton instance of <see cref="DiagnosticLogService"/> so early startup
    /// code and global crash handlers can log before DI initialization completes.
    /// </summary>
    public static DiagnosticLogService Instance { get; } = new();

    /// <inheritdoc/>
    public string LogDirectoryPath { get; }

    /// <inheritdoc/>
    public string CurrentLogFilePath { get; }

    /// <inheritdoc/>
    public string AppVersion { get; }

    /// <inheritdoc/>
    public bool IsPreReleaseBuild { get; }

    /// <inheritdoc/>
    public bool PreviousSessionCrashed
    {
        get
        {
            lock (_syncLock)
            {
                return _previousSessionCrashed;
            }
        }
    }

    /// <inheritdoc/>
    public bool HasRecordedCrash
    {
        get
        {
            lock (_syncLock)
            {
                return _hasRecordedCrash;
            }
        }
    }

    private DiagnosticLogService()
    {
        _localAppDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _roamingAppDataPath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _appBaseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _userName = Environment.UserName ?? string.Empty;
        _machineName = Environment.MachineName ?? string.Empty;

        LogDirectoryPath = Path.Combine(_localAppDataPath, "WinPDF", "logs");
        CurrentLogFilePath = Path.Combine(LogDirectoryPath, "winpdf.log");
        _crashMarkerPath = Path.Combine(LogDirectoryPath, ".last-crash");

        AppVersion = typeof(DiagnosticLogService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            .Split('+')[0]
            ?? typeof(DiagnosticLogService).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";

        IsPreReleaseBuild =
            AppVersion.Contains("-alpha", StringComparison.OrdinalIgnoreCase) ||
            AppVersion.Contains("-beta", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public void InitializeSession(bool hasTouchDigitizer, bool hasPenDigitizer)
    {
        lock (_syncLock)
        {
            _hasTouchDigitizer = hasTouchDigitizer;
            _hasPenDigitizer = hasPenDigitizer;
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            try
            {
                Directory.CreateDirectory(LogDirectoryPath);
                _previousSessionCrashed = File.Exists(_crashMarkerPath);
                if (_previousSessionCrashed)
                {
                    _hasRecordedCrash = true;
                }
                PruneOldAndLegacyLogsLocked();
                RotateIfNeededLocked();
                WriteSessionHeaderLocked();
            }
            catch
            {
                // Logging must never crash the host application.
            }
        }
    }

    /// <inheritdoc/>
    public bool ConsumePreviousCrashFlag()
    {
        lock (_syncLock)
        {
            if (!_previousSessionCrashed)
            {
                return false;
            }

            _previousSessionCrashed = false;
            try
            {
                if (File.Exists(_crashMarkerPath))
                {
                    File.Delete(_crashMarkerPath);
                }
            }
            catch
            {
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public void RecordBreadcrumb(string category, string action)
    {
        if (string.IsNullOrWhiteSpace(category) && string.IsNullOrWhiteSpace(action))
        {
            return;
        }

        string safeCategory = SanitizeText(category);
        string safeAction = SanitizeText(action);
        string entry = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] [{safeCategory}] {safeAction}";

        lock (_syncLock)
        {
            if (_breadcrumbs.Count >= MaxBreadcrumbs)
            {
                _breadcrumbs.Dequeue();
            }

            _breadcrumbs.Enqueue(entry);
        }
    }

    /// <inheritdoc/>
    public void LogWarning(string source, string message, Exception? ex = null)
    {
        WriteEntry("WARN", source, message, ex, includeBreadcrumbs: false, isCrash: false, isTerminating: false);
    }

    /// <inheritdoc/>
    public void LogError(string source, string message, Exception? ex = null)
    {
        WriteEntry("ERROR", source, message, ex, includeBreadcrumbs: true, isCrash: false, isTerminating: false);
    }

    /// <inheritdoc/>
    public void LogCrash(string source, Exception? ex, string? message = null, bool isTerminating = false)
    {
        WriteEntry("CRASH", source, message ?? "Unhandled exception", ex, includeBreadcrumbs: true, isCrash: true, isTerminating: isTerminating);
    }

    /// <inheritdoc/>
    public string BuildBugReportText()
    {
        lock (_syncLock)
        {
            StringBuilder sb = new(4096);
            sb.AppendLine("========================================================================");
            sb.AppendLine("WinPDF Diagnostic & Error Report");
            sb.AppendLine("Privacy notice: File names, folder paths, usernames, emails, URLs, and");
            sb.AppendLine("document contents are automatically redacted from this report.");
            sb.AppendLine("========================================================================");
            sb.AppendLine($"Generated (UTC): {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z");
            AppendEnvironmentBlock(sb);

            if (_breadcrumbs.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("--- Recent Session Activity (Anonymous Breadcrumbs) ---");
                foreach (string crumb in _breadcrumbs)
                {
                    sb.AppendLine(crumb);
                }
            }

            sb.AppendLine();
            sb.AppendLine("--- Recent Local Log Tail (winpdf.log) ---");
            string tail = ReadLogTailLocked(CurrentLogFilePath, MaxReportTailChars);
            if (string.IsNullOrWhiteSpace(tail))
            {
                sb.AppendLine("(No log entries recorded yet.)");
            }
            else
            {
                sb.AppendLine(tail);
            }

            return sb.ToString();
        }
    }

    /// <inheritdoc/>
    public async Task ExportBugReportAsync(string targetFilePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFilePath);
        string report = BuildBugReportText();
        await File.WriteAllTextAsync(targetFilePath, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
    }

    /// <inheritdoc/>
    public long GetLogDirectorySizeBytes()
    {
        lock (_syncLock)
        {
            try
            {
                if (!Directory.Exists(LogDirectoryPath))
                {
                    return 0;
                }

                long total = 0;
                foreach (string file in Directory.EnumerateFiles(LogDirectoryPath, "*.log"))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch
                    {
                    }
                }

                return total;
            }
            catch
            {
                return 0;
            }
        }
    }

    /// <inheritdoc/>
    public void ClearLogs()
    {
        lock (_syncLock)
        {
            try
            {
                Directory.CreateDirectory(LogDirectoryPath);
                foreach (string file in Directory.EnumerateFiles(LogDirectoryPath, "*.log"))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                    }
                }

                if (File.Exists(_crashMarkerPath))
                {
                    try
                    {
                        File.Delete(_crashMarkerPath);
                    }
                    catch
                    {
                    }
                }

                _previousSessionCrashed = false;
                _hasRecordedCrash = false;
                WriteSessionHeaderLocked();
            }
            catch
            {
            }
        }
    }

    /// <inheritdoc/>
    public string BuildGitHubIssueUrl()
    {
        string buildConfig =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        string body =
            $"### Environment\n" +
            $"- **WinPDF version:** {AppVersion} ({buildConfig}, {RuntimeInformation.ProcessArchitecture})\n" +
            $"- **OS:** {RuntimeInformation.OSDescription} (Build {Environment.OSVersion.Version})\n" +
            $"- **.NET Runtime:** {RuntimeInformation.FrameworkDescription}\n" +
            $"- **UI Language:** {CultureInfo.CurrentUICulture.Name}\n\n" +
            $"### What happened?\n" +
            $"<!-- Describe the issue or crash briefly. -->\n\n" +
            $"### Steps to reproduce\n" +
            $"1. \n2. \n\n" +
            $"### Diagnostic log\n" +
            $"<!-- Drag and drop your exported bug report (.txt) or winpdf.log here (no personal data is included). -->\n";

        string encodedBody = Uri.EscapeDataString(body);
        return $"{GitHubIssuesBaseUrl}?labels=bug&body={encodedBody}";
    }

    /// <summary>
    /// Formats a file byte count into an anonymous size bucket (e.g. <c>&lt;1MB</c>, <c>1-5MB</c>, <c>5-25MB</c>)
    /// so breadcrumbs never expose exact file sizes that could fingerprint a document.
    /// </summary>
    /// <param name="bytes">File length in bytes.</param>
    /// <returns>An anonymous size bucket string.</returns>
    public static string FormatAnonymousSizeBucket(long bytes)
    {
        if (bytes < 0)
        {
            return "unknown";
        }

        const long mb = 1024 * 1024;
        return bytes switch
        {
            < 256 * 1024 => "<256KB",
            < mb => "256KB-1MB",
            < 5 * mb => "1-5MB",
            < 25 * mb => "5-25MB",
            < 100 * mb => "25-100MB",
            _ => ">100MB"
        };
    }

    private void WriteEntry(
        string level,
        string source,
        string message,
        Exception? ex,
        bool includeBreadcrumbs,
        bool isCrash,
        bool isTerminating)
    {
        lock (_syncLock)
        {
            try
            {
                Directory.CreateDirectory(LogDirectoryPath);
                if (!_initialized)
                {
                    _initialized = true;
                    PruneOldAndLegacyLogsLocked();
                    WriteSessionHeaderLocked();
                }

                RotateIfNeededLocked();

                StringBuilder sb = new(1024);
                if (isCrash)
                {
                    sb.AppendLine();
                    sb.AppendLine("==================== CRASH REPORT ====================");
                }

                string safeSource = SanitizeText(source);
                string safeMsg = SanitizeText(message);
                sb.AppendLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{level}] [sid:{_sessionId}] [{safeSource}] {safeMsg}");

                if (isCrash)
                {
                    sb.AppendLine($"  IsTerminating: {isTerminating}");
                }

                if (includeBreadcrumbs)
                {
                    sb.AppendLine($"  Memory: {FormatMemorySnapshot()}");
                    if (_breadcrumbs.Count > 0)
                    {
                        sb.AppendLine("  Recent breadcrumbs:");
                        foreach (string crumb in _breadcrumbs)
                        {
                            sb.AppendLine($"    {crumb}");
                        }
                    }
                }

                if (ex is not null)
                {
                    AppendSanitizedException(sb, ex, depth: 0);
                }

                if (isCrash)
                {
                    _hasRecordedCrash = true;
                    sb.AppendLine("======================================================");
                    try
                    {
                        File.WriteAllText(_crashMarkerPath, $"{DateTimeOffset.UtcNow:O}\n{_sessionId}\n");
                    }
                    catch
                    {
                    }
                }

                File.AppendAllText(CurrentLogFilePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                EnforceTotalSizeCapLocked();
            }
            catch
            {
                // Never throw from logger.
            }
        }
    }

    private void WriteSessionHeaderLocked()
    {
        StringBuilder sb = new(512);
        sb.AppendLine();
        sb.AppendLine($"--- Session {_sessionId} started at {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} ---");
        AppendEnvironmentBlock(sb);
        File.AppendAllText(CurrentLogFilePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void AppendEnvironmentBlock(StringBuilder sb)
    {
        string buildConfig =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        sb.AppendLine($"App: WinPDF {AppVersion} ({buildConfig}, {RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} (Build {Environment.OSVersion.Version})");
        sb.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription} | Lang: {CultureInfo.CurrentUICulture.Name}");
        sb.AppendLine($"Hardware: Cores={Environment.ProcessorCount} | RAM={GetTotalSystemRamBucket()} | Touch={_hasTouchDigitizer} | Pen={_hasPenDigitizer}");
        sb.AppendLine($"Memory: {FormatMemorySnapshot()}");
    }

    private void AppendSanitizedException(StringBuilder sb, Exception ex, int depth)
    {
        if (depth > 6)
        {
            sb.AppendLine("  (Inner exception depth limit reached)");
            return;
        }

        string indent = new(' ', (depth + 1) * 2);
        string typeName = ex.GetType().FullName ?? ex.GetType().Name;
        string safeMessage = SanitizeText(ex.Message);
        sb.AppendLine($"{indent}Exception: {typeName} (HResult=0x{ex.HResult:X8})");
        if (!string.IsNullOrWhiteSpace(safeMessage))
        {
            sb.AppendLine($"{indent}Message: {safeMessage}");
        }

        if (ex is PdfiumException pdfEx)
        {
            sb.AppendLine($"{indent}PdfiumErrorCode: {pdfEx.ErrorCode}");
        }

        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine($"{indent}StackTrace:");
            string[] lines = ex.StackTrace.Split('\n');
            int maxLines = Math.Min(lines.Length, 40);
            for (int i = 0; i < maxLines; i++)
            {
                string trimmed = lines[i].TrimEnd('\r');
                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    sb.AppendLine($"{indent}  {SanitizeText(trimmed)}");
                }
            }

            if (lines.Length > maxLines)
            {
                sb.AppendLine($"{indent}  ... ({lines.Length - maxLines} more frames omitted)");
            }
        }

        if (ex is AggregateException aggEx && aggEx.InnerExceptions.Count > 1)
        {
            int count = Math.Min(aggEx.InnerExceptions.Count, 4);
            for (int i = 0; i < count; i++)
            {
                sb.AppendLine($"{indent}InnerException[{i}]:");
                AppendSanitizedException(sb, aggEx.InnerExceptions[i], depth + 1);
            }
        }
        else if (ex.InnerException is not null)
        {
            sb.AppendLine($"{indent}InnerException:");
            AppendSanitizedException(sb, ex.InnerException, depth + 1);
        }
    }

    private void RotateIfNeededLocked()
    {
        if (!File.Exists(CurrentLogFilePath))
        {
            return;
        }

        FileInfo info = new(CurrentLogFilePath);
        if (info.Length < MaxSingleFileBytes)
        {
            return;
        }

        for (int i = MaxArchivedFiles; i >= 1; i--)
        {
            string src = i == 1
                ? CurrentLogFilePath
                : Path.Combine(LogDirectoryPath, $"winpdf.{i - 1}.log");
            string dst = Path.Combine(LogDirectoryPath, $"winpdf.{i}.log");

            if (File.Exists(src))
            {
                try
                {
                    File.Move(src, dst, overwrite: true);
                }
                catch
                {
                }
            }
        }
    }

    private void PruneOldAndLegacyLogsLocked()
    {
        if (!Directory.Exists(LogDirectoryPath))
        {
            return;
        }

        DateTime cutoffUtc = DateTime.UtcNow.AddDays(-MaxLogAgeDays);

        // Remove legacy unsanitized crash logs from earlier versions so no personal paths linger on disk.
        foreach (string legacyName in new[] { "crash.log", "crash.old.log" })
        {
            string legacyPath = Path.Combine(LogDirectoryPath, legacyName);
            if (File.Exists(legacyPath))
            {
                try
                {
                    File.Delete(legacyPath);
                }
                catch
                {
                }
            }
        }

        foreach (string file in Directory.EnumerateFiles(LogDirectoryPath, "*.log"))
        {
            if (string.Equals(file, CurrentLogFilePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                FileInfo fi = new(file);
                if (fi.LastWriteTimeUtc < cutoffUtc)
                {
                    fi.Delete();
                }
            }
            catch
            {
            }
        }

        EnforceTotalSizeCapLocked();
    }

    private void EnforceTotalSizeCapLocked()
    {
        try
        {
            List<FileInfo> files = new();
            long total = 0;
            foreach (string path in Directory.EnumerateFiles(LogDirectoryPath, "*.log"))
            {
                FileInfo fi = new(path);
                files.Add(fi);
                total += fi.Length;
            }

            if (total <= MaxTotalDirectoryBytes)
            {
                return;
            }

            files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            foreach (FileInfo fi in files)
            {
                if (total <= MaxTotalDirectoryBytes)
                {
                    break;
                }

                if (string.Equals(fi.FullName, CurrentLogFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long len = fi.Length;
                try
                {
                    fi.Delete();
                    total -= len;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static string ReadLogTailLocked(string path, int maxChars)
    {
        try
        {
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            string text = File.ReadAllText(path, Encoding.UTF8);
            if (text.Length <= maxChars)
            {
                return text.Trim();
            }

            return "... (older entries truncated) ...\n" + text[^maxChars..].Trim();
        }
        catch
        {
            return "(Unable to read log file.)";
        }
    }

    private static string FormatMemorySnapshot()
    {
        try
        {
            using Process proc = Process.GetCurrentProcess();
            double workingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            double privateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
            double managedMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
            return FormattableString.Invariant($"WS={workingSetMb:F1}MB Private={privateMb:F1}MB Managed={managedMb:F1}MB");
        }
        catch
        {
            return "unavailable";
        }
    }

    private static string GetTotalSystemRamBucket()
    {
        try
        {
            GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
            double gb = gcInfo.TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0);
            if (gb <= 0.1)
            {
                return "unknown";
            }

            int roundedGb = Math.Max(1, (int)Math.Round(gb));
            return $"{roundedGb}GB";
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>
    /// Scrubs personal data (file paths, usernames, machine names, email addresses, and external URLs)
    /// from <paramref name="input"/> while preserving technical diagnostics and source-relative WinPDF frames.
    /// </summary>
    /// <param name="input">Raw diagnostic text.</param>
    /// <returns>Sanitized text safe for external bug reports.</returns>
    public string SanitizeText(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        string result = input;

        // 1. Preserve relative source paths in PDB stack traces (e.g. "C:\Dev\Repos\WinPDF\src\WinPDF\..." -> "src\WinPDF\...")
        result = SourceCodePathRegex().Replace(result, "src\\WinPDF\\");

        // 2. Replace app base directory and known profile directories first
        if (!string.IsNullOrEmpty(_appBaseDir))
        {
            result = result.Replace(_appBaseDir, "<APP_DIR>", StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrEmpty(_localAppDataPath))
        {
            result = result.Replace(_localAppDataPath, "<LOCALAPPDATA>", StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrEmpty(_roamingAppDataPath))
        {
            result = result.Replace(_roamingAppDataPath, "<APPDATA>", StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrEmpty(_userProfilePath))
        {
            result = result.Replace(_userProfilePath, "<USER_PROFILE>", StringComparison.OrdinalIgnoreCase);
        }

        // 3. Scrub UNC network paths (\\server\share\...)
        result = UncPathRegex().Replace(result, match => RedactPathPreservingExtension(match.Value, "<UNC_PATH>"));

        // 4. Scrub arbitrary Windows drive paths (C:\...\file.pdf -> <PATH:.pdf>), keeping Windows system DLLs readable
        result = WindowsDrivePathRegex().Replace(result, match =>
        {
            string path = match.Value;
            if (path.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase))
            {
                return "<SYS_DIR>\\" + Path.GetFileName(path);
            }

            return RedactPathPreservingExtension(path, "<PATH>");
        });

        // 5. Scrub residual <USER_PROFILE>\... or <LOCALAPPDATA>\... user file paths
        result = ProfilePlaceholderPathRegex().Replace(result, match =>
        {
            string path = match.Value;
            if (path.StartsWith("<LOCALAPPDATA>\\WinPDF\\logs", StringComparison.OrdinalIgnoreCase))
            {
                return "<LOGS_DIR>";
            }

            if (path.StartsWith("<LOCALAPPDATA>\\WinPDF\\settings.json", StringComparison.OrdinalIgnoreCase))
            {
                return "<SETTINGS_FILE>";
            }

            return RedactPathPreservingExtension(path, "<USER_PATH>");
        });

        // 6. Scrub URIs and email addresses
        result = HttpUrlRegex().Replace(result, "<URL>");
        result = SchemeUriRegex().Replace(result, match => $"<URI:{match.Groups[1].Value.ToLowerInvariant()}>");
        result = EmailRegex().Replace(result, "<EMAIL>");

        // 7. Scrub current Windows username and machine name if they appear standalone
        if (_userName.Length >= 3)
        {
            result = Regex.Replace(result, $@"\b{Regex.Escape(_userName)}\b", "<USER>", RegexOptions.IgnoreCase);
        }

        if (_machineName.Length >= 3)
        {
            result = Regex.Replace(result, $@"\b{Regex.Escape(_machineName)}\b", "<MACHINE>", RegexOptions.IgnoreCase);
        }

        return result;
    }

    private static string RedactPathPreservingExtension(string rawPath, string tag)
    {
        string trimmed = rawPath.TrimEnd('\'', '"', '.', ',', ';', ')', ']', '}');
        string ext = string.Empty;
        try
        {
            ext = Path.GetExtension(trimmed);
        }
        catch
        {
        }

        if (!string.IsNullOrEmpty(ext) && ext.Length is >= 2 and <= 6 && ext.All(c => c == '.' || char.IsLetterOrDigit(c)))
        {
            return $"{tag[..^1]}:{ext.ToLowerInvariant()}>";
        }

        return tag;
    }

    [GeneratedRegex(@"[A-Za-z]:\\[^\r\n""'<>|]*?\\src\\WinPDF\\", RegexOptions.IgnoreCase)]
    private static partial Regex SourceCodePathRegex();

    [GeneratedRegex(@"\\\\[A-Za-z0-9._-]+\\[^\r\n""'<>|]+", RegexOptions.IgnoreCase)]
    private static partial Regex UncPathRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^\r\n""'<>|]+", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsDrivePathRegex();

    [GeneratedRegex(@"<(?:USER_PROFILE|LOCALAPPDATA|APPDATA)>\\[^\r\n""'<>|\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex ProfilePlaceholderPathRegex();

    [GeneratedRegex(@"https?://[^\s""'<>)\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex(@"\b(mailto|tel|callto|sms|ftp|ftps|geo|bingmaps):[^\s""'<>)\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex SchemeUriRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailRegex();
}
