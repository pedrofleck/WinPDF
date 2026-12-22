using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using WinPDF.Interop.Shell;
using WinPDF.Models;
using WinPDF.Rendering;
using WinPDF.Services;
using WinPDF.ViewModels;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace WinPDF;

/// <summary>
/// Application entry point configuring dependency injection and initial window activation.
/// </summary>
public partial class App : Application
{
    private readonly IServiceProvider _services;
    private MainWindow? _mainWindow;

    /// <summary>
    /// Gets the current application instance strongly typed.
    /// </summary>
    public static App CurrentApp => (App)Current;

    /// <summary>
    /// Gets the application-wide dependency injection service provider.
    /// </summary>
    public IServiceProvider Services => _services;

    /// <summary>
    /// Gets the window manager tracking per-window sessions.
    /// </summary>
    public WindowManager WindowManager => _services.GetRequiredService<WindowManager>();

    /// <summary>
    /// Releases the tracked reference to the initial main window once it has closed.
    /// </summary>
    /// <param name="window">The window that closed.</param>
    internal void NotifyWindowClosed(MainWindow window)
    {
        if (ReferenceEquals(_mainWindow, window))
        {
            _mainWindow = null;
        }
    }

    /// <summary>
    /// Initializes the singleton application object and configures dependency injection.
    /// </summary>
    public App()
    {
        TaskbarShellIntegration.ApplyProcessAppUserModelId();

        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnTaskSchedulerUnobservedTaskException;

        _services = ConfigureServices();

        ISettingsService settingsService = _services.GetRequiredService<ISettingsService>();
        try
        {
            string appLang = settingsService.Settings.AppLanguage;
            bool allowBetaLangs = DiagnosticLogService.Instance.IsPreReleaseBuild &&
                                  settingsService.Settings.EnableAiBetaTranslations;
            if (!string.IsNullOrEmpty(appLang) && !WinPDF.Helpers.AppLanguageCatalog.IsSupported(appLang, allowBetaLangs))
            {
                appLang = string.Empty;
            }

            if (!string.IsNullOrEmpty(appLang))
            {
                Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = appLang;
                System.Globalization.CultureInfo culture = System.Globalization.CultureInfo.GetCultureInfo(appLang);
                System.Globalization.CultureInfo.CurrentUICulture = culture;
                System.Globalization.CultureInfo.CurrentCulture = culture;
                System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
            }
            else
            {
                Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = string.Empty;
            }
        }
        catch
        {
        }

        InitializeComponent();

        string[] cmdArgs = Environment.GetCommandLineArgs();
        for (int i = 1; i < cmdArgs.Length; i++)
        {
            if (string.Equals(cmdArgs[i], "--autotest", StringComparison.OrdinalIgnoreCase))
            {
                WinPDF.Services.Diagnostics.AutoTestRunner.InitializeMonitoring();
                break;
            }
        }
    }

    private void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        DiagnosticLogService.Instance.LogCrash("XamlUnhandledException", e.Exception, e.Message, isTerminating: false);
        e.Handled = true;
    }

    private void OnCurrentDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        DiagnosticLogService.Instance.LogCrash(
            "AppDomainUnhandledException",
            e.ExceptionObject as Exception,
            e.ExceptionObject is Exception ? null : e.ExceptionObject?.ToString(),
            isTerminating: e.IsTerminating);
    }

    private void OnTaskSchedulerUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DiagnosticLogService.Instance.LogCrash("UnobservedTaskException", e.Exception, isTerminating: false);
        e.SetObserved();
    }

    private static IServiceProvider ConfigureServices()
    {
        ServiceCollection services = new();

        // Application-wide Singletons
        services.AddSingleton<IDiagnosticLogService>(DiagnosticLogService.Instance);
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<ISignatureStoreService, SignatureStoreService>();
        services.AddSingleton<WindowManager>();

        // Core PDF Engine & Rendering Caches
        services.AddSingleton<IPdfService, PdfiumService>();
        services.AddSingleton<TileCache>();
        services.AddSingleton<RecentThumbnailCacheService>();

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Invoked when the application is launched normally or via command-line arguments.
    /// </summary>
    /// <param name="args">Details about the launch request and arguments.</param>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (WindowManager.ActiveSession?.Window is { } activeWindow)
        {
            activeWindow.Activate();
            return;
        }

        if (_mainWindow is not null)
        {
            _mainWindow.Activate();
            return;
        }

        string[] cmdArgs = Environment.GetCommandLineArgs();

        // Check for automated diagnostic test mode or explicit blank new-window launch
        bool isAutoTest = false;
        string? autoTestPdf = null;
        bool isRamBenchmark = false;
        string? ramBenchmarkPdf = null;
        bool isNewBlankWindow = !string.IsNullOrWhiteSpace(args.Arguments) &&
            args.Arguments.Contains(TaskbarShellIntegration.NewWindowArgument, StringComparison.OrdinalIgnoreCase);
        for (int i = 1; i < cmdArgs.Length; i++)
        {
            string trimmedArg = cmdArgs[i].Trim('\"', ' ');
            if (string.Equals(trimmedArg, TaskbarShellIntegration.NewWindowArgument, StringComparison.OrdinalIgnoreCase))
            {
                isNewBlankWindow = true;
                continue;
            }

            if (string.Equals(cmdArgs[i], "--autotest", StringComparison.OrdinalIgnoreCase))
            {
                isAutoTest = true;
                if (i + 1 < cmdArgs.Length && !cmdArgs[i + 1].StartsWith('-'))
                {
                    autoTestPdf = cmdArgs[i + 1].Trim('\"', ' ');
                }
                break;
            }

            if (string.Equals(cmdArgs[i], "--ram-benchmark", StringComparison.OrdinalIgnoreCase))
            {
                isRamBenchmark = true;
                if (i + 1 < cmdArgs.Length && !cmdArgs[i + 1].StartsWith('-'))
                {
                    ramBenchmarkPdf = cmdArgs[i + 1].Trim('\"', ' ');
                }
                break;
            }
        }

        // Check MSIX file activation or command-line activation for file paths before creating main window
        string? startupPdf = null;
        if (!isAutoTest && !isRamBenchmark)
        {
            startupPdf = TryGetFileActivationPath();
        }

        if (startupPdf is null && !isAutoTest && !isRamBenchmark && !string.IsNullOrWhiteSpace(args.Arguments))
        {
            try
            {
                string rawArg = args.Arguments.Trim('\"', ' ');
                string fullPath = System.IO.Path.GetFullPath(rawArg);
                if (System.IO.File.Exists(fullPath) &&
                    string.Equals(System.IO.Path.GetExtension(fullPath), ".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    startupPdf = fullPath;
                }
            }
            catch (Exception ex)
            {
                DiagnosticLogService.Instance.LogWarning("App.OnLaunched", "Failed to parse launch arguments", ex);
            }
        }
        else if (!isAutoTest && !isRamBenchmark && cmdArgs.Length > 1)
        {
            try
            {
                string? launchFilePath = cmdArgs
                    .Skip(1)
                    .Select(arg => arg.Trim('\"', ' '))
                    .FirstOrDefault(arg => !arg.StartsWith('-') &&
                                           arg.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
                                           System.IO.File.Exists(arg));

                if (!string.IsNullOrWhiteSpace(launchFilePath))
                {
                    startupPdf = System.IO.Path.GetFullPath(launchFilePath);
                }
            }
            catch
            {
            }
        }

        WindowSession session = WindowManager.CreateSession(_services);
        ShellViewModel shellViewModel = session.ShellViewModel;
        DiagnosticLogService.Instance.InitializeSession(shellViewModel.HasTouchDigitizer, shellViewModel.HasPenDigitizer);
        bool isSessionRestore = false;
        int initialPageIndex = 0;
        List<SavedOpenTab>? tabsToRestore = null;
        int activeTabIndexToRestore = 0;

        if (startupPdf is null && !isAutoTest && !isRamBenchmark && !isNewBlankWindow)
        {
            ISettingsService settingsService = _services.GetRequiredService<ISettingsService>();
            if (settingsService.Settings.ReopenLastDocument)
            {
                if (settingsService.Settings.LastOpenedTabs is { Count: > 0 } savedTabs)
                {
                    tabsToRestore = savedTabs.Where(t => !string.IsNullOrWhiteSpace(t.FilePath)).ToList();
                    activeTabIndexToRestore = Math.Clamp(settingsService.Settings.LastOpenedTabIndex, 0, Math.Max(0, tabsToRestore.Count - 1));
                    SavedOpenTab? primaryTab = tabsToRestore.ElementAtOrDefault(activeTabIndexToRestore);
                    if (primaryTab is not null && System.IO.File.Exists(primaryTab.FilePath))
                    {
                        shellViewModel.IsInitialDocumentOpening = true;
                        shellViewModel.InitialStartupWindowBounds = shellViewModel.ConsumeStartupWindowBounds(primaryTab.FilePath);
                    }
                    else if (tabsToRestore.FirstOrDefault(t => System.IO.File.Exists(t.FilePath)) is { } fallbackTab)
                    {
                        shellViewModel.IsInitialDocumentOpening = true;
                        shellViewModel.InitialStartupWindowBounds = shellViewModel.ConsumeStartupWindowBounds(fallbackTab.FilePath);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(settingsService.Settings.LastOpenedFilePath))
                {
                    string lastPath = settingsService.Settings.LastOpenedFilePath;
                    if (System.IO.File.Exists(lastPath))
                    {
                        startupPdf = lastPath;
                        isSessionRestore = true;
                        initialPageIndex = Math.Max(0, settingsService.Settings.LastOpenedPageIndex);
                    }
                    else
                    {
                        string missingFileName = System.IO.Path.GetFileName(lastPath);
                        if (string.IsNullOrWhiteSpace(missingFileName))
                        {
                            missingFileName = lastPath;
                        }

                        settingsService.Update(s =>
                        {
                            s.LastOpenedFilePath = null;
                            s.LastOpenedPageIndex = 0;
                        });
                        shellViewModel.ShowMissingLastDocumentNotification(missingFileName);
                    }
                }
            }
        }

        if (startupPdf is not null && !shellViewModel.IsInitialDocumentOpening)
        {
            shellViewModel.IsInitialDocumentOpening = true;
            shellViewModel.InitialStartupWindowBounds = shellViewModel.ConsumeStartupWindowBounds(startupPdf);
        }

        _mainWindow = new MainWindow(session);

        if (isAutoTest)
        {
            _mainWindow.Activate();
            WinPDF.Services.Diagnostics.AutoTestRunner.Run(_mainWindow, autoTestPdf);
            return;
        }

        if (isRamBenchmark)
        {
            _mainWindow.Activate();
            WinPDF.Services.Diagnostics.RamBenchmarkRunner.Run(_mainWindow, ramBenchmarkPdf);
            return;
        }

        _mainWindow.Activate();
        shellViewModel.RefreshTaskbarJumpList();

        if (DiagnosticLogService.Instance.ConsumePreviousCrashFlag())
        {
            _mainWindow.DispatcherQueue.TryEnqueue(shellViewModel.ShowPreviousCrashNotification);
        }

        if (tabsToRestore is { Count: > 0 })
        {
            List<SavedOpenTab> restoreCopy = tabsToRestore;
            int restoreIdx = activeTabIndexToRestore;
            _mainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                _ = shellViewModel.RestoreLastSessionTabsAsync(restoreCopy, restoreIdx);
            });
        }
        else if (startupPdf is not null)
        {
            string pathToOpen = startupPdf;
            bool restoreFlag = isSessionRestore;
            int pageToRestore = initialPageIndex;
            _mainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                _ = shellViewModel.OpenFilePathAsync(
                    pathToOpen,
                    default,
                    isStartupSessionRestore: restoreFlag,
                    initialPageIndex: pageToRestore);
            });
        }
        else if (!isAutoTest && !isRamBenchmark)
        {
            ISettingsService settingsService = _services.GetRequiredService<ISettingsService>();
            if (settingsService.Settings.ShowRecentFiles &&
                (settingsService.Settings.RecentFiles.Count > 0 || settingsService.Settings.PinnedFiles.Count > 0))
            {
                _mainWindow.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!shellViewModel.HasDocument)
                    {
                        shellViewModel.IsHomeViewOpen = true;
                    }
                });
            }
        }
    }

    /// <summary>
    /// Handles activation args redirected from a secondary instance (single-instance mode).
    /// </summary>
    /// <param name="activatedArgs">The redirected activation arguments.</param>
    public void HandleExternalActivation(Microsoft.Windows.AppLifecycle.AppActivationArguments activatedArgs)
    {
        WindowSession? targetSession = WindowManager.ActiveSession ?? WindowManager.Sessions.FirstOrDefault();
        MainWindow? targetWindow = targetSession?.Window ?? _mainWindow;
        if (targetWindow is null)
        {
            return;
        }

        List<string> pdfPaths = ExtractPdfPathsFromActivation(activatedArgs, out bool forceNewWindow);

        targetWindow.DispatcherQueue.TryEnqueue(() =>
        {
            ISettingsService settingsService = _services.GetRequiredService<ISettingsService>();
            bool openInNewWindow = forceNewWindow ||
                                   settingsService.Settings.DefaultOpenBehavior == DocumentOpenTarget.NewWindow;

            if (pdfPaths.Count == 0)
            {
                if (forceNewWindow)
                {
                    WindowManager.OpenNewWindowWithFiles([]);
                }
                else
                {
                    targetWindow.BringToForeground();
                }

                return;
            }

            if (openInNewWindow)
            {
                WindowManager.OpenNewWindowWithFiles(pdfPaths);
                return;
            }

            targetWindow.BringToForeground();
            _ = OpenPathsInSessionAsync(targetSession!.ShellViewModel, pdfPaths);
        });
    }

    private static async Task OpenPathsInSessionAsync(ShellViewModel shellViewModel, IReadOnlyList<string> pdfPaths)
    {
        foreach (string path in pdfPaths)
        {
            await shellViewModel.OpenFilePathAsync(path, default, openInNewTab: true);
        }
    }

    private static List<string> ExtractPdfPathsFromActivation(
        Microsoft.Windows.AppLifecycle.AppActivationArguments activatedArgs,
        out bool forceNewWindow)
    {
        List<string> paths = [];
        forceNewWindow = false;

        try
        {
            if (activatedArgs.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File &&
                activatedArgs.Data is Windows.ApplicationModel.Activation.IFileActivatedEventArgs fileArgs)
            {
                foreach (Windows.Storage.IStorageItem item in fileArgs.Files)
                {
                    if (!string.IsNullOrWhiteSpace(item.Path) &&
                        string.Equals(System.IO.Path.GetExtension(item.Path), ".pdf", StringComparison.OrdinalIgnoreCase) &&
                        System.IO.File.Exists(item.Path))
                    {
                        paths.Add(System.IO.Path.GetFullPath(item.Path));
                    }
                }
            }
            else if (activatedArgs.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Launch &&
                     activatedArgs.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs &&
                     !string.IsNullOrWhiteSpace(launchArgs.Arguments))
            {
                string raw = launchArgs.Arguments.Trim();
                if (raw.Contains(TaskbarShellIntegration.NewWindowArgument, StringComparison.OrdinalIgnoreCase))
                {
                    forceNewWindow = true;
                }

                string cleaned = raw.Replace(TaskbarShellIntegration.NewWindowArgument, string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Trim('\"', ' ');
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    string fullPath = System.IO.Path.GetFullPath(cleaned);
                    if (System.IO.File.Exists(fullPath) &&
                        string.Equals(System.IO.Path.GetExtension(fullPath), ".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        paths.Add(fullPath);
                    }
                }
            }
        }
        catch
        {
        }

        return paths;
    }

    private static string? TryGetFileActivationPath()
    {
        try
        {
            var activatedArgs = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activatedArgs.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File &&
                activatedArgs.Data is Windows.ApplicationModel.Activation.IFileActivatedEventArgs fileArgs &&
                fileArgs.Files.Count > 0)
            {
                foreach (Windows.Storage.IStorageItem item in fileArgs.Files)
                {
                    if (!string.IsNullOrWhiteSpace(item.Path) &&
                        string.Equals(System.IO.Path.GetExtension(item.Path), ".pdf", StringComparison.OrdinalIgnoreCase) &&
                        System.IO.File.Exists(item.Path))
                    {
                        return System.IO.Path.GetFullPath(item.Path);
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }
}
