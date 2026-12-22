using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPDF.Helpers;
using WinPDF.Interop.Printing;
using WinPDF.Models;
using WinPDF.Rendering;
using WinPDF.Services;

namespace WinPDF.ViewModels;

/// <summary>
/// Top-level shell view model orchestrating the window chrome, navigation sidebar,
/// tool selection, active document, theme preferences, and system dialogs.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly IFilePickerService _filePickerService;
    private readonly IDialogService _dialogService;
    private readonly IPdfService _pdfService;
    private readonly TileCache _tileCache;
    private readonly IWindowContext _windowContext;
    private readonly ISettingsService _settingsService;
    private readonly ISignatureStoreService _signatureStoreService;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcherQueue;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly bool _isInitializingSettings;
    private string? _pendingNotificationTitle;
    private string? _pendingNotificationMessage;
    private string? _startupBoundsConsumedPath;

    /// <summary>
    /// Gets or sets a callback invoked before closing or switching documents to capture current window bounds.
    /// </summary>
    public Func<DocumentWindowBounds?>? CaptureWindowBounds { get; set; }

    /// <summary>
    /// Gets or sets the saved window bounds to apply immediately before showing the window on startup.
    /// </summary>
    public DocumentWindowBounds? InitialStartupWindowBounds { get; set; }

    /// <summary>
    /// Event raised when a newly opened document in an existing window has saved bounds to restore.
    /// </summary>
    public event Action<DocumentWindowBounds>? DocumentWindowBoundsRestoreRequested;

    /// <summary>
    /// Gets or sets the decoded image waiting to be positioned on a PDF page via <see cref="AnnotationTool.InsertImage"/>.
    /// </summary>
    public PdfCapturedImage? PendingImageToInsert { get; set; }

    /// <summary>
    /// Gets the application settings persistence service.
    /// </summary>
    public ISettingsService SettingsService => _settingsService;

    /// <summary>
    /// Gets the persisted default zoom option index (0: Fit Width, 1: Fit Page, 2: 100%).
    /// </summary>
    public int DefaultZoomIndex => _settingsService.Settings.DefaultZoomIndex;

    /// <summary>
    /// Gets a value indicating whether each document's custom view settings (zoom factor and view mode) should be retained.
    /// </summary>
    public bool SaveDocumentViewSettings => _settingsService.Settings.SaveDocumentViewSettings;

    /// <summary>
    /// Event raised when a non-intrusive top InfoBar notification should be shown.
    /// </summary>
    public event Action<string, string>? NotificationRequested;

    /// <summary>
    /// Event raised when the user changes the default zoom preference in Settings.
    /// </summary>
    public event Action<int>? DefaultZoomPreferenceChanged;

    /// <summary>
    /// Event raised when a 30-second background cache trim has completed, notifying UI components
    /// (such as <see cref="Controls.PdfPageCanvas"/>) to clear off-screen detail patches and buffers.
    /// </summary>
    public event Action? BackgroundTrimRequested;

    /// <summary>
    /// Gets a value indicating whether the application window is currently minimized to the taskbar.
    /// </summary>
    [ObservableProperty]
    public partial bool IsWindowMinimized { get; set; }

    /// <summary>
    /// Gets a value indicating whether Windows battery saver / energy saver mode is currently active.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEnergySaverActive { get; set; }

    private CancellationTokenSource? _minimizeTrimCts;

    /// <summary>
    /// Gets or sets a value indicating whether the navigation sidebar pane is visible.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSidebarOpen { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the window width is below the 750 DIP compact threshold.
    /// </summary>
    [ObservableProperty]
    public partial bool IsCompactChrome { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the window width is at least 718 DIPs (500 DIPs document area plus
    /// the 218 DIPs minimum sidebar) so the sidebar can be opened manually. The sidebar still auto-closes below 950 DIPs.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSidebarAllowed { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the document area (window width minus the open sidebar) is narrower
    /// than 720 DIPs, which switches the bottom status bar to its compact layout.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDocumentAreaNarrow { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether programmatic sidebar changes should avoid overwriting user settings.
    /// </summary>
    public bool SuppressSidebarSettingsPersistence { get; set; }

    /// <summary>
    /// Gets or sets the active tab displayed in the sidebar (Thumbnails, Outline, Annotations, Bookmarks, Attachments).
    /// </summary>
    [ObservableProperty]
    public partial SidebarTab SidebarTab { get; set; } = SidebarTab.Thumbnails;

    partial void OnIsSidebarOpenChanged(bool value)
    {
        bool thumbnailsActive = !IsSettingsOpen && value && SidebarTab == SidebarTab.Thumbnails;
        CurrentDocument?.SetThumbnailsActive(thumbnailsActive);

        if (!_isInitializingSettings && !IsPresentationMode && !IsFullScreen && IsSidebarAllowed && !SuppressSidebarSettingsPersistence)
        {
            _settingsService.Update(s => s.IsSidebarOpen = value);
        }
    }

    partial void OnSidebarTabChanged(SidebarTab value)
    {
        bool thumbnailsActive = !IsSettingsOpen && IsSidebarOpen && value == SidebarTab.Thumbnails;
        CurrentDocument?.SetThumbnailsActive(thumbnailsActive);
    }

    /// <summary>
    /// Gets or sets the active page view mode (Continuous vertical scroll or Paged slide flip).
    /// </summary>
    [ObservableProperty]
    public partial ViewMode ViewMode { get; set; } = ViewMode.Continuous;

    partial void OnViewModeChanged(ViewMode value)
    {
        if (CurrentDocument is not null)
        {
            bool continuous = value == ViewMode.Continuous;
            if (CurrentDocument.IsContinuous != continuous)
            {
                CurrentDocument.IsContinuous = continuous;
            }
        }
    }

    /// <summary>
    /// Gets or sets the default annotation RGBA color applied when opening documents or creating new annotations.
    /// </summary>
    public PdfAnnotationColor DefaultAnnotationColor { get; set; } = PdfAnnotationColor.Yellow;

    /// <summary>
    /// Gets or sets the default text formatting style applied when creating new inline text boxes.
    /// </summary>
    public PdfFreeTextStyle DefaultTextStyle { get; set; } = PdfFreeTextStyle.Default;

    /// <summary>
    /// Gets a value indicating whether at least one annotation edit, move, creation, or deletion in the active document can be undone.
    /// </summary>
    public bool CanUndoAnnotation => CurrentDocument?.CanUndoAnnotation == true;

    /// <summary>
    /// Gets a value indicating whether at least one previously undone annotation action in the active document can be redone.
    /// </summary>
    public bool CanRedoAnnotation => CurrentDocument?.CanRedoAnnotation == true;

    /// <summary>
    /// Gets or sets the active interaction tool on the document canvas.
    /// </summary>
    [ObservableProperty]
    public partial AnnotationTool ActiveTool { get; set; } = AnnotationTool.Select;

    /// <summary>
    /// Gets or sets the geometric shape kind created by <see cref="AnnotationTool.Shape"/> (persisted across sessions).
    /// </summary>
    [ObservableProperty]
    public partial PdfAnnotationShapeKind ActiveShapeKind { get; set; } = PdfAnnotationShapeKind.Line;

    partial void OnActiveShapeKindChanged(PdfAnnotationShapeKind value)
    {
        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.LastUsedShape = value);
        }
    }

    /// <summary>
    /// Gets or sets the eraser behavior used by <see cref="AnnotationTool.Eraser"/> and S Pen eraser actions (persisted across sessions).
    /// </summary>
    [ObservableProperty]
    public partial PdfEraserMode ActiveEraserMode { get; set; } = PdfEraserMode.Stroke;

    partial void OnActiveEraserModeChanged(PdfEraserMode value)
    {
        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.LastUsedEraserMode = value);
        }
    }

    /// <summary>
    /// Gets or sets the preferred stroke / border thickness in PDF points for shapes and ink strokes.
    /// </summary>
    [ObservableProperty]
    public partial double StrokeThicknessPt { get; set; } = 2.0;

    partial void OnStrokeThicknessPtChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value * 2.0) / 2.0, 1.0, 12.0);
        if (Math.Abs(clamped - value) > 0.001)
        {
            StrokeThicknessPt = clamped;
            return;
        }

        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.DefaultStrokeWidthPt = clamped);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether touch contacts are routed to drawing instead of panning/zooming.
    /// </summary>
    [ObservableProperty]
    public partial bool IsTouchDrawingEnabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a touch digitizer is present on this device.
    /// Controls visibility of the <c>TouchDrawingToggle</c> toolbar button.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTouchOrPenDigitizer))]
    public partial bool HasTouchDigitizer { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a pen/stylus digitizer is present on this device.
    /// Used to choose the default state of <see cref="IsTouchDrawingEnabled"/> when not explicitly overridden.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTouchOrPenDigitizer))]
    public partial bool HasPenDigitizer { get; set; }

    /// <summary>
    /// Gets a value indicating whether either a touch or pen digitizer is present on this device.
    /// </summary>
    public bool HasTouchOrPenDigitizer => HasTouchDigitizer || HasPenDigitizer;

    /// <summary>
    /// Gets or sets a value indicating whether the stylus barrel/side button always acts as an eraser regardless of the active tool.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPenButtonAlwaysEraserEnabled { get; set; }

    partial void OnIsPenButtonAlwaysEraserEnabledChanged(bool value)
    {
        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.PenButtonAlwaysEraser = value);
        }
    }

    /// <summary>
    /// Gets or sets the interval in milliseconds within which consecutive pen strokes are grouped into one ink annotation (0 = disabled).
    /// </summary>
    [ObservableProperty]
    public partial int InkStrokeGroupingTimeoutMs { get; set; }

    partial void OnInkStrokeGroupingTimeoutMsChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 5000);
        if (clamped != value)
        {
            InkStrokeGroupingTimeoutMs = clamped;
            return;
        }

        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.InkStrokeGroupingTimeoutMs = clamped);
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autoSaveTimer;
    private bool _isAutoSaveInFlight;

    /// <summary>
    /// Gets or sets a value indicating whether edits are automatically saved to the active PDF file.
    /// </summary>
    [ObservableProperty]
    public partial bool AutoSaveEnabled { get; set; }

    partial void OnAutoSaveEnabledChanged(bool value)
    {
        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.AutoSaveEnabled = value);
        }

        SyncAutoSaveTimer();
    }

    /// <summary>
    /// Gets or sets the auto-save delay interval in seconds when <see cref="AutoSaveEnabled"/> is enabled.
    /// </summary>
    [ObservableProperty]
    public partial int AutoSaveIntervalSeconds { get; set; } = 30;

    partial void OnAutoSaveIntervalSecondsChanged(int value)
    {
        int clamped = Math.Clamp(value, 5, 3600);
        if (clamped != value)
        {
            AutoSaveIntervalSeconds = clamped;
            return;
        }

        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.AutoSaveIntervalSeconds = clamped);
        }

        SyncAutoSaveTimer(restartIfRunning: true);
    }

    private bool _isAutoAdjustingTouchDrawing;

    /// <summary>
    /// Marks that a touch digitizer has been detected dynamically.
    /// </summary>
    public void NotifyTouchDetected()
    {
        if (!HasTouchDigitizer)
        {
            HasTouchDigitizer = true;
            if (_settingsService.Settings.DefaultTouchDrawing is null && !HasPenDigitizer && !IsTouchDrawingEnabled)
            {
                _isAutoAdjustingTouchDrawing = true;
                try
                {
                    IsTouchDrawingEnabled = true;
                }
                finally
                {
                    _isAutoAdjustingTouchDrawing = false;
                }
            }
        }
    }

    /// <summary>
    /// Marks that a stylus/pen digitizer has been detected dynamically (e.g. an external tablet plugged in mid-session).
    /// </summary>
    public void NotifyPenDetected()
    {
        if (!HasPenDigitizer)
        {
            HasPenDigitizer = true;
            if (_settingsService.Settings.DefaultTouchDrawing is null && IsTouchDrawingEnabled)
            {
                _isAutoAdjustingTouchDrawing = true;
                try
                {
                    IsTouchDrawingEnabled = false;
                }
                finally
                {
                    _isAutoAdjustingTouchDrawing = false;
                }
            }
        }
    }

    private static bool DetectTouchDigitizer()
    {
        try
        {
            IReadOnlyList<Windows.Devices.Input.PointerDevice> devices = Windows.Devices.Input.PointerDevice.GetPointerDevices();
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool DetectPenDigitizer()
    {
        try
        {
            IReadOnlyList<Windows.Devices.Input.PointerDevice> devices = Windows.Devices.Input.PointerDevice.GetPointerDevices();
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Pen)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    partial void OnIsTouchDrawingEnabledChanged(bool value)
    {
        if (!_isInitializingSettings && !_isAutoAdjustingTouchDrawing)
        {
            _settingsService.Update(s => s.DefaultTouchDrawing = value);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the floating annotation toolbar is expanded.
    /// </summary>
    [ObservableProperty]
    public partial bool IsAnnotationToolbarOpen { get; set; }

    partial void OnIsAnnotationToolbarOpenChanged(bool value)
    {
        if (value)
        {
            PendingImageToInsert = null;
            if (ActiveTool is AnnotationTool.TextNote or AnnotationTool.InsertText or AnnotationTool.InsertImage)
            {
                ActiveTool = AnnotationTool.Select;
            }
        }
        else
        {
            IsAnnotationNoticeOpen = false;
            if (ActiveTool != AnnotationTool.Select)
            {
                ActiveTool = AnnotationTool.Select;
            }
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the annotation not implemented notice InfoBar is open.
    /// </summary>
    [ObservableProperty]
    public partial bool IsAnnotationNoticeOpen { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the floating document search bar is open.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    /// <summary>
    /// Gets or sets the search query text bound to the floating search box.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the floating search bar is matching case (<c>Aa</c>).
    /// </summary>
    [ObservableProperty]
    public partial bool IsSearchMatchCase { get; set; }

    /// <summary>
    /// Gets a value indicating whether non-empty text is currently selected in the active document.
    /// </summary>
    public bool HasTextSelection => CurrentDocument?.HasTextSelection ?? false;

    /// <summary>
    /// Gets the formatted search match counter string (e.g. "1 of 12") for the active document.
    /// </summary>
    public string SearchStatusText => CurrentDocument?.SearchStatusText ?? string.Empty;

    /// <summary>
    /// Event raised when the floating search bar should receive keyboard focus and select its query text.
    /// </summary>
    public event Action? SearchFocusRequested;

    /// <summary>
    /// Gets or sets the visual theme preference of the application.
    /// </summary>
    [ObservableProperty]
    public partial AppThemePreference CurrentTheme { get; set; } = AppThemePreference.System;

    partial void OnCurrentThemeChanged(AppThemePreference value)
    {
        if (!_isInitializingSettings)
        {
            _settingsService.Update(s => s.Theme = value);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether document night / inverted reading mode is active.
    /// This is independent of the application UI shell theme configured in settings.
    /// </summary>
    [ObservableProperty]
    public partial bool IsNightMode { get; set; }

    partial void OnIsNightModeChanged(bool value)
    {
        if (CurrentDocument is not null && CurrentDocument.IsNightMode != value)
        {
            CurrentDocument.IsNightMode = value;
        }
    }

    /// <summary>
    /// Toggles the document night reading mode.
    /// </summary>
    [RelayCommand]
    public void ToggleNightMode()
    {
        IsNightMode = !IsNightMode;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the full-page settings view is open.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabBarVisible))]
    [NotifyPropertyChangedFor(nameof(ShowDocumentChrome))]
    public partial bool IsSettingsOpen { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the Home screen displaying recent documents is currently shown.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabBarVisible))]
    [NotifyPropertyChangedFor(nameof(CanCloseHomeView))]
    [NotifyPropertyChangedFor(nameof(ShowDocumentChrome))]
    [NotifyPropertyChangedFor(nameof(ShowTitleBarDocumentName))]
    public partial bool IsHomeViewOpen { get; set; }

    /// <summary>
    /// Gets a value indicating whether the user can dismiss the Home screen back to an open document.
    /// </summary>
    public bool CanCloseHomeView => IsHomeViewOpen && HasDocument;

    /// <summary>
    /// Gets a value indicating whether document-specific chrome (Search, annotations, insert menu, sidebar) should be active.
    /// </summary>
    public bool ShowDocumentChrome => HasDocument && !IsHomeViewOpen;

    /// <summary>
    /// Closes the Home screen when returning to an already open document is possible.
    /// </summary>
    [RelayCommand]
    public void CloseHomeView()
    {
        if (CanCloseHomeView)
        {
            IsHomeViewOpen = false;
        }
    }

    /// <summary>
    /// Handles changes to the <see cref="AppSettings.ShowRecentFiles"/> setting.
    /// </summary>
    /// <param name="enabled">Whether recent files are enabled.</param>
    public void OnShowRecentFilesPreferenceChanged(bool enabled)
    {
        if (!enabled && IsHomeViewOpen)
        {
            IsHomeViewOpen = false;
        }
        else if (enabled &&
                 !HasDocument &&
                 !IsHomeViewOpen &&
                 (_settingsService.Settings.RecentFiles.Count > 0 || _settingsService.Settings.PinnedFiles.Count > 0))
        {
            IsHomeViewOpen = true;
        }
    }

    partial void OnIsSettingsOpenChanged(bool value)
    {
        CurrentDocument?.SetThumbnailsActive(!value && IsSidebarOpen && SidebarTab == SidebarTab.Thumbnails);
    }


    /// <summary>
    /// Gets or sets a value indicating whether dual page mode is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDualPage { get; set; }

    partial void OnIsDualPageChanged(bool value)
    {
        if (CurrentDocument is not null && CurrentDocument.IsDoublePage != value)
        {
            CurrentDocument.IsDoublePage = value;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether odd pages are aligned on the left.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOddPagesLeft { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether right-to-left document flow is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRightToLeft { get; set; }

    private readonly List<TabHibernationSnapshot> _closedTabsHistory = new();
    private const int MaxClosedTabsHistory = 15;
    private bool _isSwitchingTab;

    /// <summary>
    /// Gets a value indicating whether the shell is currently switching between document tabs.
    /// </summary>
    public bool IsSwitchingTab => _isSwitchingTab;

    /// <summary>
    /// Gets the collection of open document tabs hosted by this window.
    /// </summary>
    public ObservableCollection<DocumentTabItem> Tabs { get; } = new();

    /// <summary>
    /// Gets or sets the currently selected document tab, or <see langword="null"/> when no document is open.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMultipleTabs))]
    public partial DocumentTabItem? SelectedTab { get; set; }

    /// <summary>
    /// Gets a value indicating whether more than one document tab is currently open in this window.
    /// </summary>
    public bool HasMultipleTabs => Tabs.Count > 1;

    /// <summary>
    /// Gets a value indicating whether the top tab strip should be visible (only when more than one tab is open and not in presentation/settings).
    /// </summary>
    public bool IsTabBarVisible => HasMultipleTabs && !IsPresentationMode && !IsSettingsOpen && !IsHomeViewOpen;

    /// <summary>
    /// Gets a value indicating whether the centered document name in the TitleBar should be visible (hidden when the tab strip is shown).
    /// </summary>
    public bool ShowTitleBarDocumentName => HasDocument && !HasMultipleTabs && !IsHomeViewOpen;

    /// <summary>
    /// Gets the read-only history of recently closed tabs (most recent last) available for reopening.
    /// </summary>
    public IReadOnlyList<TabHibernationSnapshot> ClosedTabsHistory => _closedTabsHistory;

    /// <summary>
    /// Gets a value indicating whether at least one closed tab can be reopened.
    /// </summary>
    public bool CanReopenClosedTab => _closedTabsHistory.Count > 0;

    /// <summary>
    /// Gets a value indicating whether any open tab in this window has unsaved changes.
    /// </summary>
    public bool HasAnyUnsavedChanges => Tabs.Any(t => t.HasUnsavedChanges) || (CurrentDocument?.HasUnsavedChanges == true);

    /// <summary>
    /// Pops and returns the most recently closed tab snapshot, or <see langword="null"/> if history is empty.
    /// </summary>
    /// <returns>The most recent <see cref="TabHibernationSnapshot"/>, or <see langword="null"/>.</returns>
    public TabHibernationSnapshot? PopLastClosedTab()
    {
        if (_closedTabsHistory.Count == 0)
        {
            return null;
        }

        int lastIdx = _closedTabsHistory.Count - 1;
        TabHibernationSnapshot snapshot = _closedTabsHistory[lastIdx];
        _closedTabsHistory.RemoveAt(lastIdx);
        OnPropertyChanged(nameof(CanReopenClosedTab));
        return snapshot;
    }

    private void PushClosedTabSnapshot(TabHibernationSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.FilePath))
        {
            return;
        }

        _closedTabsHistory.Add(snapshot);
        if (_closedTabsHistory.Count > MaxClosedTabsHistory)
        {
            _closedTabsHistory.RemoveAt(0);
        }

        OnPropertyChanged(nameof(CanReopenClosedTab));
    }

    /// <summary>
    /// Gets or sets the active PDF document, or <c>null</c> if no document is currently open.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocument))]
    [NotifyPropertyChangedFor(nameof(ShowTitleBarDocumentName))]
    [NotifyPropertyChangedFor(nameof(ShowDocumentChrome))]
    [NotifyPropertyChangedFor(nameof(CanCloseHomeView))]
    [NotifyPropertyChangedFor(nameof(HasTextSelection))]
    [NotifyPropertyChangedFor(nameof(SearchStatusText))]
    [NotifyCanExecuteChangedFor(nameof(PrintCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopySelectedTextCommand))]
    public partial DocumentViewModel? CurrentDocument { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an initial document is opening from launch arguments.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocument))]
    [NotifyPropertyChangedFor(nameof(ShowTitleBarDocumentName))]
    [NotifyCanExecuteChangedFor(nameof(PrintCommand))]
    public partial bool IsInitialDocumentOpening { get; set; }

    /// <summary>
    /// Gets a value indicating whether a document is currently loaded or opening.
    /// </summary>
    public bool HasDocument => CurrentDocument is not null || IsInitialDocumentOpening;

    /// <summary>
    /// Gets or sets the window title string.
    /// </summary>
    [ObservableProperty]
    public partial string Title { get; set; }

    /// <summary>
    /// Gets or sets the formatted total page count string (e.g. "of 10").
    /// </summary>
    [ObservableProperty]
    public partial string FormattedPageCount { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the formatted zoom percentage string (e.g. "100%").
    /// </summary>
    [ObservableProperty]
    public partial string FormattedZoomPercent { get; set; } = "100%";

    /// <summary>
    /// Gets or sets an optional transition coordinator registered by the host window so that
    /// full-screen and presentation state mutations execute only after the fade-out curtain is 100% opaque.
    /// Parameters: (targetFullScreen, isPresentationTransition, applyStateAction).
    /// </summary>
    public Action<bool, bool, Action>? FullScreenTransitionRunner { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the window is in full screen mode (F11).
    /// </summary>
    [ObservableProperty]
    public partial bool IsFullScreen { get; set; }

    partial void OnIsFullScreenChanged(bool value)
    {
        if (!value && IsPresentationMode)
        {
            IsPresentationMode = false;
        }
    }

    private bool _hasSavedPresentationState;
    private bool _sidebarOpenBeforePresentation;
    private ViewMode _viewModeBeforePresentation = ViewMode.Continuous;
    private bool _dualPageBeforePresentation;
    private double _zoomBeforePresentation = 1.0;

    /// <summary>
    /// Gets the zoom factor captured right before entering presentation mode.
    /// </summary>
    public double ZoomBeforePresentation => _zoomBeforePresentation;

    /// <summary>
    /// Gets or sets a value indicating whether slide presentation mode is active (F5).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabBarVisible))]
    public partial bool IsPresentationMode { get; set; }

    partial void OnIsPresentationModeChanged(bool value)
    {
        if (CurrentDocument is not null)
        {
            CurrentDocument.IsPresentationMode = value;
        }

        if (!value && _hasSavedPresentationState)
        {
            _hasSavedPresentationState = false;
            int activePage = CurrentDocument?.CurrentPageIndex ?? 0;

            if (CurrentDocument is not null)
            {
                IsDualPage = _dualPageBeforePresentation;
                CurrentDocument.IsDoublePage = _dualPageBeforePresentation;
                bool restoreContinuous = _viewModeBeforePresentation == ViewMode.Continuous;
                ViewMode = _viewModeBeforePresentation;
                CurrentDocument.IsContinuous = restoreContinuous;
                CurrentDocument.GoToPage(activePage);
                if (_zoomBeforePresentation > 0.05)
                {
                    CurrentDocument.ZoomFactor = _zoomBeforePresentation;
                }
            }

            if (_sidebarOpenBeforePresentation)
            {
                SuppressSidebarSettingsPersistence = true;
                try
                {
                    if (IsSidebarAllowed)
                    {
                        IsSidebarOpen = true;
                    }
                }
                finally
                {
                    SuppressSidebarSettingsPersistence = false;
                }
                _sidebarOpenBeforePresentation = false;
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShellViewModel"/> class.
    /// </summary>
    /// <param name="filePickerService">File open and save picker service.</param>
    /// <param name="dialogService">Message and confirmation dialog service.</param>
    /// <param name="pdfService">PDF rendering and document engine.</param>
    /// <param name="tileCache">Bitmap and tile cache.</param>
    /// <param name="windowContext">Window context providing UI dispatcher queue access.</param>
    /// <param name="settingsService">Settings persistence service.</param>
    /// <param name="signatureStoreService">Local non-digital signature persistence service.</param>
    public ShellViewModel(
        IFilePickerService filePickerService,
        IDialogService dialogService,
        IPdfService pdfService,
        TileCache tileCache,
        IWindowContext windowContext,
        ISettingsService settingsService,
        ISignatureStoreService signatureStoreService)
    {
        _filePickerService = filePickerService;
        _dialogService = dialogService;
        _pdfService = pdfService;
        _tileCache = tileCache;
        _windowContext = windowContext;
        _settingsService = settingsService;
        _signatureStoreService = signatureStoreService;
        _uiDispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        _isInitializingSettings = true;
        CurrentTheme = _settingsService.Settings.Theme;
        ViewMode = _settingsService.Settings.DefaultViewMode;
        HasTouchDigitizer = DetectTouchDigitizer();
        HasPenDigitizer = DetectPenDigitizer();
        IsTouchDrawingEnabled = _settingsService.Settings.DefaultTouchDrawing
            ?? (HasTouchDigitizer && !HasPenDigitizer);
        IsPenButtonAlwaysEraserEnabled = _settingsService.Settings.PenButtonAlwaysEraser;
        InkStrokeGroupingTimeoutMs = Math.Clamp(_settingsService.Settings.InkStrokeGroupingTimeoutMs, 0, 5000);
        AutoSaveEnabled = _settingsService.Settings.AutoSaveEnabled;
        AutoSaveIntervalSeconds = Math.Clamp(_settingsService.Settings.AutoSaveIntervalSeconds, 5, 3600);
        ActiveShapeKind = Enum.IsDefined(_settingsService.Settings.LastUsedShape)
            ? _settingsService.Settings.LastUsedShape
            : PdfAnnotationShapeKind.Line;
        ActiveEraserMode = Enum.IsDefined(_settingsService.Settings.LastUsedEraserMode)
            ? _settingsService.Settings.LastUsedEraserMode
            : PdfEraserMode.Stroke;
        StrokeThicknessPt = Math.Clamp(_settingsService.Settings.DefaultStrokeWidthPt, 1.0, 12.0);
        IsSidebarOpen = _settingsService.Settings.IsSidebarOpen;
        _isInitializingSettings = false;

        Title = ResourceStrings.Get(ResourceKeys.AppDisplayName);
        Tabs.CollectionChanged += OnTabsCollectionChanged;
        UpdateFormattedStrings();

        try
        {
            IsEnergySaverActive = Windows.System.Power.PowerManager.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On;
            Windows.System.Power.PowerManager.EnergySaverStatusChanged += (_, _) =>
            {
                try
                {
                    var dispatcher = _windowContext.DispatcherQueue ?? _uiDispatcherQueue;
                    dispatcher?.TryEnqueue(() =>
                    {
                        try
                        {
                            bool active = Windows.System.Power.PowerManager.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On;
                            if (IsEnergySaverActive != active)
                            {
                                IsEnergySaverActive = active;
                                if (CurrentDocument is not null)
                                {
                                    _ = _pdfService.SetPageCacheCapacityAsync(active ? 3 : 8);
                                }
                            }
                        }
                        catch
                        {
                        }
                    });
                }
                catch
                {
                }
            };
        }
        catch
        {
            // Gracefully ignore on hardware/configurations where PowerManager is unsupported (e.g. desktop PCs without battery)
        }
    }

    private bool _isEfficiencyTrimWindowHidden;

    /// <summary>
    /// Handles application window minimization or background deactivation: immediately pauses background tasks
    /// (thumbnail generation, prefetch, low-priority PDFium queue) and schedules a 30-second debounced cache trim.
    /// </summary>
    /// <param name="isWindowHidden">
    /// <see langword="true"/> when the window is minimized/hidden; <see langword="false"/> when merely unfocused on screen,
    /// so visible sidebar thumbnails remain rendered.
    /// </param>
    public void HandleWindowMinimized(bool isWindowHidden = true)
    {
        if (IsWindowMinimized)
        {
            if (isWindowHidden && !_isEfficiencyTrimWindowHidden)
            {
                _isEfficiencyTrimWindowHidden = true;
            }
            else
            {
                return;
            }
        }
        else
        {
            IsWindowMinimized = true;
            _isEfficiencyTrimWindowHidden = isWindowHidden;

            // 1. Immediately halt background work: pause sidebar thumbnail generation and drain pending low-priority jobs
            CurrentDocument?.SetThumbnailsActive(false);
            _pdfService.CancelPendingBackgroundJobs();
        }

        // 2. Schedule debounced cache trimming after 30 seconds
        _minimizeTrimCts?.Cancel();
        _minimizeTrimCts?.Dispose();
        _minimizeTrimCts = new CancellationTokenSource();
        CancellationToken ct = _minimizeTrimCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ct.IsCancellationRequested || !IsWindowMinimized)
            {
                return;
            }

            await PerformBackgroundCacheTrimAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// Handles application window restoration: cancels pending trim and resumes normal foreground operations.
    /// </summary>
    public void HandleWindowRestored()
    {
        if (!IsWindowMinimized)
        {
            return;
        }

        IsWindowMinimized = false;
        _isEfficiencyTrimWindowHidden = false;

        // Cancel scheduled 30s trim if restored in time
        _minimizeTrimCts?.Cancel();
        _minimizeTrimCts?.Dispose();
        _minimizeTrimCts = null;

        // Resume sidebar thumbnails if sidebar is currently visible
        CurrentDocument?.SetThumbnailsActive(!IsSettingsOpen && IsSidebarOpen && SidebarTab == SidebarTab.Thumbnails);
    }

    private async Task PerformBackgroundCacheTrimAsync(CancellationToken ct)
    {
        DocumentViewModel? doc = CurrentDocument;
        long docId = doc?.DocumentId ?? -1;
        int curPage = doc?.CurrentPageIndex ?? 0;
        bool keepVisibleThumbnails = !_isEfficiencyTrimWindowHidden;

        // 1. First release UI-held references (off-range PdfPageCanvas bitmaps, slide buffer, staging buffer, thumbnails)
        //    on the UI thread so their ref-counts drop before TileCache eviction and GC run.
        TaskCompletionSource uiTrimTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = _windowContext.DispatcherQueue ?? _uiDispatcherQueue;
        bool enqueued = dispatcher?.TryEnqueue(() =>
        {
            try
            {
                doc?.TrimThumbnailsForBackground(curPage, margin: 1, keepRealized: keepVisibleThumbnails);
                BackgroundTrimRequested?.Invoke();
            }
            finally
            {
                uiTrimTcs.TrySetResult();
            }
        }) ?? false;

        if (enqueued)
        {
            await uiTrimTcs.Task.ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested || !IsWindowMinimized)
        {
            return;
        }

        // 2. Trim TileCache: discard cached bitmaps/thumbnails outside current page ± 2
        if (docId > 0)
        {
            _tileCache.TrimPagesOutside(docId, curPage, margin: 2, keepThumbnails: keepVisibleThumbnails);
        }
        else
        {
            _tileCache.Clear();
        }

        // 3. Trim PdfiumPageCache on the PDFium worker thread: close FPDF_PAGE, FPDF_TEXTPAGE, and FPDF_PAGELINK handles outside current page ± 2
        if (docId > 0)
        {
            try
            {
                await _pdfService.TrimPageCacheAsync(docId, curPage, margin: 2, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (ct.IsCancellationRequested || !IsWindowMinimized)
        {
            return;
        }

        // 4. Perform a single compacting GC collection now that all managed and native wrappers are unrooted (Strictly NO EmptyWorkingSet!)
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: true);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Queues and raises a non-intrusive top InfoBar notification when the last opened PDF file is missing on startup.
    /// </summary>
    /// <param name="fileName">The missing file name to display in the notification message.</param>
    public void ShowMissingLastDocumentNotification(string fileName)
    {
        string title = ResourceStrings.Get(ResourceKeys.MissingLastDocInfoBarTitle);
        string message = ResourceStrings.Format(ResourceKeys.MissingLastDocInfoBarMessageFormat, fileName);
        _pendingNotificationTitle = title;
        _pendingNotificationMessage = message;
        NotificationRequested?.Invoke(title, message);
    }

    /// <summary>
    /// Raises a non-intrusive top InfoBar notification.
    /// </summary>
    /// <param name="title">The notification title.</param>
    /// <param name="message">The notification body text.</param>
    public void ShowNotification(string title, string message)
    {
        NotificationRequested?.Invoke(title, message);
    }

    /// <summary>
    /// Raises a non-intrusive top InfoBar notice when the user attempts to open a document that is already open in a tab.
    /// </summary>
    /// <param name="fileName">The document file name to display.</param>
    public void ShowDocumentAlreadyOpenNotification(string fileName)
    {
        string title = ResourceStrings.Get(ResourceKeys.TabAlreadyOpenInfoBarTitle);
        string message = ResourceStrings.Format(ResourceKeys.TabAlreadyOpenInfoBarMessageFormat, fileName);
        _pendingNotificationTitle = title;
        _pendingNotificationMessage = message;
        NotificationRequested?.Invoke(title, message);
    }

    /// <summary>
    /// Queues and raises a non-intrusive InfoBar notice when the previous session crashed on a pre-release build.
    /// </summary>
    public void ShowPreviousCrashNotification()
    {
        string title = ResourceStrings.Get(ResourceKeys.PreviousCrashInfoBarTitle);
        string message = ResourceStrings.Get(ResourceKeys.PreviousCrashInfoBarMessage);
        _pendingNotificationTitle = title;
        _pendingNotificationMessage = message;
        NotificationRequested?.Invoke(title, message);
    }

    /// <summary>
    /// Attempts to consume any pending startup notification so it is displayed once when the document view loads.
    /// </summary>
    /// <param name="title">The notification title.</param>
    /// <param name="message">The notification body text.</param>
    /// <returns><c>true</c> if a pending notification was consumed; otherwise, <c>false</c>.</returns>
    public bool TryConsumePendingNotification(out string title, out string message)
    {
        if (!string.IsNullOrEmpty(_pendingNotificationMessage))
        {
            title = _pendingNotificationTitle ?? string.Empty;
            message = _pendingNotificationMessage;
            _pendingNotificationTitle = null;
            _pendingNotificationMessage = null;
            return true;
        }

        title = string.Empty;
        message = string.Empty;
        return false;
    }

    /// <summary>
    /// Notifies listeners that the default zoom preference changed in Settings.
    /// </summary>
    /// <param name="zoomIndex">The new default zoom index (0: Fit Width, 1: Fit Page, 2: 100%).</param>
    public void NotifyDefaultZoomPreferenceChanged(int zoomIndex)
    {
        DefaultZoomPreferenceChanged?.Invoke(zoomIndex);
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasMultipleTabs));
        OnPropertyChanged(nameof(IsTabBarVisible));
        OnPropertyChanged(nameof(ShowTitleBarDocumentName));
        OnPropertyChanged(nameof(HasAnyUnsavedChanges));
    }

    partial void OnSelectedTabChanged(DocumentTabItem? oldValue, DocumentTabItem? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.SidebarTab = SidebarTab;
            oldValue.IsSearchOpen = IsSearchOpen;
            oldValue.SearchQuery = SearchQuery;
            oldValue.IsSearchMatchCase = IsSearchMatchCase;
            if (oldValue.Document is not null)
            {
                oldValue.HasInitializedViewport = true;
            }
        }

        _isSwitchingTab = true;
        try
        {
            if (newValue is not null)
            {
                newValue.LastActivatedUtc = DateTime.UtcNow;
                CurrentDocument = newValue.Document;
                SidebarTab = newValue.SidebarTab;
                IsSearchOpen = newValue.IsSearchOpen;
                SearchQuery = newValue.SearchQuery;
                IsSearchMatchCase = newValue.IsSearchMatchCase;
                CurrentDocument?.SetThumbnailsActive(!IsSettingsOpen && IsSidebarOpen && SidebarTab == SidebarTab.Thumbnails);
            }
            else
            {
                CurrentDocument = null;
            }
        }
        finally
        {
            _isSwitchingTab = false;
        }
    }

    partial void OnCurrentDocumentChanged(DocumentViewModel? oldValue, DocumentViewModel? newValue)
    {
        if (oldValue is not null)
        {
            if (!string.IsNullOrWhiteSpace(oldValue.FilePath))
            {
                int? pageToSave = _settingsService.Settings.RememberDocumentPage ? oldValue.CurrentPageIndex : null;
                bool saveView = _settingsService.Settings.SaveDocumentViewSettings;
                double? zoomToSave = saveView ? oldValue.ZoomFactor : null;
                ViewMode? viewModeToSave = saveView ? ViewMode : null;
                bool? hasCustom = saveView ? true : (bool?)null;
                DocumentWindowBounds? bounds = _settingsService.Settings.RememberDocumentWindowBounds
                    ? CaptureWindowBounds?.Invoke()
                    : null;

                if (pageToSave.HasValue || saveView || bounds.HasValue)
                {
                    _settingsService.UpdateDocumentState(
                        oldValue.FilePath,
                        pageToSave,
                        zoomToSave,
                        viewModeToSave,
                        hasCustomViewSettings: hasCustom,
                        windowWidthDip: bounds?.WidthDip,
                        windowHeightDip: bounds?.HeightDip,
                        isWindowMaximized: bounds?.IsMaximized);
                }
            }

            oldValue.SetThumbnailsActive(false);
            oldValue.PropertyChanged -= OnDocumentPropertyChanged;
        }

        if (newValue is not null)
        {
            if (SelectedTab is { HasInitializedViewport: true })
            {
                IsNightMode = newValue.IsNightMode;
                ViewMode = newValue.IsContinuous ? ViewMode.Continuous : ViewMode.Paged;
                IsDualPage = newValue.IsDoublePage;
            }
            else
            {
                newValue.IsNightMode = IsNightMode;
                newValue.IsContinuous = (ViewMode == ViewMode.Continuous);
                newValue.IsDoublePage = IsDualPage;
                newValue.IsPresentationMode = IsPresentationMode;
            }

            newValue.ActiveAnnotationColor = DefaultAnnotationColor;
            newValue.PropertyChanged += OnDocumentPropertyChanged;
            newValue.SetThumbnailsActive(!IsSettingsOpen && IsSidebarOpen && SidebarTab == SidebarTab.Thumbnails);

            if (IsSearchOpen && !string.IsNullOrEmpty(SearchQuery) && SelectedTab is not { HasInitializedViewport: true })
            {
                _ = newValue.ExecuteSearchAsync(SearchQuery, IsSearchMatchCase, jumpToNearestMatch: false);
            }
        }
        else
        {
            IsSearchOpen = false;
            IsAnnotationToolbarOpen = false;
            IsAnnotationNoticeOpen = false;
        }

        UpdateTitle();
        UpdateFormattedStrings();
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(HasTextSelection));
        OnPropertyChanged(nameof(CanUndoAnnotation));
        OnPropertyChanged(nameof(CanRedoAnnotation));
        OnPropertyChanged(nameof(HasAnyUnsavedChanges));
        OnPropertyChanged(nameof(SearchStatusText));
        CopySelectedTextCommand.NotifyCanExecuteChanged();
        UndoAnnotationCommand.NotifyCanExecuteChanged();
        RedoAnnotationCommand.NotifyCanExecuteChanged();
        SyncAutoSaveTimer();
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentViewModel.FileName) or nameof(DocumentViewModel.HasUnsavedChanges))
        {
            UpdateTitle();
            if (e.PropertyName == nameof(DocumentViewModel.HasUnsavedChanges))
            {
                SyncAutoSaveTimer();
                OnPropertyChanged(nameof(HasAnyUnsavedChanges));
            }
        }
        else if (e.PropertyName is nameof(DocumentViewModel.PageCount) or nameof(DocumentViewModel.ZoomFactor))
        {
            UpdateFormattedStrings();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.IsContinuous))
        {
            if (CurrentDocument is not null)
            {
                ViewMode = CurrentDocument.IsContinuous ? ViewMode.Continuous : ViewMode.Paged;
            }
        }
        else if (e.PropertyName == nameof(DocumentViewModel.IsDoublePage))
        {
            if (CurrentDocument is not null)
            {
                IsDualPage = CurrentDocument.IsDoublePage;
            }
        }
        else if (e.PropertyName == nameof(DocumentViewModel.CurrentPageIndex))
        {
            if (CurrentDocument is not null)
            {
                _settingsService.Settings.LastOpenedPageIndex = CurrentDocument.CurrentPageIndex;
                if (_settingsService.Settings.RememberDocumentPage && !string.IsNullOrWhiteSpace(CurrentDocument.FilePath))
                {
                    _settingsService.UpdateDocumentState(CurrentDocument.FilePath, pageIndex: CurrentDocument.CurrentPageIndex, zoomFactor: null);
                }
            }
        }
        else if (e.PropertyName is nameof(DocumentViewModel.ActiveSelection) or nameof(DocumentViewModel.HasTextSelection))
        {
            OnPropertyChanged(nameof(HasTextSelection));
            CopySelectedTextCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.CanUndoAnnotation))
        {
            OnPropertyChanged(nameof(CanUndoAnnotation));
            UndoAnnotationCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.CanRedoAnnotation))
        {
            OnPropertyChanged(nameof(CanRedoAnnotation));
            RedoAnnotationCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.SearchStatusText))
        {
            OnPropertyChanged(nameof(SearchStatusText));
        }
    }

    private void UpdateTitle()
    {
        if (CurrentDocument is null)
        {
            Title = ResourceStrings.Get(ResourceKeys.AppDisplayName);
        }
        else if (CurrentDocument.HasUnsavedChanges)
        {
            Title = ResourceStrings.Format(ResourceKeys.WindowTitleModifiedFormat, CurrentDocument.FileName);
        }
        else
        {
            Title = ResourceStrings.Format(ResourceKeys.WindowTitleFormat, CurrentDocument.FileName);
        }
    }

    private void UpdateFormattedStrings()
    {
        int count = CurrentDocument?.PageCount ?? 0;
        FormattedPageCount = ResourceStrings.Format(ResourceKeys.PageCountFormat, count);

        int zoomInt = (int)Math.Round((CurrentDocument?.ZoomFactor ?? 1.0) * 100);
        FormattedZoomPercent = ResourceStrings.Format(ResourceKeys.ZoomPercentFormat, zoomInt);
    }

    /// <summary>
    /// Initializes startup document loading, inspecting command-line launch arguments
    /// and restoring the previous session document if configured.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        string[] cmdArgs = Environment.GetCommandLineArgs();
        string? launchFilePath = cmdArgs
            .Skip(1)
            .Select(arg => arg.Trim('\"', ' '))
            .FirstOrDefault(arg => !arg.StartsWith('-') &&
                                   arg.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
                                   System.IO.File.Exists(arg));

        if (!string.IsNullOrWhiteSpace(launchFilePath))
        {
            await OpenFilePathAsync(launchFilePath, cancellationToken);
            return;
        }

        if (_settingsService.Settings.ReopenLastDocument &&
            !string.IsNullOrWhiteSpace(_settingsService.Settings.LastOpenedFilePath))
        {
            string lastPath = _settingsService.Settings.LastOpenedFilePath;
            if (System.IO.File.Exists(lastPath))
            {
                int pageToRestore = Math.Max(0, _settingsService.Settings.LastOpenedPageIndex);
                await OpenFilePathAsync(lastPath, cancellationToken, isStartupSessionRestore: true, initialPageIndex: pageToRestore);
            }
            else
            {
                string missingFileName = System.IO.Path.GetFileName(lastPath);
                if (string.IsNullOrWhiteSpace(missingFileName))
                {
                    missingFileName = lastPath;
                }

                _settingsService.Update(s =>
                {
                    s.LastOpenedFilePath = null;
                    s.LastOpenedPageIndex = 0;
                });
                ShowMissingLastDocumentNotification(missingFileName);
            }
        }
    }

    /// <summary>
    /// Prompts the user to pick and open one or more PDF documents in new tabs.
    /// </summary>
    [RelayCommand]
    public async Task OpenFileAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> paths = await _filePickerService.PickOpenPdfsAsync(cancellationToken);
        foreach (string path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                await OpenFilePathAsync(path, cancellationToken, openInNewTab: true);
            }
        }
    }

    /// <summary>
    /// Prompts the user to pick and open PDF file(s) using the configured <see cref="AppSettings.DefaultOpenBehavior"/>.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public Task OpenFilePrimaryAsync(CancellationToken cancellationToken = default)
        => _settingsService.Settings.DefaultOpenBehavior == DocumentOpenTarget.NewWindow && HasDocument
            ? OpenFileInNewWindowAsync(cancellationToken)
            : OpenFileAsync(cancellationToken);

    /// <summary>
    /// Prompts the user to pick and open PDF file(s) using the secondary open target
    /// (the opposite of <see cref="AppSettings.DefaultOpenBehavior"/>).
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public Task OpenFileSecondaryAsync(CancellationToken cancellationToken = default)
        => _settingsService.Settings.DefaultOpenBehavior == DocumentOpenTarget.NewWindow
            ? OpenFileAsync(cancellationToken)
            : OpenFileInNewWindowAsync(cancellationToken);

    /// <summary>
    /// Prompts the user to pick one or more PDF documents and opens them in a new window.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public async Task OpenFileInNewWindowAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> paths = await _filePickerService.PickOpenPdfsAsync(cancellationToken);
        List<string> validPaths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (validPaths.Count > 0)
        {
            App.CurrentApp.WindowManager.OpenNewWindowWithFiles(validPaths);
        }
    }

    /// <summary>
    /// Restores multiple saved tabs from the previous session in order and selects the previously active tab.
    /// </summary>
    /// <param name="tabs">Ordered saved tabs to reopen.</param>
    /// <param name="activeIndex">Zero-based index of the tab that was active when closing.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task RestoreLastSessionTabsAsync(
        IReadOnlyList<SavedOpenTab> tabs,
        int activeIndex,
        CancellationToken cancellationToken = default)
    {
        DocumentTabItem? tabToActivate = null;
        int restoredCount = 0;

        for (int i = 0; i < tabs.Count; i++)
        {
            SavedOpenTab saved = tabs[i];
            if (string.IsNullOrWhiteSpace(saved.FilePath))
            {
                continue;
            }

            if (!System.IO.File.Exists(saved.FilePath))
            {
                string missingName = System.IO.Path.GetFileName(saved.FilePath);
                if (string.IsNullOrWhiteSpace(missingName))
                {
                    missingName = saved.FilePath;
                }

                ShowMissingLastDocumentNotification(missingName);
                continue;
            }

            await OpenFilePathAsync(
                saved.FilePath,
                cancellationToken,
                isStartupSessionRestore: true,
                initialPageIndex: Math.Max(0, saved.PageIndex),
                openInNewTab: restoredCount > 0,
                allowDuplicate: true);

            if (Tabs.Count > 0 && (i == activeIndex || tabToActivate is null))
            {
                tabToActivate = Tabs[^1];
            }

            restoredCount++;
        }

        if (tabToActivate is not null && Tabs.Contains(tabToActivate))
        {
            SelectedTab = tabToActivate;
        }
    }

    /// <summary>
    /// Opens the Home screen with recent documents when enabled, or opens the file picker for a new tab (<c>Ctrl+T</c>).
    /// </summary>
    [RelayCommand]
    public Task OpenFileInNewTabAsync(CancellationToken cancellationToken = default)
    {
        if (_settingsService.Settings.ShowRecentFiles &&
            (_settingsService.Settings.RecentFiles.Count > 0 || _settingsService.Settings.PinnedFiles.Count > 0))
        {
            IsHomeViewOpen = true;
            return Task.CompletedTask;
        }

        return OpenFileAsync(cancellationToken);
    }

    /// <summary>
    /// Reopens the most recently closed document tab (<c>Ctrl+Shift+T</c>).
    /// </summary>
    [RelayCommand]
    public async Task ReopenClosedTabAsync(CancellationToken cancellationToken = default)
    {
        TabHibernationSnapshot? snap = PopLastClosedTab();
        if (snap is null || string.IsNullOrWhiteSpace(snap.FilePath))
        {
            return;
        }

        if (!System.IO.File.Exists(snap.FilePath))
        {
            string missingName = System.IO.Path.GetFileName(snap.FilePath);
            if (string.IsNullOrWhiteSpace(missingName))
            {
                missingName = snap.FilePath;
            }

            string title = ResourceStrings.Get(ResourceKeys.MissingClosedTabInfoBarTitle);
            string message = ResourceStrings.Format(ResourceKeys.MissingClosedTabInfoBarMessageFormat, missingName);
            NotificationRequested?.Invoke(title, message);
            return;
        }

        await OpenFilePathAsync(
            snap.FilePath,
            cancellationToken,
            isStartupSessionRestore: false,
            initialPageIndex: snap.CurrentPageIndex,
            openInNewTab: true,
            allowDuplicate: false);

        if (SelectedTab is { Document: { } restoredDoc } restoredTab)
        {
            restoredDoc.Rotation = snap.Rotation;
            restoredDoc.IsContinuous = snap.IsContinuous;
            restoredDoc.IsDoublePage = snap.IsDoublePage;
            restoredDoc.IsNightMode = snap.IsNightMode;
            restoredDoc.LastHorizontalOffset = snap.LastHorizontalOffset;
            restoredDoc.LastVerticalOffset = snap.LastVerticalOffset;
            if (snap.ZoomFactor >= DocumentViewModel.MinZoom && snap.ZoomFactor <= DocumentViewModel.MaxZoom)
            {
                restoredDoc.ZoomFactor = snap.ZoomFactor;
            }

            restoredTab.SidebarTab = snap.SidebarTab;
            restoredTab.IsSearchOpen = snap.IsSearchOpen;
            restoredTab.SearchQuery = snap.SearchQuery;
            restoredTab.IsSearchMatchCase = snap.IsSearchMatchCase;

            SidebarTab = snap.SidebarTab;
            IsSearchOpen = snap.IsSearchOpen;
            SearchQuery = snap.SearchQuery;
            IsSearchMatchCase = snap.IsSearchMatchCase;
            IsNightMode = snap.IsNightMode;
            ViewMode = snap.IsContinuous ? ViewMode.Continuous : ViewMode.Paged;
            IsDualPage = snap.IsDoublePage;
        }
    }

    /// <summary>
    /// Opens a duplicate tab for the document currently hosted by <paramref name="tab"/>.
    /// </summary>
    /// <param name="tab">The source tab to duplicate.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public Task DuplicateTabAsync(DocumentTabItem tab, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (string.IsNullOrWhiteSpace(tab.FilePath))
        {
            return Task.CompletedTask;
        }

        int pageIndex = tab.Document?.CurrentPageIndex ?? tab.HibernatedState?.CurrentPageIndex ?? 0;
        return OpenFilePathAsync(
            tab.FilePath,
            cancellationToken,
            isStartupSessionRestore: false,
            initialPageIndex: pageIndex,
            openInNewTab: true,
            allowDuplicate: true);
    }

    /// <summary>
    /// Closes every open tab in this window except <paramref name="keepTab"/>.
    /// </summary>
    /// <param name="keepTab">The tab to keep open.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task CloseOtherTabsAsync(DocumentTabItem keepTab, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keepTab);
        List<DocumentTabItem> others = Tabs.Where(t => !ReferenceEquals(t, keepTab)).ToList();
        foreach (DocumentTabItem tab in others)
        {
            if (!await CloseTabAsync(tab, cancellationToken))
            {
                break;
            }
        }
    }

    /// <summary>
    /// Closes all tabs located to the right of <paramref name="anchorTab"/>.
    /// </summary>
    /// <param name="anchorTab">The reference tab.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task CloseTabsToRightAsync(DocumentTabItem anchorTab, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(anchorTab);
        int idx = Tabs.IndexOf(anchorTab);
        if (idx < 0 || idx >= Tabs.Count - 1)
        {
            return;
        }

        List<DocumentTabItem> rightTabs = Tabs.Skip(idx + 1).ToList();
        foreach (DocumentTabItem tab in rightTabs)
        {
            if (!await CloseTabAsync(tab, cancellationToken))
            {
                break;
            }
        }
    }

    /// <summary>
    /// Switches to the next tab in the tab strip, wrapping around to the first tab.
    /// </summary>
    public void SelectNextTab()
    {
        if (Tabs.Count <= 1 || SelectedTab is null)
        {
            return;
        }

        int currentIdx = Tabs.IndexOf(SelectedTab);
        int nextIdx = (currentIdx + 1) % Tabs.Count;
        SelectedTab = Tabs[nextIdx];
    }

    /// <summary>
    /// Switches to the previous tab in the tab strip, wrapping around to the last tab.
    /// </summary>
    public void SelectPreviousTab()
    {
        if (Tabs.Count <= 1 || SelectedTab is null)
        {
            return;
        }

        int currentIdx = Tabs.IndexOf(SelectedTab);
        int prevIdx = (currentIdx - 1 + Tabs.Count) % Tabs.Count;
        SelectedTab = Tabs[prevIdx];
    }

    /// <summary>
    /// Switches to the tab at the specified zero-based <paramref name="index"/>, clamped to valid bounds.
    /// </summary>
    /// <param name="index">The target zero-based tab index.</param>
    public void SelectTabByIndex(int index)
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        int clamped = Math.Clamp(index, 0, Tabs.Count - 1);
        SelectedTab = Tabs[clamped];
    }

    /// <summary>
    /// Detaches <paramref name="tab"/> from this window without disposing its native document,
    /// preparing it for transfer to another <see cref="MainWindow"/>.
    /// </summary>
    /// <param name="tab">The tab to detach.</param>
    /// <returns>The detached tab, or <see langword="null"/> if not found.</returns>
    public DocumentTabItem? DetachTabForTransfer(DocumentTabItem tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        int idx = Tabs.IndexOf(tab);
        if (idx < 0)
        {
            return null;
        }

        bool wasSelected = ReferenceEquals(SelectedTab, tab);
        if (wasSelected)
        {
            tab.SidebarTab = SidebarTab;
            tab.IsSearchOpen = IsSearchOpen;
            tab.SearchQuery = SearchQuery;
            tab.IsSearchMatchCase = IsSearchMatchCase;
            if (tab.Document is not null)
            {
                tab.HasInitializedViewport = true;
            }
        }

        Tabs.RemoveAt(idx);

        if (wasSelected)
        {
            if (Tabs.Count > 0)
            {
                int nextIdx = Math.Clamp(idx, 0, Tabs.Count - 1);
                SelectedTab = Tabs[nextIdx];
            }
            else
            {
                SelectedTab = null;
            }
        }

        return tab;
    }

    /// <summary>
    /// Adopts a <see cref="DocumentTabItem"/> transferred from another window and activates it.
    /// </summary>
    /// <param name="tab">The transferred tab.</param>
    /// <param name="insertIndex">Optional insertion index, or <c>-1</c> to append at the end.</param>
    public void AdoptTab(DocumentTabItem tab, int insertIndex = -1)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (Tabs.Contains(tab))
        {
            SelectedTab = tab;
            return;
        }

        if (insertIndex >= 0 && insertIndex <= Tabs.Count)
        {
            Tabs.Insert(insertIndex, tab);
        }
        else
        {
            Tabs.Add(tab);
        }

        SelectedTab = tab;
    }

    /// <summary>
    /// Opens the specified PDF file path.
    /// </summary>
    /// <param name="filePath">Absolute path to the PDF file.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public Task OpenFileFromPathAsync(string filePath, CancellationToken cancellationToken = default)
        => OpenFilePathAsync(filePath, cancellationToken);

    /// <summary>
    /// Opens the specified PDF file path in a new tab (or focuses the existing tab if already open).
    /// </summary>
    /// <param name="filePath">Absolute path to the PDF file.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="initialPageIndex">Optional initial zero-based page index to restore.</param>
    public Task OpenInNewTabAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        int initialPageIndex = 0)
        => OpenFilePathAsync(filePath, cancellationToken, isStartupSessionRestore: false, initialPageIndex: initialPageIndex, openInNewTab: true);

    /// <summary>
    /// Selects the specified <see cref="DocumentTabItem"/> if it belongs to this window.
    /// </summary>
    /// <param name="tab">The tab to activate.</param>
    public void SelectTab(DocumentTabItem tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (Tabs.Contains(tab) && !ReferenceEquals(SelectedTab, tab))
        {
            SelectedTab = tab;
        }
    }

    /// <summary>
    /// Opens the specified PDF file path.
    /// </summary>
    /// <param name="filePath">Absolute path to the PDF file.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="isStartupSessionRestore">Whether this open request is an automatic startup restore of the last document.</param>
    /// <param name="initialPageIndex">Optional initial zero-based page index to restore.</param>
    /// <param name="openInNewTab">When <see langword="true"/>, opens the document in a new tab instead of replacing the active tab.</param>
    /// <param name="allowDuplicate">When <see langword="true"/>, opens a new tab even if the same file path is already open.</param>
    public async Task OpenFilePathAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        bool isStartupSessionRestore = false,
        int initialPageIndex = 0,
        bool openInNewTab = false,
        bool allowDuplicate = false)
    {
        try
        {
            if (isStartupSessionRestore && !System.IO.File.Exists(filePath))
            {
                string missingName = System.IO.Path.GetFileName(filePath);
                if (string.IsNullOrWhiteSpace(missingName))
                {
                    missingName = filePath;
                }

                _settingsService.Update(s =>
                {
                    s.LastOpenedFilePath = null;
                    s.LastOpenedPageIndex = 0;
                });

                if (_windowContext.DispatcherQueue?.HasThreadAccess == true)
                {
                    ShowMissingLastDocumentNotification(missingName);
                }
                else
                {
                    _windowContext.DispatcherQueue?.TryEnqueue(() => ShowMissingLastDocumentNotification(missingName));
                }

                return;
            }

            if (!allowDuplicate && !isStartupSessionRestore)
            {
                string normalizedPath = System.IO.Path.GetFullPath(filePath);
                DocumentTabItem? existingTab = Tabs.FirstOrDefault(t =>
                    !string.IsNullOrWhiteSpace(t.FilePath) &&
                    string.Equals(System.IO.Path.GetFullPath(t.FilePath), normalizedPath, StringComparison.OrdinalIgnoreCase));
                if (existingTab is not null)
                {
                    IsHomeViewOpen = false;
                    SelectedTab = existingTab;
                    string displayName = !string.IsNullOrWhiteSpace(existingTab.FileName)
                        ? existingTab.FileName
                        : System.IO.Path.GetFileName(normalizedPath);
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = normalizedPath;
                    }

                    ShowDocumentAlreadyOpenNotification(displayName);
                    return;
                }
            }
            if (!openInNewTab && CurrentDocument is { } oldDoc)
            {
                if (!isStartupSessionRestore && !await ConfirmUnsavedChangesIfNeededAsync(oldDoc, cancellationToken))
                {
                    return;
                }
            }

            PdfDocumentInfo docInfo = await _pdfService.OpenDocumentAsync(filePath, null, cancellationToken);
            var outline = await _pdfService.GetOutlineAsync(docInfo.DocumentId, cancellationToken);
            var attachments = await _pdfService.GetAttachmentNamesAsync(docInfo.DocumentId, cancellationToken);
            var metadata = await _pdfService.GetDocumentMetadataAsync(docInfo.DocumentId, cancellationToken);

            DocumentViewModel doc = new(_pdfService, _tileCache, docInfo, outline, attachments, metadata, _settingsService);

            int targetPage = initialPageIndex;
            if (targetPage <= 0 && _settingsService.Settings.RememberDocumentPage &&
                _settingsService.TryGetDocumentState(docInfo.FilePath, out SavedDocumentState? savedState) &&
                savedState is not null && savedState.PageIndex >= 0 && savedState.PageIndex < doc.PageCount)
            {
                targetPage = savedState.PageIndex;
            }

            if (targetPage > 0 && targetPage < doc.PageCount)
            {
                doc.GoToPage(targetPage);
            }

            _settingsService.Update(s =>
            {
                s.LastOpenedFilePath = doc.FilePath;
                s.LastOpenedPageIndex = doc.CurrentPageIndex;
            });
            _settingsService.AddRecentFile(doc.FilePath);
            Interop.Shell.TaskbarShellIntegration.NotifyRecentFileOpened(doc.FilePath);
            RefreshTaskbarJumpList();

            ViewMode targetViewMode = _settingsService.Settings.DefaultViewMode;
            if (_settingsService.Settings.SaveDocumentViewSettings &&
                _settingsService.TryGetDocumentState(docInfo.FilePath, out SavedDocumentState? viewState) &&
                viewState is { HasCustomViewSettings: true, ViewMode: { } savedMode })
            {
                targetViewMode = savedMode;
            }

            doc.IsContinuous = (targetViewMode == ViewMode.Continuous);

            DiagnosticLogService.Instance.RecordBreadcrumb(
                "Document",
                $"Opened (pages={doc.PageCount}, size={DiagnosticLogService.FormatAnonymousSizeBucket(doc.FileSizeBytes)}, sigs={doc.HasSignatures})");

            void ActivateLoadedDocument()
            {
                IsHomeViewOpen = false;
                if (openInNewTab || SelectedTab is null)
                {
                    DocumentTabItem newTab = new(doc) { SidebarTab = SidebarTab };
                    Tabs.Add(newTab);
                    SelectedTab = newTab;
                    ViewMode = targetViewMode;
                }
                else
                {
                    DocumentTabItem currentTab = SelectedTab;
                    DocumentViewModel? replacedDoc = currentTab.Document;
                    long replacedId = replacedDoc?.DocumentId ?? -1;

                    currentTab.HasInitializedViewport = false;
                    currentTab.Document = doc;
                    ViewMode = targetViewMode;
                    CurrentDocument = doc;

                    if (replacedDoc is not null)
                    {
                        replacedDoc.Dispose();
                        if (replacedId > 0)
                        {
                            _tileCache.RemoveDocument(replacedId);
                        }

                        Controls.PdfPageCanvas.ClearSlideBuffer();
                        Controls.PdfPageCanvas.ReleaseReusableBuffer();
                        Controls.PdfPageCanvas.TrimSharedGpuDevice();
                    }
                }

                if (Tabs.Count <= 1)
                {
                    RestoreDocumentWindowBoundsIfNeeded(doc.FilePath);
                }

                _ = doc.LoadAnnotationsAndSignaturesAsync();
            }

            if (_windowContext.DispatcherQueue.HasThreadAccess)
            {
                ActivateLoadedDocument();
            }
            else
            {
                _windowContext.DispatcherQueue.TryEnqueue(ActivateLoadedDocument);
            }
        }
        catch (PdfiumException ex)
        {
            if (isStartupSessionRestore && ex.ErrorCode == PdfiumErrorCode.File)
            {
                string missingName = System.IO.Path.GetFileName(filePath);
                _settingsService.Update(s =>
                {
                    s.LastOpenedFilePath = null;
                    s.LastOpenedPageIndex = 0;
                });
                ShowMissingLastDocumentNotification(missingName);
                return;
            }

            if (ex.ErrorCode is PdfiumErrorCode.Password or PdfiumErrorCode.File)
            {
                DiagnosticLogService.Instance.LogWarning("OpenDocument", $"PDFium {ex.ErrorCode} opening document", ex);
            }
            else
            {
                DiagnosticLogService.Instance.LogError("OpenDocument", $"PDFium {ex.ErrorCode} opening document", ex);
            }

            string errorReason = ex.ErrorCode switch
            {
                PdfiumErrorCode.Password => ResourceStrings.Get(ResourceKeys.ErrorInvalidPassword),
                PdfiumErrorCode.File => ResourceStrings.Get(ResourceKeys.ErrorFileNotFound),
                PdfiumErrorCode.Format => ResourceStrings.Get(ResourceKeys.ErrorInvalidFormat),
                PdfiumErrorCode.Security => ResourceStrings.Get(ResourceKeys.ErrorUnsupportedSecurity),
                PdfiumErrorCode.Page => ResourceStrings.Get(ResourceKeys.ErrorPage),
                _ => ResourceStrings.Get(ResourceKeys.ErrorUnknown)
            };

            DiagnosticLogService.Instance.LogError("OpenDocument", "Unexpected failure opening PDF", ex);
            string title = ResourceStrings.Get(ResourceKeys.DialogOpenErrorTitle);
            string content = ResourceStrings.Format(ResourceKeys.DialogOpenErrorContent, System.IO.Path.GetFileName(filePath), errorReason);
            string close = ResourceStrings.Get(ResourceKeys.DialogClose);
            await _dialogService.ShowMessageAsync(title, content, close, cancellationToken);
        }
        catch (Exception ex)
        {
            if (isStartupSessionRestore)
            {
                string missingName = System.IO.Path.GetFileName(filePath);
                _settingsService.Update(s =>
                {
                    s.LastOpenedFilePath = null;
                    s.LastOpenedPageIndex = 0;
                });
                ShowMissingLastDocumentNotification(missingName);
                return;
            }

            DiagnosticLogService.Instance.LogError("OpenDocument", "Unexpected failure opening PDF", ex);
            string title = ResourceStrings.Get(ResourceKeys.DialogOpenErrorTitle);
            string content = ResourceStrings.Format(ResourceKeys.DialogOpenErrorContent, System.IO.Path.GetFileName(filePath), ex.Message);
            string close = ResourceStrings.Get(ResourceKeys.DialogClose);
            await _dialogService.ShowMessageAsync(title, content, close, cancellationToken);
        }
        finally
        {
            if (IsInitialDocumentOpening)
            {
                if (_windowContext.DispatcherQueue?.HasThreadAccess == true)
                {
                    IsInitialDocumentOpening = false;
                }
                else
                {
                    _windowContext.DispatcherQueue?.TryEnqueue(() => IsInitialDocumentOpening = false);
                }
            }
        }
    }

    private bool _isPrinting;

    /// <summary>
    /// Event raised when the active document should be printed using the Windows 11 PrintManager preview pipeline.
    /// </summary>
    public event Func<Task>? PrintRequested;

    /// <summary>
    /// Gets the command that opens the native print dialog and spools the current document.
    /// </summary>
    public IAsyncRelayCommand PrintDocumentCommand => PrintCommand;

    /// <summary>
    /// Prompts the user to save, discard, or cancel when the target (or active) document has unsaved annotation changes.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if it is safe to proceed; <see langword="false"/> if cancelled.</returns>
    public Task<bool> ConfirmUnsavedChangesIfNeededAsync(CancellationToken cancellationToken = default)
        => ConfirmUnsavedChangesIfNeededAsync(CurrentDocument, cancellationToken);

    /// <summary>
    /// Prompts the user to save, discard, or cancel when the specified document has unsaved annotation changes.
    /// </summary>
    /// <param name="targetDocument">The document to check, or <see langword="null"/> to skip.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if it is safe to proceed; <see langword="false"/> if cancelled.</returns>
    public async Task<bool> ConfirmUnsavedChangesIfNeededAsync(DocumentViewModel? targetDocument, CancellationToken cancellationToken = default)
    {
        if (targetDocument is not { HasUnsavedChanges: true } doc)
        {
            return true;
        }

        UnsavedChangesChoice choice = await _dialogService.ShowUnsavedChangesAsync(doc.FileName, cancellationToken);
        switch (choice)
        {
            case UnsavedChangesChoice.Save:
                await SaveAsync(doc, cancellationToken);
                return !doc.HasUnsavedChanges;

            case UnsavedChangesChoice.DontSave:
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Iterates all open tabs with unsaved changes, focusing each tab before prompting the user.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if all dirty tabs were resolved; <see langword="false"/> if cancelled.</returns>
    public async Task<bool> ConfirmAllUnsavedTabsAsync(CancellationToken cancellationToken = default)
    {
        List<DocumentTabItem> dirtyTabs = Tabs.Where(t => t.HasUnsavedChanges).ToList();
        foreach (DocumentTabItem tab in dirtyTabs)
        {
            SelectedTab = tab;
            if (!await ConfirmUnsavedChangesIfNeededAsync(tab.Document, cancellationToken))
            {
                return false;
            }
        }

        if (dirtyTabs.Count == 0 && CurrentDocument is { HasUnsavedChanges: true } orphanDoc)
        {
            return await ConfirmUnsavedChangesIfNeededAsync(orphanDoc, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// Displays the document properties modal dialog scrolled to the embedded digital signatures section.
    /// </summary>
    /// <param name="focused">Optional signature parameter (kept for command bindings).</param>
    [RelayCommand]
    public async Task ShowSignatureDetailsAsync(PdfSignatureInfo? focused = null)
    {
        if (CurrentDocument is null)
        {
            return;
        }

        await _dialogService.ShowDocumentPropertiesAsync(CurrentDocument, focusSignatures: true);
    }

    /// <summary>
    /// Saves the current document (including any rotation and annotation edits) in-place,
    /// or prompts for a target location if the file cannot be overwritten directly.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public Task SaveAsync(CancellationToken cancellationToken = default)
        => SaveAsync(CurrentDocument, cancellationToken);

    /// <summary>
    /// Saves the specified document (including any rotation and annotation edits) in-place,
    /// or prompts for a target location if the file cannot be overwritten directly.
    /// </summary>
    /// <param name="targetDocument">The document to save.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task SaveAsync(DocumentViewModel? targetDocument, CancellationToken cancellationToken = default)
    {
        if (targetDocument is null)
        {
            return;
        }

        string? filePath = targetDocument.FilePath;
        bool isReadOnly = false;
        if (!string.IsNullOrWhiteSpace(filePath) && System.IO.File.Exists(filePath))
        {
            try
            {
                isReadOnly = (System.IO.File.GetAttributes(filePath) & System.IO.FileAttributes.ReadOnly) != 0;
            }
            catch
            {
                isReadOnly = true;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath) || isReadOnly)
        {
            if (ReferenceEquals(targetDocument, CurrentDocument))
            {
                await SaveAsAsync(cancellationToken);
            }
            return;
        }

        bool fallbackToSaveAs = false;
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            if (string.IsNullOrWhiteSpace(targetDocument.FilePath))
            {
                return;
            }

            uint saveFlags = targetDocument.HasSignatures ? 1u : 0u;
            PdfSaveOptions options = new(
                UserRotationDegrees: targetDocument.Rotation,
                PageEditCommitters: null,
                SaveFlags: saveFlags);

            await _pdfService.SaveDocumentAsync(
                targetDocument.DocumentId,
                targetDocument.FilePath,
                options,
                cancellationToken);

            targetDocument.MarkAsSaved();
            if (ReferenceEquals(targetDocument, CurrentDocument))
            {
                _autoSaveTimer?.Stop();
            }

            targetDocument.RefreshFileInfo();
            UpdateTitle();
            UpdateFormattedStrings();
            OnPropertyChanged(nameof(HasAnyUnsavedChanges));
            if (targetDocument.HasSignatures)
            {
                _ = targetDocument.LoadAnnotationsAndSignaturesAsync();
            }

            string savedTitle = ResourceStrings.Get(ResourceKeys.StatusSaved);
            NotificationRequested?.Invoke(savedTitle, targetDocument.FileName);
            DiagnosticLogService.Instance.RecordBreadcrumb("Save", "Saved in-place");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (IsDirectSaveAccessFailure(ex))
        {
            DiagnosticLogService.Instance.LogWarning("Save", "Direct save blocked or read-only; falling back to Save As", ex);
            fallbackToSaveAs = true;
        }
        catch (Exception ex)
        {
            DiagnosticLogService.Instance.LogError("Save", "Failed to save PDF in-place", ex);
            string title = ResourceStrings.Get(ResourceKeys.DialogSaveErrorTitle);
            string content = ResourceStrings.Format(ResourceKeys.DialogSaveErrorContent, targetDocument.FileName, ex.Message);
            string close = ResourceStrings.Get(ResourceKeys.DialogClose);
            await _dialogService.ShowMessageAsync(title, content, close, cancellationToken);
        }
        finally
        {
            _saveGate.Release();
        }

        if (fallbackToSaveAs && ReferenceEquals(targetDocument, CurrentDocument))
        {
            await SaveAsAsync(cancellationToken);
        }
    }

    private static bool IsDirectSaveAccessFailure(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is UnauthorizedAccessException or System.IO.IOException)
            {
                return true;
            }
        }

        return ex is PdfiumException pdfEx &&
               pdfEx.ErrorCode == PdfiumErrorCode.File &&
               (pdfEx.Message.Contains("Access", StringComparison.OrdinalIgnoreCase) ||
                pdfEx.Message.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                pdfEx.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
                pdfEx.Message.Contains("read-only", StringComparison.OrdinalIgnoreCase));
    }

    private void SyncAutoSaveTimer(bool restartIfRunning = false)
    {
        if (!AutoSaveEnabled ||
            CurrentDocument is not { HasUnsavedChanges: true } doc ||
            string.IsNullOrWhiteSpace(doc.FilePath))
        {
            _autoSaveTimer?.Stop();
            return;
        }

        if (_autoSaveTimer is null)
        {
            var dispatcher = _windowContext.DispatcherQueue ?? _uiDispatcherQueue;
            if (dispatcher is null)
            {
                return;
            }

            _autoSaveTimer = dispatcher.CreateTimer();
            _autoSaveTimer.IsRepeating = false;
            _autoSaveTimer.Tick += (_, _) => _ = TryAutoSaveAsync();
        }

        if (!_autoSaveTimer.IsRunning || restartIfRunning)
        {
            _autoSaveTimer.Stop();
            _autoSaveTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(AutoSaveIntervalSeconds, 5, 3600));
            _autoSaveTimer.Start();
        }
    }

    private async Task TryAutoSaveAsync()
    {
        if (!AutoSaveEnabled ||
            _isAutoSaveInFlight ||
            CurrentDocument is not { HasUnsavedChanges: true } doc ||
            string.IsNullOrWhiteSpace(doc.FilePath) ||
            !System.IO.File.Exists(doc.FilePath))
        {
            return;
        }

        _isAutoSaveInFlight = true;
        await _saveGate.WaitAsync();
        try
        {
            if (CurrentDocument is not { HasUnsavedChanges: true } activeDoc ||
                !ReferenceEquals(activeDoc, doc) ||
                string.IsNullOrWhiteSpace(activeDoc.FilePath) ||
                !System.IO.File.Exists(activeDoc.FilePath))
            {
                return;
            }

            uint saveFlags = doc.HasSignatures ? 1u : 0u;
            PdfSaveOptions options = new(
                UserRotationDegrees: doc.Rotation,
                PageEditCommitters: null,
                SaveFlags: saveFlags);

            await _pdfService.SaveDocumentAsync(
                doc.DocumentId,
                doc.FilePath,
                options,
                CancellationToken.None);

            if (ReferenceEquals(CurrentDocument, doc))
            {
                doc.MarkAsSaved();
                doc.RefreshFileInfo();
                UpdateTitle();
                UpdateFormattedStrings();
                if (doc.HasSignatures)
                {
                    _ = doc.LoadAnnotationsAndSignaturesAsync();
                }
            }
        }
        catch
        {
        }
        finally
        {
            _saveGate.Release();
            _isAutoSaveInFlight = false;
            if (AutoSaveEnabled && CurrentDocument is { HasUnsavedChanges: true })
            {
                SyncAutoSaveTimer();
            }
        }
    }

    /// <summary>
    /// Prompts the user for a destination file path via the native Windows Save Picker and writes
    /// the PDF document (including any committed page rotations and annotation layers) via PDFium.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public async Task SaveAsAsync(CancellationToken cancellationToken = default)
    {
        if (CurrentDocument is null)
        {
            return;
        }

        string? targetPath = await _filePickerService.PickSavePdfAsync(CurrentDocument.FileName, cancellationToken);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            if (CurrentDocument is null)
            {
                return;
            }

            uint saveFlags = CurrentDocument.HasSignatures ? 1u : 0u;
            PdfSaveOptions options = new(
                UserRotationDegrees: CurrentDocument.Rotation,
                PageEditCommitters: null,
                SaveFlags: saveFlags);

            await _pdfService.SaveDocumentAsync(
                CurrentDocument.DocumentId,
                targetPath,
                options,
                cancellationToken);

            CurrentDocument.FilePath = targetPath;
            CurrentDocument.FileName = System.IO.Path.GetFileName(targetPath);
            CurrentDocument.MarkAsSaved();
            _autoSaveTimer?.Stop();
            CurrentDocument.RefreshFileInfo();
            UpdateTitle();
            UpdateFormattedStrings();
            if (CurrentDocument.HasSignatures)
            {
                _ = CurrentDocument.LoadAnnotationsAndSignaturesAsync();
            }

            _settingsService.Update(s =>
            {
                s.LastOpenedFilePath = targetPath;
                s.LastOpenedPageIndex = CurrentDocument.CurrentPageIndex;
            });
            CurrentDocument.SaveBookmarksToSettings();

            string savedTitle = ResourceStrings.Get(ResourceKeys.StatusSaved);
            NotificationRequested?.Invoke(savedTitle, CurrentDocument.FileName);
            DiagnosticLogService.Instance.RecordBreadcrumb("Save", "Saved as copy");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLogService.Instance.LogError("SaveAs", "Failed to save PDF copy", ex);
            string title = ResourceStrings.Get(ResourceKeys.DialogSaveErrorTitle);
            string content = ResourceStrings.Format(ResourceKeys.DialogSaveErrorContent, System.IO.Path.GetFileName(targetPath), ex.Message);
            string close = ResourceStrings.Get(ResourceKeys.DialogClose);
            await _dialogService.ShowMessageAsync(title, content, close, cancellationToken);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// Opens the native Windows print dialog (<c>PrintDlgExW</c>) and spools vector GDI commands
    /// for the selected pages on the dedicated PDFium worker thread.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    public async Task PrintAsync(CancellationToken cancellationToken = default)
    {
        if (_isPrinting || CurrentDocument is null || _windowContext.WindowHandle == nint.Zero)
        {
            return;
        }

        _isPrinting = true;
        try
        {
            if (PrintRequested is not null)
            {
                await PrintRequested.Invoke();
                return;
            }

            DocumentViewModel doc = CurrentDocument;
            Dictionary<int, int>? pageRotations = null;
            if (doc.Rotation != 0)
            {
                pageRotations = new Dictionary<int, int>(doc.Pages.Count);
                for (int i = 0; i < doc.Pages.Count; i++)
                {
                    pageRotations[i] = doc.Rotation;
                }
            }

            PdfPrintJobOptions? jobOptions = Win32PrintInterop.ShowPrintDialog(
                _windowContext.WindowHandle,
                doc.FileName,
                doc.CurrentPageNumber,
                doc.PageCount,
                doc.Rotation,
                pageRotations);

            if (jobOptions is null)
            {
                return;
            }

            DiagnosticLogService.Instance.RecordBreadcrumb("Print", $"Started (pages={doc.PageCount})");
            await _pdfService.PrintDocumentAsync(doc.DocumentId, jobOptions, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLogService.Instance.LogError("Print", "Print operation failed", ex);
        }
        finally
        {
            _isPrinting = false;
        }
    }

    /// <summary>
    /// Opens a copy of the current document in a new independent WinPDF window (Ctrl+Shift+N).
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public Task OpenCopyAsync(CancellationToken cancellationToken = default)
    {
        if (CurrentDocument is null || string.IsNullOrWhiteSpace(CurrentDocument.FilePath))
        {
            return Task.CompletedTask;
        }

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && System.IO.File.Exists(exePath))
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = false,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(exePath) ?? System.AppContext.BaseDirectory
                };
                startInfo.ArgumentList.Add(CurrentDocument.FilePath);
                System.Diagnostics.Process.Start(startInfo);
                return Task.CompletedTask;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogService.Instance.LogWarning("OpenCopy", "Failed to spawn new window for OpenCopy", ex);
        }

        return OpenFilePathAsync(CurrentDocument.FilePath, cancellationToken);
    }

    /// <summary>
    /// Launches the external system application picker to open the current PDF file.
    /// </summary>
    [RelayCommand]
    public async Task OpenWithAsync()
    {
        if (CurrentDocument is null || string.IsNullOrWhiteSpace(CurrentDocument.FilePath) || !System.IO.File.Exists(CurrentDocument.FilePath))
        {
            return;
        }

        var storageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(CurrentDocument.FilePath);
        var options = new Windows.System.LauncherOptions { DisplayApplicationPicker = true };
        await Windows.System.Launcher.LaunchFileAsync(storageFile, options);
    }

    /// <summary>
    /// Enters slide presentation mode (F5).
    /// </summary>
    [RelayCommand]
    public void StartPresentation()
    {
        if (CurrentDocument is null || IsPresentationMode)
        {
            return;
        }

        void ApplyStartPresentationState()
        {
            if (CurrentDocument is null)
            {
                return;
            }

            if (!IsPresentationMode)
            {
                _hasSavedPresentationState = true;
                _sidebarOpenBeforePresentation = IsSidebarOpen;
                _viewModeBeforePresentation = ViewMode;
                _dualPageBeforePresentation = IsDualPage;
                _zoomBeforePresentation = CurrentDocument.ZoomFactor > 0.05 ? CurrentDocument.ZoomFactor : 1.0;
            }

            int preservedPage = CurrentDocument.CurrentPageIndex;
            SuppressSidebarSettingsPersistence = true;
            try
            {
                IsSearchOpen = false;
                IsAnnotationToolbarOpen = false;
                IsAnnotationNoticeOpen = false;
                CurrentDocument.IsPresentationMode = true;
                IsPresentationMode = true;
                IsFullScreen = true;
                IsSidebarOpen = false;
                CurrentDocument.IsDoublePage = false;
                CurrentDocument.IsContinuous = false;
                ViewMode = ViewMode.Paged;
                CurrentDocument.GoToPage(preservedPage);
            }
            finally
            {
                SuppressSidebarSettingsPersistence = false;
            }
        }

        if (FullScreenTransitionRunner is not null)
        {
            FullScreenTransitionRunner(true, true, ApplyStartPresentationState);
        }
        else
        {
            ApplyStartPresentationState();
        }
    }

    /// <summary>
    /// Exits slide presentation mode (Esc).
    /// </summary>
    [RelayCommand]
    public void ExitPresentation()
    {
        if (!IsPresentationMode && !IsFullScreen)
        {
            return;
        }

        void ApplyExitPresentationState()
        {
            SuppressSidebarSettingsPersistence = true;
            try
            {
                IsFullScreen = false;
                IsPresentationMode = false;
            }
            finally
            {
                SuppressSidebarSettingsPersistence = false;
            }
        }

        if (FullScreenTransitionRunner is not null)
        {
            FullScreenTransitionRunner(false, true, ApplyExitPresentationState);
        }
        else
        {
            ApplyExitPresentationState();
        }
    }

    /// <summary>
    /// Toggles between continuous scrolling and paged slide viewing modes.
    /// </summary>
    [RelayCommand]
    public void ToggleContinuousMode()
    {
        ViewMode = ViewMode == ViewMode.Continuous ? ViewMode.Paged : ViewMode.Continuous;
    }

    /// <summary>
    /// Toggles the navigation sidebar visibility.
    /// </summary>
    [RelayCommand]
    public void ToggleSidebar()
    {
        if (IsSidebarAllowed)
        {
            IsSidebarOpen = !IsSidebarOpen;
        }
    }

    /// <summary>
    /// Switches the active view mode between Continuous and Paged.
    /// </summary>
    /// <param name="mode">The target view mode.</param>
    [RelayCommand]
    public void SetViewMode(ViewMode mode)
    {
        if (ViewMode != mode)
        {
            ViewMode = mode;
        }
    }

    /// <summary>
    /// Switches the active sidebar tab.
    /// </summary>
    /// <param name="tab">The target sidebar tab.</param>
    [RelayCommand]
    public void SetSidebarTab(SidebarTab tab)
    {
        if (SidebarTab != tab)
        {
            SidebarTab = tab;
        }
    }

    /// <summary>
    /// Selects the active annotation or interaction tool.
    /// </summary>
    /// <param name="tool">The target tool.</param>
    [RelayCommand]
    public void SetTool(AnnotationTool tool)
    {
        if (IsAnnotationNoticeOpen)
        {
            IsAnnotationNoticeOpen = false;
        }

        if (ActiveTool != tool)
        {
            ActiveTool = tool;
        }
    }

    /// <summary>
    /// Toggles the touch drawing mode on or off.
    /// </summary>
    [RelayCommand]
    public void ToggleTouchDrawing()
    {
        IsTouchDrawingEnabled = !IsTouchDrawingEnabled;
    }

    /// <summary>
    /// Toggles the visibility of the floating annotation tool bar.
    /// </summary>
    [RelayCommand]
    public void ToggleAnnotationToolbar()
    {
        IsAnnotationToolbarOpen = !IsAnnotationToolbarOpen;
    }

    /// <summary>
    /// Activates the Add Comment placement tool from the top-bar Insert menu.
    /// </summary>
    [RelayCommand]
    public void StartInsertComment()
    {
        if (CurrentDocument is null)
        {
            return;
        }

        IsAnnotationToolbarOpen = false;
        IsAnnotationNoticeOpen = false;
        PendingImageToInsert = null;
        ActiveTool = AnnotationTool.TextNote;
        NotificationRequested?.Invoke(string.Empty, ResourceStrings.Get(ResourceKeys.InsertCommentHint));
    }

    /// <summary>
    /// Activates the Add Text placement tool from the top-bar Insert menu.
    /// </summary>
    [RelayCommand]
    public void StartInsertText()
    {
        if (CurrentDocument is null)
        {
            return;
        }

        IsAnnotationToolbarOpen = false;
        IsAnnotationNoticeOpen = false;
        PendingImageToInsert = null;
        ActiveTool = AnnotationTool.InsertText;
        NotificationRequested?.Invoke(string.Empty, ResourceStrings.Get(ResourceKeys.InsertTextHint));
    }

    /// <summary>
    /// Prompts the user to pick an image file and enters placement mode (<see cref="AnnotationTool.InsertImage"/>).
    /// </summary>
    [RelayCommand]
    public async Task StartInsertImageAsync()
    {
        if (CurrentDocument is null)
        {
            return;
        }

        IsAnnotationToolbarOpen = false;
        IsAnnotationNoticeOpen = false;

        string? path = await _filePickerService.PickOpenImageAsync();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            const long MaxImageFileBytes = 20L * 1024 * 1024;
            var fileInfo = new System.IO.FileInfo(path);
            if (fileInfo.Exists && fileInfo.Length > MaxImageFileBytes)
            {
                NotificationRequested?.Invoke(string.Empty, ResourceStrings.Get(ResourceKeys.InsertImageTooLarge));
                return;
            }

            Windows.Storage.StorageFile file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            Windows.Graphics.Imaging.BitmapDecoder decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            uint srcW = decoder.PixelWidth;
            uint srcH = decoder.PixelHeight;
            if (srcW == 0 || srcH == 0)
            {
                return;
            }

            const uint MaxDim = 1600;
            uint dstW = srcW;
            uint dstH = srcH;
            Windows.Graphics.Imaging.BitmapTransform transform = new();
            if (Math.Max(srcW, srcH) > MaxDim)
            {
                double scale = MaxDim / (double)Math.Max(srcW, srcH);
                dstW = Math.Max(1u, (uint)Math.Round(srcW * scale));
                dstH = Math.Max(1u, (uint)Math.Round(srcH * scale));
                transform.ScaledWidth = dstW;
                transform.ScaledHeight = dstH;
                transform.InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Fant;
            }

            Windows.Graphics.Imaging.PixelDataProvider pixelData = await decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                transform,
                Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.ColorManageToSRgb);

            byte[] pixels = pixelData.DetachPixelData();
            string subject = System.IO.Path.GetFileNameWithoutExtension(path);
            PendingImageToInsert = new PdfCapturedImage((int)dstW, (int)dstH, pixels, subject);
            ActiveTool = AnnotationTool.InsertImage;
            NotificationRequested?.Invoke(string.Empty, ResourceStrings.Get(ResourceKeys.InsertImageHint));
        }
        catch (Exception ex)
        {
            DiagnosticLogService.Instance.LogError("InsertImage", "Failed to decode or prepare inserted image", ex);
            NotificationRequested?.Invoke(string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// Opens the non-digital signature picker/drawing/upload dialog and enters placement mode (<see cref="AnnotationTool.InsertImage"/>).
    /// </summary>
    [RelayCommand]
    public async Task StartInsertSignatureAsync()
    {
        if (CurrentDocument is null)
        {
            return;
        }

        IsAnnotationToolbarOpen = false;
        IsAnnotationNoticeOpen = false;

        try
        {
            SavedSignatureItem? selected = await _dialogService.ShowSignaturePickerAsync();
            if (selected is null || CurrentDocument is null)
            {
                return;
            }

            (PdfCapturedImage image, _) = await _signatureStoreService.DecodeImageForSignatureAsync(selected.FilePath);
            PendingImageToInsert = image with { Subject = PdfAnnotationInfo.SignatureStampSubject };
            ActiveTool = AnnotationTool.InsertImage;
            NotificationRequested?.Invoke(string.Empty, ResourceStrings.Get(ResourceKeys.InsertSignatureHint));
        }
        catch (Exception ex)
        {
            DiagnosticLogService.Instance.LogError("InsertSignature", "Failed to insert signature", ex);
            NotificationRequested?.Invoke(string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// Reads and marks the saved window bounds for the startup PDF so <see cref="MainWindow"/> applies them before activation
    /// without redundantly resizing again once the PDF finishes loading.
    /// </summary>
    /// <param name="filePath">Startup PDF file path, if any.</param>
    /// <returns>Saved window bounds, or <see langword="null"/> if none are recorded.</returns>
    public DocumentWindowBounds? ConsumeStartupWindowBounds(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            _startupBoundsConsumedPath = null;
            return null;
        }

        _startupBoundsConsumedPath = filePath;
        return TryGetSavedWindowBounds(filePath);
    }

    private DocumentWindowBounds? TryGetSavedWindowBounds(string filePath)
    {
        if (!_settingsService.Settings.RememberDocumentWindowBounds)
        {
            return null;
        }

        if (_settingsService.TryGetDocumentState(filePath, out SavedDocumentState? state) && state is not null)
        {
            bool hasSize = state.WindowWidthDip is >= 300.0 && state.WindowHeightDip is >= 200.0;
            bool hasMax = state.IsWindowMaximized.HasValue;
            if (hasSize || hasMax)
            {
                return new DocumentWindowBounds(
                    state.WindowWidthDip ?? 1280.0,
                    state.WindowHeightDip ?? 800.0,
                    state.IsWindowMaximized ?? false);
            }
        }

        return null;
    }

    private void RestoreDocumentWindowBoundsIfNeeded(string filePath)
    {
        if (!string.IsNullOrWhiteSpace(_startupBoundsConsumedPath) &&
            string.Equals(_startupBoundsConsumedPath, filePath, StringComparison.OrdinalIgnoreCase))
        {
            _startupBoundsConsumedPath = null;
            return;
        }

        _startupBoundsConsumedPath = null;
        if (!_settingsService.Settings.RememberDocumentWindowBounds)
        {
            return;
        }

        DocumentWindowBounds targetBounds = TryGetSavedWindowBounds(filePath)
            ?? new DocumentWindowBounds(1280.0, 800.0, IsMaximized: false);
        DocumentWindowBoundsRestoreRequested?.Invoke(targetBounds);
    }

    /// <summary>
    /// Refreshes the Windows taskbar Jump List with recent documents and the "New window" task.
    /// </summary>
    public void RefreshTaskbarJumpList()
    {
        IReadOnlyList<string> recent = _settingsService.GetRecentFiles();
        string recentTitle = ResourceStrings.Get(ResourceKeys.JumpListRecentCategory);
        string newWindowTitle = ResourceStrings.Get(ResourceKeys.JumpListNewWindowTask);

        Interop.Shell.TaskbarShellIntegration.RefreshJumpListAsync(
            recent,
            recentTitle,
            newWindowTitle,
            removedPath => _settingsService.RemoveRecentFile(removedPath));
    }

    /// <summary>
    /// Cancels any active drawing, markup, shape, or Insert-menu placement mode and restores <see cref="AnnotationTool.Select"/>.
    /// </summary>
    public void CancelActiveInsertTool()
    {
        PendingImageToInsert = null;
        if (ActiveTool != AnnotationTool.Select)
        {
            ActiveTool = AnnotationTool.Select;
        }
    }

    /// <summary>
    /// Undoes the most recent annotation edit, move, creation, or deletion in the active document.
    /// </summary>
    /// <returns>A task representing the asynchronous undo operation.</returns>
    [RelayCommand(CanExecute = nameof(CanUndoAnnotation))]
    private async Task UndoAnnotationAsync()
    {
        if (CurrentDocument is { CanUndoAnnotation: true } doc)
        {
            _ = await doc.UndoAnnotationAsync();
        }
    }

    /// <summary>
    /// Redoes the most recently undone annotation edit, move, creation, or deletion in the active document.
    /// </summary>
    /// <returns>A task representing the asynchronous redo operation.</returns>
    [RelayCommand(CanExecute = nameof(CanRedoAnnotation))]
    private async Task RedoAnnotationAsync()
    {
        if (CurrentDocument is { CanRedoAnnotation: true } doc)
        {
            _ = await doc.RedoAnnotationAsync();
        }
    }

    /// <summary>
    /// Opens the floating search bar and requests focus on the search input box.
    /// </summary>
    [RelayCommand]
    public void OpenSearch()
    {
        if (CurrentDocument is null)
        {
            return;
        }

        if (CurrentDocument.ActiveSelection is { HasContent: true } selection)
        {
            string candidate = selection.SelectedText.Trim();
            if (candidate.Length is > 0 and <= 120 && !candidate.Contains('\n') && !candidate.Contains('\r'))
            {
                SearchQuery = candidate;
            }
        }

        if (!IsSearchOpen)
        {
            IsSearchOpen = true;
        }

        if (!string.IsNullOrEmpty(SearchQuery))
        {
            _ = CurrentDocument.ExecuteSearchAsync(SearchQuery, IsSearchMatchCase, jumpToNearestMatch: false);
        }

        SearchFocusRequested?.Invoke();
    }

    /// <summary>
    /// Closes the floating search bar and clears search highlights on the active document.
    /// </summary>
    [RelayCommand]
    public void CloseSearch()
    {
        if (IsSearchOpen)
        {
            IsSearchOpen = false;
        }

        CurrentDocument?.ClearSearchResults();
    }

    /// <summary>
    /// Toggles the visibility of the floating search bar.
    /// </summary>
    [RelayCommand]
    public void ToggleSearch()
    {
        if (CurrentDocument is null)
        {
            IsSearchOpen = false;
            return;
        }

        if (IsSearchOpen)
        {
            CloseSearch();
        }
        else
        {
            OpenSearch();
        }
    }

    /// <summary>
    /// Advances to the next search match in the active document (F3 / Enter).
    /// </summary>
    [RelayCommand]
    public Task FindNextMatchAsync()
    {
        if (CurrentDocument is null || string.IsNullOrEmpty(SearchQuery))
        {
            return Task.CompletedTask;
        }

        CurrentDocument.SearchQuery = SearchQuery;
        CurrentDocument.IsSearchMatchCase = IsSearchMatchCase;
        return CurrentDocument.FindNextMatchAsync();
    }

    /// <summary>
    /// Moves to the previous search match in the active document (Shift+F3 / Shift+Enter).
    /// </summary>
    [RelayCommand]
    public Task FindPreviousMatchAsync()
    {
        if (CurrentDocument is null || string.IsNullOrEmpty(SearchQuery))
        {
            return Task.CompletedTask;
        }

        CurrentDocument.SearchQuery = SearchQuery;
        CurrentDocument.IsSearchMatchCase = IsSearchMatchCase;
        return CurrentDocument.FindPreviousMatchAsync();
    }

    /// <summary>
    /// Copies the currently selected PDF text (UTF-16) to the Windows Clipboard (Ctrl+C).
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasTextSelection))]
    public void CopySelectedText()
    {
        if (CurrentDocument?.ActiveSelection is not { HasContent: true } selection)
        {
            return;
        }

        var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage
        {
            RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
        };
        dataPackage.SetText(selection.SelectedText);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
                try
                {
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                }
                catch
                {
                }
                break;
            }
            catch
            {
                if (attempt < 2)
                {
                    System.Threading.Thread.Sleep(15);
                }
            }
        }
    }

    /// <summary>
    /// Executes an interactive link clicked inside a PDF page (navigating to an internal page destination
    /// or prompting the user before opening an external URI in the browser).
    /// </summary>
    /// <param name="link">The resolved link target.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task HandleLinkClickedAsync(PdfLinkTarget link)
    {
        if (!link.IsValid || CurrentDocument is null)
        {
            return;
        }

        if (link.Kind == PdfLinkKind.InternalPage)
        {
            CurrentDocument.GoToPage(link.TargetPageIndex);
            return;
        }

        if (link.Kind == PdfLinkKind.ExternalUri && !string.IsNullOrWhiteSpace(link.Uri))
        {
            string rawUri = link.Uri.Trim();
            if (rawUri.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                rawUri = "https://" + rawUri;
            }

            if (!Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? parsedUri) ||
                !TryGetExternalLinkPrompt(parsedUri, out string title, out string content, out string confirm))
            {
                return;
            }

            string cancel = ResourceStrings.Get(ResourceKeys.DialogCancel);

            bool confirmed = await _dialogService.ShowConfirmationAsync(title, content, confirm, cancel);
            if (confirmed)
            {
                try
                {
                    _ = await Windows.System.Launcher.LaunchUriAsync(parsedUri);
                }
                catch
                {
                }
            }
        }
    }

    private static bool TryGetExternalLinkPrompt(
        Uri parsedUri,
        out string title,
        out string content,
        out string confirm)
    {
        string scheme = parsedUri.Scheme.ToLowerInvariant();
        switch (scheme)
        {
            case "http":
            case "https":
                title = ResourceStrings.Get(ResourceKeys.DialogOpenExternalLinkTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogOpenExternalLinkContent, parsedUri.AbsoluteUri);
                confirm = ResourceStrings.Get(ResourceKeys.DialogOpenExternalLinkConfirm);
                return true;

            case "mailto":
                title = ResourceStrings.Get(ResourceKeys.DialogSendEmailTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogSendEmailContent, FormatSchemeTarget(parsedUri, "mailto:"));
                confirm = ResourceStrings.Get(ResourceKeys.DialogSendEmailConfirm);
                return true;

            case "tel":
            case "callto":
                title = ResourceStrings.Get(ResourceKeys.DialogCallPhoneTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogCallPhoneContent, FormatSchemeTarget(parsedUri, scheme + ":"));
                confirm = ResourceStrings.Get(ResourceKeys.DialogCallPhoneConfirm);
                return true;

            case "sms":
                title = ResourceStrings.Get(ResourceKeys.DialogSendSmsTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogSendSmsContent, FormatSchemeTarget(parsedUri, "sms:"));
                confirm = ResourceStrings.Get(ResourceKeys.DialogSendSmsConfirm);
                return true;

            case "geo":
            case "bingmaps":
                title = ResourceStrings.Get(ResourceKeys.DialogOpenLocationTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogOpenLocationContent, FormatSchemeTarget(parsedUri, scheme + ":"));
                confirm = ResourceStrings.Get(ResourceKeys.DialogOpenLocationConfirm);
                return true;

            case "ftp":
            case "ftps":
                title = ResourceStrings.Get(ResourceKeys.DialogOpenFtpTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogOpenFtpContent, parsedUri.AbsoluteUri);
                confirm = ResourceStrings.Get(ResourceKeys.DialogOpenFtpConfirm);
                return true;

            case "webcal":
            case "irc":
            case "ircs":
            case "news":
            case "nntp":
            case "skype":
            case "msteams":
            case "whatsapp":
            case "tg":
            case "zoommtg":
                title = ResourceStrings.Get(ResourceKeys.DialogOpenExternalAppTitle);
                content = ResourceStrings.Format(ResourceKeys.DialogOpenExternalAppContent, parsedUri.AbsoluteUri);
                confirm = ResourceStrings.Get(ResourceKeys.DialogOpenExternalAppConfirm);
                return true;

            default:
                title = string.Empty;
                content = string.Empty;
                confirm = string.Empty;
                return false;
        }
    }

    private static string FormatSchemeTarget(Uri uri, string prefix)
    {
        string raw = uri.OriginalString.Trim();
        if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[prefix.Length..].TrimStart('/');
        }

        string unescaped = Uri.UnescapeDataString(raw);
        return string.IsNullOrWhiteSpace(unescaped) ? uri.AbsoluteUri : unescaped;
    }

    /// <summary>
    /// Closes the specified tab (confirming unsaved edits if any), records a snapshot in closed-tab history,
    /// switches to an adjacent tab if available, and releases native resources.
    /// </summary>
    /// <param name="tab">The tab to close.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if the tab was closed; <see langword="false"/> if canceled by the user.</returns>
    public async Task<bool> CloseTabAsync(DocumentTabItem tab, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!Tabs.Contains(tab))
        {
            return true;
        }

        if (tab.HasUnsavedChanges && !await ConfirmUnsavedChangesIfNeededAsync(tab.Document, cancellationToken))
        {
            return false;
        }

        int closingIndex = Tabs.IndexOf(tab);
        bool wasSelected = ReferenceEquals(SelectedTab, tab);

        if (wasSelected)
        {
            tab.SidebarTab = SidebarTab;
            tab.IsSearchOpen = IsSearchOpen;
            tab.SearchQuery = SearchQuery;
            tab.IsSearchMatchCase = IsSearchMatchCase;
        }

        TabHibernationSnapshot snapshot = tab.CreateSnapshot();
        PushClosedTabSnapshot(snapshot);

        DocumentViewModel? docToDispose = tab.Document;
        long oldId = docToDispose?.DocumentId ?? -1;

        Tabs.RemoveAt(closingIndex);

        if (wasSelected)
        {
            IsSearchOpen = false;
            IsAnnotationToolbarOpen = false;
            IsAnnotationNoticeOpen = false;
            CancelActiveInsertTool();
            if (IsPresentationMode)
            {
                IsPresentationMode = false;
                IsFullScreen = false;
            }

            if (IsSettingsOpen)
            {
                IsSettingsOpen = false;
            }

            if (Tabs.Count > 0)
            {
                int nextIndex = Math.Clamp(closingIndex, 0, Tabs.Count - 1);
                SelectedTab = Tabs[nextIndex];
            }
            else
            {
                SelectedTab = null;
            }
        }

        tab.DetachDocument();
        if (docToDispose is not null)
        {
            DiagnosticLogService.Instance.RecordBreadcrumb("Document", "Closed");
            docToDispose.Dispose();
            if (oldId > 0)
            {
                _tileCache.RemoveDocument(oldId);
            }
        }

        if (Tabs.Count == 0)
        {
            if (_settingsService.Settings.RememberDocumentWindowBounds)
            {
                DocumentWindowBoundsRestoreRequested?.Invoke(new DocumentWindowBounds(1280.0, 800.0, IsMaximized: false));
            }

            Controls.PdfPageCanvas.ClearSlideBuffer();
            Controls.PdfPageCanvas.ReleaseReusableBuffer();
            Controls.PdfPageCanvas.TrimSharedGpuDevice();
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            if (_settingsService.Settings.ShowRecentFiles &&
                (_settingsService.Settings.RecentFiles.Count > 0 || _settingsService.Settings.PinnedFiles.Count > 0))
            {
                IsHomeViewOpen = true;
            }

            _settingsService.Update(s =>
            {
                s.LastOpenedFilePath = null;
                s.LastOpenedPageIndex = 0;
            });
        }

        return true;
    }

    /// <summary>
    /// Disposes all open document tabs and cancels pending background timers when the host window closes.
    /// </summary>
    public void DisposeAllTabs()
    {
        _autoSaveTimer?.Stop();
        _minimizeTrimCts?.Cancel();
        _minimizeTrimCts?.Dispose();
        _minimizeTrimCts = null;

        List<DocumentTabItem> snapshot = Tabs.ToList();
        Tabs.Clear();
        SelectedTab = null;
        CurrentDocument = null;

        foreach (DocumentTabItem tab in snapshot)
        {
            DocumentViewModel? doc = tab.Document;
            long docId = doc?.DocumentId ?? -1;
            tab.DetachDocument();
            if (doc is not null)
            {
                doc.Dispose();
                if (docId > 0)
                {
                    _tileCache.RemoveDocument(docId);
                }
            }
        }
    }

    /// <summary>
    /// Returns the list of currently visible <c>(DocumentId, CurrentPageIndex)</c> pairs in this window
    /// for coordinated background cache trimming.
    /// </summary>
    public IReadOnlyList<(long DocumentId, int CurrentPageIndex)> GetActiveVisibleDocuments()
    {
        if (CurrentDocument is { DocumentId: > 0 } doc)
        {
            return new[] { (doc.DocumentId, doc.CurrentPageIndex) };
        }

        return Array.Empty<(long, int)>();
    }

    /// <summary>
    /// Closes the active PDF document tab (confirming unsaved annotation edits if any) and returns to the empty state screen when no tabs remain.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    [RelayCommand]
    public async Task CloseDocumentAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedTab is { } tab)
        {
            await CloseTabAsync(tab, cancellationToken);
            return;
        }

        if (CurrentDocument is null)
        {
            return;
        }

        if (!await ConfirmUnsavedChangesIfNeededAsync(cancellationToken))
        {
            return;
        }

        IsSearchOpen = false;
        IsAnnotationToolbarOpen = false;
        IsAnnotationNoticeOpen = false;
        CancelActiveInsertTool();
        if (IsPresentationMode)
        {
            IsPresentationMode = false;
            IsFullScreen = false;
        }

        if (IsSettingsOpen)
        {
            IsSettingsOpen = false;
        }

        DocumentViewModel? doc = CurrentDocument;
        CurrentDocument = null;
        if (doc is not null)
        {
            DiagnosticLogService.Instance.RecordBreadcrumb("Document", "Closed");
            long oldId = doc.DocumentId;
            doc.Dispose();
            _tileCache.RemoveDocument(oldId);
        }

        if (_settingsService.Settings.RememberDocumentWindowBounds)
        {
            DocumentWindowBoundsRestoreRequested?.Invoke(new DocumentWindowBounds(1280.0, 800.0, IsMaximized: false));
        }

        Controls.PdfPageCanvas.ClearSlideBuffer();
        Controls.PdfPageCanvas.ReleaseReusableBuffer();
        Controls.PdfPageCanvas.TrimSharedGpuDevice();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        _settingsService.Update(s =>
        {
            s.LastOpenedFilePath = null;
            s.LastOpenedPageIndex = 0;
        });
    }

    /// <summary>
    /// Toggles favorite/bookmark status on the current page.
    /// </summary>
    [RelayCommand]
    public void ToggleBookmarkCurrentPage()
    {
        CurrentDocument?.ToggleBookmarkCurrentPage();
    }

    /// <summary>
    /// Rotates the active document 90 degrees clockwise.
    /// </summary>
    [RelayCommand]
    public void RotateClockwise()
    {
        CurrentDocument?.RotateClockwise();
    }

    /// <summary>
    /// Rotates the active document 90 degrees counter-clockwise.
    /// </summary>
    [RelayCommand]
    public void RotateCounterClockwise()
    {
        CurrentDocument?.RotateCounterClockwise();
    }

    /// <summary>
    /// Navigates to the previous page of the active document.
    /// </summary>
    [RelayCommand]
    public void PreviousPage()
    {
        CurrentDocument?.PreviousPage();
    }

    /// <summary>
    /// Navigates to the next page of the active document.
    /// </summary>
    [RelayCommand]
    public void NextPage()
    {
        CurrentDocument?.NextPage();
    }

    /// <summary>
    /// Increases the document zoom level.
    /// </summary>
    [RelayCommand]
    public void ZoomIn()
    {
        CurrentDocument?.ZoomIn();
    }

    /// <summary>
    /// Decreases the document zoom level.
    /// </summary>
    [RelayCommand]
    public void ZoomOut()
    {
        CurrentDocument?.ZoomOut();
    }

    /// <summary>
    /// Sets an explicit zoom factor on the active document.
    /// </summary>
    /// <param name="zoom">Target zoom factor (1.0 = 100%).</param>
    [RelayCommand]
    public void SetZoom(double zoom)
    {
        if (CurrentDocument is not null)
        {
            double target = Math.Clamp(zoom, 0.25, 8.0);
            if (Math.Abs(CurrentDocument.ZoomFactor - target) > 0.0001)
            {
                CurrentDocument.ZoomFactor = target;
            }
        }
    }

    /// <summary>
    /// Adjusts zoom factor to fit page width.
    /// </summary>
    [RelayCommand]
    public void FitWidth()
    {
        SetZoom(1.25);
    }

    /// <summary>
    /// Adjusts zoom factor to fit the entire page height.
    /// </summary>
    [RelayCommand]
    public void FitPage()
    {
        SetZoom(1.0);
    }

    /// <summary>
    /// Toggles full screen mode (F11).
    /// </summary>
    [RelayCommand]
    public void ToggleFullScreen()
    {
        bool targetFullScreen = !IsFullScreen;
        bool isPresentationTransition = IsPresentationMode;

        void ApplyToggleFullScreenState()
        {
            SuppressSidebarSettingsPersistence = true;
            try
            {
                IsFullScreen = targetFullScreen;
                if (!targetFullScreen && IsPresentationMode)
                {
                    IsPresentationMode = false;
                }
            }
            finally
            {
                SuppressSidebarSettingsPersistence = false;
            }
        }

        if (FullScreenTransitionRunner is not null)
        {
            FullScreenTransitionRunner(targetFullScreen, isPresentationTransition, ApplyToggleFullScreenState);
        }
        else
        {
            ApplyToggleFullScreenState();
        }
    }

    /// <summary>
    /// Sets application visual theme preference.
    /// </summary>
    /// <param name="theme">Target theme preference.</param>
    [RelayCommand]
    public void SetTheme(AppThemePreference theme)
    {
        if (CurrentTheme != theme)
        {
            CurrentTheme = theme;
        }
    }

    /// <summary>
    /// Opens the full-page settings view.
    /// </summary>
    [RelayCommand]
    public void OpenSettings()
    {
        if (!IsSettingsOpen)
        {
            IsSettingsOpen = true;
        }
    }

    /// <summary>
    /// Closes the full-page settings view and returns to the document viewing area.
    /// </summary>
    [RelayCommand]
    public void CloseSettings()
    {
        if (IsSettingsOpen)
        {
            IsSettingsOpen = false;
        }
    }

    /// <summary>
    /// Toggles the settings view between open and closed.
    /// </summary>
    [RelayCommand]
    public void ToggleSettings()
    {
        IsSettingsOpen = !IsSettingsOpen;
    }

    /// <summary>
    /// Displays the document properties modal dialog.
    /// </summary>
    [RelayCommand]
    public async Task TogglePropertiesAsync()
    {
        if (CurrentDocument is not null)
        {
            await _dialogService.ShowDocumentPropertiesAsync(CurrentDocument);
        }
    }

    /// <summary>
    /// Opens the folder containing the current document in File Explorer with the file selected.
    /// </summary>
    [RelayCommand]
    public void OpenFileLocation()
    {
        if (CurrentDocument is null || string.IsNullOrWhiteSpace(CurrentDocument.FilePath))
        {
            return;
        }

        try
        {
            if (System.IO.File.Exists(CurrentDocument.FilePath))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{CurrentDocument.FilePath}\"",
                    UseShellExecute = true
                });
                return;
            }

            string? dir = System.IO.Path.GetDirectoryName(CurrentDocument.FilePath);
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore explorer launch failures
        }
    }

    /// <summary>
    /// Copies the full file path of the current document to the system clipboard.
    /// </summary>
    [RelayCommand]
    public void CopyFilePath()
    {
        if (CurrentDocument is null || string.IsNullOrWhiteSpace(CurrentDocument.FilePath))
        {
            return;
        }

        try
        {
            var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPackage.SetText(CurrentDocument.FilePath);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
        }
        catch
        {
            // Ignore clipboard errors
        }
    }

    /// <summary>
    /// Displays the document properties modal dialog.
    /// </summary>
    [RelayCommand]
    public async Task ShowPropertiesAsync()
    {
        if (CurrentDocument is not null)
        {
            await _dialogService.ShowDocumentPropertiesAsync(CurrentDocument);
        }
    }

    /// <summary>
    /// Displays the application information dialog.
    /// </summary>
    [RelayCommand]
    public async Task ShowAboutAsync()
    {
        string name = ResourceStrings.Get(ResourceKeys.AppDisplayName);
        string description = ResourceStrings.Get(ResourceKeys.AppDescription);
        string version = typeof(ShellViewModel).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            .Split('+')[0]
            ?? typeof(ShellViewModel).Assembly.GetName().Version?.ToString(3)
            ?? "0.6.1-alpha.6";
        string close = ResourceStrings.Get(ResourceKeys.DialogClose);

        await _dialogService.ShowMessageAsync(name, $"{description}\n\nv{version}", close);
    }
}
