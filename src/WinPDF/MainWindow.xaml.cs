using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using WinPDF.Helpers;
using WinPDF.Models;
using WinPDF.Services;
using WinPDF.ViewModels;
using WinPDF.Views;
using WinPDF.Views.Sidebar;

namespace WinPDF;

/// <summary>
/// Main application window hosting the Mica backdrop, unified single 48 DIPs TitleBar,
/// resizable sidebar with directional frame navigation, and responsive document view frame.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const double CompactBreakpoint = 750.0;
    private const double SidebarAutoCloseBreakpoint = 950.0;
    private const double SidebarManualMinWindowDip = 718.0;
    private const double SidebarMaxConstraintBreakpoint = 1200.0;
    private const double MinDocumentAreaWithSidebarDip = 720.0;
    private const double MinWindowWidthDip = 500.0;
    private const double MinWindowHeightDip = 360.0;
    private const double MinSidebarWidth = 218.0;
    private const double MaxSidebarWidth = 480.0;
    private const double DefaultSidebarWidth = 260.0;
    private const double SidebarToggleSlotWidthDip = 44.0;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private const uint WM_WINDOWPOSCHANGING = 0x0046;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SW_SHOWMAXIMIZED = 3;
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;
    private static readonly UIntPtr WindowSubclassId = new(0x57504446);

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public uint length;
        public uint flags;
        public uint showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private double _savedSidebarWidth = DefaultSidebarWidth;
    private double _effectiveSidebarWidth = DefaultSidebarWidth;
    private bool _wasSidebarClosedByNarrowWindow;
    private bool? _lastWindowInAutoOpenZone;
    private bool _isNarrowWindowSidebarToggle;
    private bool _suppressSidebarAnimation;
    private bool _isSidebarOpenCloseAnimating;
    private int _previousSidebarIndex = -1;
    private bool _isClosingConfirmed;
    private bool _isPromptingUnsavedClose;
    private Models.DocumentWindowBounds? _closingCapturedWindowBounds;
    private IntPtr _hwnd;
    private SubclassProc? _subclassDelegate;
    private IntPtr _subclassPtr;

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW", SetLastError = true)]
    private static partial IntPtr SendMessage(IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(IntPtr hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(IntPtr hWnd, IntPtr pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(IntPtr hWnd, IntPtr pfnSubclass, UIntPtr uIdSubclass);

    [LibraryImport("comctl32.dll")]
    private static partial IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPlacement(IntPtr hWnd, in WINDOWPLACEMENT lpwndpl);

    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, in int pvAttribute, int cbAttribute);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmFlush();

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_PRIORITY_INFORMATION
    {
        public uint MemoryPriority;
    }

    private const int ProcessMemoryPriority = 0;
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 1;
    private const uint MEMORY_PRIORITY_VERY_LOW = 1;
    private const uint MEMORY_PRIORITY_NORMAL = 5;

    private const uint WM_SIZE = 0x0005;
    private const uint WM_ACTIVATE = 0x0006;
    private const uint WA_INACTIVE = 0;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_POINTERDOWN = 0x0246;
    private const uint WM_NCLBUTTONDBLCLK = 0x00A3;
    private const uint WM_POINTERWHEEL = 0x024E;
    private const uint WM_POINTERHWHEEL = 0x024F;
    private const uint SIZE_RESTORED = 0;
    private const uint SIZE_MINIMIZED = 1;
    private const uint SIZE_MAXIMIZED = 2;

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        in PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        in MEMORY_PRIORITY_INFORMATION processInformation,
        uint processInformationSize);

    private static void SetBackgroundMode(bool on)
    {
        try
        {
            IntPtr h = GetCurrentProcess();

            if (!on)
            {
                // Restore normal CPU scheduling priority first so window restoration is instantaneous
                using System.Diagnostics.Process pRestore = System.Diagnostics.Process.GetCurrentProcess();
                pRestore.PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal;
            }

            PROCESS_POWER_THROTTLING_STATE power = new()
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = on ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u,
            };
            _ = SetProcessInformation(h, ProcessPowerThrottling, in power, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());

            if (!on)
            {
                // Also clear ControlMask back to OS default after explicitly clearing StateMask
                PROCESS_POWER_THROTTLING_STATE defaultPower = new()
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = 0u,
                    StateMask = 0u,
                };
                _ = SetProcessInformation(h, ProcessPowerThrottling, in defaultPower, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
            }

            MEMORY_PRIORITY_INFORMATION mem = new()
            {
                MemoryPriority = on ? MEMORY_PRIORITY_VERY_LOW : MEMORY_PRIORITY_NORMAL,
            };
            _ = SetProcessInformation(h, ProcessMemoryPriority, in mem, (uint)Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>());

            if (on)
            {
                using System.Diagnostics.Process pIdle = System.Diagnostics.Process.GetCurrentProcess();
                pIdle.PriorityClass = System.Diagnostics.ProcessPriorityClass.Idle;
            }
        }
        catch
        {
            // Ignore permission or platform variations gracefully
        }
    }

    private bool _isWindowLoaded;
    private bool _isWindowClosed;
    private Guid? _pendingTearOffTabId;
    private bool _isWindowMinimized;
    private bool _isWindowDeactivated;
    private bool _isInEfficiencyMode;
    private static bool s_isProcessInBackgroundMode;
    private CancellationTokenSource? _inactiveEfficiencyCts;

    /// <summary>
    /// Gets a value indicating whether this window is currently in efficiency mode.
    /// </summary>
    internal bool IsInEfficiencyMode => _isInEfficiencyMode;

    /// <summary>
    /// Brings this window to the top of the Z-order and activates it in the foreground.
    /// </summary>
    internal void BringToForeground()
    {
        if (_isWindowClosed)
        {
            return;
        }

        try
        {
            AppWindow.MoveInZOrderAtTop();
        }
        catch
        {
        }

        Activate();

        try
        {
            IntPtr hwnd = _hwnd != IntPtr.Zero ? _hwnd : WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd != IntPtr.Zero)
            {
                _ = BringWindowToTop(hwnd);
                _ = SetForegroundWindow(hwnd);
            }
        }
        catch
        {
        }
    }

    private static void SyncProcessBackgroundMode()
    {
        var sessions = App.CurrentApp.WindowManager.Sessions;
        bool allInEfficiency = sessions.Count > 0 && sessions.All(s => s.Window is null || s.Window.IsInEfficiencyMode);
        if (s_isProcessInBackgroundMode != allInEfficiency)
        {
            s_isProcessInBackgroundMode = allInEfficiency;
            SetBackgroundMode(allInEfficiency);
        }
    }

    private void CancelInactiveEfficiencyTimer()
    {
        _inactiveEfficiencyCts?.Cancel();
        _inactiveEfficiencyCts?.Dispose();
        _inactiveEfficiencyCts = null;
    }

    private void ScheduleInactiveEfficiencyMode()
    {
        CancelInactiveEfficiencyTimer();
        if (_isWindowMinimized || !_isWindowDeactivated || ViewModel.IsPresentationMode)
        {
            return;
        }

        _inactiveEfficiencyCts = new CancellationTokenSource();
        CancellationToken ct = _inactiveEfficiencyCts.Token;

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

            if (ct.IsCancellationRequested || !_isWindowDeactivated || _isWindowMinimized)
            {
                return;
            }

            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_isWindowDeactivated && !_isWindowMinimized && !ViewModel.IsPresentationMode)
                {
                    ApplyEfficiencyModeCore(true);
                }
            });
        }, ct);
    }

    private void EnterMinimizedEfficiencyMode()
    {
        CancelInactiveEfficiencyTimer();
        _isWindowMinimized = true;
        if (_isInEfficiencyMode)
        {
            DispatcherQueue?.TryEnqueue(() => ViewModel.HandleWindowMinimized(isWindowHidden: true));
            return;
        }

        ApplyEfficiencyModeCore(true);
    }

    private void ExitMinimizedEfficiencyMode()
    {
        if (!_isWindowMinimized)
        {
            return;
        }

        CancelInactiveEfficiencyTimer();
        _isWindowMinimized = false;
        ApplyEfficiencyModeCore(false);
        if (_isWindowDeactivated && _isWindowLoaded)
        {
            ScheduleInactiveEfficiencyMode();
        }
    }

    private void OnWindowActivatedStateChanged(bool isDeactivated)
    {
        _isWindowDeactivated = isDeactivated;
        if (!_isWindowLoaded)
        {
            return;
        }

        if (!isDeactivated)
        {
            CancelInactiveEfficiencyTimer();
            if (!_isWindowMinimized)
            {
                ApplyEfficiencyModeCore(false);
            }
        }
        else if (!_isWindowMinimized)
        {
            ScheduleInactiveEfficiencyMode();
        }
    }

    private void OnInactiveWindowUserInteraction()
    {
        if (_isWindowMinimized)
        {
            return;
        }

        if (_isInEfficiencyMode)
        {
            ApplyEfficiencyModeCore(false);
        }

        if (_isWindowDeactivated)
        {
            ScheduleInactiveEfficiencyMode();
        }
    }

    private void ApplyEfficiencyModeCore(bool enable)
    {
        if (_isInEfficiencyMode == enable)
        {
            return;
        }

        _isInEfficiencyMode = enable;
        SyncProcessBackgroundMode();

        if (enable)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                _ellipsisWaveStoryboard?.Stop();

                ViewModel.HandleWindowMinimized(isWindowHidden: _isWindowMinimized);

                if (MainContentFrame.Content is DocumentView docView)
                {
                    docView.OnWindowMinimized();
                }
            });
        }
        else
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                ViewModel.HandleWindowRestored();

                if (MainContentFrame.Content is DocumentView docView)
                {
                    docView.OnWindowRestored();
                }
            });
        }
    }

    private readonly WindowSession _session;

    /// <summary>
    /// Gets the per-window session owning this window's services and view models.
    /// </summary>
    public WindowSession Session => _session;

    /// <summary>
    /// Gets the shell view model orchestrating window state, documents, and navigation.
    /// </summary>
    public ShellViewModel ViewModel { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="MainWindow"/> class bound to the specified window session.
    /// </summary>
    /// <param name="session">The per-window session.</param>
    public MainWindow(WindowSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        ViewModel = session.ShellViewModel;
        _session.AttachWindow(this);

        InitializeComponent();
        HomeOverlayView.Initialize(ViewModel);
        UpdateDocumentMenuDotsOpacity();
        SyncProcessBackgroundMode();

        var initialDocName = ViewModel.CurrentDocument?.FileName;
        if (!string.IsNullOrEmpty(initialDocName))
        {
            Title = $"{initialDocName} — WinPDF";
        }

        Activated += OnMainWindowActivated;

        // Custom TitleBar integration with Mica: entire top bar is caption-draggable except interactive buttons (Passthrough)
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarNonClientRegions();
        OpenFileBtn.SizeChanged += (_, _) => UpdateTitleBarNonClientRegions();
        ExitFullScreenBtn.SizeChanged += (_, _) => UpdateTitleBarNonClientRegions();
        TitleBarUndoClipContainer.SizeChanged += (_, e) =>
        {
            if (TitleBarUndoClip is not null)
            {
                TitleBarUndoClip.Rect = new Rect(0, 0, Math.Max(0, e.NewSize.Width), Math.Max(36, e.NewSize.Height));
            }
        };

        string iconPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets", "appicon.ico");
        if (System.IO.File.Exists(iconPath))
        {
            try { AppWindow.SetIcon(iconPath); } catch { }

            try
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd != IntPtr.Zero)
                {
                    const uint IMAGE_ICON = 1;
                    const uint LR_LOADFROMFILE = 0x00000010;
                    const uint WM_SETICON = 0x0080;

                    IntPtr hSmall = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
                    if (hSmall != IntPtr.Zero)
                    {
                        _ = SendMessage(hwnd, WM_SETICON, UIntPtr.Zero, hSmall);
                    }

                    IntPtr hBig = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
                    if (hBig != IntPtr.Zero)
                    {
                        _ = SendMessage(hwnd, WM_SETICON, new UIntPtr(1), hBig);
                    }
                }
            }
            catch { }
        }

        try
        {
            IntPtr taskbarHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinPDF.Interop.Shell.TaskbarShellIntegration.ConfigureWindowProperties(taskbarHwnd);
        }
        catch { }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        RootGrid.RequestedTheme = ViewModel.CurrentTheme switch
        {
            AppThemePreference.Light => ElementTheme.Light,
            AppThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        UpdateTitleBarTheme();
        _uiSettings.ColorValuesChanged += OnUiSettingsColorValuesChanged;
        RootGrid.Loaded += (_, _) => UpdateTitleBarTheme();
        RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();

        // Window size and layout events
        SizeChanged += OnMainWindowSizeChanged;
        ViewModel.FullScreenTransitionRunner = ExecuteFullScreenTransition;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.CaptureWindowBounds = CaptureCurrentWindowBounds;
        ViewModel.DocumentWindowBoundsRestoreRequested += ApplyDocumentWindowBounds;
        RegisterTitleBarAnimatedIconPointerHandlers();

        InstallMinSizeWindowSubclass();

        _savedSidebarWidth = Math.Clamp(ViewModel.SettingsService.Settings.SidebarWidth, MinSidebarWidth, MaxSidebarWidth);
        _effectiveSidebarWidth = _savedSidebarWidth;
        SidebarPaneContainer.Width = _effectiveSidebarWidth;
        SetupSidebarClipping();
        Closed += OnMainWindowClosed;

        SelectSidebarTab(ViewModel.SidebarTab);

        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;

        // Position and size the window while it is still hidden (before Activate() is called)
        // so it never flashes at the default Win32 cascade position before centering.
        SetInitialWindowBounds();

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) =>
            {
                SetInitialWindowBounds();
                InstallMinSizeWindowSubclass();
                UpdateWindowMinimumSize();
                ApplyRequestedThemeFromViewModel(isStartup: true);
                UpdateTitleBarTheme();
                UpdateTitleBarInsets();
                UpdateTitleBarNonClientRegions();
                if (root.XamlRoot is { } xamlRoot)
                {
                    xamlRoot.Changed -= OnRootXamlRootChanged;
                    xamlRoot.Changed += OnRootXamlRootChanged;
                }

                double initialWidthDip = root.ActualWidth > 0 ? root.ActualWidth : 1280.0;
                bool initialSidebarAllowed = initialWidthDip >= SidebarManualMinWindowDip;
                bool initialInAutoOpenZone = initialWidthDip >= SidebarAutoCloseBreakpoint;
                _lastWindowInAutoOpenZone = initialInAutoOpenZone;
                ViewModel.IsSidebarAllowed = initialSidebarAllowed;
                _effectiveSidebarWidth = GetEffectiveSidebarWidth(initialWidthDip);
                SidebarPaneContainer.Width = _effectiveSidebarWidth;

                if (!initialInAutoOpenZone && ViewModel.IsSidebarOpen)
                {
                    _wasSidebarClosedByNarrowWindow = true;
                    SetSidebarOpenFromWindowThreshold(false, animate: false);
                }

                ApplySidebarToggleStateImmediate(collapse: !ViewModel.HasDocument || !initialSidebarAllowed);
                bool showUndoRedo = ShowTitleBarUndoRedoCluster;
                ApplyTitleBarUndoStateImmediate(showUndoRedo);
                ApplyTitleBarRedoStateImmediate(showUndoRedo);

                bool initialCompact = initialWidthDip < CompactBreakpoint;
                ViewModel.IsCompactChrome = initialCompact;
                ApplyTitleBarCompactStateImmediate(initialCompact);

                UpdateSidebarLayout();
                UpdateSidebarClipGeometries();
                UpdateMainContainerStyle();
                UpdateDocumentAreaNarrowState();

                // Initial DocumentView host
                DocumentView initialDocView = new(ViewModel, _session.WindowContext);
                MainContentFrame.Content = initialDocView;
                initialDocView.SetSidebarStateImmediate(
                    ViewModel.HasDocument && ViewModel.IsSidebarOpen,
                    _effectiveSidebarWidth);

                SelectSidebarTab(ViewModel.SidebarTab);
                _isWindowLoaded = true;

                if (root.XamlRoot is not null)
                {
                    root.XamlRoot.Changed += (_, _) =>
                    {
                        UpdateWindowMinimumSize();
                        UpdateTitleBarInsets();
                        UpdateTitleBarNonClientRegions();
                    };
                }
            };
        }
    }

    private bool _hasSetInitialBounds;

    private void SetInitialWindowBounds()
    {
        if (_hasSetInitialBounds)
        {
            return;
        }

        _hasSetInitialBounds = true;
        double scale = Content?.XamlRoot?.RasterizationScale ?? 0.0;
        if (scale <= 0.0)
        {
            try
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
                scale = dpi > 0 ? dpi / 96.0 : 1.0;
            }
            catch
            {
                scale = 1.0;
            }
        }

        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);

        Models.DocumentWindowBounds? startupBounds = ViewModel.InitialStartupWindowBounds;
        double targetWidthDip = startupBounds is { } sb && sb.WidthDip >= MinWindowWidthDip ? sb.WidthDip : 1280.0;
        double targetHeightDip = startupBounds is { } sb2 && sb2.HeightDip >= MinWindowHeightDip ? sb2.HeightDip : 800.0;

        int targetWidthPx = (int)Math.Round(targetWidthDip * scale);
        int targetHeightPx = (int)Math.Round(targetHeightDip * scale);

        if (displayArea is not null)
        {
            int maxW = startupBounds.HasValue ? displayArea.WorkArea.Width : (int)(displayArea.WorkArea.Width * 0.90);
            int maxH = startupBounds.HasValue ? displayArea.WorkArea.Height : (int)(displayArea.WorkArea.Height * 0.90);
            targetWidthPx = Math.Clamp(targetWidthPx, (int)Math.Round(MinWindowWidthDip * scale), maxW);
            targetHeightPx = Math.Clamp(targetHeightPx, (int)Math.Round(MinWindowHeightDip * scale), maxH);
            int x = displayArea.WorkArea.X + ((displayArea.WorkArea.Width - targetWidthPx) / 2);
            int y = displayArea.WorkArea.Y + ((displayArea.WorkArea.Height - targetHeightPx) / 2);
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, targetWidthPx, targetHeightPx));
        }
        else
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(targetWidthPx, targetHeightPx));
        }

        if (startupBounds is { IsMaximized: true } && AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.Maximize();
        }

        UpdateWindowMinimumSize(scale);
    }

    private double GetWindowScaleFactor()
    {
        double scale = Content?.XamlRoot?.RasterizationScale ?? 0.0;
        if (scale > 0.0)
        {
            return scale;
        }

        try
        {
            IntPtr hwnd = _hwnd != IntPtr.Zero ? _hwnd : WinRT.Interop.WindowNative.GetWindowHandle(this);
            uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private Models.DocumentWindowBounds? CaptureCurrentWindowBounds()
    {
        if (ViewModel.IsPresentationMode || ViewModel.IsFullScreen)
        {
            return null;
        }

        try
        {
            IntPtr hwnd = _hwnd != IntPtr.Zero ? _hwnd : WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            double scale = GetWindowScaleFactor();
            WINDOWPLACEMENT placement = new() { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref placement))
            {
                bool isMaximized = placement.showCmd == SW_SHOWMAXIMIZED ||
                                   (AppWindow.Presenter is OverlappedPresenter ov && ov.State == OverlappedPresenterState.Maximized);
                double wDip = (placement.rcNormalPosition.Right - placement.rcNormalPosition.Left) / scale;
                double hDip = (placement.rcNormalPosition.Bottom - placement.rcNormalPosition.Top) / scale;
                if (wDip >= MinWindowWidthDip && hDip >= MinWindowHeightDip)
                {
                    return new Models.DocumentWindowBounds(Math.Round(wDip, 1), Math.Round(hDip, 1), isMaximized);
                }
            }

            double fallbackW = AppWindow.Size.Width / scale;
            double fallbackH = AppWindow.Size.Height / scale;
            if (fallbackW >= MinWindowWidthDip && fallbackH >= MinWindowHeightDip)
            {
                bool isMax = AppWindow.Presenter is OverlappedPresenter ov && ov.State == OverlappedPresenterState.Maximized;
                return new Models.DocumentWindowBounds(Math.Round(fallbackW, 1), Math.Round(fallbackH, 1), isMax);
            }
        }
        catch
        {
        }

        return null;
    }

    private void ApplyDocumentWindowBounds(Models.DocumentWindowBounds bounds)
    {
        if (ViewModel.IsPresentationMode || ViewModel.IsFullScreen)
        {
            return;
        }

        try
        {
            double scale = GetWindowScaleFactor();
            double widthDip = Math.Max(MinWindowWidthDip, bounds.WidthDip);
            double heightDip = Math.Max(MinWindowHeightDip, bounds.HeightDip);

            var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                AppWindow.Id,
                Microsoft.UI.Windowing.DisplayAreaFallback.Primary);

            int targetW = (int)Math.Round(widthDip * scale);
            int targetH = (int)Math.Round(heightDip * scale);
            int minW = (int)Math.Round(MinWindowWidthDip * scale);
            int minH = (int)Math.Round(MinWindowHeightDip * scale);

            int targetX = AppWindow.Position.X;
            int targetY = AppWindow.Position.Y;

            IntPtr hwnd = _hwnd != IntPtr.Zero ? _hwnd : WinRT.Interop.WindowNative.GetWindowHandle(this);
            WINDOWPLACEMENT currentPlacement = new() { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (hwnd != IntPtr.Zero && GetWindowPlacement(hwnd, ref currentPlacement))
            {
                targetX = currentPlacement.rcNormalPosition.Left;
                targetY = currentPlacement.rcNormalPosition.Top;
            }

            if (displayArea is not null)
            {
                var work = displayArea.WorkArea;
                targetW = Math.Clamp(targetW, minW, work.Width);
                targetH = Math.Clamp(targetH, minH, work.Height);
                targetX = Math.Clamp(targetX, work.X, Math.Max(work.X, work.X + work.Width - targetW));
                targetY = Math.Clamp(targetY, work.Y, Math.Max(work.Y, work.Y + work.Height - targetH));
            }

            if (bounds.IsMaximized)
            {
                if (hwnd != IntPtr.Zero && GetWindowPlacement(hwnd, ref currentPlacement))
                {
                    currentPlacement.showCmd = SW_SHOWMAXIMIZED;
                    currentPlacement.rcNormalPosition = new RECT
                    {
                        Left = targetX,
                        Top = targetY,
                        Right = targetX + targetW,
                        Bottom = targetY + targetH,
                    };
                    _ = SetWindowPlacement(hwnd, in currentPlacement);
                }
                else if (AppWindow.Presenter is OverlappedPresenter ovMax)
                {
                    ovMax.Maximize();
                }
            }
            else
            {
                if (AppWindow.Presenter is OverlappedPresenter ov && ov.State == OverlappedPresenterState.Maximized)
                {
                    ov.Restore();
                }

                AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(targetX, targetY, targetW, targetH));
            }
        }
        catch
        {
        }
    }

    private void InstallMinSizeWindowSubclass()
    {
        try
        {
            if (_hwnd == IntPtr.Zero)
            {
                _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            }

            if (_hwnd != IntPtr.Zero && _subclassDelegate is null)
            {
                _subclassDelegate = WindowSubclassProc;
                _subclassPtr = Marshal.GetFunctionPointerForDelegate(_subclassDelegate);
                _ = SetWindowSubclass(_hwnd, _subclassPtr, WindowSubclassId, UIntPtr.Zero);
            }
        }
        catch
        {
        }
    }

    private void ComputeMinWindowTrackSizePx(IntPtr hwnd, double explicitScale, out int minWidthPx, out int minHeightPx)
    {
        uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
        if (dpi == 0)
        {
            dpi = 96u;
        }

        double scale = explicitScale > 0.0 ? explicitScale : (dpi / 96.0);
        int extraW = 0;
        int extraH = 0;

        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT winRect) && GetClientRect(hwnd, out RECT clientRect))
        {
            int winW = winRect.Right - winRect.Left;
            int clientW = clientRect.Right - clientRect.Left;
            if (clientW > 0 && winW >= clientW && (winW - clientW) <= (int)Math.Round(64 * scale))
            {
                extraW = winW - clientW;
            }

            int winH = winRect.Bottom - winRect.Top;
            int clientH = clientRect.Bottom - clientRect.Top;
            if (clientH > 0 && winH >= clientH && (winH - clientH) <= (int)Math.Round(64 * scale))
            {
                extraH = winH - clientH;
            }
        }

        if (extraW == 0)
        {
            try
            {
                int borderX = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
                if (borderX > 0 && borderX <= 32)
                {
                    extraW = borderX * 2;
                }
            }
            catch
            {
            }
        }

        if (extraH == 0)
        {
            try
            {
                int borderY = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
                if (borderY > 0 && borderY <= 32)
                {
                    extraH = borderY;
                }
            }
            catch
            {
            }
        }

        minWidthPx = (int)Math.Ceiling(MinWindowWidthDip * scale) + extraW;
        minHeightPx = (int)Math.Ceiling(MinWindowHeightDip * scale) + extraH;
    }

    private bool _isLockingWindowPos;
    private RECT _lockedWindowPosRect;
    private bool _hasMaximizedRectBeforeFullScreen;
    private RECT _maximizedRectBeforeFullScreen;
    private bool _hasSavedPlacementBeforeFullScreen;
    private WINDOWPLACEMENT _savedPlacementBeforeFullScreen;

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (uMsg == WM_NCLBUTTONDBLCLK && (ViewModel?.IsPresentationMode == true || ViewModel?.IsFullScreen == true))
        {
            // Never allow OS titlebar double-click to unmaximize/restore while in Presentation or FullScreen mode.
            return IntPtr.Zero;
        }

        if (uMsg == WM_WINDOWPOSCHANGING && _isLockingWindowPos && lParam != IntPtr.Zero)
        {
            int targetW = _lockedWindowPosRect.Right - _lockedWindowPosRect.Left;
            int targetH = _lockedWindowPosRect.Bottom - _lockedWindowPosRect.Top;
            if (targetW > 0 && targetH > 0)
            {
                unsafe
                {
                    WINDOWPOS* wp = (WINDOWPOS*)lParam;
                    wp->x = _lockedWindowPosRect.Left;
                    wp->y = _lockedWindowPosRect.Top;
                    wp->cx = targetW;
                    wp->cy = targetH;
                    wp->flags &= ~(SWP_NOMOVE | SWP_NOSIZE);
                }
            }
        }

        IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);

        if (uMsg == WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            if (ViewModel?.IsFullScreen != true && ViewModel?.IsPresentationMode != true)
            {
                ComputeMinWindowTrackSizePx(hWnd, 0.0, out int minW, out int minH);
                unsafe
                {
                    MINMAXINFO* mmi = (MINMAXINFO*)lParam;
                    if (mmi->ptMinTrackSize.X < minW)
                    {
                        mmi->ptMinTrackSize.X = minW;
                    }

                    if (mmi->ptMinTrackSize.Y < minH)
                    {
                        mmi->ptMinTrackSize.Y = minH;
                    }
                }
            }
        }
        else if (uMsg == WM_SIZE && _isWindowLoaded)
        {
            uint sizeType = (uint)(wParam.ToUInt64() & 0xFFFF);
            if (sizeType == SIZE_MINIMIZED)
            {
                EnterMinimizedEfficiencyMode();
            }
            else if (sizeType is SIZE_RESTORED or SIZE_MAXIMIZED)
            {
                ExitMinimizedEfficiencyMode();
            }
        }
        else if (uMsg == WM_ACTIVATE && _isWindowLoaded)
        {
            uint activateState = (uint)(wParam.ToUInt64() & 0xFFFF);
            OnWindowActivatedStateChanged(isDeactivated: activateState == WA_INACTIVE);
        }
        else if (_isWindowLoaded && uMsg is WM_MOUSEWHEEL or WM_MOUSEHWHEEL or WM_POINTERWHEEL or WM_POINTERHWHEEL
                      or WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_POINTERDOWN)
        {
            if (_isInEfficiencyMode || _isWindowDeactivated)
            {
                OnInactiveWindowUserInteraction();
            }
        }
        else if (uMsg == WM_DPICHANGED)
        {
            DispatcherQueue?.TryEnqueue(() => UpdateWindowMinimumSize());
        }

        return result;
    }

    private void UpdateWindowMinimumSize(double explicitScale = 0.0)
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                if (_hwnd == IntPtr.Zero)
                {
                    _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                }

                double scale = explicitScale > 0.0 ? explicitScale : (Content?.XamlRoot?.RasterizationScale ?? 0.0);
                ComputeMinWindowTrackSizePx(_hwnd, scale, out int minW, out int minH);
                presenter.PreferredMinimumWidth = minW;
                presenter.PreferredMinimumHeight = minH;
            }
        }
        catch
        {
        }
    }

    private void SetupSidebarClipping()
    {
        try
        {
            var frameVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidebarTabHost);
            frameVisual.Clip = frameVisual.Compositor.CreateInsetClip();

            var paneVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidebarPaneContainer);
            paneVisual.Clip = paneVisual.Compositor.CreateInsetClip();

            var gridVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidebarContentGrid);
            gridVisual.Clip = gridVisual.Compositor.CreateInsetClip();
        }
        catch
        {
            // Ignore in environments where composition is unavailable
        }

        SidebarTabHost.SizeChanged += (_, _) => UpdateSidebarClipGeometries();
        SidebarContentGrid.SizeChanged += (_, _) => UpdateSidebarClipGeometries();
        SidebarPaneContainer.SizeChanged += (_, _) => UpdateSidebarClipGeometries();
        UpdateSidebarClipGeometries();
    }

    private void UpdateSidebarClipGeometries()
    {
        double paneW = SidebarPaneContainer.ActualWidth > 0 ? SidebarPaneContainer.ActualWidth : SidebarPaneContainer.Width;
        double paneH = SidebarPaneContainer.ActualHeight;
        if (paneW > 0 && paneH > 0)
        {
            SidebarPaneContainer.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, paneW, paneH)
            };
        }

        double frameW = SidebarTabHost.ActualWidth;
        double frameH = SidebarTabHost.ActualHeight;
        if (frameW > 0 && frameH > 0)
        {
            SidebarTabHost.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, frameW, frameH)
            };
        }

        double gridW = SidebarContentGrid.ActualWidth;
        double gridH = SidebarContentGrid.ActualHeight;
        if (gridW > 0 && gridH > 0)
        {
            SidebarContentGrid.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, gridW, gridH)
            };
        }
    }

    private Windows.Foundation.Size _lastWindowSize;

    private double GetCurrentWindowWidthDip()
    {
        if (_lastWindowSize.Width > 0)
        {
            return _lastWindowSize.Width;
        }

        if (RootGrid?.ActualWidth > 0)
        {
            return RootGrid.ActualWidth;
        }

        return 1280.0;
    }

    private static double GetMaxAllowedSidebarWidth(double windowWidthDip)
    {
        if (windowWidthDip <= 0 || windowWidthDip >= SidebarMaxConstraintBreakpoint)
        {
            return MaxSidebarWidth;
        }

        return Math.Clamp(windowWidthDip - MinDocumentAreaWithSidebarDip, MinSidebarWidth, MaxSidebarWidth);
    }

    private double GetEffectiveSidebarWidth(double windowWidthDip)
    {
        double maxAllowed = GetMaxAllowedSidebarWidth(windowWidthDip);
        return Math.Clamp(_savedSidebarWidth, MinSidebarWidth, maxAllowed);
    }

    private void SetSidebarOpenFromWindowThreshold(bool open, bool animate)
    {
        _isNarrowWindowSidebarToggle = true;
        _suppressSidebarAnimation = !animate;
        ViewModel.SuppressSidebarSettingsPersistence = true;
        try
        {
            ViewModel.IsSidebarOpen = open;
        }
        finally
        {
            ViewModel.SuppressSidebarSettingsPersistence = false;
            _suppressSidebarAnimation = false;
            _isNarrowWindowSidebarToggle = false;
        }
    }

    private void ApplyEffectiveSidebarWidthForWindow(double windowWidthDip)
    {
        double targetEffective = GetEffectiveSidebarWidth(windowWidthDip);
        if (Math.Abs(targetEffective - _effectiveSidebarWidth) <= 0.5 &&
            Math.Abs(SidebarPaneContainer.Width - targetEffective) <= 0.5)
        {
            return;
        }

        _effectiveSidebarWidth = targetEffective;
        SidebarPaneContainer.Width = targetEffective;

        if (ViewModel.HasDocument && ViewModel.IsSidebarOpen && !_isSidebarOpenCloseAnimating)
        {
            MainContentBackdropTransform.TranslateX = targetEffective;
            MainContentClipTransform.TranslateX = targetEffective;
            SyncDocumentTabStripLayout(targetEffective, sidebarOpen: true);
            if (MainContentFrame.Content is DocumentView docView)
            {
                docView.SetSidebarStateImmediate(true, targetEffective);
            }
        }

        UpdateSidebarClipGeometries();
    }

    private void OnMainWindowSizeChanged(object sender, WindowSizeChangedEventArgs args)
    {
        if (_isWindowMinimized || args.Size.Width <= 0 || args.Size.Height <= 0)
        {
            return;
        }

        if (args.Size.Width == _lastWindowSize.Width && args.Size.Height == _lastWindowSize.Height)
        {
            return;
        }

        _lastWindowSize = args.Size;
        double widthDip = args.Size.Width;

        if (!ViewModel.IsFullScreen && !ViewModel.IsPresentationMode &&
            (widthDip < MinWindowWidthDip - 0.5 || args.Size.Height < MinWindowHeightDip - 0.5))
        {
            UpdateWindowMinimumSize();
            if (_hwnd != IntPtr.Zero)
            {
                ComputeMinWindowTrackSizePx(_hwnd, 0.0, out int minW, out int minH);
                int curW = Math.Max(AppWindow.Size.Width, minW);
                int curH = Math.Max(AppWindow.Size.Height, minH);
                if (curW != AppWindow.Size.Width || curH != AppWindow.Size.Height)
                {
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(curW, curH));
                }
            }
        }

        UpdateTitleBarInsets();
        UpdateTitleBarNonClientRegions();

        // 1. < 750 DIPs Compact Chrome (TitleBar & StatusBar text/buttons swallow animation)
        bool isCompact = widthDip < CompactBreakpoint;
        if (ViewModel.IsCompactChrome != isCompact)
        {
            ViewModel.IsCompactChrome = isCompact;
            if (_isFullScreenTransitionRunning)
            {
                ApplyTitleBarCompactStateImmediate(isCompact);
            }
            else
            {
                AnimateTitleBarCompactMode(isCompact);
            }
        }

        // 2. Sidebar availability: the toggle button stays available while the window is >= 718 DIPs
        //    (document area >= 500 DIPs + 218 DIPs sidebar). An open sidebar still auto-closes when the
        //    window shrinks across the 950 DIPs breakpoint, and auto-reopens when it grows back past it.
        //    [718..1200] DIPs also dynamically reduces the sidebar width (keeping document area >= 720 DIPs when possible).
        bool isSidebarAllowed = widthDip >= SidebarManualMinWindowDip;
        bool inAutoOpenZone = widthDip >= SidebarAutoCloseBreakpoint;
        bool crossedBelowAutoClose = _lastWindowInAutoOpenZone == true && !inAutoOpenZone;
        _lastWindowInAutoOpenZone = inAutoOpenZone;
        bool sidebarAllowedChanged = ViewModel.IsSidebarAllowed != isSidebarAllowed;
        if (sidebarAllowedChanged)
        {
            ViewModel.IsSidebarAllowed = isSidebarAllowed;
            if (ViewModel.HasDocument && !_isFullScreenTransitionRunning)
            {
                AnimateSidebarToggleButton(collapse: !isSidebarAllowed);
            }
            else
            {
                ApplySidebarToggleStateImmediate(collapse: !ViewModel.HasDocument || !isSidebarAllowed);
            }
        }

        if (!isSidebarAllowed)
        {
            if (ViewModel.IsSidebarOpen)
            {
                _wasSidebarClosedByNarrowWindow = true;
                SetSidebarOpenFromWindowThreshold(false, animate: !_isFullScreenTransitionRunning);
            }
        }
        else
        {
            ApplyEffectiveSidebarWidthForWindow(widthDip);

            if (crossedBelowAutoClose && ViewModel.IsSidebarOpen)
            {
                _wasSidebarClosedByNarrowWindow = true;
                SetSidebarOpenFromWindowThreshold(false, animate: !_isFullScreenTransitionRunning);
            }
            else if (inAutoOpenZone && _wasSidebarClosedByNarrowWindow && !ViewModel.IsSidebarOpen && !ViewModel.IsFullScreen && !ViewModel.IsPresentationMode)
            {
                _wasSidebarClosedByNarrowWindow = false;
                SetSidebarOpenFromWindowThreshold(true, animate: !_isFullScreenTransitionRunning);
            }
        }

        UpdateDocumentAreaNarrowState();
    }

    /// <summary>
    /// Recomputes whether the document area (window width minus the open sidebar) is narrower than 720 DIPs,
    /// which makes the bottom status bar use its compact (swallowed) layout.
    /// </summary>
    private void UpdateDocumentAreaNarrowState()
    {
        bool narrow = ViewModel.HasDocument &&
                      ViewModel.IsSidebarOpen &&
                      !ViewModel.IsFullScreen &&
                      !ViewModel.IsPresentationMode &&
                      (GetCurrentWindowWidthDip() - _effectiveSidebarWidth) < MinDocumentAreaWithSidebarDip - 0.5;
        if (ViewModel.IsDocumentAreaNarrow != narrow)
        {
            ViewModel.IsDocumentAreaNarrow = narrow;
        }
    }

    private void OnToggleMenuFlyoutItemLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject root)
        {
            AlignMenuFlyoutAcceleratorRight(root);
        }
    }

    private static void AlignMenuFlyoutAcceleratorRight(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock tb && tb.Name == "KeyboardAcceleratorTextBlock")
            {
                tb.TextAlignment = TextAlignment.Right;
                tb.HorizontalAlignment = HorizontalAlignment.Right;
                return;
            }

            AlignMenuFlyoutAcceleratorRight(child);
        }
    }

    private void OnSidebarToggleClick(object sender, RoutedEventArgs e)
    {
        // Manual user interaction clears automatic narrow memory
        _wasSidebarClosedByNarrowWindow = false;
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private static bool IsInsideContentDialog(DependencyObject? element)
    {
        DependencyObject? cur = element;
        while (cur is not null)
        {
            if (cur is ContentDialog)
            {
                return true;
            }

            cur = VisualTreeHelper.GetParent(cur);
        }

        return false;
    }

    private void OnRootGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (ViewModel.IsSettingsOpen)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                ViewModel.CloseSettings();
            }
            return;
        }

        object? focusedObj = Content?.XamlRoot is { } xr ? FocusManager.GetFocusedElement(xr) : null;
        if (!IsInsideContentDialog(focusedObj as DependencyObject))
        {
            bool isCtrl = IsKeyDown(Windows.System.VirtualKey.Control)
                || IsKeyDown(Windows.System.VirtualKey.LeftControl)
                || IsKeyDown(Windows.System.VirtualKey.RightControl);
            bool isShift = IsKeyDown(Windows.System.VirtualKey.Shift)
                || IsKeyDown(Windows.System.VirtualKey.LeftShift)
                || IsKeyDown(Windows.System.VirtualKey.RightShift);
            bool isAlt = IsKeyDown(Windows.System.VirtualKey.Menu)
                || IsKeyDown(Windows.System.VirtualKey.LeftMenu)
                || IsKeyDown(Windows.System.VirtualKey.RightMenu);

            if (isCtrl && !isAlt)
            {
                if (e.Key == Windows.System.VirtualKey.T)
                {
                    e.Handled = true;
                    if (isShift)
                    {
                        _ = ViewModel.ReopenClosedTabCommand.ExecuteAsync(null);
                    }
                    else
                    {
                        _ = ViewModel.OpenFileInNewTabCommand.ExecuteAsync(null);
                    }
                    return;
                }

                if ((e.Key == Windows.System.VirtualKey.W || e.Key == Windows.System.VirtualKey.F4) && !isShift)
                {
                    if (ViewModel.HasDocument)
                    {
                        e.Handled = true;
                        _ = ViewModel.CloseDocumentCommand.ExecuteAsync(null);
                    }
                    return;
                }

                if (ViewModel.Tabs.Count > 1)
                {
                    if (e.Key == Windows.System.VirtualKey.Tab)
                    {
                        e.Handled = true;
                        if (isShift)
                        {
                            ViewModel.SelectPreviousTab();
                        }
                        else
                        {
                            ViewModel.SelectNextTab();
                        }
                        return;
                    }

                    if (e.Key == Windows.System.VirtualKey.PageDown && !isShift)
                    {
                        e.Handled = true;
                        ViewModel.SelectNextTab();
                        return;
                    }

                    if (e.Key == Windows.System.VirtualKey.PageUp && !isShift)
                    {
                        e.Handled = true;
                        ViewModel.SelectPreviousTab();
                        return;
                    }

                    if (!isShift && e.Key is >= Windows.System.VirtualKey.Number1 and <= Windows.System.VirtualKey.Number8)
                    {
                        e.Handled = true;
                        ViewModel.SelectTabByIndex((int)e.Key - (int)Windows.System.VirtualKey.Number1);
                        return;
                    }

                    if (!isShift && e.Key == Windows.System.VirtualKey.Number9)
                    {
                        e.Handled = true;
                        ViewModel.SelectTabByIndex(ViewModel.Tabs.Count - 1);
                        return;
                    }
                }
            }
        }


        if (MainContentFrame.Content is DocumentView docView)
        {
            docView.HandleWindowPreviewKeyDown(e);
        }
        else
        {
            if (e.Key == Windows.System.VirtualKey.F11)
            {
                e.Handled = true;
                ViewModel.ToggleFullScreen();
                return;
            }

            if (e.Key == Windows.System.VirtualKey.Escape && ViewModel.IsHomeViewOpen && ViewModel.CanCloseHomeView)
            {
                e.Handled = true;
                ViewModel.CloseHomeView();
                return;
            }

            if (e.Key == Windows.System.VirtualKey.Escape && ViewModel.IsFullScreen)
            {
                e.Handled = true;
                ViewModel.ToggleFullScreen();
                return;
            }
        }
    }

    private void RegisterTitleBarAnimatedIconPointerHandlers()
    {
        HookAnimatedIconButton(SidebarToggleButton, SidebarToggleAnimatedIcon);
        HookAnimatedIconButton(SearchBtn, SearchAnimatedIcon);
        HookAnimatedIconButton(SettingsBackBtn, SettingsBackAnimatedIcon);
        HookAnimatedIconButton(SettingsBtn, SettingsAnimatedIcon);
        HookDocumentMenuButton();
    }

    private static void HookAnimatedIconButton(ButtonBase button, AnimatedIcon icon)
    {
        AnimatedIcon.SetState(icon, "Normal");

        button.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            AnimatedIcon.SetState(icon, "PointerOver");
        }), true);

        button.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            AnimatedIcon.SetState(icon, "Normal");
        }), true);

        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            AnimatedIcon.SetState(icon, "Pressed");
        }), true);

        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((sender, e) =>
        {
            if (sender is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                var pos = e.GetCurrentPoint(fe).Position;
                if (pos.X >= 0 && pos.Y >= 0 && pos.X <= fe.ActualWidth && pos.Y <= fe.ActualHeight)
                {
                    AnimatedIcon.SetState(icon, "PointerOver");
                    return;
                }
            }

            AnimatedIcon.SetState(icon, "Normal");
        }), true);

        button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            AnimatedIcon.SetState(icon, "Normal");
        }), true);

        button.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            AnimatedIcon.SetState(icon, "Normal");
        }), true);
    }

    private const double TitleBarUndoSlotWidthDip = 40.0;
    private Storyboard? _ellipsisWaveStoryboard;
    private Storyboard? _settingsTransitionStoryboard;
    private Storyboard? _homeTransitionStoryboard;
    private Storyboard? _sidebarStoryboard;
    private Storyboard? _sidebarToggleStoryboard;
    private Storyboard? _titleBarUndoStoryboard;
    private Storyboard? _titleBarRedoStoryboard;
    private Storyboard? _titleBarCompactStoryboard;
    private double _cachedAppTitleTextWidth = 56.0;
    private double _cachedOpenFileTextWidth = 88.0;
    private double _cachedSettingsTitleTextWidth = 56.0;
    private bool _isSidebarVisualOpen;

    private void ApplySidebarToggleStateImmediate(bool collapse)
    {
        if (SidebarToggleClipContainer is null || SidebarToggleButton is null || SidebarToggleTransform is null)
        {
            return;
        }

        _sidebarToggleStoryboard?.Stop();
        if (collapse)
        {
            SidebarToggleClipContainer.Width = 0.0;
            SidebarToggleClipContainer.Visibility = Visibility.Collapsed;
            SidebarToggleTransform.TranslateX = -SidebarToggleSlotWidthDip;
            SidebarToggleButton.Opacity = 0.0;
        }
        else
        {
            SidebarToggleClipContainer.Visibility = Visibility.Visible;
            SidebarToggleClipContainer.Width = SidebarToggleSlotWidthDip;
            SidebarToggleTransform.TranslateX = 0.0;
            SidebarToggleButton.Opacity = 1.0;
        }

        DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
    }

    private void AnimateSidebarToggleButton(bool collapse)
    {
        if (SidebarToggleClipContainer is null || SidebarToggleButton is null || SidebarToggleTransform is null)
        {
            return;
        }

        _sidebarToggleStoryboard?.Stop();
        SidebarToggleClipContainer.Visibility = Visibility.Visible;

        double startW = collapse
            ? (SidebarToggleClipContainer.ActualWidth > 0.5 ? SidebarToggleClipContainer.ActualWidth : SidebarToggleSlotWidthDip)
            : (double.IsNaN(SidebarToggleClipContainer.Width) ? 0.0 : SidebarToggleClipContainer.Width);
        double targetW = collapse ? 0.0 : SidebarToggleSlotWidthDip;

        double startX = collapse ? SidebarToggleTransform.TranslateX : -SidebarToggleSlotWidthDip;
        double targetX = collapse ? -SidebarToggleSlotWidthDip : 0.0;

        double startOpacity = collapse ? SidebarToggleButton.Opacity : 0.0;
        double targetOpacity = collapse ? 0.0 : 1.0;

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(250));

        var widthAnim = new DoubleAnimation
        {
            From = startW,
            To = targetW,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(widthAnim, SidebarToggleClipContainer);
        Storyboard.SetTargetProperty(widthAnim, "Width");
        sb.Children.Add(widthAnim);

        var translateAnim = new DoubleAnimation
        {
            From = startX,
            To = targetX,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(translateAnim, SidebarToggleTransform);
        Storyboard.SetTargetProperty(translateAnim, "TranslateX");
        sb.Children.Add(translateAnim);

        var opacityAnim = new DoubleAnimation
        {
            From = startOpacity,
            To = targetOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(opacityAnim, SidebarToggleButton);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        sb.Completed += (_, _) =>
        {
            ApplySidebarToggleStateImmediate(!ViewModel.HasDocument || !ViewModel.IsSidebarAllowed);
            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        };

        _sidebarToggleStoryboard = sb;
        sb.Begin();
    }

    private bool ShowTitleBarUndoRedoCluster => ViewModel.ShowDocumentChrome && (ViewModel.CanUndoAnnotation || ViewModel.CanRedoAnnotation);

    private void ApplyTitleBarUndoStateImmediate(bool show)
    {
        if (TitleBarUndoClipContainer is null || TitleBarUndoBtn is null || TitleBarUndoTransform is null)
        {
            return;
        }

        _titleBarUndoStoryboard?.Stop();
        if (show)
        {
            TitleBarUndoClipContainer.Visibility = Visibility.Visible;
            TitleBarUndoClipContainer.Width = TitleBarUndoSlotWidthDip;
            TitleBarUndoTransform.TranslateX = 0.0;
            TitleBarUndoTransform.ScaleX = 1.0;
            TitleBarUndoTransform.ScaleY = 1.0;
            TitleBarUndoBtn.Opacity = 1.0;
            TitleBarUndoBtn.IsHitTestVisible = true;
        }
        else
        {
            TitleBarUndoBtn.IsHitTestVisible = false;
            TitleBarUndoBtn.Opacity = 0.0;
            TitleBarUndoTransform.TranslateX = 8.0;
            TitleBarUndoTransform.ScaleX = 0.84;
            TitleBarUndoTransform.ScaleY = 0.84;
            TitleBarUndoClipContainer.Width = 0.0;
            TitleBarUndoClipContainer.Visibility = Visibility.Collapsed;
        }

        DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
    }

    private void AnimateTitleBarUndoButton(bool show)
    {
        if (TitleBarUndoClipContainer is null || TitleBarUndoBtn is null || TitleBarUndoTransform is null)
        {
            return;
        }

        if (!_isWindowLoaded)
        {
            ApplyTitleBarUndoStateImmediate(show);
            return;
        }

        if (!show && TitleBarUndoClipContainer.Visibility == Visibility.Collapsed)
        {
            ApplyTitleBarUndoStateImmediate(false);
            return;
        }

        _titleBarUndoStoryboard?.Stop();
        TitleBarUndoClipContainer.Visibility = Visibility.Visible;
        TitleBarUndoBtn.IsHitTestVisible = show;

        double startW = TitleBarUndoClipContainer.ActualWidth > 0.5
            ? TitleBarUndoClipContainer.ActualWidth
            : (double.IsNaN(TitleBarUndoClipContainer.Width) ? (show ? 0.0 : TitleBarUndoSlotWidthDip) : TitleBarUndoClipContainer.Width);
        double targetW = show ? TitleBarUndoSlotWidthDip : 0.0;

        double startX = show ? (startW < 1.0 ? 8.0 : TitleBarUndoTransform.TranslateX) : TitleBarUndoTransform.TranslateX;
        double targetX = show ? 0.0 : 8.0;

        double startScale = show ? (startW < 1.0 ? 0.84 : TitleBarUndoTransform.ScaleX) : TitleBarUndoTransform.ScaleX;
        double targetScale = show ? 1.0 : 0.84;

        double startOpacity = show ? (startW < 1.0 ? 0.0 : TitleBarUndoBtn.Opacity) : TitleBarUndoBtn.Opacity;
        double targetOpacity = show ? 1.0 : 0.0;

        var sb = new Storyboard();
        var layoutEase = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var fadeEase = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var layoutDuration = new Duration(TimeSpan.FromMilliseconds(show ? 240 : 200));
        var fadeDuration = new Duration(TimeSpan.FromMilliseconds(show ? 180 : 140));

        var widthAnim = new DoubleAnimation
        {
            From = startW,
            To = targetW,
            Duration = layoutDuration,
            EasingFunction = layoutEase,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(widthAnim, TitleBarUndoClipContainer);
        Storyboard.SetTargetProperty(widthAnim, "Width");
        sb.Children.Add(widthAnim);

        var translateAnim = new DoubleAnimation
        {
            From = startX,
            To = targetX,
            Duration = layoutDuration,
            EasingFunction = layoutEase
        };
        Storyboard.SetTarget(translateAnim, TitleBarUndoTransform);
        Storyboard.SetTargetProperty(translateAnim, "TranslateX");
        sb.Children.Add(translateAnim);

        var scaleXAnim = new DoubleAnimation
        {
            From = startScale,
            To = targetScale,
            Duration = fadeDuration,
            EasingFunction = fadeEase
        };
        Storyboard.SetTarget(scaleXAnim, TitleBarUndoTransform);
        Storyboard.SetTargetProperty(scaleXAnim, "ScaleX");
        sb.Children.Add(scaleXAnim);

        var scaleYAnim = new DoubleAnimation
        {
            From = startScale,
            To = targetScale,
            Duration = fadeDuration,
            EasingFunction = fadeEase
        };
        Storyboard.SetTarget(scaleYAnim, TitleBarUndoTransform);
        Storyboard.SetTargetProperty(scaleYAnim, "ScaleY");
        sb.Children.Add(scaleYAnim);

        var opacityAnim = new DoubleAnimation
        {
            From = startOpacity,
            To = targetOpacity,
            Duration = fadeDuration,
            EasingFunction = fadeEase
        };
        Storyboard.SetTarget(opacityAnim, TitleBarUndoBtn);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        sb.Completed += (_, _) =>
        {
            ApplyTitleBarUndoStateImmediate(ShowTitleBarUndoRedoCluster);
        };

        _titleBarUndoStoryboard = sb;
        sb.Begin();
    }

    private void ApplyTitleBarRedoStateImmediate(bool show)
    {
        if (TitleBarRedoClipContainer is null || TitleBarRedoBtn is null || TitleBarRedoTransform is null)
        {
            return;
        }

        _titleBarRedoStoryboard?.Stop();
        if (show)
        {
            TitleBarRedoClipContainer.Visibility = Visibility.Visible;
            TitleBarRedoClipContainer.Width = TitleBarUndoSlotWidthDip;
            TitleBarRedoTransform.TranslateX = 0.0;
            TitleBarRedoTransform.ScaleX = 1.0;
            TitleBarRedoTransform.ScaleY = 1.0;
            TitleBarRedoBtn.Opacity = 1.0;
            TitleBarRedoBtn.IsHitTestVisible = true;
        }
        else
        {
            TitleBarRedoBtn.IsHitTestVisible = false;
            TitleBarRedoBtn.Opacity = 0.0;
            TitleBarRedoTransform.TranslateX = 8.0;
            TitleBarRedoTransform.ScaleX = 0.84;
            TitleBarRedoTransform.ScaleY = 0.84;
            TitleBarRedoClipContainer.Width = 0.0;
            TitleBarRedoClipContainer.Visibility = Visibility.Collapsed;
        }

        DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
    }

    private void AnimateTitleBarRedoButton(bool show)
    {
        if (TitleBarRedoClipContainer is null || TitleBarRedoBtn is null || TitleBarRedoTransform is null)
        {
            return;
        }

        if (!_isWindowLoaded)
        {
            ApplyTitleBarRedoStateImmediate(show);
            return;
        }

        if (!show && TitleBarRedoClipContainer.Visibility == Visibility.Collapsed)
        {
            ApplyTitleBarRedoStateImmediate(false);
            return;
        }

        _titleBarRedoStoryboard?.Stop();
        TitleBarRedoClipContainer.Visibility = Visibility.Visible;
        TitleBarRedoBtn.IsHitTestVisible = show;

        double startW = TitleBarRedoClipContainer.ActualWidth > 0.5
            ? TitleBarRedoClipContainer.ActualWidth
            : (double.IsNaN(TitleBarRedoClipContainer.Width) ? (show ? 0.0 : TitleBarUndoSlotWidthDip) : TitleBarRedoClipContainer.Width);
        double targetW = show ? TitleBarUndoSlotWidthDip : 0.0;

        double startX = show ? (startW < 1.0 ? 8.0 : TitleBarRedoTransform.TranslateX) : TitleBarRedoTransform.TranslateX;
        double targetX = show ? 0.0 : 8.0;

        double startScale = show ? (startW < 1.0 ? 0.84 : TitleBarRedoTransform.ScaleX) : TitleBarRedoTransform.ScaleX;
        double targetScale = show ? 1.0 : 0.84;

        double startOpacity = show ? (startW < 1.0 ? 0.0 : TitleBarRedoBtn.Opacity) : TitleBarRedoBtn.Opacity;
        double targetOpacity = show ? 1.0 : 0.0;

        var sb = new Storyboard();
        var layoutEase = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var fadeEase = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var layoutDuration = new Duration(TimeSpan.FromMilliseconds(show ? 240 : 200));
        var fadeDuration = new Duration(TimeSpan.FromMilliseconds(show ? 180 : 140));

        var widthAnim = new DoubleAnimation
        {
            From = startW,
            To = targetW,
            Duration = layoutDuration,
            EasingFunction = layoutEase,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(widthAnim, TitleBarRedoClipContainer);
        Storyboard.SetTargetProperty(widthAnim, "Width");
        sb.Children.Add(widthAnim);

        var translateAnim = new DoubleAnimation
        {
            From = startX,
            To = targetX,
            Duration = layoutDuration,
            EasingFunction = layoutEase
        };
        Storyboard.SetTarget(translateAnim, TitleBarRedoTransform);
        Storyboard.SetTargetProperty(translateAnim, "TranslateX");
        sb.Children.Add(translateAnim);

        var scaleXAnim = new DoubleAnimation
        {
            From = startScale,
            To = targetScale,
            Duration = fadeDuration,
            EasingFunction = fadeEase
        };
        Storyboard.SetTarget(scaleXAnim, TitleBarRedoTransform);
        Storyboard.SetTargetProperty(scaleXAnim, "ScaleX");
        sb.Children.Add(scaleXAnim);

        var scaleYAnim = new DoubleAnimation
        {
            From = startScale,
            To = targetScale,
            Duration = fadeDuration,
            EasingFunction = fadeEase
        };
        Storyboard.SetTarget(scaleYAnim, TitleBarRedoTransform);
        Storyboard.SetTargetProperty(scaleYAnim, "ScaleY");
        sb.Children.Add(scaleYAnim);

        var opacityAnim = new DoubleAnimation
        {
            From = startOpacity,
            To = targetOpacity,
            Duration = fadeDuration,
            EasingFunction = fadeEase
        };
        Storyboard.SetTarget(opacityAnim, TitleBarRedoBtn);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        sb.Completed += (_, _) =>
        {
            ApplyTitleBarRedoStateImmediate(ShowTitleBarUndoRedoCluster);
        };

        _titleBarRedoStoryboard = sb;
        sb.Begin();
    }

    private void ApplyTitleBarCompactStateImmediate(bool compact)
    {
        _titleBarCompactStoryboard?.Stop();
        if (OpenFileGroupPanel is not null)
        {
            OpenFileGroupPanel.Margin = compact ? new Thickness(8, 0, 0, 0) : new Thickness(20, 0, 0, 0);
        }

        SetElementSwallowStateImmediate(AppTitleTextClipContainer, AppTitleTextBlock, AppTitleTextTransform, compact, ref _cachedAppTitleTextWidth, 56.0);
        SetElementSwallowStateImmediate(OpenFileTextClipContainer, OpenFileButtonTextBlock, OpenFileTextTransform, compact, ref _cachedOpenFileTextWidth, 88.0);
        SetElementSwallowStateImmediate(SettingsTitleTextClipContainer, SettingsTitleTextBlock, SettingsTitleTextTransform, compact, ref _cachedSettingsTitleTextWidth, 56.0);
        DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
    }

    private static void SetElementSwallowStateImmediate(
        FrameworkElement? clipContainer,
        FrameworkElement? innerElement,
        CompositeTransform? innerTransform,
        bool compact,
        ref double cachedWidth,
        double fallbackWidth)
    {
        if (clipContainer is null || innerElement is null || innerTransform is null)
        {
            return;
        }

        if (clipContainer.ActualWidth > 1.0)
        {
            cachedWidth = clipContainer.ActualWidth;
        }
        else if (innerElement.ActualWidth > 1.0)
        {
            cachedWidth = innerElement.ActualWidth;
        }

        if (compact)
        {
            double w = cachedWidth > 1.0 ? cachedWidth : fallbackWidth;
            clipContainer.Width = 0.0;
            clipContainer.Visibility = Visibility.Collapsed;
            innerTransform.TranslateX = -w;
            innerElement.Opacity = 0.0;
        }
        else
        {
            clipContainer.Visibility = Visibility.Visible;
            clipContainer.Width = double.NaN;
            innerTransform.TranslateX = 0.0;
            innerElement.Opacity = 1.0;
        }
    }

    private void AnimateTitleBarCompactMode(bool collapse)
    {
        _titleBarCompactStoryboard?.Stop();
        if (OpenFileGroupPanel is not null)
        {
            OpenFileGroupPanel.Margin = collapse ? new Thickness(8, 0, 0, 0) : new Thickness(20, 0, 0, 0);
        }

        var sb = new Storyboard();
        AddSwallowAnimations(sb, AppTitleTextClipContainer, AppTitleTextBlock, AppTitleTextTransform, collapse, ref _cachedAppTitleTextWidth, 56.0);
        AddSwallowAnimations(sb, OpenFileTextClipContainer, OpenFileButtonTextBlock, OpenFileTextTransform, collapse, ref _cachedOpenFileTextWidth, 88.0);
        AddSwallowAnimations(sb, SettingsTitleTextClipContainer, SettingsTitleTextBlock, SettingsTitleTextTransform, collapse, ref _cachedSettingsTitleTextWidth, 56.0);

        sb.Completed += (_, _) =>
        {
            ApplyTitleBarCompactStateImmediate(ViewModel.IsCompactChrome);
            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        };

        _titleBarCompactStoryboard = sb;
        sb.Begin();
    }

    private static void AddSwallowAnimations(
        Storyboard sb,
        FrameworkElement? clipContainer,
        FrameworkElement? innerElement,
        CompositeTransform? innerTransform,
        bool collapse,
        ref double cachedWidth,
        double fallbackWidth)
    {
        if (clipContainer is null || innerElement is null || innerTransform is null)
        {
            return;
        }

        if (collapse)
        {
            double startW = clipContainer.ActualWidth > 1.0
                ? clipContainer.ActualWidth
                : (innerElement.ActualWidth > 1.0 ? innerElement.ActualWidth : (cachedWidth > 1.0 ? cachedWidth : fallbackWidth));
            if (startW > 1.0)
            {
                cachedWidth = startW;
            }

            clipContainer.Visibility = Visibility.Visible;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = new Duration(TimeSpan.FromMilliseconds(185));

            var widthAnim = new DoubleAnimation
            {
                From = startW,
                To = 0.0,
                Duration = duration,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(widthAnim, clipContainer);
            Storyboard.SetTargetProperty(widthAnim, "Width");
            sb.Children.Add(widthAnim);

            var translateAnim = new DoubleAnimation
            {
                From = innerTransform.TranslateX,
                To = -startW,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(translateAnim, innerTransform);
            Storyboard.SetTargetProperty(translateAnim, "TranslateX");
            sb.Children.Add(translateAnim);

            var opacityAnim = new DoubleAnimation
            {
                From = innerElement.Opacity,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(140)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(opacityAnim, innerElement);
            Storyboard.SetTargetProperty(opacityAnim, "Opacity");
            sb.Children.Add(opacityAnim);
        }
        else
        {
            clipContainer.Visibility = Visibility.Visible;
            innerElement.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double targetW = innerElement.DesiredSize.Width > 1.0
                ? innerElement.DesiredSize.Width
                : (cachedWidth > 1.0 ? cachedWidth : fallbackWidth);
            cachedWidth = targetW;

            clipContainer.Width = 0.0;
            innerTransform.TranslateX = -targetW;
            innerElement.Opacity = 0.0;

            var ease = new ExponentialEase { Exponent = 4.0, EasingMode = EasingMode.EaseOut };
            var duration = new Duration(TimeSpan.FromMilliseconds(210));

            var widthAnim = new DoubleAnimation
            {
                From = 0.0,
                To = targetW,
                Duration = duration,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(widthAnim, clipContainer);
            Storyboard.SetTargetProperty(widthAnim, "Width");
            sb.Children.Add(widthAnim);

            var translateAnim = new DoubleAnimation
            {
                From = -targetW,
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(translateAnim, innerTransform);
            Storyboard.SetTargetProperty(translateAnim, "TranslateX");
            sb.Children.Add(translateAnim);

            var opacityAnim = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(175)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(opacityAnim, innerElement);
            Storyboard.SetTargetProperty(opacityAnim, "Opacity");
            sb.Children.Add(opacityAnim);
        }
    }

    private void UpdateDocumentMenuDotsOpacity()
    {
        if (DocumentMenuDotsPanel is not null && DocumentMenuBtn is not null)
        {
            DocumentMenuDotsPanel.Opacity = DocumentMenuBtn.IsEnabled ? 1.0 : 0.36;
        }
    }

    private void OnDocumentMenuBtnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateDocumentMenuDotsOpacity();
    }

    private void AnimateHomeTransition(bool opening)
    {
        _homeTransitionStoryboard?.Stop();

        if (ViewModel.IsSettingsOpen)
        {
            if (opening)
            {
                _ = HomeOverlayView.LoadRecentDocumentsAsync();
            }
            else
            {
                HomeOverlayView.ReleaseThumbnails();
            }

            HomeOverlayView.Visibility = Visibility.Collapsed;
            HomeOverlayView.Opacity = 0.0;
            HomeOverlayView.IsHitTestVisible = false;
            return;
        }

        var sb = new Storyboard();
        var outEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var inEase = new ExponentialEase { Exponent = 5.0, EasingMode = EasingMode.EaseOut };

        if (opening)
        {
            _ = HomeOverlayView.LoadRecentDocumentsAsync();
            HomeOverlayView.Visibility = Visibility.Visible;
            HomeOverlayView.IsHitTestVisible = true;
            MainSplitView.IsHitTestVisible = false;

            HomeOverlayView.Opacity = 0.0;
            HomeOverlayTransform.TranslateX = 0.0;
            HomeOverlayTransform.TranslateY = -24.0;

            var splitOut = new DoubleAnimation
            {
                From = MainSplitView.Opacity,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(110)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(splitOut, MainSplitView);
            Storyboard.SetTargetProperty(splitOut, "Opacity");
            sb.Children.Add(splitOut);

            var homeIn = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(homeIn, HomeOverlayView);
            Storyboard.SetTargetProperty(homeIn, "Opacity");
            sb.Children.Add(homeIn);

            var homeDrop = new DoubleAnimation
            {
                From = -24.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(280)),
                EasingFunction = inEase
            };
            Storyboard.SetTarget(homeDrop, HomeOverlayTransform);
            Storyboard.SetTargetProperty(homeDrop, "TranslateY");
            sb.Children.Add(homeDrop);

            sb.Completed += (_, _) =>
            {
                if (ViewModel.IsHomeViewOpen && !ViewModel.IsSettingsOpen)
                {
                    MainSplitView.Visibility = Visibility.Collapsed;
                    MainSplitView.Opacity = 0.0;
                    HomeOverlayView.Opacity = 1.0;
                    HomeOverlayTransform.TranslateY = 0.0;
                }
            };
        }
        else
        {
            MainSplitView.Visibility = Visibility.Visible;
            MainSplitView.IsHitTestVisible = true;
            HomeOverlayView.IsHitTestVisible = false;

            MainSplitView.Opacity = 0.0;
            MainSplitViewTransform.TranslateX = 0.0;
            MainSplitViewTransform.TranslateY = -20.0;

            var homeOut = new DoubleAnimation
            {
                From = HomeOverlayView.Opacity,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(130)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(homeOut, HomeOverlayView);
            Storyboard.SetTargetProperty(homeOut, "Opacity");
            sb.Children.Add(homeOut);

            var homeDrop = new DoubleAnimation
            {
                From = HomeOverlayTransform.TranslateY,
                To = 20.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(160)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(homeDrop, HomeOverlayTransform);
            Storyboard.SetTargetProperty(homeDrop, "TranslateY");
            sb.Children.Add(homeDrop);

            var splitIn = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(splitIn, MainSplitView);
            Storyboard.SetTargetProperty(splitIn, "Opacity");
            sb.Children.Add(splitIn);

            var splitDrop = new DoubleAnimation
            {
                From = -20.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                EasingFunction = inEase
            };
            Storyboard.SetTarget(splitDrop, MainSplitViewTransform);
            Storyboard.SetTargetProperty(splitDrop, "TranslateY");
            sb.Children.Add(splitDrop);

            sb.Completed += (_, _) =>
            {
                if (!ViewModel.IsHomeViewOpen)
                {
                    HomeOverlayView.Visibility = Visibility.Collapsed;
                    HomeOverlayView.Opacity = 0.0;
                    HomeOverlayTransform.TranslateY = 0.0;
                    HomeOverlayView.ReleaseThumbnails();
                    MainSplitView.Opacity = 1.0;
                    MainSplitViewTransform.TranslateY = 0.0;
                }
            };
        }

        _homeTransitionStoryboard = sb;
        sb.Begin();
    }

    private void AnimateSettingsTransition(bool opening)
    {
        _settingsTransitionStoryboard?.Stop();
        _homeTransitionStoryboard?.Stop();

        UIElement bgView = ViewModel.IsHomeViewOpen ? (UIElement)HomeOverlayView : MainSplitView;
        CompositeTransform bgTransform = ViewModel.IsHomeViewOpen ? HomeOverlayTransform : MainSplitViewTransform;

        if (opening)
        {
            if (SettingsContentFrame.Content is not SettingsView existingSettings)
            {
                existingSettings = new SettingsView(_session.SettingsViewModel);
                SettingsContentFrame.Content = existingSettings;
            }

            existingSettings.PrepareForDisplay();

            SettingsContentFrame.Visibility = Visibility.Visible;
            SettingsContentFrame.IsHitTestVisible = true;
            MainSplitView.IsHitTestVisible = false;
            HomeOverlayView.IsHitTestVisible = false;

            bgView.Opacity = 1.0;
            bgTransform.TranslateX = 0.0;
            bgTransform.TranslateY = 0.0;
            SettingsContentFrame.Opacity = 0.0;
            SettingsFrameTransform.TranslateX = 0.0;
            SettingsFrameTransform.TranslateY = -28.0;

            var sb = new Storyboard();
            var outEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var inEase = new ExponentialEase { Exponent = 5.0, EasingMode = EasingMode.EaseOut };

            var bgOpacityAnim = new DoubleAnimation
            {
                From = 1.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(110)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(bgOpacityAnim, bgView);
            Storyboard.SetTargetProperty(bgOpacityAnim, "Opacity");
            sb.Children.Add(bgOpacityAnim);

            var settingsOpacityAnim = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(settingsOpacityAnim, SettingsContentFrame);
            Storyboard.SetTargetProperty(settingsOpacityAnim, "Opacity");
            sb.Children.Add(settingsOpacityAnim);

            var settingsDropAnim = new DoubleAnimation
            {
                From = -28.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(280)),
                EasingFunction = inEase
            };
            Storyboard.SetTarget(settingsDropAnim, SettingsFrameTransform);
            Storyboard.SetTargetProperty(settingsDropAnim, "TranslateY");
            sb.Children.Add(settingsDropAnim);

            sb.Completed += (_, _) =>
            {
                if (ViewModel.IsSettingsOpen)
                {
                    bgView.Opacity = 0.0;
                    bgView.Visibility = Visibility.Collapsed;
                    bgTransform.TranslateX = 0.0;
                    bgTransform.TranslateY = 0.0;
                    SettingsContentFrame.Opacity = 1.0;
                    SettingsFrameTransform.TranslateX = 0.0;
                    SettingsFrameTransform.TranslateY = 0.0;
                }
            };

            _settingsTransitionStoryboard = sb;
            sb.Begin();
        }
        else
        {
            if (ViewModel.IsHomeViewOpen)
            {
                MainSplitView.Visibility = Visibility.Collapsed;
                MainSplitView.IsHitTestVisible = false;
                HomeOverlayView.Visibility = Visibility.Visible;
                HomeOverlayView.IsHitTestVisible = true;
            }
            else
            {
                HomeOverlayView.Visibility = Visibility.Collapsed;
                HomeOverlayView.IsHitTestVisible = false;
                MainSplitView.Visibility = Visibility.Visible;
                MainSplitView.IsHitTestVisible = true;

                if (MainContentFrame.Content is DocumentView docView)
                {
                    docView.OnReturnedFromSettings();
                }

                if (_activeSidebarPage is WinPDF.Views.Sidebar.ThumbnailsTabPage thumbPage && ViewModel.SidebarTab == SidebarTab.Thumbnails)
                {
                    thumbPage.RefreshAfterVisibilityRestored();
                }
            }

            SettingsContentFrame.IsHitTestVisible = false;
            SettingsContentFrame.Visibility = Visibility.Visible;
            SettingsContentFrame.Opacity = 1.0;
            SettingsFrameTransform.TranslateX = 0.0;
            SettingsFrameTransform.TranslateY = 0.0;
            bgView.Opacity = 0.0;
            bgTransform.TranslateX = 0.0;
            bgTransform.TranslateY = -20.0;

            var sb = new Storyboard();
            var outEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var inEase = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };

            var settingsOpacityAnim = new DoubleAnimation
            {
                From = 1.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(130)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(settingsOpacityAnim, SettingsContentFrame);
            Storyboard.SetTargetProperty(settingsOpacityAnim, "Opacity");
            sb.Children.Add(settingsOpacityAnim);

            var settingsTranslateAnim = new DoubleAnimation
            {
                From = 0.0,
                To = 20.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(160)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(settingsTranslateAnim, SettingsFrameTransform);
            Storyboard.SetTargetProperty(settingsTranslateAnim, "TranslateY");
            sb.Children.Add(settingsTranslateAnim);

            var bgOpacityAnim = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = outEase
            };
            Storyboard.SetTarget(bgOpacityAnim, bgView);
            Storyboard.SetTargetProperty(bgOpacityAnim, "Opacity");
            sb.Children.Add(bgOpacityAnim);

            var bgTranslateAnim = new DoubleAnimation
            {
                From = -20.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                EasingFunction = inEase
            };
            Storyboard.SetTarget(bgTranslateAnim, bgTransform);
            Storyboard.SetTargetProperty(bgTranslateAnim, "TranslateY");
            sb.Children.Add(bgTranslateAnim);

            sb.Completed += (_, _) =>
            {
                if (!ViewModel.IsSettingsOpen)
                {
                    SettingsContentFrame.Visibility = Visibility.Collapsed;
                    SettingsContentFrame.Opacity = 0.0;
                    SettingsFrameTransform.TranslateX = 0.0;
                    SettingsFrameTransform.TranslateY = 0.0;
                    bgView.Opacity = 1.0;
                    bgTransform.TranslateX = 0.0;
                    bgTransform.TranslateY = 0.0;
                }
            };

            _settingsTransitionStoryboard = sb;
            sb.Begin();
        }
    }

    private void HookDocumentMenuButton()
    {
        DocumentMenuBtn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            PlayEllipsisWaveAnimation();
        }), true);
    }

    private void PlayEllipsisWaveAnimation()
    {
        _ellipsisWaveStoryboard?.Stop();
        var sb = new Storyboard();

        TranslateTransform[] dots = [EllipsisDot1Transform, EllipsisDot2Transform, EllipsisDot3Transform];
        for (int i = 0; i < dots.Length; i++)
        {
            var keyFrames = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = TimeSpan.FromMilliseconds(i * 45)
            };
            keyFrames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0)),
                Value = 0.0
            });
            keyFrames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105)),
                Value = -2.5,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            keyFrames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(225)),
                Value = 0.0,
                EasingFunction = new BounceEase { Bounces = 1, Bounciness = 3, EasingMode = EasingMode.EaseOut }
            });

            Storyboard.SetTarget(keyFrames, dots[i]);
            Storyboard.SetTargetProperty(keyFrames, "Y");
            sb.Children.Add(keyFrames);
        }

        _ellipsisWaveStoryboard = sb;
        sb.Begin();
    }

    private static void AddDoubleAnimation(Storyboard sb, DependencyObject target, string property, double toValue, double durationMs)
    {
        var anim = new DoubleAnimation
        {
            To = toValue,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, property);
        sb.Children.Add(anim);
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        _closingCapturedWindowBounds = CaptureCurrentWindowBounds();

        if (_isClosingConfirmed || !ViewModel.HasAnyUnsavedChanges)
        {
            return;
        }

        args.Cancel = true;
        if (_isPromptingUnsavedClose)
        {
            return;
        }

        _isPromptingUnsavedClose = true;
        try
        {
            bool canClose = await ViewModel.ConfirmAllUnsavedTabsAsync();
            if (canClose)
            {
                _closingCapturedWindowBounds = CaptureCurrentWindowBounds() ?? _closingCapturedWindowBounds;
                _isClosingConfirmed = true;
                Close();
            }
        }
        finally
        {
            _isPromptingUnsavedClose = false;
        }
    }

    private void OnMainWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_isWindowClosed && args.WindowActivationState != WindowActivationState.Deactivated)
        {
            App.CurrentApp.WindowManager.SetActiveSession(_session);
        }
    }

    private void OnUiSettingsColorValuesChanged(Windows.UI.ViewManagement.UISettings sender, object args)
    {
        if (_isWindowClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isWindowClosed)
            {
                UpdateTitleBarTheme();
            }
        });
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        _isWindowClosed = true;
        CancelInactiveEfficiencyTimer();

        ViewModel.SettingsService.Update(s =>
        {
            s.SidebarWidth = _savedSidebarWidth;
            if (ViewModel.CurrentDocument is { } doc && !string.IsNullOrWhiteSpace(doc.FilePath))
            {
                s.LastOpenedFilePath = doc.FilePath;
                s.LastOpenedPageIndex = doc.CurrentPageIndex;

                int? pageToSave = s.RememberDocumentPage ? doc.CurrentPageIndex : null;
                bool saveView = s.SaveDocumentViewSettings;
                double? zoomToSave = saveView ? doc.ZoomFactor : null;
                ViewMode? viewModeToSave = saveView ? ViewModel.ViewMode : null;
                Models.DocumentWindowBounds? closingBounds = s.RememberDocumentWindowBounds
                    ? _closingCapturedWindowBounds
                    : null;

                if (pageToSave.HasValue || saveView || closingBounds.HasValue)
                {
                    if (!s.DocumentStates.TryGetValue(doc.FilePath, out var docState) || docState is null)
                    {
                        docState = new Models.SavedDocumentState();
                        s.DocumentStates[doc.FilePath] = docState;
                    }

                    if (pageToSave.HasValue)
                    {
                        docState.PageIndex = pageToSave.Value;
                    }

                    if (saveView)
                    {
                        docState.HasCustomViewSettings = true;
                        if (zoomToSave.HasValue && double.IsFinite(zoomToSave.Value))
                        {
                            docState.ZoomFactor = zoomToSave.Value;
                        }

                        if (viewModeToSave.HasValue)
                        {
                            docState.ViewMode = viewModeToSave.Value;
                        }
                    }

                    if (closingBounds is { } cb)
                    {
                        docState.WindowWidthDip = cb.WidthDip;
                        docState.WindowHeightDip = cb.HeightDip;
                        docState.IsWindowMaximized = cb.IsMaximized;
                    }

                    docState.LastOpenedUtc = DateTime.UtcNow;
                }
            }
            else
            {
                s.LastOpenedFilePath = null;
                s.LastOpenedPageIndex = 0;
            }

            foreach (DocumentTabItem tab in ViewModel.Tabs)
            {
                if (tab.Document is not { } tabDoc ||
                    ReferenceEquals(tabDoc, ViewModel.CurrentDocument) ||
                    string.IsNullOrWhiteSpace(tabDoc.FilePath))
                {
                    continue;
                }

                int? tabPage = s.RememberDocumentPage ? tabDoc.CurrentPageIndex : null;
                bool saveTabView = s.SaveDocumentViewSettings;
                if (!tabPage.HasValue && !saveTabView)
                {
                    continue;
                }

                if (!s.DocumentStates.TryGetValue(tabDoc.FilePath, out var tabState) || tabState is null)
                {
                    tabState = new Models.SavedDocumentState();
                    s.DocumentStates[tabDoc.FilePath] = tabState;
                }

                if (tabPage.HasValue)
                {
                    tabState.PageIndex = tabPage.Value;
                }

                if (saveTabView)
                {
                    tabState.HasCustomViewSettings = true;
                    if (double.IsFinite(tabDoc.ZoomFactor))
                    {
                        tabState.ZoomFactor = tabDoc.ZoomFactor;
                    }

                    tabState.ViewMode = tabDoc.IsContinuous ? ViewMode.Continuous : ViewMode.Paged;
                }

                tabState.LastOpenedUtc = DateTime.UtcNow;
            }

            Services.SettingsService.PruneDocumentStates(s.DocumentStates);

            List<Models.SavedOpenTab> openTabs = [];
            int activeTabIndex = 0;
            foreach (DocumentTabItem tab in ViewModel.Tabs)
            {
                if (string.IsNullOrWhiteSpace(tab.FilePath))
                {
                    continue;
                }

                if (ReferenceEquals(tab, ViewModel.SelectedTab))
                {
                    activeTabIndex = openTabs.Count;
                }

                openTabs.Add(new Models.SavedOpenTab
                {
                    FilePath = tab.FilePath,
                    PageIndex = Math.Max(0, tab.Document?.CurrentPageIndex ?? tab.HibernatedState?.CurrentPageIndex ?? 0)
                });
            }

            s.LastOpenedTabs = openTabs;
            s.LastOpenedTabIndex = activeTabIndex;
        });

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.DocumentWindowBoundsRestoreRequested -= ApplyDocumentWindowBounds;
        ViewModel.CaptureWindowBounds = null;
        ViewModel.FullScreenTransitionRunner = null;
        SizeChanged -= OnMainWindowSizeChanged;
        Activated -= OnMainWindowActivated;
        Closed -= OnMainWindowClosed;
        _uiSettings.ColorValuesChanged -= OnUiSettingsColorValuesChanged;

        try
        {
            AppWindow.Changed -= OnAppWindowChanged;
            AppWindow.Closing -= OnAppWindowClosing;
        }
        catch
        {
        }

        if (Content is FrameworkElement root && root.XamlRoot is { } xamlRoot)
        {
            xamlRoot.Changed -= OnRootXamlRootChanged;
        }

        _sidebarStoryboard?.Stop();
        _sidebarToggleStoryboard?.Stop();
        _titleBarCompactStoryboard?.Stop();
        _settingsTransitionStoryboard?.Stop();
        _homeTransitionStoryboard?.Stop();
        _ellipsisWaveStoryboard?.Stop();

        HomeOverlayView?.ReleaseThumbnails();
        if (MainContentFrame.Content is DocumentView docView)
        {
            docView.PrepareForWindowClose();
        }

        MainContentFrame.Content = null;
        SettingsContentFrame.Content = null;
        SidebarTabHost.Children.Clear();
        _activeSidebarPage = null;

        if (_hwnd != IntPtr.Zero && _subclassPtr != IntPtr.Zero)
        {
            try { _ = RemoveWindowSubclass(_hwnd, _subclassPtr, WindowSubclassId); } catch { }
            _subclassPtr = IntPtr.Zero;
        }

        ViewModel.DisposeAllTabs();
        App.CurrentApp.WindowManager.UnregisterSession(_session);
        App.CurrentApp.NotifyWindowClosed(this);
        SyncProcessBackgroundMode();
    }

    private void ApplyRequestedThemeFromViewModel(bool isStartup = false)
    {
        ElementTheme desiredTheme = ViewModel.CurrentTheme switch
        {
            AppThemePreference.Light => ElementTheme.Light,
            AppThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        if (isStartup && desiredTheme != ElementTheme.Default && RootGrid.ActualTheme == desiredTheme)
        {
            return;
        }

        if (RootGrid.RequestedTheme != desiredTheme)
        {
            RootGrid.RequestedTheme = desiredTheme;
        }
    }

    private void OnSidebarSplitterDragDelta(object sender, DragDeltaEventArgs e)
    {
        double maxAllowed = GetMaxAllowedSidebarWidth(GetCurrentWindowWidthDip());
        double currentWidth = SidebarPaneContainer.Width > 0 ? SidebarPaneContainer.Width : _effectiveSidebarWidth;
        double newWidth = Math.Clamp(currentWidth + e.HorizontalChange, MinSidebarWidth, maxAllowed);
        _savedSidebarWidth = newWidth;
        _effectiveSidebarWidth = newWidth;
        SidebarPaneContainer.Width = newWidth;
        ViewModel.SettingsService.Settings.SidebarWidth = newWidth;

        if (ViewModel.HasDocument && ViewModel.IsSidebarOpen)
        {
            MainContentBackdropTransform.TranslateX = newWidth;
            MainContentClipTransform.TranslateX = newWidth;
            SyncDocumentTabStripLayout(newWidth, sidebarOpen: true);
            if (MainContentFrame.Content is DocumentView docView)
            {
                docView.SetSidebarStateImmediate(true, newWidth);
            }
        }

        UpdateSidebarClipGeometries();
    }

    private void OnMainContentContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            MainContentClipGeometry.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width + 600, e.NewSize.Height + 100);
        }
    }

    private void UpdateSidebarLayout(bool animate = false)
    {
        bool shouldOpenPane = ViewModel.HasDocument && ViewModel.IsSidebarOpen && ViewModel.IsSidebarAllowed;
        double targetEffectiveWidth = GetEffectiveSidebarWidth(GetCurrentWindowWidthDip());
        _effectiveSidebarWidth = targetEffectiveWidth;

        double paneWidth = shouldOpenPane
            ? targetEffectiveWidth
            : (SidebarPaneContainer.ActualWidth > 0 ? SidebarPaneContainer.ActualWidth : targetEffectiveWidth);
        SidebarPaneContainer.Width = paneWidth;

        if (!ViewModel.HasDocument)
        {
            MainContentBackdropBorder.CornerRadius = new CornerRadius(0);
            MainContentBackdropBorder.BorderThickness = new Thickness(0);
        }
        else if (shouldOpenPane)
        {
            MainContentBackdropBorder.CornerRadius = new CornerRadius(8, 0, 0, 0);
            MainContentBackdropBorder.BorderThickness = new Thickness(1, 1, 0, 0);
        }

        if (!animate || !ViewModel.HasDocument || ViewModel.IsSettingsOpen || ViewModel.IsPresentationMode || _isFullScreenTransitionRunning)
        {
            _sidebarStoryboard?.Stop();
            _isSidebarOpenCloseAnimating = false;
            _isSidebarVisualOpen = shouldOpenPane;
            SidebarPaneContainer.Visibility = shouldOpenPane ? Visibility.Visible : Visibility.Collapsed;
            SidebarPaneContainer.Opacity = shouldOpenPane ? 1.0 : 0.0;
            SidebarPaneTransform.TranslateX = shouldOpenPane ? 0.0 : -paneWidth;
            MainContentBackdropTransform.TranslateX = shouldOpenPane ? paneWidth : 0.0;
            MainContentClipTransform.TranslateX = shouldOpenPane ? paneWidth : 0.0;
            SyncDocumentTabStripLayout(shouldOpenPane ? paneWidth : 0.0, shouldOpenPane && ViewModel.HasDocument);

            if (!shouldOpenPane && ViewModel.HasDocument)
            {
                MainContentBackdropBorder.CornerRadius = new CornerRadius(0);
                MainContentBackdropBorder.BorderThickness = new Thickness(0, 1, 0, 0);
            }

            if (MainContentFrame.Content is DocumentView docViewImmediate)
            {
                docViewImmediate.SetSidebarStateImmediate(shouldOpenPane, paneWidth);
            }

            if (shouldOpenPane && _activeSidebarPage is WinPDF.Views.Sidebar.ThumbnailsTabPage thumbPage && ViewModel.SidebarTab == SidebarTab.Thumbnails)
            {
                DispatcherQueue.TryEnqueue(thumbPage.RefreshAfterVisibilityRestored);
            }

            return;
        }

        if (_isSidebarVisualOpen == shouldOpenPane)
        {
            return;
        }

        _isSidebarVisualOpen = shouldOpenPane;
        _sidebarStoryboard?.Stop();
        _isSidebarOpenCloseAnimating = true;

        if (MainContentFrame.Content is DocumentView docView)
        {
            docView.AnimateSidebarTransition(shouldOpenPane, paneWidth);
        }

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(250));

        if (shouldOpenPane)
        {
            if (SidebarPaneContainer.Visibility == Visibility.Collapsed)
            {
                SidebarPaneTransform.TranslateX = -paneWidth;
                SidebarPaneContainer.Opacity = 0.0;
                SidebarPaneContainer.Visibility = Visibility.Visible;
            }

            var paneTranslate = new DoubleAnimation
            {
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(paneTranslate, SidebarPaneTransform);
            Storyboard.SetTargetProperty(paneTranslate, "TranslateX");
            sb.Children.Add(paneTranslate);

            var paneOpacity = new DoubleAnimation
            {
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(paneOpacity, SidebarPaneContainer);
            Storyboard.SetTargetProperty(paneOpacity, "Opacity");
            sb.Children.Add(paneOpacity);

            var backdropTranslate = new DoubleAnimation
            {
                To = paneWidth,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(backdropTranslate, MainContentBackdropTransform);
            Storyboard.SetTargetProperty(backdropTranslate, "TranslateX");
            sb.Children.Add(backdropTranslate);

            var clipTranslate = new DoubleAnimation
            {
                To = paneWidth,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(clipTranslate, MainContentClipTransform);
            Storyboard.SetTargetProperty(clipTranslate, "TranslateX");
            sb.Children.Add(clipTranslate);

            DocumentTabStripContainer.Margin = new Thickness(paneWidth, 0, 0, 0);
            DocumentTabStripContainer.CornerRadius = new CornerRadius(8, 0, 0, 0);
            DocumentTabStripContainer.BorderThickness = new Thickness(1, 1, 0, 1);
            DocumentTabStripContainer.Padding = new Thickness(8, 1, 4, 0);
            DocumentTabStripTransform.TranslateX = -paneWidth;
            var tabStripTranslate = new DoubleAnimation
            {
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(tabStripTranslate, DocumentTabStripTransform);
            Storyboard.SetTargetProperty(tabStripTranslate, "TranslateX");
            sb.Children.Add(tabStripTranslate);

            if (_activeSidebarPage is WinPDF.Views.Sidebar.ThumbnailsTabPage thumbPage && ViewModel.SidebarTab == SidebarTab.Thumbnails)
            {
                DispatcherQueue.TryEnqueue(thumbPage.RefreshAfterVisibilityRestored);
            }

            sb.Completed += (_, _) =>
            {
                _isSidebarOpenCloseAnimating = false;
                if (ViewModel.IsSidebarOpen && ViewModel.HasDocument && ViewModel.IsSidebarAllowed)
                {
                    double latestWidth = GetEffectiveSidebarWidth(GetCurrentWindowWidthDip());
                    _effectiveSidebarWidth = latestWidth;
                    SidebarPaneContainer.Width = latestWidth;
                    SidebarPaneTransform.TranslateX = 0.0;
                    SidebarPaneContainer.Opacity = 1.0;
                    MainContentBackdropTransform.TranslateX = latestWidth;
                    MainContentClipTransform.TranslateX = latestWidth;
                    SyncDocumentTabStripLayout(latestWidth, sidebarOpen: true);
                    if (MainContentFrame.Content is DocumentView dv)
                    {
                        dv.SetSidebarStateImmediate(true, latestWidth);
                    }
                    if (_activeSidebarPage is WinPDF.Views.Sidebar.ThumbnailsTabPage tp && ViewModel.SidebarTab == SidebarTab.Thumbnails)
                    {
                        DispatcherQueue.TryEnqueue(tp.RefreshAfterVisibilityRestored);
                    }
                }
            };
        }
        else
        {
            if (ViewModel.HasDocument)
            {
                MainContentBackdropBorder.CornerRadius = new CornerRadius(8, 0, 0, 0);
                MainContentBackdropBorder.BorderThickness = new Thickness(1, 1, 0, 0);
            }

            var paneTranslate = new DoubleAnimation
            {
                To = -paneWidth,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(paneTranslate, SidebarPaneTransform);
            Storyboard.SetTargetProperty(paneTranslate, "TranslateX");
            sb.Children.Add(paneTranslate);

            var paneOpacity = new DoubleAnimation
            {
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(170)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(paneOpacity, SidebarPaneContainer);
            Storyboard.SetTargetProperty(paneOpacity, "Opacity");
            sb.Children.Add(paneOpacity);

            var backdropTranslate = new DoubleAnimation
            {
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(backdropTranslate, MainContentBackdropTransform);
            Storyboard.SetTargetProperty(backdropTranslate, "TranslateX");
            sb.Children.Add(backdropTranslate);

            var clipTranslate = new DoubleAnimation
            {
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(clipTranslate, MainContentClipTransform);
            Storyboard.SetTargetProperty(clipTranslate, "TranslateX");
            sb.Children.Add(clipTranslate);

            DocumentTabStripContainer.Margin = new Thickness(0);
            DocumentTabStripContainer.CornerRadius = new CornerRadius(8, 0, 0, 0);
            DocumentTabStripContainer.BorderThickness = new Thickness(0, 1, 0, 1);
            DocumentTabStripContainer.Padding = new Thickness(8, 1, 4, 0);
            DocumentTabStripTransform.TranslateX = paneWidth;
            var tabStripCloseTranslate = new DoubleAnimation
            {
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(tabStripCloseTranslate, DocumentTabStripTransform);
            Storyboard.SetTargetProperty(tabStripCloseTranslate, "TranslateX");
            sb.Children.Add(tabStripCloseTranslate);

            sb.Completed += (_, _) =>
            {
                _isSidebarOpenCloseAnimating = false;
                if (!ViewModel.IsSidebarOpen || !ViewModel.HasDocument || !ViewModel.IsSidebarAllowed)
                {
                    SidebarPaneContainer.Visibility = Visibility.Collapsed;
                    SidebarPaneContainer.Opacity = 0.0;
                    SidebarPaneTransform.TranslateX = -paneWidth;
                    MainContentBackdropTransform.TranslateX = 0.0;
                    MainContentClipTransform.TranslateX = 0.0;
                    SyncDocumentTabStripLayout(0.0, sidebarOpen: false);
                    MainContentBackdropBorder.CornerRadius = new CornerRadius(0);
                    MainContentBackdropBorder.BorderThickness = ViewModel.HasDocument ? new Thickness(0, 1, 0, 0) : new Thickness(0);
                }
            };
        }

        _sidebarStoryboard = sb;
        sb.Begin();
    }

    private void SyncDocumentTabStripLayout(double leftOffsetDip, bool sidebarOpen)
    {
        if (DocumentTabStripContainer is null || DocumentTabStripTransform is null)
        {
            return;
        }

        DocumentTabStripContainer.Margin = new Thickness(leftOffsetDip, 0, 0, 0);
        DocumentTabStripTransform.TranslateX = 0.0;
        DocumentTabStripContainer.CornerRadius = sidebarOpen ? new CornerRadius(8, 0, 0, 0) : new CornerRadius(0);
        DocumentTabStripContainer.BorderThickness = sidebarOpen ? new Thickness(1, 1, 0, 1) : new Thickness(0, 1, 0, 1);
        DocumentTabStripContainer.Padding = new Thickness(8, 1, 4, 0);
    }

    private void UpdateMainContainerStyle()
    {
        MainContentBackdropBorder.Visibility = ViewModel.HasDocument ? Visibility.Visible : Visibility.Collapsed;
        if (ViewModel.HasDocument)
        {
            bool sidebarOpen = (ViewModel.IsSidebarOpen && ViewModel.IsSidebarAllowed) || _isSidebarOpenCloseAnimating;
            MainContentBackdropBorder.BorderThickness = sidebarOpen ? new Thickness(1, 1, 0, 0) : new Thickness(0, 1, 0, 0);
            MainContentBackdropBorder.CornerRadius = sidebarOpen ? new CornerRadius(8, 0, 0, 0) : new CornerRadius(0);
            if (DocumentTabStripContainer is not null)
            {
                DocumentTabStripContainer.CornerRadius = sidebarOpen ? new CornerRadius(8, 0, 0, 0) : new CornerRadius(0);
                DocumentTabStripContainer.BorderThickness = sidebarOpen ? new Thickness(1, 1, 0, 1) : new Thickness(0, 1, 0, 1);
                DocumentTabStripContainer.Padding = new Thickness(8, 1, 4, 0);
            }
        }
        else
        {
            MainContentBackdropBorder.BorderThickness = new Thickness(0);
            MainContentBackdropBorder.CornerRadius = new CornerRadius(0);
            if (DocumentTabStripContainer is not null)
            {
                DocumentTabStripContainer.CornerRadius = new CornerRadius(0);
                DocumentTabStripContainer.BorderThickness = new Thickness(0, 1, 0, 1);
                DocumentTabStripContainer.Padding = new Thickness(8, 1, 4, 0);
            }
        }
    }

    private double _lastRightInsetDip = -1;

    private void UpdateTitleBarInsets()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        if (ViewModel.IsFullScreen)
        {
            if (Math.Abs(_lastRightInsetDip - 12.0) > 0.5)
            {
                _lastRightInsetDip = 12.0;
                AppTitleBar.Padding = new Thickness(12, 0, 12, 0);
            }
            return;
        }

        if (AppWindow.TitleBar.RightInset > 0)
        {
            double scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
            double rightInsetDip = AppWindow.TitleBar.RightInset / scale;
            if (Math.Abs(_lastRightInsetDip - rightInsetDip) > 0.5)
            {
                _lastRightInsetDip = rightInsetDip;
                AppTitleBar.Padding = new Thickness(12, 0, Math.Max(140, rightInsetDip), 0);
            }
        }
        else
        {
            if (_lastRightInsetDip < 140)
            {
                _lastRightInsetDip = 140;
                AppTitleBar.Padding = new Thickness(12, 0, 140, 0);
            }
        }
    }



    private void OnRootXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateTitleBarInsets();
        UpdateTitleBarNonClientRegions();
    }

    private void UpdateTitleBarNonClientRegions()
    {
        if (_isWindowClosed || !AppWindowTitleBar.IsCustomizationSupported() || AppTitleBar is null || Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        try
        {
            var nonClientInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            if (!ExtendsContentIntoTitleBar || ViewModel.IsFullScreen || ViewModel.IsPresentationMode || AppTitleBar.Visibility != Visibility.Visible)
            {
                nonClientInput.ClearRegionRects(NonClientRegionKind.Caption);
                if (ViewModel.IsPresentationMode)
                {
                    // Ensure the entire top exit strip routes clicks directly to XAML ExitPresentationTopZone
                    // instead of being swallowed by Windows as HTCAPTION.
                    double presScale = xamlRoot.RasterizationScale > 0.01 ? xamlRoot.RasterizationScale : 1.0;
                    int stripW = Math.Max(1, AppWindow.Size.Width);
                    int stripH = Math.Max(1, (int)Math.Ceiling(48.0 * presScale));
                    nonClientInput.SetRegionRects(NonClientRegionKind.Passthrough, [new RectInt32(0, 0, stripW, stripH)]);
                }
                else
                {
                    nonClientInput.ClearRegionRects(NonClientRegionKind.Passthrough);
                }

                return;
            }

            double scale = xamlRoot.RasterizationScale > 0.01 ? xamlRoot.RasterizationScale : 1.0;
            var rects = new List<RectInt32>(8);

            void TryAddPassthrough(FrameworkElement? element)
            {
                if (element is null ||
                    element.ActualWidth < 1.0 ||
                    element.ActualHeight < 1.0 ||
                    !IsElementTreeVisible(element, AppTitleBar))
                {
                    return;
                }

                GeneralTransform transform = element.TransformToVisual(null);
                Rect bounds = transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                if (bounds.Width < 1.0 || bounds.Height < 1.0)
                {
                    return;
                }

                int x = (int)Math.Floor(bounds.X * scale);
                int y = (int)Math.Floor(bounds.Y * scale);
                int w = (int)Math.Ceiling((bounds.X + bounds.Width) * scale) - x;
                int h = (int)Math.Ceiling((bounds.Y + bounds.Height) * scale) - y;
                if (w > 0 && h > 0)
                {
                    rects.Add(new RectInt32(x, y, w, h));
                }
            }

            if (SidebarToggleClipContainer is not null &&
                SidebarToggleClipContainer.Visibility == Visibility.Visible &&
                SidebarToggleClipContainer.ActualWidth >= 4.0)
            {
                TryAddPassthrough(SidebarToggleButton);
            }

            TryAddPassthrough(OpenFileBtn);
            TryAddPassthrough(SearchBtn);
            TryAddPassthrough(SettingsBackBtn);
            if (TitleBarUndoClipContainer is not null &&
                TitleBarUndoClipContainer.Visibility == Visibility.Visible &&
                TitleBarUndoClipContainer.ActualWidth >= 4.0)
            {
                TryAddPassthrough(TitleBarUndoBtn);
            }

            if (TitleBarRedoClipContainer is not null &&
                TitleBarRedoClipContainer.Visibility == Visibility.Visible &&
                TitleBarRedoClipContainer.ActualWidth >= 4.0)
            {
                TryAddPassthrough(TitleBarRedoBtn);
            }

            TryAddPassthrough(AnnotationToolsToggleBtn);
            TryAddPassthrough(InsertMenuBtn);
            TryAddPassthrough(DocumentMenuBtn);
            TryAddPassthrough(SettingsBtn);
            TryAddPassthrough(ExitFullScreenBtn);

            if (rects.Count > 0)
            {
                nonClientInput.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
            }
            else
            {
                nonClientInput.ClearRegionRects(NonClientRegionKind.Passthrough);
            }
        }
        catch
        {
            // Fallback gracefully on environments where custom non-client regions are unavailable
        }
    }

    private static bool IsElementTreeVisible(FrameworkElement element, DependencyObject stopAt)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is FrameworkElement fe && fe.Visibility != Visibility.Visible)
            {
                return false;
            }

            if (ReferenceEquals(current, stopAt))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.CurrentDocument))
        {
            var docName = ViewModel.CurrentDocument?.FileName;
            Title = string.IsNullOrEmpty(docName) ? "WinPDF" : $"{docName} — WinPDF";

            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsFullScreen))
        {
            UpdateFullScreenState(ViewModel.IsFullScreen);
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsPresentationMode))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateTitleBarInsets();
                UpdateTitleBarNonClientRegions();
            });
        }
        else if (e.PropertyName == nameof(ShellViewModel.CurrentTheme))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ApplyRequestedThemeFromViewModel(isStartup: false);
                UpdateTitleBarTheme();
            });
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsSidebarOpen))
        {
            if (!_isNarrowWindowSidebarToggle && !_suppressSidebarAnimation && !_isFullScreenTransitionRunning)
            {
                _wasSidebarClosedByNarrowWindow = false;
            }

            UpdateSidebarLayout(animate: !_suppressSidebarAnimation && !_isFullScreenTransitionRunning);
            UpdateDocumentAreaNarrowState();
        }
        else if (e.PropertyName == nameof(ShellViewModel.HasDocument))
        {
            double currentW = GetCurrentWindowWidthDip();
            bool sidebarAllowed = currentW >= SidebarManualMinWindowDip;
            ViewModel.IsSidebarAllowed = sidebarAllowed;

            if (ViewModel.HasDocument && !sidebarAllowed && ViewModel.IsSidebarOpen)
            {
                _wasSidebarClosedByNarrowWindow = true;
                SetSidebarOpenFromWindowThreshold(false, animate: false);
            }

            ApplySidebarToggleStateImmediate(collapse: !ViewModel.HasDocument || !sidebarAllowed);
            bool showUndoRedo = ShowTitleBarUndoRedoCluster;
            ApplyTitleBarUndoStateImmediate(showUndoRedo);
            ApplyTitleBarRedoStateImmediate(showUndoRedo);
            UpdateSidebarLayout();
            UpdateMainContainerStyle();
            UpdateDocumentAreaNarrowState();
            SelectSidebarTab(ViewModel.SidebarTab);
            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        }
        else if (e.PropertyName is nameof(ShellViewModel.CanUndoAnnotation) or nameof(ShellViewModel.CanRedoAnnotation))
        {
            bool showUndoRedo = ShowTitleBarUndoRedoCluster;
            AnimateTitleBarUndoButton(showUndoRedo);
            AnimateTitleBarRedoButton(showUndoRedo);
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsAnnotationToolbarOpen))
        {
            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsSettingsOpen))
        {
            UpdateSidebarLayout();
            UpdateMainContainerStyle();
            AnimateSettingsTransition(ViewModel.IsSettingsOpen);
            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsHomeViewOpen))
        {
            ApplyTitleBarUndoStateImmediate(ShowTitleBarUndoRedoCluster);
            ApplyTitleBarRedoStateImmediate(ShowTitleBarUndoRedoCluster);
            ApplySidebarToggleStateImmediate(collapse: !ViewModel.ShowDocumentChrome || !ViewModel.IsSidebarAllowed);
            AnimateHomeTransition(ViewModel.IsHomeViewOpen);
            DispatcherQueue.TryEnqueue(UpdateTitleBarNonClientRegions);
        }
        else if (e.PropertyName == nameof(ShellViewModel.SidebarTab))
        {
            SelectSidebarTab(ViewModel.SidebarTab);
        }
    }

    private void OnAppWindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (_isWindowLoaded && AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            if (overlapped.State == OverlappedPresenterState.Minimized)
            {
                EnterMinimizedEfficiencyMode();
                return;
            }
            else if (_isWindowMinimized)
            {
                ExitMinimizedEfficiencyMode();
            }
        }

        if (args.DidPresenterChange)
        {
            if (_isFullScreenTransitionRunning)
            {
                return;
            }

            bool isFullScreen = AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen;
            if (!isFullScreen && (!ExtendsContentIntoTitleBar || ViewModel.IsPresentationMode))
            {
                // Safety net: if Windows ever exits FullScreen externally, restore custom titlebar state cleanly
                // so the classic Win32 caption bar can never remain stuck above AppTitleBar.
                ExtendsContentIntoTitleBar = true;
                SetTitleBar(AppTitleBar);
                if (AppWindowTitleBar.IsCustomizationSupported())
                {
                    AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
                    UpdateTitleBarTheme();
                }

                if (ViewModel.IsPresentationMode)
                {
                    ViewModel.IsPresentationMode = false;
                }
            }

            if (ViewModel.IsFullScreen != isFullScreen)
            {
                ViewModel.IsFullScreen = isFullScreen;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateTitleBarInsets();
                UpdateTitleBarNonClientRegions();
            });
        }
    }

    private void SetDwmTransitionsEnabled(bool enabled)
    {
        try
        {
            if (_hwnd == IntPtr.Zero)
            {
                _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            }

            if (_hwnd != IntPtr.Zero)
            {
                int forceDisable = enabled ? 0 : 1;
                _ = DwmSetWindowAttribute(_hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, in forceDisable, sizeof(int));
            }
        }
        catch
        {
        }
    }

    private bool _sidebarOpenBeforeFullScreen;
    private bool _wasMaximizedBeforeFullScreen;
    private bool _isPresentationFullScreen;
    private bool _isFullScreenTransitionRunning;
    private Storyboard? _activeFadeStoryboard;
    private Action? _activeFadeOnCompleted;

    private Brush GetSolidThemeBackgroundBrush()
    {
        if (Application.Current.Resources.TryGetValue("SolidBackgroundFillColorBaseBrush", out var brushObj) && brushObj is Brush brush)
        {
            return brush;
        }

        return RootGrid.ActualTheme == ElementTheme.Dark
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 32, 32, 32))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 243, 243, 243));
    }

    /// <summary>
    /// Executes a coordinated Fade-Out -> State &amp; Presenter Change Behind Opaque Curtain -> Spatial Fluent 2 Fade-In transition.
    /// Ensures that no UI layout changes, sidebar movements, or presenter swaps happen until the curtain is 100% opaque.
    /// </summary>
    /// <param name="stateChangeAction">Action to perform while the screen is 100% covered by the opaque curtain.</param>
    /// <param name="isDarkCurtain">Whether to use pure black for the transition curtain (presentation enter/exit) or solid theme background.</param>
    /// <param name="targetIsPresentation">Whether the destination state is dark Presentation mode.</param>
    /// <param name="isEnteringFullScreen">True when entering FullScreen/Presentation; false when restoring normal window.</param>
    /// <param name="onCompleted">Optional callback invoked after the fade-in completes.</param>
    private void RunFadeTransition(
        Action stateChangeAction,
        bool isDarkCurtain,
        bool targetIsPresentation,
        bool isEnteringFullScreen,
        Action? onCompleted = null)
    {
        void ResetTransitionVisualState()
        {
            if (AppTitleBar is not null)
            {
                AppTitleBar.Opacity = 1.0;
            }
            if (MainSplitView is not null)
            {
                MainSplitView.Opacity = 1.0;
            }
            if (SettingsContentFrame is not null)
            {
                SettingsContentFrame.Opacity = 1.0;
            }
            if (MainSplitViewTransform is not null)
            {
                MainSplitViewTransform.ScaleX = 1.0;
                MainSplitViewTransform.ScaleY = 1.0;
            }
            if (TransitionFadeOverlay is not null)
            {
                TransitionFadeOverlay.Opacity = 0.0;
                TransitionFadeOverlay.Visibility = Visibility.Collapsed;
            }
        }

        if (_activeFadeStoryboard != null)
        {
            try
            {
                _activeFadeStoryboard.Stop();
            }
            catch
            {
            }
            _activeFadeStoryboard = null;
            ResetTransitionVisualState();
            var prevCallback = _activeFadeOnCompleted;
            _activeFadeOnCompleted = null;
            prevCallback?.Invoke();
        }

        if (TransitionFadeOverlay == null)
        {
            stateChangeAction();
            onCompleted?.Invoke();
            return;
        }

        // For regular FullScreen (F11), fade the XAML content over DWM's native MicaBackdrop instead of
        // an opaque TransitionFadeOverlay so HWND expansion never reveals an old-size opaque rectangle.
        bool useOpaqueCurtain = isDarkCurtain;
        Brush solidThemeBrush = GetSolidThemeBackgroundBrush();

        var fadeOutStoryboard = new Storyboard();

        void AddOpacityAnim(DependencyObject target, double from, double to, int ms, EasingMode easingMode)
        {
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                EasingFunction = new CubicEase { EasingMode = easingMode }
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fadeOutStoryboard.Children.Add(anim);
        }

        if (useOpaqueCurtain)
        {
            TransitionFadeOverlay.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
            TransitionFadeOverlay.Opacity = 0.0;
            TransitionFadeOverlay.Visibility = Visibility.Visible;
            AddOpacityAnim(TransitionFadeOverlay, 0.0, 1.0, 75, EasingMode.EaseIn);
        }
        else
        {
            RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            TransitionFadeOverlay.Visibility = Visibility.Collapsed;
            if (AppTitleBar is not null)
            {
                AddOpacityAnim(AppTitleBar, AppTitleBar.Opacity, 0.0, 45, EasingMode.EaseIn);
            }
            if (MainSplitView is not null)
            {
                AddOpacityAnim(MainSplitView, MainSplitView.Opacity, 0.0, 45, EasingMode.EaseIn);
            }
            if (SettingsContentFrame is not null && SettingsContentFrame.Visibility == Visibility.Visible)
            {
                AddOpacityAnim(SettingsContentFrame, SettingsContentFrame.Opacity, 0.0, 45, EasingMode.EaseIn);
            }
        }

        fadeOutStoryboard.Completed += async (_, _) =>
        {
            if (useOpaqueCurtain)
            {
                TransitionFadeOverlay.Opacity = 1.0;
            }
            else
            {
                if (AppTitleBar is not null)
                {
                    AppTitleBar.Opacity = 0.0;
                }
                if (MainSplitView is not null)
                {
                    MainSplitView.Opacity = 0.0;
                }
                if (SettingsContentFrame is not null && SettingsContentFrame.Visibility == Visibility.Visible)
                {
                    SettingsContentFrame.Opacity = 0.0;
                }
            }

            if (_hwnd == IntPtr.Zero)
            {
                _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            }

            SetDwmTransitionsEnabled(false);
            try
            {
                if (useOpaqueCurtain)
                {
                    RootGrid.Background = targetIsPresentation
                        ? new SolidColorBrush(Microsoft.UI.Colors.Black)
                        : solidThemeBrush;
                }

                try
                {
                    // Phase 2: Execute presenter, titlebar, ViewModel, Sidebar, and DocumentView changes.
                    stateChangeAction();
                    RootGrid.UpdateLayout();
                    if (useOpaqueCurtain)
                    {
                        TransitionFadeOverlay.UpdateLayout();
                    }
                    try { _ = DwmFlush(); } catch { }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MainWindow] Fade transition state change error: {ex}");
                }

                // Phase 3: Allow ScrollViewer/swapchain to settle (~32 ms for F11 resize, ~105 ms for F5 mode swap).
                await Task.Delay(useOpaqueCurtain ? 105 : 32);
                RootGrid.UpdateLayout();
                try { _ = DwmFlush(); } catch { }

                // Restore target RootGrid background BEFORE lifting the curtain / fading content back in.
                RootGrid.Background = targetIsPresentation
                    ? new SolidColorBrush(Microsoft.UI.Colors.Black)
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            finally
            {
                SetDwmTransitionsEnabled(true);
            }

            // Phase 4: Spatial Fluent 2 reveal (EaseOut opacity + subtle depth scale).
            var fadeInStoryboard = new Storyboard();
            int revealMs = useOpaqueCurtain ? 185 : 160;

            void AddRevealAnim(DependencyObject target, string property, double from, double to)
            {
                var anim = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(revealMs)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, property);
                fadeInStoryboard.Children.Add(anim);
            }

            if (useOpaqueCurtain)
            {
                AddRevealAnim(TransitionFadeOverlay, "Opacity", 1.0, 0.0);
            }
            else
            {
                if (AppTitleBar is not null)
                {
                    AddRevealAnim(AppTitleBar, "Opacity", 0.0, 1.0);
                }
                if (MainSplitView is not null)
                {
                    AddRevealAnim(MainSplitView, "Opacity", 0.0, 1.0);
                }
                if (SettingsContentFrame is not null && SettingsContentFrame.Visibility == Visibility.Visible)
                {
                    AddRevealAnim(SettingsContentFrame, "Opacity", 0.0, 1.0);
                }
            }

            if (MainSplitViewTransform is not null)
            {
                double startScale = isEnteringFullScreen ? 0.986 : 1.012;
                MainSplitViewTransform.ScaleX = startScale;
                MainSplitViewTransform.ScaleY = startScale;
                AddRevealAnim(MainSplitViewTransform, "ScaleX", startScale, 1.0);
                AddRevealAnim(MainSplitViewTransform, "ScaleY", startScale, 1.0);
            }

            fadeInStoryboard.Completed += (_, _) =>
            {
                ResetTransitionVisualState();
                _activeFadeStoryboard = null;
                var callback = _activeFadeOnCompleted;
                _activeFadeOnCompleted = null;
                callback?.Invoke();
            };

            _activeFadeStoryboard = fadeInStoryboard;
            _activeFadeOnCompleted = onCompleted;
            fadeInStoryboard.Begin();
        };

        _activeFadeStoryboard = fadeOutStoryboard;
        _activeFadeOnCompleted = onCompleted;
        fadeOutStoryboard.Begin();
    }

    private void RestoreSidebarAfterFullScreenIfNeeded()
    {
        if (_sidebarOpenBeforeFullScreen)
        {
            _sidebarOpenBeforeFullScreen = false;
            if (GetCurrentWindowWidthDip() >= SidebarManualMinWindowDip)
            {
                SetSidebarOpenFromWindowThreshold(true, animate: false);
            }
            else
            {
                _wasSidebarClosedByNarrowWindow = true;
            }
        }
    }

    private void ExecuteFullScreenTransition(bool targetFullScreen, bool isPresentationTransition, Action applyViewModelState)
    {
        if (_isFullScreenTransitionRunning)
        {
            return;
        }

        if (targetFullScreen)
        {
            _isPresentationFullScreen = isPresentationTransition;
        }

        bool isDark = isPresentationTransition || _isPresentationFullScreen || ViewModel.IsPresentationMode;
        bool targetIsPresentation = targetFullScreen && isPresentationTransition;
        _isFullScreenTransitionRunning = true;

        RunFadeTransition(() =>
        {
            _sidebarStoryboard?.Stop();
            _sidebarToggleStoryboard?.Stop();
            _titleBarCompactStoryboard?.Stop();
            _isSidebarOpenCloseAnimating = false;
            _suppressSidebarAnimation = true;

            try
            {
                if (_hwnd == IntPtr.Zero)
                {
                    _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                }

                if (targetFullScreen)
                {
                    if (AppWindow.Presenter is OverlappedPresenter op)
                    {
                        _wasMaximizedBeforeFullScreen = op.State == OverlappedPresenterState.Maximized;
                    }
                    else
                    {
                        _wasMaximizedBeforeFullScreen = false;
                    }

                    if (_wasMaximizedBeforeFullScreen && _hwnd != IntPtr.Zero)
                    {
                        _savedPlacementBeforeFullScreen = new WINDOWPLACEMENT
                        {
                            length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>()
                        };
                        _hasSavedPlacementBeforeFullScreen = GetWindowPlacement(_hwnd, ref _savedPlacementBeforeFullScreen);
                        _hasMaximizedRectBeforeFullScreen = GetWindowRect(_hwnd, out _maximizedRectBeforeFullScreen);
                    }
                    else
                    {
                        _hasSavedPlacementBeforeFullScreen = false;
                        _hasMaximizedRectBeforeFullScreen = false;
                    }

                    if (!isPresentationTransition)
                    {
                        _sidebarOpenBeforeFullScreen = ViewModel.IsSidebarOpen;
                        if (ViewModel.IsSidebarOpen)
                        {
                            SetSidebarOpenFromWindowThreshold(false, animate: false);
                        }
                    }

                    // Lock WM_WINDOWPOSCHANGING to the monitor outer bounds when entering FullScreen from Maximized
                    // so Windows App SDK never shrinks the HWND to Restored bounds before expanding to FullScreen.
                    if (_wasMaximizedBeforeFullScreen)
                    {
                        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                        if (displayArea is not null)
                        {
                            _lockedWindowPosRect = new RECT
                            {
                                Left = displayArea.OuterBounds.X,
                                Top = displayArea.OuterBounds.Y,
                                Right = displayArea.OuterBounds.X + displayArea.OuterBounds.Width,
                                Bottom = displayArea.OuterBounds.Y + displayArea.OuterBounds.Height
                            };
                            _isLockingWindowPos = true;
                        }
                    }

                    // Switch presenter and detach titlebar sink BEFORE applying ViewModel state so DocumentView
                    // computes FitVertical / viewport layout once at the final FullScreen dimensions.
                    try
                    {
                        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                    }
                    finally
                    {
                        _isLockingWindowPos = false;
                    }

                    SetTitleBar(null);
                    if (ExtendsContentIntoTitleBar)
                    {
                        ExtendsContentIntoTitleBar = false;
                    }

                    applyViewModelState();

                    UpdateTitleBarInsets();
                    UpdateTitleBarNonClientRegions();
                }
                else
                {
                    // Re-enable custom titlebar BEFORE restoring Default presenter so Windows never flashes
                    // a classic Win32 caption bar during presenter swap.
                    if (!ExtendsContentIntoTitleBar)
                    {
                        ExtendsContentIntoTitleBar = true;
                    }
                    SetTitleBar(AppTitleBar);

                    // Exiting FullScreen / Presentation:
                    // Restore presenter while locking WM_WINDOWPOSCHANGING if returning to Maximized,
                    // preventing the intermediate shrink to Restored bounds that exposed the desktop.
                    bool restoreMaximized = _wasMaximizedBeforeFullScreen;
                    _wasMaximizedBeforeFullScreen = false;

                    if (restoreMaximized && _hasMaximizedRectBeforeFullScreen)
                    {
                        _lockedWindowPosRect = _maximizedRectBeforeFullScreen;
                        _isLockingWindowPos = true;
                    }

                    try
                    {
                        AppWindow.SetPresenter(AppWindowPresenterKind.Default);
                    }
                    finally
                    {
                        _isLockingWindowPos = false;
                    }

                    UpdateWindowMinimumSize();

                    if (restoreMaximized)
                    {
                        if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
                        {
                            overlappedPresenter.Maximize();
                        }

                        if (_hasSavedPlacementBeforeFullScreen && _hwnd != IntPtr.Zero)
                        {
                            var placement = new WINDOWPLACEMENT
                            {
                                length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>()
                            };
                            if (GetWindowPlacement(_hwnd, ref placement))
                            {
                                placement.rcNormalPosition = _savedPlacementBeforeFullScreen.rcNormalPosition;
                                placement.showCmd = SW_SHOWMAXIMIZED;
                                _ = SetWindowPlacement(_hwnd, in placement);
                            }
                        }

                        _hasSavedPlacementBeforeFullScreen = false;
                        _hasMaximizedRectBeforeFullScreen = false;
                    }

                    if (!ExtendsContentIntoTitleBar)
                    {
                        ExtendsContentIntoTitleBar = true;
                    }
                    SetTitleBar(AppTitleBar);

                    if (AppWindowTitleBar.IsCustomizationSupported())
                    {
                        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
                        UpdateTitleBarTheme();
                    }

                    // Apply ViewModel state (exiting PresentationMode, restoring ViewMode, Zoom, and Sidebar) behind the curtain
                    applyViewModelState();
                    RestoreSidebarAfterFullScreenIfNeeded();
                    _isPresentationFullScreen = false;

                    UpdateTitleBarInsets();
                    UpdateTitleBarNonClientRegions();
                }
            }
            finally
            {
                _suppressSidebarAnimation = false;
            }

            UpdateSidebarLayout(animate: false);
            UpdateMainContainerStyle();

            if (MainContentFrame.Content is DocumentView docView)
            {
                docView.SetSidebarStateImmediate(
                    ViewModel.HasDocument && ViewModel.IsSidebarOpen && ViewModel.IsSidebarAllowed,
                    _effectiveSidebarWidth);
            }
        }, isDarkCurtain: isDark, targetIsPresentation: targetIsPresentation, isEnteringFullScreen: targetFullScreen, onCompleted: () =>
        {
            _isFullScreenTransitionRunning = false;
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateTitleBarInsets();
                UpdateTitleBarNonClientRegions();
            });
        });
    }

    private void UpdateFullScreenState(bool isFullScreen)
    {
        if (_isFullScreenTransitionRunning)
        {
            return;
        }

        bool isActualFullScreen = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        if (isActualFullScreen == isFullScreen)
        {
            return;
        }

        ExecuteFullScreenTransition(isFullScreen, ViewModel.IsPresentationMode, () => { });
    }


    private void UpdateTitleBarTheme()
    {
        if (_isWindowClosed || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var titleBar = AppWindow.TitleBar;

        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;

        titleBar.ButtonForegroundColor = isDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        titleBar.ButtonHoverForegroundColor = isDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        titleBar.ButtonHoverBackgroundColor = isDark ? Windows.UI.Color.FromArgb(24, 255, 255, 255) : Windows.UI.Color.FromArgb(16, 0, 0, 0);
        titleBar.ButtonPressedBackgroundColor = isDark ? Windows.UI.Color.FromArgb(40, 255, 255, 255) : Windows.UI.Color.FromArgb(28, 0, 0, 0);
        titleBar.ButtonInactiveForegroundColor = isDark ? Windows.UI.Color.FromArgb(128, 255, 255, 255) : Windows.UI.Color.FromArgb(128, 0, 0, 0);
        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
    }

    private void OnSidebarTabButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } &&
            Enum.TryParse<SidebarTab>(tag, out var tab))
        {
            SelectSidebarTab(tab);
        }
    }

    private Storyboard? _sidebarTabTransitionStoryboard;
    private Page? _activeSidebarPage;

    private void OnSidebarTabHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SidebarTabHost is not null)
        {
            SidebarTabHost.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, e.NewSize.Width), Math.Max(0, e.NewSize.Height))
            };
        }
    }

    private Page CreateSidebarTabPage(SidebarTab tab)
    {
        Page created = tab switch
        {
            SidebarTab.Thumbnails => new ThumbnailsTabPage(ViewModel),
            SidebarTab.Outline => new OutlineTabPage(ViewModel),
            SidebarTab.Annotations => new AnnotationsTabPage(ViewModel),
            SidebarTab.Bookmarks => new BookmarksTabPage(ViewModel),
            SidebarTab.Attachments => new AttachmentsTabPage(ViewModel),
            _ => new ThumbnailsTabPage(ViewModel)
        };

        created.RenderTransform = new CompositeTransform();
        return created;
    }

    private void RemoveOtherSidebarPages(Page? keepA, Page? keepB = null)
    {
        if (SidebarTabHost is null)
        {
            return;
        }

        for (int i = SidebarTabHost.Children.Count - 1; i >= 0; i--)
        {
            UIElement child = SidebarTabHost.Children[i];
            if (!ReferenceEquals(child, keepA) && !ReferenceEquals(child, keepB))
            {
                SidebarTabHost.Children.RemoveAt(i);
            }
        }
    }

    private void SelectSidebarTab(SidebarTab targetTab)
    {
        int targetIndex = (int)targetTab;
        if (ViewModel.SidebarTab != targetTab)
        {
            ViewModel.SetSidebarTab(targetTab);
        }

        if (_activeSidebarPage is not null && targetIndex == _previousSidebarIndex)
        {
            return;
        }

        _sidebarTabTransitionStoryboard?.Stop();
        _sidebarTabTransitionStoryboard = null;

        Page? outgoing = _activeSidebarPage;

        if (outgoing is null || _previousSidebarIndex == -1)
        {
            Page incoming = CreateSidebarTabPage(targetTab);
            RemoveOtherSidebarPages(null);
            SidebarTabHost?.Children.Add(incoming);

            _activeSidebarPage = incoming;
            _previousSidebarIndex = targetIndex;
            return;
        }

        if (outgoing is ThumbnailsTabPage outgoingThumbs)
        {
            outgoingThumbs.PauseForTabSwitch();
        }

        outgoing.IsHitTestVisible = false;
        RemoveOtherSidebarPages(outgoing);

        Page incomingPage = CreateSidebarTabPage(targetTab);
        SidebarTabHost?.Children.Add(incomingPage);

        double direction = targetIndex > _previousSidebarIndex ? 1.0 : -1.0;
        const double slideDistance = 36.0;

        if (incomingPage.RenderTransform is not CompositeTransform inCt)
        {
            inCt = new CompositeTransform();
            incomingPage.RenderTransform = inCt;
        }

        if (outgoing.RenderTransform is not CompositeTransform outCt)
        {
            outCt = new CompositeTransform();
            outgoing.RenderTransform = outCt;
        }

        inCt.TranslateX = direction * slideDistance;
        incomingPage.Opacity = 0.0;
        incomingPage.IsHitTestVisible = true;

        outCt.TranslateX = 0.0;
        outgoing.Opacity = 1.0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(180));

        var sb = new Storyboard();

        var inSlide = new DoubleAnimation { From = direction * slideDistance, To = 0.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(inSlide, inCt);
        Storyboard.SetTargetProperty(inSlide, "TranslateX");
        sb.Children.Add(inSlide);

        var inFade = new DoubleAnimation { From = 0.0, To = 1.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(inFade, incomingPage);
        Storyboard.SetTargetProperty(inFade, "Opacity");
        sb.Children.Add(inFade);

        var outSlide = new DoubleAnimation { From = 0.0, To = -direction * slideDistance, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(outSlide, outCt);
        Storyboard.SetTargetProperty(outSlide, "TranslateX");
        sb.Children.Add(outSlide);

        var outFade = new DoubleAnimation { From = 1.0, To = 0.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(outFade, outgoing);
        Storyboard.SetTargetProperty(outFade, "Opacity");
        sb.Children.Add(outFade);

        Page capturedOutgoing = outgoing;
        Page capturedIncoming = incomingPage;
        sb.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_activeSidebarPage, capturedOutgoing))
            {
                SidebarTabHost?.Children.Remove(capturedOutgoing);
            }

            capturedIncoming.Opacity = 1.0;
            capturedIncoming.IsHitTestVisible = true;
            if (capturedIncoming.RenderTransform is CompositeTransform ict)
            {
                ict.TranslateX = 0.0;
            }

            if (ReferenceEquals(_sidebarTabTransitionStoryboard, sb))
            {
                _sidebarTabTransitionStoryboard = null;
            }
        };

        _activeSidebarPage = incomingPage;
        _previousSidebarIndex = targetIndex;
        _sidebarTabTransitionStoryboard = sb;
        sb.Begin();
    }

    private void OnPrintClick(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.PrintAsync();
    }

    private void OnOpenFileSplitButtonClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        _ = ViewModel.OpenFilePrimaryCommand.ExecuteAsync(null);
    }

    private void OnOpenFileDropdownOpening(object sender, object e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        flyout.Items.Clear();
        bool primaryIsNewWindow = ViewModel.SettingsService.Settings.DefaultOpenBehavior == Models.DocumentOpenTarget.NewWindow;

        var secondaryItem = new MenuFlyoutItem
        {
            Text = ResourceStrings.Get(primaryIsNewWindow ? ResourceKeys.OpenMenuOpenInNewTab : ResourceKeys.OpenMenuOpenInNewWindow),
            Icon = new FontIcon { Glyph = primaryIsNewWindow ? "\uE710" : "\uE8A7" }
        };
        secondaryItem.Click += (_, _) => _ = ViewModel.OpenFileSecondaryCommand.ExecuteAsync(null);
        flyout.Items.Add(secondaryItem);

        var reopenClosedItem = new MenuFlyoutItem
        {
            Text = ResourceStrings.Get(ResourceKeys.OpenMenuReopenClosed),
            Icon = new FontIcon { Glyph = "\uE7A7" },
            KeyboardAcceleratorTextOverride = "Ctrl+Shift+T",
            IsEnabled = ViewModel.CanReopenClosedTab
        };
        reopenClosedItem.Click += (_, _) => _ = ViewModel.ReopenClosedTabCommand.ExecuteAsync(null);
        flyout.Items.Add(reopenClosedItem);

        if (ViewModel.SettingsService.Settings.ShowRecentFiles)
        {
            IReadOnlyList<string> recentFiles = ViewModel.SettingsService.GetRecentFiles();
            if (recentFiles.Count > 0)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                foreach (string path in recentFiles.Take(10))
                {
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        continue;
                    }

                    Models.DocumentLocationKind locKind = Models.RecentDocumentItem.DetectLocationKind(path, out _);
                    string glyph = locKind switch
                    {
                        Models.DocumentLocationKind.OneDrive or
                        Models.DocumentLocationKind.GoogleDrive or
                        Models.DocumentLocationKind.Dropbox or
                        Models.DocumentLocationKind.ICloud => "\uE753",
                        Models.DocumentLocationKind.Network => "\uE8CE",
                        _ => "\uE8A5"
                    };

                    string capturedPath = path;
                    var recentItem = new MenuFlyoutItem
                    {
                        Text = System.IO.Path.GetFileName(capturedPath),
                        Icon = new FontIcon { Glyph = glyph }
                    };
                    ToolTipService.SetToolTip(recentItem, capturedPath);
                    recentItem.Click += (_, _) =>
                    {
                        ViewModel.IsHomeViewOpen = false;
                        _ = ViewModel.OpenFilePathAsync(capturedPath, default, openInNewTab: ViewModel.HasDocument);
                    };
                    flyout.Items.Add(recentItem);
                }
            }
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = ResourceStrings.Get(ResourceKeys.OpenFile_DragCaption);
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
            e.Handled = true;
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            List<StorageFile> pdfFiles = items.OfType<StorageFile>()
                .Where(f => string.Equals(f.FileType, ".pdf", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (pdfFiles.Count > 0)
            {
                e.Handled = true;
                foreach (StorageFile pdfFile in pdfFiles)
                {
                    await ViewModel.OpenInNewTabAsync(pdfFile.Path);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to open dropped PDF file in window: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnTabViewSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DocumentTabView?.SelectedItem is DocumentTabItem selected && ViewModel.Tabs.Contains(selected))
        {
            ViewModel.SelectTab(selected);
        }
    }

    private void OnTabViewAddTabButtonClick(TabView sender, object args)
    {
        _ = ViewModel.OpenFileInNewTabCommand.ExecuteAsync(null);
    }

    private void OnTabViewTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Item is DocumentTabItem tab)
        {
            _ = ViewModel.CloseTabAsync(tab);
        }
    }

    private void OnTabItemPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement element &&
            e.GetCurrentPoint(element).Properties.IsMiddleButtonPressed)
        {
            DocumentTabItem? tab = (sender as FrameworkElement)?.DataContext as DocumentTabItem;
            if (tab is not null)
            {
                e.Handled = true;
                _ = ViewModel.CloseTabAsync(tab);
            }
        }
    }

    private void OnTabItemContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        DocumentTabItem? tab = (sender as FrameworkElement)?.DataContext as DocumentTabItem;
        if (tab is null || !ViewModel.Tabs.Contains(tab))
        {
            return;
        }

        int tabIndex = ViewModel.Tabs.IndexOf(tab);
        MenuFlyout flyout = new();

        MenuFlyoutItem duplicateItem = new()
        {
            Text = ResourceStrings.Get(ResourceKeys.TabContextDuplicate),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        duplicateItem.Click += (_, _) => _ = ViewModel.DuplicateTabAsync(tab);
        flyout.Items.Add(duplicateItem);

        MenuFlyoutItem moveItem = new()
        {
            Text = ResourceStrings.Get(ResourceKeys.TabContextMoveToNewWindow),
            Icon = new FontIcon { Glyph = "\uE8A7" },
            IsEnabled = ViewModel.Tabs.Count > 1
        };
        moveItem.Click += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isWindowClosed && ViewModel.Tabs.Count > 1 && ViewModel.Tabs.Contains(tab) &&
                    ViewModel.DetachTabForTransfer(tab) is { } detached)
                {
                    App.CurrentApp.WindowManager.OpenWindowWithTab(detached);
                }
            });
        };
        flyout.Items.Add(moveItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        MenuFlyoutItem closeItem = new()
        {
            Text = ResourceStrings.Get(ResourceKeys.TabContextClose),
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        closeItem.Click += (_, _) => _ = ViewModel.CloseTabAsync(tab);
        flyout.Items.Add(closeItem);

        MenuFlyoutItem closeOthersItem = new()
        {
            Text = ResourceStrings.Get(ResourceKeys.TabContextCloseOthers),
            IsEnabled = ViewModel.Tabs.Count > 1
        };
        closeOthersItem.Click += (_, _) => _ = ViewModel.CloseOtherTabsAsync(tab);
        flyout.Items.Add(closeOthersItem);

        MenuFlyoutItem closeRightItem = new()
        {
            Text = ResourceStrings.Get(ResourceKeys.TabContextCloseToRight),
            IsEnabled = tabIndex >= 0 && tabIndex < ViewModel.Tabs.Count - 1
        };
        closeRightItem.Click += (_, _) => _ = ViewModel.CloseTabsToRightAsync(tab);
        flyout.Items.Add(closeRightItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        MenuFlyoutItem reopenItem = new()
        {
            Text = ResourceStrings.Get(ResourceKeys.TabContextReopenClosed),
            Icon = new FontIcon { Glyph = "\uE7A7" },
            IsEnabled = ViewModel.CanReopenClosedTab
        };
        reopenItem.Click += (_, _) => _ = ViewModel.ReopenClosedTabCommand.ExecuteAsync(null);
        flyout.Items.Add(reopenItem);

        args.Handled = true;
        if (sender is FrameworkElement targetElement)
        {
            if (args.TryGetPosition(targetElement, out Point pt))
            {
                flyout.ShowAt(targetElement, new FlyoutShowOptions { Position = pt });
            }
            else
            {
                flyout.ShowAt(targetElement);
            }
        }
    }

    private void OnTabViewTabDragStarting(TabView sender, TabViewTabDragStartingEventArgs args)
    {
        if (args.Item is DocumentTabItem tab)
        {
            App.CurrentApp.WindowManager.BeginTabDrag(_session, tab);
            args.Data.RequestedOperation = DataPackageOperation.Move;
            args.Data.Properties["WinPDFTabId"] = tab.Id.ToString();
        }
    }

    private void OnTabViewTabDragCompleted(TabView sender, TabViewTabDragCompletedEventArgs args)
    {
        DocumentTabItem? tab = args.Item as DocumentTabItem;
        if (tab is not null &&
            !_isWindowClosed &&
            ViewModel.Tabs.Count > 1 &&
            !App.CurrentApp.WindowManager.IsTabTransferAlreadyClaimed(tab.Id) &&
            _pendingTearOffTabId != tab.Id &&
            GetCursorPos(out POINT pt) &&
            IsCursorOutsideTabStrip(pt))
        {
            TryStartTabTearOff(tab, new PointInt32(pt.X, pt.Y));
        }

        App.CurrentApp.WindowManager.ClearTabDrag(_session, tab);
    }

    private bool IsCursorOutsideTabStrip(POINT screenPt)
    {
        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        }

        if (_hwnd == IntPtr.Zero ||
            DocumentTabView.ActualWidth <= 0 ||
            DocumentTabView.ActualHeight <= 0 ||
            DocumentTabView.XamlRoot is null)
        {
            return false;
        }

        try
        {
            Point topLeftDip = DocumentTabView.TransformToVisual(null).TransformPoint(new Point(0, 0));
            double scale = DocumentTabView.XamlRoot.RasterizationScale;
            POINT clientOrigin = default;
            if (!ClientToScreen(_hwnd, ref clientOrigin))
            {
                return false;
            }

            int left = clientOrigin.X + (int)Math.Round(topLeftDip.X * scale);
            int top = clientOrigin.Y + (int)Math.Round(topLeftDip.Y * scale);
            int right = left + (int)Math.Round(DocumentTabView.ActualWidth * scale);
            int bottom = top + (int)Math.Round(DocumentTabView.ActualHeight * scale);
            int tolX = (int)Math.Round(16 * scale);
            int tolY = (int)Math.Round(24 * scale);

            return screenPt.X < left - tolX ||
                   screenPt.X > right + tolX ||
                   screenPt.Y < top - tolY ||
                   screenPt.Y > bottom + tolY;
        }
        catch
        {
            return false;
        }
    }

    private void TryStartTabTearOff(DocumentTabItem tab, PointInt32? dropPos)
    {
        if (_isWindowClosed ||
            ViewModel.Tabs.Count <= 1 ||
            _pendingTearOffTabId == tab.Id ||
            App.CurrentApp.WindowManager.IsTabTransferAlreadyClaimed(tab.Id) ||
            !ViewModel.Tabs.Contains(tab))
        {
            return;
        }

        _pendingTearOffTabId = tab.Id;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (_isWindowClosed ||
                    App.CurrentApp.WindowManager.IsTabTransferAlreadyClaimed(tab.Id) ||
                    ViewModel.Tabs.Count <= 1 ||
                    !ViewModel.Tabs.Contains(tab))
                {
                    return;
                }

                if (ViewModel.DetachTabForTransfer(tab) is { } detached)
                {
                    UpdateTitleBarNonClientRegions();
                    App.CurrentApp.WindowManager.OpenWindowWithTab(detached, dropPos);
                }
            }
            finally
            {
                if (_pendingTearOffTabId == tab.Id)
                {
                    _pendingTearOffTabId = null;
                }
            }
        });
    }

    private void OnTabViewTabStripDragOver(object sender, DragEventArgs e)
    {
        if (App.CurrentApp.WindowManager.PendingDraggedTab is { SourceSession: var src } && !ReferenceEquals(src, _session))
        {
            e.AcceptedOperation = DataPackageOperation.Move;
            e.Handled = true;
        }
    }

    private void OnTabViewTabStripDrop(object sender, DragEventArgs e)
    {
        if (!App.CurrentApp.WindowManager.TryClaimPendingDraggedTab(_session, out WindowSession? src, out DocumentTabItem? tab) ||
            src is null || tab is null)
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (_isWindowClosed || !src.ShellViewModel.Tabs.Contains(tab))
                {
                    return;
                }

                if (src.ShellViewModel.DetachTabForTransfer(tab) is { } detached)
                {
                    ViewModel.AdoptTab(detached);
                    Activate();
                    if (src.ShellViewModel.Tabs.Count == 0)
                    {
                        src.Window?.Close();
                    }
                }
            }
            finally
            {
                App.CurrentApp.WindowManager.ClearClaimedTransfer(tab.Id);
            }
        });
    }

    private void OnTabViewTabDroppedOutside(TabView sender, TabViewTabDroppedOutsideEventArgs args)
    {
        if (args.Item is not DocumentTabItem tab)
        {
            App.CurrentApp.WindowManager.ClearTabDrag(_session);
            return;
        }

        if (App.CurrentApp.WindowManager.IsTabTransferAlreadyClaimed(tab.Id))
        {
            return;
        }

        App.CurrentApp.WindowManager.ClearTabDrag(_session, tab);
        PointInt32? dropPos = GetCursorPos(out POINT pt) ? new PointInt32(pt.X, pt.Y) : null;
        TryStartTabTearOff(tab, dropPos);
    }
}
