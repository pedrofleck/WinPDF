using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPDF.Helpers;
using WinPDF.Models;
using WinPDF.Services;

namespace WinPDF.ViewModels;

/// <summary>
/// View model managing the full-page settings categories, persisted preferences, and app information.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    /// <summary>
    /// Official Ko-fi page URL for voluntary project support.
    /// </summary>
    public const string SupportKoFiUrl = "https://ko-fi.com/fluentify";

    /// <summary>
    /// Pix key (email) for voluntary project support in Brazil.
    /// </summary>
    public const string SupportPixKey = "fluentifyapps@outlook.com";

    private readonly ShellViewModel _shellViewModel;
    private readonly ISettingsService _settingsService;
    private readonly IDiagnosticLogService _diagnosticLogService;
    private readonly IFilePickerService _filePickerService;
    private readonly bool _isInitializing;

    /// <summary>
    /// Gets the shell view model for root window and document integration.
    /// </summary>
    public ShellViewModel ShellViewModel => _shellViewModel;

    /// <summary>
    /// Gets or sets the currently selected settings category.
    /// </summary>
    [ObservableProperty]
    public partial SettingsCategory SelectedCategory { get; set; } = SettingsCategory.Appearance;

    /// <summary>
    /// Gets or sets the application visual theme preference.
    /// </summary>
    public AppThemePreference AppTheme
    {
        get => _shellViewModel.CurrentTheme;
        set
        {
            if (_shellViewModel.CurrentTheme != value)
            {
                _shellViewModel.SetTheme(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThemeIndex));
            }
        }
    }

    /// <summary>
    /// Gets or sets the theme ComboBox selected index (0: System, 1: Light, 2: Dark).
    /// </summary>
    public int ThemeIndex
    {
        get => AppTheme switch
        {
            AppThemePreference.Light => 1,
            AppThemePreference.Dark => 2,
            _ => 0
        };
        set
        {
            AppTheme = value switch
            {
                1 => AppThemePreference.Light,
                2 => AppThemePreference.Dark,
                _ => AppThemePreference.System
            };
        }
    }

    /// <summary>
    /// Gets or sets the default document view mode upon opening files.
    /// </summary>
    public ViewMode DefaultViewMode
    {
        get => _defaultViewMode;
        set
        {
            if (_defaultViewMode != value)
            {
                _defaultViewMode = value;
                if (!_isInitializing)
                {
                    _settingsService.Update(s => s.DefaultViewMode = value);
                    if (!_shellViewModel.IsPresentationMode)
                    {
                        _shellViewModel.SetViewMode(value);
                    }
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(ViewModeIndex));
            }
        }
    }
    private ViewMode _defaultViewMode = ViewMode.Continuous;

    /// <summary>
    /// Gets or sets the view mode ComboBox selected index (0: Continuous, 1: Paged).
    /// </summary>
    public int ViewModeIndex
    {
        get => DefaultViewMode switch
        {
            ViewMode.Paged => 1,
            _ => 0
        };
        set
        {
            DefaultViewMode = value switch
            {
                1 => ViewMode.Paged,
                _ => ViewMode.Continuous
            };
        }
    }

    /// <summary>
    /// Gets or sets the default initial zoom option index (0: Fit Width, 1: Fit Page, 2: 100%).
    /// </summary>
    [ObservableProperty]
    public partial int DefaultZoomIndex { get; set; }

    partial void OnDefaultZoomIndexChanged(int value)
    {
        if (_isInitializing)
        {
            return;
        }

        int clamped = Math.Clamp(value, 0, 2);
        _settingsService.Update(s => s.DefaultZoomIndex = clamped);
        _shellViewModel.NotifyDefaultZoomPreferenceChanged(clamped);
    }

    /// <summary>
    /// Gets or sets the default open behavior index (0: New tab, 1: New window).
    /// </summary>
    [ObservableProperty]
    public partial int DefaultOpenBehaviorIndex { get; set; }

    partial void OnDefaultOpenBehaviorIndexChanged(int value)
    {
        if (_isInitializing)
        {
            return;
        }

        DocumentOpenTarget target = value == 1 ? DocumentOpenTarget.NewWindow : DocumentOpenTarget.NewTab;
        _settingsService.Update(s => s.DefaultOpenBehavior = target);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the last opened PDF document(s) should be reopened on startup.
    /// </summary>
    [ObservableProperty]
    public partial bool ReopenLastDocument { get; set; }

    partial void OnReopenLastDocumentChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s =>
        {
            s.ReopenLastDocument = value;
            if (value)
            {
                if (_shellViewModel.CurrentDocument is { } doc && !string.IsNullOrWhiteSpace(doc.FilePath))
                {
                    s.LastOpenedFilePath = doc.FilePath;
                    s.LastOpenedPageIndex = doc.CurrentPageIndex;
                }

                List<SavedOpenTab> openTabs = [];
                int activeIdx = 0;
                foreach (DocumentTabItem tab in _shellViewModel.Tabs)
                {
                    if (string.IsNullOrWhiteSpace(tab.FilePath))
                    {
                        continue;
                    }

                    if (ReferenceEquals(tab, _shellViewModel.SelectedTab))
                    {
                        activeIdx = openTabs.Count;
                    }

                    openTabs.Add(new SavedOpenTab
                    {
                        FilePath = tab.FilePath,
                        PageIndex = Math.Max(0, tab.Document?.CurrentPageIndex ?? tab.HibernatedState?.CurrentPageIndex ?? 0)
                    });
                }

                s.LastOpenedTabs = openTabs;
                s.LastOpenedTabIndex = activeIdx;
            }
        });
    }

    /// <summary>
    /// Gets or sets a value indicating whether recent documents are shown on the Home screen and in the Open dropdown menu.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowRecentFiles { get; set; }

    partial void OnShowRecentFilesChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s => s.ShowRecentFiles = value);
        _shellViewModel.OnShowRecentFilesPreferenceChanged(value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the last viewed page of each document should be remembered and restored.
    /// </summary>
    [ObservableProperty]
    public partial bool RememberDocumentPage { get; set; }

    partial void OnRememberDocumentPageChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s => s.RememberDocumentPage = value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether each document's custom view settings (zoom level and continuous/paged mode) should be remembered and restored.
    /// </summary>
    [ObservableProperty]
    public partial bool SaveDocumentViewSettings { get; set; }

    partial void OnSaveDocumentViewSettingsChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s => s.SaveDocumentViewSettings = value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether window size and maximized state should be remembered per document.
    /// </summary>
    [ObservableProperty]
    public partial bool RememberDocumentWindowBounds { get; set; }

    partial void OnRememberDocumentWindowBoundsChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s => s.RememberDocumentWindowBounds = value);
    }

    private readonly string _initialLanguage;

    /// <summary>
    /// Gets or sets the application language override code (e.g. "", "en-US", "pt-BR").
    /// </summary>
    [ObservableProperty]
    public partial string SelectedLanguage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether experimental AI-translated (Beta) languages
    /// are shown in the language selector (only active on Alpha/Beta builds).
    /// </summary>
    [ObservableProperty]
    public partial bool EnableAiBetaTranslations { get; set; }

    partial void OnEnableAiBetaTranslationsChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s => s.EnableAiBetaTranslations = value);
        if (!value && AppLanguageCatalog.IsBeta(SelectedLanguage))
        {
            SelectedLanguage = string.Empty;
        }

        OnPropertyChanged(nameof(AvailableLanguages));
    }

    /// <summary>
    /// Gets the list of languages currently available for selection based on <see cref="IsPreReleaseBuild"/>
    /// and <see cref="EnableAiBetaTranslations"/>.
    /// </summary>
    public IReadOnlyList<AppLanguageInfo> AvailableLanguages
    {
        get
        {
            bool includeBeta = IsPreReleaseBuild && EnableAiBetaTranslations;
            List<AppLanguageInfo> list = new(AppLanguageCatalog.All.Count);
            for (int i = 0; i < AppLanguageCatalog.All.Count; i++)
            {
                AppLanguageInfo lang = AppLanguageCatalog.All[i];
                if (includeBeta || !lang.IsBeta)
                {
                    list.Add(lang);
                }
            }

            return list;
        }
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        _settingsService.Update(s => s.AppLanguage = value);
        try
        {
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = value;
        }
        catch
        {
        }

        OnPropertyChanged(nameof(IsLanguageRestartNoticeVisible));
        OnPropertyChanged(nameof(IsSelectedLanguageBeta));
    }

    /// <summary>
    /// Gets a value indicating whether the language was changed from the launch language, requiring an app restart.
    /// </summary>
    public bool IsLanguageRestartNoticeVisible =>
        !string.Equals(_initialLanguage, SelectedLanguage, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets a value indicating whether the currently selected display language is a Beta translation
    /// on an Alpha/Beta pre-release build.
    /// </summary>
    public bool IsSelectedLanguageBeta => IsPreReleaseBuild && AppLanguageCatalog.IsBeta(SelectedLanguage);

    /// <summary>
    /// Returns the native display name for the currently selected language, or <see langword="null"/> if System default.
    /// </summary>
    public string? GetSelectedLanguageDisplayName()
    {
        for (int i = 0; i < AppLanguageCatalog.All.Count; i++)
        {
            if (string.Equals(AppLanguageCatalog.All[i].Code, SelectedLanguage, StringComparison.OrdinalIgnoreCase))
            {
                return AppLanguageCatalog.All[i].NativeName;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets a value indicating whether a touch digitizer is present on this device.
    /// </summary>
    public bool HasTouchDigitizer => _shellViewModel.HasTouchDigitizer;

    /// <summary>
    /// Gets a value indicating whether a pen/stylus digitizer is present on this device.
    /// </summary>
    public bool HasPenDigitizer => _shellViewModel.HasPenDigitizer;

    /// <summary>
    /// Gets or sets a value indicating whether the stylus barrel/side button always acts as an eraser regardless of active tool.
    /// </summary>
    public bool PenButtonAlwaysEraser
    {
        get => _shellViewModel.IsPenButtonAlwaysEraserEnabled;
        set
        {
            if (_shellViewModel.IsPenButtonAlwaysEraserEnabled != value)
            {
                _shellViewModel.IsPenButtonAlwaysEraserEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether touch drawing is active by default.
    /// </summary>
    public bool DefaultTouchDrawing
    {
        get => _shellViewModel.IsTouchDrawingEnabled;
        set
        {
            if (_shellViewModel.IsTouchDrawingEnabled != value)
            {
                _shellViewModel.IsTouchDrawingEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether edits are automatically saved to the active PDF file.
    /// </summary>
    public bool AutoSaveEnabled
    {
        get => _shellViewModel.AutoSaveEnabled;
        set
        {
            if (_shellViewModel.AutoSaveEnabled != value)
            {
                _shellViewModel.AutoSaveEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    private static readonly int[] AutoSaveIntervalOptionsSec = [5, 15, 30, 60, 120, 300];

    /// <summary>
    /// Gets or sets the selected ComboBox index for the auto-save interval.
    /// </summary>
    public int AutoSaveIntervalIndex
    {
        get
        {
            int sec = _shellViewModel.AutoSaveIntervalSeconds;
            for (int i = 0; i < AutoSaveIntervalOptionsSec.Length; i++)
            {
                if (AutoSaveIntervalOptionsSec[i] == sec)
                {
                    return i;
                }
            }

            return 2;
        }
        set
        {
            int idx = Math.Clamp(value, 0, AutoSaveIntervalOptionsSec.Length - 1);
            int targetSec = AutoSaveIntervalOptionsSec[idx];
            if (_shellViewModel.AutoSaveIntervalSeconds != targetSec)
            {
                _shellViewModel.AutoSaveIntervalSeconds = targetSec;
                OnPropertyChanged();
            }
        }
    }

    private static readonly int[] InkGroupingTimeoutOptionsMs = [0, 500, 1000, 1500, 2000, 3000];

    /// <summary>
    /// Gets or sets the selected ComboBox index for the consecutive pen stroke grouping timeout.
    /// </summary>
    public int InkStrokeGroupingIndex
    {
        get
        {
            int ms = _shellViewModel.InkStrokeGroupingTimeoutMs;
            for (int i = 0; i < InkGroupingTimeoutOptionsMs.Length; i++)
            {
                if (InkGroupingTimeoutOptionsMs[i] == ms)
                {
                    return i;
                }
            }

            return 0;
        }
        set
        {
            int idx = Math.Clamp(value, 0, InkGroupingTimeoutOptionsMs.Length - 1);
            int targetMs = InkGroupingTimeoutOptionsMs[idx];
            if (_shellViewModel.InkStrokeGroupingTimeoutMs != targetMs)
            {
                _shellViewModel.InkStrokeGroupingTimeoutMs = targetMs;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Gets the application display version string.
    /// </summary>
    public string AppVersion => typeof(SettingsViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion
        .Split('+')[0]
        ?? typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>
    /// Gets the runtime processor architecture description.
    /// </summary>
    public string AppArchitecture => RuntimeInformation.ProcessArchitecture.ToString();

    /// <summary>
    /// Gets a value indicating whether the current build is an alpha or beta pre-release.
    /// </summary>
    public bool IsPreReleaseBuild => _diagnosticLogService.IsPreReleaseBuild;

    /// <summary>
    /// Gets a value indicating whether the Diagnostic Logs card should be visible in Settings
    /// (always visible on Alpha/Beta builds, and also visible on stable builds if a crash was recorded).
    /// </summary>
    public bool ShowDiagnosticLogsCard => _diagnosticLogService.IsPreReleaseBuild || _diagnosticLogService.HasRecordedCrash;

    /// <summary>
    /// Gets or sets the formatted total size of local diagnostic log files.
    /// </summary>
    [ObservableProperty]
    public partial string FormattedLogSize { get; set; } = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsViewModel"/> class.
    /// </summary>
    /// <param name="shellViewModel">The parent shell view model.</param>
    /// <param name="settingsService">The disk settings persistence service.</param>
    /// <param name="diagnosticLogService">The local diagnostic logging service.</param>
    /// <param name="filePickerService">The file picker service for exporting bug reports.</param>
    public SettingsViewModel(
        ShellViewModel shellViewModel,
        ISettingsService settingsService,
        IDiagnosticLogService diagnosticLogService,
        IFilePickerService filePickerService)
    {
        _shellViewModel = shellViewModel;
        _settingsService = settingsService;
        _diagnosticLogService = diagnosticLogService;
        _filePickerService = filePickerService;

        _isInitializing = true;
        _defaultViewMode = _settingsService.Settings.DefaultViewMode;
        DefaultZoomIndex = Math.Clamp(_settingsService.Settings.DefaultZoomIndex, 0, 2);
        DefaultOpenBehaviorIndex = _settingsService.Settings.DefaultOpenBehavior == DocumentOpenTarget.NewWindow ? 1 : 0;
        ShowRecentFiles = _settingsService.Settings.ShowRecentFiles;
        ReopenLastDocument = _settingsService.Settings.ReopenLastDocument;
        RememberDocumentPage = _settingsService.Settings.RememberDocumentPage;
        SaveDocumentViewSettings = _settingsService.Settings.SaveDocumentViewSettings;
        RememberDocumentWindowBounds = _settingsService.Settings.RememberDocumentWindowBounds;
        EnableAiBetaTranslations = _settingsService.Settings.EnableAiBetaTranslations;
        string savedLang = _settingsService.Settings.AppLanguage ?? string.Empty;
        bool allowBeta = IsPreReleaseBuild && EnableAiBetaTranslations;
        SelectedLanguage = AppLanguageCatalog.IsSupported(savedLang, allowBeta) ? savedLang : string.Empty;
        _initialLanguage = SelectedLanguage;
        _isInitializing = false;

        _shellViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.CurrentTheme))
            {
                OnPropertyChanged(nameof(AppTheme));
                OnPropertyChanged(nameof(ThemeIndex));
            }
            else if (e.PropertyName == nameof(ShellViewModel.IsTouchDrawingEnabled))
            {
                OnPropertyChanged(nameof(DefaultTouchDrawing));
            }
            else if (e.PropertyName == nameof(ShellViewModel.HasTouchDigitizer))
            {
                OnPropertyChanged(nameof(HasTouchDigitizer));
            }
            else if (e.PropertyName == nameof(ShellViewModel.HasPenDigitizer))
            {
                OnPropertyChanged(nameof(HasPenDigitizer));
            }
            else if (e.PropertyName == nameof(ShellViewModel.IsPenButtonAlwaysEraserEnabled))
            {
                OnPropertyChanged(nameof(PenButtonAlwaysEraser));
            }
            else if (e.PropertyName == nameof(ShellViewModel.AutoSaveEnabled))
            {
                OnPropertyChanged(nameof(AutoSaveEnabled));
            }
            else if (e.PropertyName == nameof(ShellViewModel.AutoSaveIntervalSeconds))
            {
                OnPropertyChanged(nameof(AutoSaveIntervalIndex));
            }
            else if (e.PropertyName == nameof(ShellViewModel.InkStrokeGroupingTimeoutMs))
            {
                OnPropertyChanged(nameof(InkStrokeGroupingIndex));
            }
        };
    }

    /// <summary>
    /// Selects the active settings category.
    /// </summary>
    /// <param name="category">Target settings category.</param>
    [RelayCommand]
    public void SelectCategory(SettingsCategory category)
    {
        SelectedCategory = category;
    }

    /// <summary>
    /// Refreshes the displayed local diagnostic log directory size.
    /// </summary>
    public void RefreshLogSize()
    {
        long bytes = _diagnosticLogService.GetLogDirectorySizeBytes();
        string formatted = bytes switch
        {
            < 1024 => string.Format(CultureInfo.CurrentUICulture, "{0} B", bytes),
            < 1024 * 1024 => string.Format(CultureInfo.CurrentUICulture, "{0:F1} KB", bytes / 1024.0),
            _ => string.Format(CultureInfo.CurrentUICulture, "{0:F2} MB", bytes / (1024.0 * 1024.0))
        };
        FormattedLogSize = ResourceStrings.Format(ResourceKeys.SettingsAdvancedLogsSizeFormat, formatted);
        OnPropertyChanged(nameof(ShowDiagnosticLogsCard));
    }

    /// <summary>
    /// Opens the local diagnostic logs folder in Windows File Explorer.
    /// </summary>
    [RelayCommand]
    public void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(_diagnosticLogService.LogDirectoryPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_diagnosticLogService.LogDirectoryPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _diagnosticLogService.LogWarning("SettingsViewModel", "Failed to open logs folder", ex);
        }
    }

    /// <summary>
    /// Exports a single privacy-sanitized diagnostic bug report (<c>.txt</c>) to a user-chosen path.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public async Task ExportBugReportAsync(CancellationToken cancellationToken = default)
    {
        string suggested = $"WinPDF-report-{DateTime.Now:yyyyMMdd-HHmm}.txt";
        string? targetPath = await _filePickerService.PickSaveTextAsync(suggested, cancellationToken);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        try
        {
            await _diagnosticLogService.ExportBugReportAsync(targetPath, cancellationToken);
            RefreshLogSize();
            _shellViewModel.ShowNotification(
                ResourceStrings.Get(ResourceKeys.StatusBugReportExportedTitle),
                ResourceStrings.Get(ResourceKeys.StatusBugReportExportedMessage));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _diagnosticLogService.LogError("SettingsViewModel", "Failed to export bug report", ex);
        }
    }

    /// <summary>
    /// Clears rotated logs and resets the active local log file.
    /// </summary>
    [RelayCommand]
    public void ClearLogs()
    {
        _diagnosticLogService.ClearLogs();
        RefreshLogSize();
        _shellViewModel.ShowNotification(
            ResourceStrings.Get(ResourceKeys.StatusLogsClearedTitle),
            ResourceStrings.Get(ResourceKeys.StatusLogsClearedMessage));
    }

    /// <summary>
    /// Opens a pre-populated WinPDF GitHub issue page (with anonymous environment details only).
    /// </summary>
    [RelayCommand]
    public async Task ReportBugOnGitHubAsync()
    {
        try
        {
            Uri issueUri = new(_diagnosticLogService.BuildGitHubIssueUrl());
            _ = await Windows.System.Launcher.LaunchUriAsync(issueUri);
        }
        catch (Exception ex)
        {
            _diagnosticLogService.LogWarning("SettingsViewModel", "Failed to open GitHub issue URL", ex);
        }
    }

    /// <summary>
    /// Gets a value indicating whether the user's OS region or locale is Brazil (enabling Pix support).
    /// </summary>
    public bool IsBrazilRegion { get; } = DetectBrazilRegion();

    private static bool DetectBrazilRegion()
    {
        try
        {
            string geo = new Windows.Globalization.GeographicRegion().CodeTwoLetter;
            if (string.Equals(geo, "BR", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            if (string.Equals(RegionInfo.CurrentRegion.TwoLetterISORegionName, "BR", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
        }

        return string.Equals(CultureInfo.CurrentCulture.Name, "pt-BR", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Opens the official Ko-fi support page in the default browser.
    /// </summary>
    [RelayCommand]
    public async Task OpenKoFiSupportAsync()
    {
        try
        {
            _ = await Windows.System.Launcher.LaunchUriAsync(new Uri(SupportKoFiUrl));
        }
        catch (Exception ex)
        {
            _diagnosticLogService.LogWarning("SettingsViewModel", "Failed to open Ko-fi support URL", ex);
        }
    }

    /// <summary>
    /// Opens a pre-populated GitHub issue page for reporting issues or confirming a Beta translation works well.
    /// </summary>
    [RelayCommand]
    public async Task ReportBetaTranslationFeedbackAsync()
    {
        try
        {
            string code = string.IsNullOrWhiteSpace(SelectedLanguage) ? "unknown" : SelectedLanguage;
            string name = GetSelectedLanguageDisplayName() ?? code;
            string title = Uri.EscapeDataString($"[Translation] {name} ({code})");
            string body = Uri.EscapeDataString(
                $"### Translation Feedback\n" +
                $"- **Language:** {name} (`{code}`)\n" +
                $"- **WinPDF version:** {AppVersion}\n" +
                $"- **Translation file:** `translations/{code}.json`\n\n" +
                $"### Status (check one)\n" +
                $"- [ ] Looks good — ready to promote from Beta\n" +
                $"- [ ] Found translation issues (describe below)\n\n" +
                $"### Details / Suggested corrections\n" +
                $"<!-- Tell us what looks great or which strings need fixing. -->\n");

            Uri issueUri = new($"https://github.com/fluentifyapps/WinPDF/issues/new?labels=translation&title={title}&body={body}");
            _ = await Windows.System.Launcher.LaunchUriAsync(issueUri);
        }
        catch (Exception ex)
        {
            _diagnosticLogService.LogWarning("SettingsViewModel", "Failed to open Beta translation feedback URL", ex);
        }
    }
}
