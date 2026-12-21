using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinPDF.ViewModels;

namespace WinPDF.Views.Sidebar;

/// <summary>
/// Sidebar tab page presenting document page thumbnails with dynamic responsive card sizing,
/// fluid critically-damped spring synchronization, and uninterrupted touch manipulation.
/// </summary>
public sealed partial class ThumbnailsTabPage : Page
{
    private const double TwoColumnThresholdDip = 300.0;
    private const double BaseMaxSpringVelocityDipPerSec = 8000.0;
    private const double ReferenceVelocityPageCount = 30.0;
    private const long InitialScrollSnapWindowMs = 800;
    private const int InitialRevealFallbackMs = 220;

    private readonly DispatcherTimer _userScrollDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _initialRevealFallbackTimer = new() { Interval = TimeSpan.FromMilliseconds(InitialRevealFallbackMs) };
    private readonly HashSet<ThumbnailItemViewModel> _pendingRevealThumbnails = new();
    private DocumentViewModel? _observedDocument;
    private Storyboard? _revealStoryboard;
    private bool _isAwaitingInitialReveal;
    private bool _suppressThumbnailRealization;
    private long _pendingRevealDocId = -1;
    private bool _isPointerDownOnSidebar;
    private bool _isUserInteractingWithSidebar;
    private bool _isRenderingHooked;
    private bool _isCatchingUp;
    private double _springVelocity;
    private long _lastSpringTimestamp;
    private double _targetThumbScrollY;
    private double _currentRowHeight = 182.0;
    private double _lastHandledWidth;
    private double _lastProgrammaticScrollY = -1;
    private long _lastSizedDocumentId = -1;
    private int _lastSizedRotation = -1;
    private long _suppressInitialScrollAnimDocId = -1;
    private long _suppressInitialScrollAnimUntilTick;

    /// <summary>
    /// Gets the shell view model.
    /// </summary>
    public ShellViewModel ViewModel { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ThumbnailsTabPage"/> class.
    /// </summary>
    public ThumbnailsTabPage()
        : this(App.CurrentApp.WindowManager.ActiveSession?.ShellViewModel
            ?? throw new InvalidOperationException("No active window session."))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ThumbnailsTabPage"/> class bound to the specified shell view model.
    /// </summary>
    /// <param name="viewModel">The owning window's shell view model.</param>
    public ThumbnailsTabPage(ShellViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _userScrollDebounceTimer.Tick += OnUserScrollDebounceTimerTick;
        _initialRevealFallbackTimer.Tick += OnInitialRevealFallbackTimerTick;

        // Register pointer handlers with handledEventsToo: true so that DirectManipulation touch interactions
        // immediately set _isUserInteractingWithSidebar and prevent any interference from document scroll inertia.
        ThumbnailsScrollViewer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnThumbnailsPointerPressed), handledEventsToo: true);
        ThumbnailsScrollViewer.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnThumbnailsPointerReleased), handledEventsToo: true);
        ThumbnailsScrollViewer.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnThumbnailsPointerCanceled), handledEventsToo: true);
        ThumbnailsScrollViewer.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnThumbnailsPointerCaptureLost), handledEventsToo: true);
        ThumbnailsScrollViewer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnThumbnailsPointerWheelChanged), handledEventsToo: true);
    }

    /// <inheritdoc/>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ShellViewModel vm)
        {
            ViewModel = vm;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _userScrollDebounceTimer.Tick -= OnUserScrollDebounceTimerTick;
        _userScrollDebounceTimer.Tick += OnUserScrollDebounceTimerTick;
        _initialRevealFallbackTimer.Tick -= OnInitialRevealFallbackTimerTick;
        _initialRevealFallbackTimer.Tick += OnInitialRevealFallbackTimerTick;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (ViewModel.CurrentDocument is { } doc && _lastSizedDocumentId != doc.DocumentId)
        {
            SubscribeToDocument(doc);
            PrepareInitialDocumentReveal(doc);
            return;
        }

        SubscribeToDocument(ViewModel.CurrentDocument);
        RefreshAfterVisibilityRestored();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RefreshAfterVisibilityRestored);
    }

    private bool IsThumbnailsSidebarVisible()
        => ViewModel.IsSidebarOpen &&
           !ViewModel.IsSettingsOpen &&
           ViewModel.SidebarTab == Models.SidebarTab.Thumbnails;

    private void PrepareInitialDocumentReveal(DocumentViewModel? doc)
    {
        CancelPendingInitialReveal(restoreOpacity: false);
        ArmInitialScrollSnap(doc);
        _springVelocity = 0.0;
        _isCatchingUp = false;
        _isUserInteractingWithSidebar = false;
        _userScrollDebounceTimer.Stop();
        _lastSizedDocumentId = -1;
        _lastSizedRotation = -1;
        _lastHandledWidth = 0;
        _lastProgrammaticScrollY = -1;

        if (doc is not { PageCount: > 0 } || !IsThumbnailsSidebarVisible())
        {
            ThumbnailsRepeater.ItemsSource = null;
            ThumbnailsRepeater.ItemsSource = doc?.Thumbnails;
            CancelPendingInitialReveal(restoreOpacity: true);
            RefreshAfterVisibilityRestored();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RefreshAfterVisibilityRestored);
            return;
        }

        _isAwaitingInitialReveal = true;
        _pendingRevealDocId = doc.DocumentId;
        _revealStoryboard?.Stop();
        ThumbnailsScrollViewer.Opacity = 0.0;

        double width = ThumbnailsScrollViewer.ActualWidth > 0 ? ThumbnailsScrollViewer.ActualWidth : 260.0;
        UpdateThumbnailSizes(width, force: true);

        _suppressThumbnailRealization = true;
        try
        {
            ThumbnailsRepeater.ItemsSource = null;
            ThumbnailsRepeater.ItemsSource = doc.Thumbnails;
            ThumbnailsScrollViewer.UpdateLayout();
            UpdateTargetScrollPosition(allowAnimation: false, useCurrentPageIndex: true);
        }
        finally
        {
            _suppressThumbnailRealization = false;
        }

        ThumbnailsScrollViewer.UpdateLayout();
        RefreshAfterVisibilityRestored();
        BeginAwaitVisibleThumbnailsForReveal(doc);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(ViewModel.CurrentDocument, doc))
            {
                return;
            }

            UpdateTargetScrollPosition(allowAnimation: false, useCurrentPageIndex: true);
            RefreshAfterVisibilityRestored();
            if (_isAwaitingInitialReveal && _pendingRevealDocId == doc.DocumentId)
            {
                BeginAwaitVisibleThumbnailsForReveal(doc);
                CheckInitialRevealReady();
            }
        });
    }

    private void BeginAwaitVisibleThumbnailsForReveal(DocumentViewModel doc)
    {
        if (!_isAwaitingInitialReveal || _pendingRevealDocId != doc.DocumentId)
        {
            return;
        }

        ClearPendingRevealSubscriptions();

        int start = Math.Max(0, doc.CurrentPageIndex - 3);
        int end = Math.Min(doc.Thumbnails.Count - 1, doc.CurrentPageIndex + 3);
        for (int i = start; i <= end; i++)
        {
            if (ThumbnailsRepeater.TryGetElement(i) is not null)
            {
                ThumbnailItemViewModel thumb = doc.Thumbnails[i];
                if (thumb.Image is null && _pendingRevealThumbnails.Add(thumb))
                {
                    thumb.PropertyChanged += OnPendingRevealThumbnailPropertyChanged;
                }
            }
        }

        if (_pendingRevealThumbnails.Count == 0 && ThumbnailsScrollViewer.ViewportHeight > 0)
        {
            CompleteInitialReveal(animate: false);
            return;
        }

        _initialRevealFallbackTimer.Stop();
        _initialRevealFallbackTimer.Start();
    }

    private void OnPendingRevealThumbnailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ThumbnailItemViewModel.Image) ||
            sender is not ThumbnailItemViewModel thumb ||
            thumb.Image is null)
        {
            return;
        }

        thumb.PropertyChanged -= OnPendingRevealThumbnailPropertyChanged;
        _pendingRevealThumbnails.Remove(thumb);
        CheckInitialRevealReady();
    }

    private void CheckInitialRevealReady()
    {
        if (!_isAwaitingInitialReveal)
        {
            return;
        }

        if (_pendingRevealThumbnails.Count == 0 && ThumbnailsScrollViewer.ViewportHeight > 0)
        {
            CompleteInitialReveal(animate: true);
        }
    }

    private void OnInitialRevealFallbackTimerTick(object? sender, object e)
    {
        _initialRevealFallbackTimer.Stop();
        if (_isAwaitingInitialReveal)
        {
            CompleteInitialReveal(animate: true);
        }
    }

    private void CompleteInitialReveal(bool animate)
    {
        ClearPendingRevealSubscriptions();
        _initialRevealFallbackTimer.Stop();
        _isAwaitingInitialReveal = false;
        _pendingRevealDocId = -1;

        if (!animate || ThumbnailsScrollViewer.Opacity >= 0.99)
        {
            _revealStoryboard?.Stop();
            ThumbnailsScrollViewer.Opacity = 1.0;
            return;
        }

        _revealStoryboard?.Stop();
        var anim = new DoubleAnimation
        {
            From = ThumbnailsScrollViewer.Opacity,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(120)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, ThumbnailsScrollViewer);
        Storyboard.SetTargetProperty(anim, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(anim);
        _revealStoryboard = sb;
        sb.Begin();
    }

    private void ClearPendingRevealSubscriptions()
    {
        foreach (ThumbnailItemViewModel thumb in _pendingRevealThumbnails)
        {
            thumb.PropertyChanged -= OnPendingRevealThumbnailPropertyChanged;
        }

        _pendingRevealThumbnails.Clear();
    }

    private void CancelPendingInitialReveal(bool restoreOpacity)
    {
        ClearPendingRevealSubscriptions();
        _initialRevealFallbackTimer.Stop();
        _isAwaitingInitialReveal = false;
        _pendingRevealDocId = -1;
        _suppressThumbnailRealization = false;
        _revealStoryboard?.Stop();

        if (restoreOpacity && ThumbnailsScrollViewer is not null)
        {
            ThumbnailsScrollViewer.Opacity = 1.0;
        }
    }

    private void ArmInitialScrollSnap(DocumentViewModel? doc)
    {
        if (doc is not null)
        {
            _suppressInitialScrollAnimDocId = doc.DocumentId;
            _suppressInitialScrollAnimUntilTick = Environment.TickCount64 + InitialScrollSnapWindowMs;
        }
        else
        {
            _suppressInitialScrollAnimDocId = -1;
            _suppressInitialScrollAnimUntilTick = 0;
        }
    }

    private bool ShouldSuppressInitialScrollAnimation(DocumentViewModel? doc)
        => doc is not null &&
           doc.DocumentId == _suppressInitialScrollAnimDocId &&
           Environment.TickCount64 < _suppressInitialScrollAnimUntilTick;

    /// <summary>
    /// Ensures thumbnail active state, layout metrics, and realized item rasterization are synchronized
    /// when the sidebar pane opens or returns from the settings overlay.
    /// </summary>
    public void RefreshAfterVisibilityRestored()
    {
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        if (ViewModel.CurrentDocument is not null && ViewModel.IsSidebarOpen && !ViewModel.IsSettingsOpen && ViewModel.SidebarTab == Models.SidebarTab.Thumbnails)
        {
            ViewModel.CurrentDocument.SetThumbnailsActive(true, scale);
        }

        double width = ThumbnailsScrollViewer.ActualWidth > 0 ? ThumbnailsScrollViewer.ActualWidth : 260.0;
        UpdateThumbnailSizes(width, force: true);
        UpdateTargetScrollPosition(allowAnimation: false, useCurrentPageIndex: true);

        if (ViewModel.CurrentDocument is { } doc && ViewModel.IsSidebarOpen && !ViewModel.IsSettingsOpen && ViewModel.SidebarTab == Models.SidebarTab.Thumbnails)
        {
            for (int i = 0; i < doc.Thumbnails.Count; i++)
            {
                if (ThumbnailsRepeater.TryGetElement(i) is FrameworkElement realizedEl)
                {
                    realizedEl.DataContext = doc.Thumbnails[i];
                    BindPresenterInElement(realizedEl, doc.Thumbnails[i]);
                    doc.Thumbnails[i].NotifyRealized(scale);
                }
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        UnsubscribeFromDocument();
        CancelPendingInitialReveal(restoreOpacity: true);
        _initialRevealFallbackTimer.Tick -= OnInitialRevealFallbackTimerTick;
        _springVelocity = 0.0;
        _isCatchingUp = false;
        StopSmoothScrollLoop();
        _userScrollDebounceTimer.Stop();
    }

    /// <summary>
    /// Stops active scroll loops and timers immediately when leaving the Thumbnails tab during a slide transition.
    /// </summary>
    internal void PauseForTabSwitch()
    {
        CancelPendingInitialReveal(restoreOpacity: true);
        _springVelocity = 0.0;
        _isCatchingUp = false;
        StopSmoothScrollLoop();
        _userScrollDebounceTimer.Stop();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.CurrentDocument))
        {
            SubscribeToDocument(ViewModel.CurrentDocument);
            PrepareInitialDocumentReveal(ViewModel.CurrentDocument);
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsWindowMinimized))
        {
            if (ViewModel.IsWindowMinimized)
            {
                CancelPendingInitialReveal(restoreOpacity: true);
                _springVelocity = 0.0;
                _isCatchingUp = false;
                StopSmoothScrollLoop();
                _userScrollDebounceTimer.Stop();
            }
            else if (ViewModel.IsSidebarOpen && !ViewModel.IsSettingsOpen && ViewModel.SidebarTab == Models.SidebarTab.Thumbnails)
            {
                RefreshAfterVisibilityRestored();
            }
        }
        else if (e.PropertyName is nameof(ShellViewModel.IsSidebarOpen) or nameof(ShellViewModel.SidebarTab) or nameof(ShellViewModel.IsSettingsOpen))
        {
            if (ViewModel.IsSidebarOpen && !ViewModel.IsSettingsOpen && ViewModel.SidebarTab == Models.SidebarTab.Thumbnails)
            {
                RefreshAfterVisibilityRestored();
            }
        }
    }

    private void SubscribeToDocument(DocumentViewModel? doc)
    {
        if (ReferenceEquals(_observedDocument, doc))
        {
            return;
        }

        UnsubscribeFromDocument();

        if (doc is not null)
        {
            _observedDocument = doc;
            _observedDocument.PropertyChanged += OnDocumentPropertyChanged;
            _observedDocument.UserDocumentScrollInitiated += OnUserDocumentScrollInitiated;
        }
    }

    private void UnsubscribeFromDocument()
    {
        if (_observedDocument is not null)
        {
            _observedDocument.PropertyChanged -= OnDocumentPropertyChanged;
            _observedDocument.UserDocumentScrollInitiated -= OnUserDocumentScrollInitiated;
            _observedDocument = null;
        }
    }

    private void OnUserDocumentScrollInitiated()
    {
        if (!_isPointerDownOnSidebar)
        {
            _isUserInteractingWithSidebar = false;
            _userScrollDebounceTimer.Stop();
        }
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ViewModel.IsSidebarOpen || ViewModel.SidebarTab != Models.SidebarTab.Thumbnails)
        {
            return;
        }

        if (e.PropertyName == nameof(DocumentViewModel.Rotation))
        {
            double width = ThumbnailsScrollViewer.ActualWidth > 0 ? ThumbnailsScrollViewer.ActualWidth : 260.0;
            UpdateThumbnailSizes(width, force: true);
            UpdateTargetScrollPosition(allowAnimation: false, useCurrentPageIndex: true);
        }
        else if (e.PropertyName == nameof(DocumentViewModel.CurrentPageIndex))
        {
            // Selected page changed. In non-continuous mode (e.g. paged or presentation mode), center on the chosen page.
            // In continuous mode, FractionalPageIndex drives smooth, uninterrupted scrolling without boundary stutters.
            if (_observedDocument is not { IsContinuous: true })
            {
                _isUserInteractingWithSidebar = false;
                _userScrollDebounceTimer.Stop();
                bool allowAnim = !ShouldSuppressInitialScrollAnimation(_observedDocument);
                UpdateTargetScrollPosition(allowAnimation: allowAnim, useCurrentPageIndex: true);
            }
        }
        else if (e.PropertyName == nameof(DocumentViewModel.FractionalPageIndex))
        {
            // If the user is actively touching or scrolling the sidebar, do not interrupt or fight their gesture!
            if (_isUserInteractingWithSidebar)
            {
                return;
            }

            bool allowAnim = !ShouldSuppressInitialScrollAnimation(_observedDocument);
            UpdateTargetScrollPosition(allowAnimation: allowAnim, useCurrentPageIndex: false);
        }
    }

    private void OnThumbnailsScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 50.0)
        {
            UpdateThumbnailSizes(e.NewSize.Width, force: false);
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateTargetScrollPosition(allowAnimation: false, useCurrentPageIndex: true);
            });
        }
    }

    private void UpdateThumbnailSizes(double scrollViewerWidth, bool force = false)
    {
        if (ViewModel.CurrentDocument is not { } doc || scrollViewerWidth <= 0 || ThumbnailsLayout is null)
        {
            return;
        }

        bool sameDocAndRot = (_lastSizedDocumentId == doc.DocumentId) && (_lastSizedRotation == doc.Rotation);
        if (!force && sameDocAndRot && Math.Abs(_lastHandledWidth - scrollViewerWidth) < 0.5)
        {
            return;
        }

        _lastHandledWidth = scrollViewerWidth;
        _lastSizedDocumentId = doc.DocumentId;
        _lastSizedRotation = doc.Rotation;

        double horizontalPadding = ThumbnailsScrollViewer.Padding.Left + ThumbnailsScrollViewer.Padding.Right;
        double availableW = Math.Max(80.0, scrollViewerWidth - horizontalPadding - 14.0);

        int numCols = scrollViewerWidth >= TwoColumnThresholdDip ? 2 : 1;

        if (ThumbnailsLayout.MaximumRowsOrColumns != numCols)
        {
            ThumbnailsLayout.MaximumRowsOrColumns = numCols;
        }

        double colSpacing = ThumbnailsLayout.MinColumnSpacing;
        double colWidth = (numCols == 1)
            ? availableW
            : Math.Floor((availableW - colSpacing) / 2.0);

        double maxCardW = (numCols == 1)
            ? Math.Clamp(colWidth - 12.0, 48.0, 190.0)
            : Math.Clamp(colWidth - 8.0, 44.0, 180.0);

        // Allow portrait pages to maintain their full aspect ratio without clipping.
        double maxCardH = Math.Round(maxCardW * 1.48);

        double maxCalculatedH = 0.0;

        for (int i = 0; i < doc.Thumbnails.Count; i++)
        {
            var thumb = doc.Thumbnails[i];
            double aspect = 1.0 / Math.Sqrt(2.0);
            if (i < doc.Pages.Count)
            {
                aspect = DocumentViewModel.GetPageDisplayAspectRatio(doc.Pages[i], doc.Rotation);
            }

            (double w, double h) = DocumentViewModel.ComputeThumbnailBox(aspect, maxCardW, maxCardH);

            thumb.WidthDip = w;
            thumb.HeightDip = h;

            if (ThumbnailsRepeater.TryGetElement(i) is FrameworkElement realizedEl)
            {
                realizedEl.DataContext = thumb;
                BindPresenterInElement(realizedEl, thumb);
            }

            if (h > maxCalculatedH)
            {
                maxCalculatedH = h;
            }
        }

        _currentRowHeight = (maxCalculatedH > 32.0 ? maxCalculatedH : 140.0) + 26.0 + ThumbnailsLayout.MinRowSpacing;
        ThumbnailsLayout.UpdateRowMetrics(doc.Thumbnails);
    }

    private void UpdateTargetScrollPosition(bool allowAnimation = false, bool useCurrentPageIndex = false)
    {
        if (_isPointerDownOnSidebar ||
            _isUserInteractingWithSidebar ||
            !ViewModel.IsSidebarOpen ||
            ViewModel.SidebarTab != Models.SidebarTab.Thumbnails ||
            ViewModel.CurrentDocument is not { PageCount: > 0 } doc ||
            ThumbnailsScrollViewer.ViewportHeight <= 0 ||
            ThumbnailsScrollViewer.ActualWidth < 50.0)
        {
            return;
        }

        double pageProgress = useCurrentPageIndex ? (doc.CurrentPageIndex + 0.5) : doc.FractionalPageIndex;

        ThumbnailsLayout.GetRowVerticalBounds(
            pageProgress,
            _currentRowHeight,
            out double rowCenterY,
            out double rowTop,
            out double rowHeight);

        // 8.0 DIPs is the top padding of ThumbnailsScrollViewer (Padding="16,8,16,8")
        double targetCenterY = 8.0 + rowCenterY;
        double totalH = ThumbnailsLayout.TotalContentHeight;
        double maxScrollY = Math.Max(0.0, totalH > 0
            ? (totalH + 16.0 - ThumbnailsScrollViewer.ViewportHeight)
            : (ThumbnailsScrollViewer.ExtentHeight > 0
                ? (ThumbnailsScrollViewer.ExtentHeight - ThumbnailsScrollViewer.ViewportHeight)
                : ThumbnailsScrollViewer.ScrollableHeight));

        double targetScrollY = Math.Clamp(targetCenterY - (ThumbnailsScrollViewer.ViewportHeight / 2.0), 0, maxScrollY);

        _targetThumbScrollY = targetScrollY;

        if (!allowAnimation)
        {
            _springVelocity = 0.0;
            _isCatchingUp = false;
            _lastProgrammaticScrollY = targetScrollY;
            StopSmoothScrollLoop();
            try
            {
                ThumbnailsScrollViewer.ChangeView(null, targetScrollY, null, disableAnimation: true);
            }
            catch { }
            return;
        }

        double curY = ThumbnailsScrollViewer.VerticalOffset;
        double viewportH = ThumbnailsScrollViewer.ViewportHeight;

        double cardTop = 8.0 + rowTop;
        double cardBottom = cardTop + rowHeight;
        bool isCardVisible = (cardBottom >= curY && cardTop <= curY + viewportH);
        double scrollDistance = Math.Abs(targetScrollY - curY);

        if (!isCardVisible || scrollDistance > 50.0)
        {
            _isCatchingUp = true;
        }

        StartSmoothScrollLoop();
    }

    private void StartSmoothScrollLoop()
    {
        if (!_isRenderingHooked)
        {
            _isRenderingHooked = true;
            _lastSpringTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnCompositionTargetRendering;
        }
    }

    private void StopSmoothScrollLoop()
    {
        if (_isRenderingHooked)
        {
            _isRenderingHooked = false;
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
        }
    }

    private void OnCompositionTargetRendering(object? sender, object e)
    {
        if (ThumbnailsScrollViewer is null ||
            _isPointerDownOnSidebar ||
            _isUserInteractingWithSidebar ||
            !ViewModel.IsSidebarOpen ||
            ViewModel.SidebarTab != Models.SidebarTab.Thumbnails)
        {
            _springVelocity = 0.0;
            _isCatchingUp = false;
            StopSmoothScrollLoop();
            return;
        }

        long currentTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = (double)(currentTimestamp - _lastSpringTimestamp) / System.Diagnostics.Stopwatch.Frequency;
        _lastSpringTimestamp = currentTimestamp;
        dt = Math.Clamp(dt, 0.001, 0.050);

        double curY = ThumbnailsScrollViewer.VerticalOffset;
        double diff = _targetThumbScrollY - curY;

        // When within snapping threshold, place at target and unhook rendering to guarantee 0.0% idle CPU and PSR
        if (Math.Abs(diff) < 0.75 && Math.Abs(_springVelocity) < 2.0)
        {
            _springVelocity = 0.0;
            _isCatchingUp = false;
            try
            {
                ThumbnailsScrollViewer.ChangeView(null, _targetThumbScrollY, null, disableAnimation: true);
            }
            catch { }
            StopSmoothScrollLoop();
            return;
        }

        int pageCount = Math.Max(1, _observedDocument?.PageCount ?? ViewModel.CurrentDocument?.PageCount ?? (int)ReferenceVelocityPageCount);
        double velocityScale = pageCount >= ReferenceVelocityPageCount
            ? (pageCount / ReferenceVelocityPageCount)
            : (0.65 + (0.35 * (pageCount / ReferenceVelocityPageCount)));

        // Balanced micro-bounce (~2.5% overshoot at 30 pages, tapering smoothly toward 0.86 damping on very large documents
        // so high-speed jumps keep a tactile bounce without overshooting multiple thumbnail rows); critically damped during normal reading.
        double catchUpZeta = Math.Min(0.86, 0.76 + (0.03 * Math.Log2(Math.Max(1.0, velocityScale))));
        double omega = _isCatchingUp ? 13.8 : 19.0;
        double zeta = _isCatchingUp ? catchUpZeta : 1.0;

        double accel = (omega * omega * diff) - (2.0 * zeta * omega * _springVelocity);
        _springVelocity += accel * dt;
        double maxVelocity = BaseMaxSpringVelocityDipPerSec * velocityScale;
        _springVelocity = Math.Clamp(_springVelocity, -maxVelocity, maxVelocity);

        double nextY = curY + (_springVelocity * dt);

        if (_isCatchingUp && Math.Abs(diff) < 1.0 && Math.Abs(_springVelocity) < 5.0)
        {
            _isCatchingUp = false;
        }

        double totalH = ThumbnailsLayout?.TotalContentHeight ?? 0.0;
        double maxScroll = Math.Max(ThumbnailsScrollViewer.ScrollableHeight,
            totalH > 0 ? (totalH + 16.0 - ThumbnailsScrollViewer.ViewportHeight) : 0.0);
        double clampedY = maxScroll > 0 ? Math.Clamp(nextY, 0.0, maxScroll) : Math.Max(0.0, nextY);
        if (Math.Abs(clampedY - nextY) > 0.01 &&
            ((clampedY <= 0.0 && _targetThumbScrollY <= 0.5) ||
             (maxScroll > 0 && clampedY >= maxScroll && _targetThumbScrollY >= maxScroll - 0.5)))
        {
            _springVelocity = 0.0;
        }

        _lastProgrammaticScrollY = clampedY;

        try
        {
            ThumbnailsScrollViewer.ChangeView(null, clampedY, null, disableAnimation: true);
        }
        catch
        {
            StopSmoothScrollLoop();
        }
    }

    private void OnThumbnailsPointerEntered(object sender, PointerRoutedEventArgs e)
    {
    }

    private void OnThumbnailsPointerExited(object sender, PointerRoutedEventArgs e)
    {
    }

    private void OnThumbnailsPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _suppressInitialScrollAnimUntilTick = 0;
        _isPointerDownOnSidebar = true;
        _isUserInteractingWithSidebar = true;
        _springVelocity = 0.0;
        _isCatchingUp = false;
        _lastProgrammaticScrollY = -1;
        _userScrollDebounceTimer.Stop();
        StopSmoothScrollLoop();
    }

    private void OnThumbnailsPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _isPointerDownOnSidebar = false;
        if (_isUserInteractingWithSidebar)
        {
            _userScrollDebounceTimer.Stop();
            _userScrollDebounceTimer.Start();
        }
    }

    private void OnThumbnailsPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _isPointerDownOnSidebar = false;
        if (_isUserInteractingWithSidebar)
        {
            _userScrollDebounceTimer.Stop();
            _userScrollDebounceTimer.Start();
        }
    }

    private void OnThumbnailsPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isPointerDownOnSidebar = false;
        if (_isUserInteractingWithSidebar)
        {
            _userScrollDebounceTimer.Stop();
            _userScrollDebounceTimer.Start();
        }
    }

    private void OnThumbnailsPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        _suppressInitialScrollAnimUntilTick = 0;
        _isUserInteractingWithSidebar = true;
        _springVelocity = 0.0;
        _isCatchingUp = false;
        _lastProgrammaticScrollY = -1;
        StopSmoothScrollLoop();
        _userScrollDebounceTimer.Stop();
        _userScrollDebounceTimer.Start();
    }

    private void OnThumbnailsScrollViewerViewChanging(object? sender, ScrollViewerViewChangingEventArgs e)
    {
        // Ignore ViewChanging raised by our own instant ChangeView(..., disableAnimation: true) snap
        // or by initial layout clamping before the user interacts with the sidebar.
        if ((!_isRenderingHooked &&
             _lastProgrammaticScrollY >= 0 &&
             Math.Abs(e.NextView.VerticalOffset - _lastProgrammaticScrollY) <= 1.5) ||
            (!_isPointerDownOnSidebar && ShouldSuppressInitialScrollAnimation(_observedDocument)))
        {
            return;
        }

        // If the new offset differs from what we programmatically asked for, the user is scrolling the sidebar directly
        if (!_isRenderingHooked || Math.Abs(e.NextView.VerticalOffset - _lastProgrammaticScrollY) > 1.5)
        {
            _isUserInteractingWithSidebar = true;
            _springVelocity = 0.0;
            _isCatchingUp = false;
            StopSmoothScrollLoop();
            _userScrollDebounceTimer.Stop();
            _userScrollDebounceTimer.Start();
        }
    }

    private void OnThumbnailsScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_isRenderingHooked)
        {
            if (e.IsIntermediate)
            {
                _isUserInteractingWithSidebar = true;
                _userScrollDebounceTimer.Stop();
                _userScrollDebounceTimer.Start();
            }
            else
            {
                _userScrollDebounceTimer.Stop();
                _userScrollDebounceTimer.Start();
            }
        }
    }

    private void OnUserScrollDebounceTimerTick(object? sender, object e)
    {
        _userScrollDebounceTimer.Stop();
        _isUserInteractingWithSidebar = false;
    }

    private void OnThumbnailTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel.CurrentDocument is null)
        {
            return;
        }

        ThumbnailItemViewModel? targetItem = null;
        if (sender is FrameworkElement fe)
        {
            targetItem = fe.DataContext as ThumbnailItemViewModel;
            if (targetItem is null)
            {
                int index = ThumbnailsRepeater.GetElementIndex(fe);
                if (index >= 0 && index < ViewModel.CurrentDocument.Thumbnails.Count)
                {
                    targetItem = ViewModel.CurrentDocument.Thumbnails[index];
                }
            }
        }

        if (targetItem is not null)
        {
            _suppressInitialScrollAnimUntilTick = 0;
            _isPointerDownOnSidebar = false;
            _isUserInteractingWithSidebar = false;
            _springVelocity = 0.0;
            _isCatchingUp = false;
            _userScrollDebounceTimer.Stop();
            StopSmoothScrollLoop();
            ViewModel.CurrentDocument.GoToPage(targetItem.PageIndex);
            UpdateTargetScrollPosition(allowAnimation: true, useCurrentPageIndex: true);
        }
    }

    private void OnThumbnailsElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (ViewModel.CurrentDocument is not null && args.Index >= 0 && args.Index < ViewModel.CurrentDocument.Thumbnails.Count)
        {
            var thumbnail = ViewModel.CurrentDocument.Thumbnails[args.Index];
            if (args.Element is FrameworkElement fe)
            {
                fe.DataContext = thumbnail;
                BindPresenterInElement(fe, thumbnail);
            }

            if (!_suppressThumbnailRealization)
            {
                double scale = XamlRoot?.RasterizationScale ?? 1.0;
                thumbnail.NotifyRealized(scale);
            }
        }
    }

    private static void BindPresenterInElement(DependencyObject parent, ThumbnailItemViewModel thumbnail)
    {
        if (parent is FrameworkElement rootFe)
        {
            Microsoft.UI.Xaml.Markup.XamlBindingHelper.GetDataTemplateComponent(rootFe)?.ProcessBindings(thumbnail, thumbnail.PageIndex, 0, out _);
            if (rootFe is Panel rootPanel && rootPanel.Children.Count > 0 && rootPanel.Children[0] is Border cardBorder)
            {
                cardBorder.Width = thumbnail.WidthDip;
                cardBorder.Height = thumbnail.HeightDip;

                if (cardBorder.Child is Panel cardGrid)
                {
                    for (int c = 0; c < cardGrid.Children.Count; c++)
                    {
                        if (cardGrid.Children[c] is WinPDF.Controls.ThumbnailPresenter presenter)
                        {
                            if (!ReferenceEquals(presenter.Item, thumbnail))
                            {
                                presenter.Item = thumbnail;
                            }

                            presenter.IsNightMode = thumbnail.IsNightMode;
                            presenter.SyncCardDimensions();
                            return;
                        }
                    }
                }
            }
        }

        BindPresenterRecursive(parent, thumbnail);
    }

    private static void BindPresenterRecursive(DependencyObject parent, ThumbnailItemViewModel thumbnail)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is WinPDF.Controls.ThumbnailPresenter presenter)
            {
                if (!ReferenceEquals(presenter.Item, thumbnail))
                {
                    presenter.Item = thumbnail;
                }

                presenter.IsNightMode = thumbnail.IsNightMode;
                presenter.SyncCardDimensions();
                return;
            }

            BindPresenterRecursive(child, thumbnail);
        }
    }

    private static void ClearPresenterRecursive(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is WinPDF.Controls.ThumbnailPresenter presenter)
            {
                presenter.Item = null;
                return;
            }

            ClearPresenterRecursive(child);
        }
    }

    private void OnThumbnailsElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is FrameworkElement fe)
        {
            if (fe.DataContext is ThumbnailItemViewModel thumbnail)
            {
                thumbnail.NotifyRecycled();
            }
            else if (ViewModel.CurrentDocument is not null)
            {
                int index = ThumbnailsRepeater.GetElementIndex(fe);
                if (index >= 0 && index < ViewModel.CurrentDocument.Thumbnails.Count)
                {
                    ViewModel.CurrentDocument.Thumbnails[index].NotifyRecycled();
                }
            }

            ClearPresenterRecursive(fe);
            fe.DataContext = null;
        }
    }
}
