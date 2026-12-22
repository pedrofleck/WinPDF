using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Printing;
using Windows.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Printing;
using WinPDF.Controls;
using WinPDF.Helpers;
using WinPDF.Models;
using WinPDF.Rendering;
using WinPDF.Services;
using WinPDF.ViewModels;

namespace WinPDF.Views;

/// <summary>
/// Page hosting the responsive document canvas, unified scroll viewer, and floating overlays.
/// </summary>
public sealed partial class DocumentView : Page
{


    private const double DocumentRepeaterMarginDip = 16.0;
    private static readonly TimeSpan ViewportDebounceInterval = TimeSpan.FromMilliseconds(85);
    private static readonly TimeSpan IntermediateScrollSettleInterval = TimeSpan.FromMilliseconds(400);

    private readonly HashSet<PdfPageCanvas> _activeCanvases = new();
    private readonly DispatcherTimer _presentationHideTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _topNotificationTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _viewportDebounceTimer = new() { Interval = ViewportDebounceInterval };
    private readonly DispatcherTimer _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly IPdfService _pdfService;
    private readonly IWindowContext _windowContext;
    private readonly PdfCanvasHost _canvasHost;
    private DocumentViewModel? _observedDocument;
    private bool _isProgrammaticPageScroll;
    private bool _isUpdatingPageFromScroll;
    private bool _isApplyingZoom;
    private bool _isUpdatingZoomFromScrollViewer;
    private bool _isUpdatingSliderFromZoom;
    private bool _isPageBoxEditing;
    private bool _isFittedVertically;
    private Size _lastHandledScrollViewerSize;
    private bool _isApplyingFitZoom;
    private bool _pendingFitHorizontalOnLayout;
    private bool _pendingFitVerticalOnLayout;
    private bool _isSwitchingMode;
    private bool _isRestoringFromPresentation;
    private bool _wasInPresentationMode;
    private bool _prePresentationFittedVertically;
    private double _prePresentationZoom = 1.0;
    private double _currentSidebarWidthDip = 260.0;
    private bool _isHorizontalPushAnimating;
    private UIElement? _hookedScrollTemplateRoot;
    private PointerEventHandler? _wheelHandler;
    private Storyboard? _transitionStoryboard;
    private Storyboard? _searchBarStoryboard;
    private Storyboard? _annotationToolbarStoryboard;
    private Storyboard? _horizontalPushStoryboard;
    private Storyboard? _statusBarCompactStoryboard;
    private bool _lastStatusBarCompact;
    private bool _isPreparedForWindowClose;

    private bool IsStatusBarCompact => ViewModel.IsCompactChrome || ViewModel.IsDocumentAreaNarrow;
    private double _statusBarMetadataExpandedWidth = 148.0;
    private double _statusBarPresentationExpandedWidth = 68.0;
    private bool _isAutoScrolling;
    private bool _autoScrollMiddleButtonDown;
    private long _autoScrollStartTimestamp;
    private long _lastAutoScrollRenderTicks;
    private long _lastAutoScrollPageFlipTicks;
    private Point _autoScrollAnchorPoint;
    private Point _autoScrollCurrentPoint;
    private double _autoScrollAccumulatedX;
    private double _autoScrollAccumulatedY;
    private bool _isAutoScrollRenderingSubscribed;
    private PointerEventHandler? _autoScrollPointerPressedHandler;
    private PointerEventHandler? _autoScrollPointerMovedHandler;
    private PointerEventHandler? _autoScrollPointerReleasedHandler;


    private Point _lastMousePointerPosition;
    private bool _hasLastMousePointerPosition;
    private PointerRoutedEventArgs? _lastProcessedWheelEventArgs;
    private bool _isSmoothZoomRenderingSubscribed;
    private double _smoothZoomStartFactor = 1.0;
    private double _smoothZoomCurrentFactor = 1.0;
    private double _smoothZoomTargetFactor;
    private double _smoothZoomStartOffsetX;
    private double _smoothZoomStartOffsetY;
    private double _smoothZoomTargetOffsetX;
    private double _smoothZoomTargetOffsetY;
    private double _smoothZoomContentBaseX;
    private double _smoothZoomContentBaseY;
    private double _smoothZoomUnzoomedW;
    private double _smoothZoomUnzoomedH;
    private double _smoothZoomViewportW;
    private double _smoothZoomViewportH;
    private double _smoothZoomDocOffsetDip;
    private long _smoothZoomAnimStartTicks;
    private double _smoothZoomAnimDurationSec = 0.25;
    private Point _smoothZoomPivotPoint;
    private long _lastSmoothZoomRenderTicks;
    private bool _hasInteractiveViewportState;
    private double _interactiveZoomFactor = 1.0;
    private double _interactiveOffsetX;
    private double _interactiveOffsetY;
    private bool _isInteractiveViewportFlushSubscribed;
    private bool _isMouseButtonDown;
    private long _crossPageSelectionSessionId;
    private bool _isCrossPageSelectionInFlight;
    private bool _hasPendingCrossPageSelection;
    private Point _pendingCrossPageRootPoint;
    private Point _selDragLastRootPoint = new(-10000, -10000);
    private PdfPageCanvas? _selDragSourceCanvas;
    private long _selDragSourceSessionId;
    private int _selDragAnchorPageIndex = -1;
    private int _selDragAnchorCharIndex = -1;
    private System.Numerics.Vector2 _selDragAnchorPdfPt;
    private PdfSelectionAnchorClamp _selDragClampMode;
    private int _selDragInitWordPageIndex = -1;
    private int _selDragInitWordStart = -1;
    private int _selDragInitWordEnd = -1;
    private int _selDragLastActivePageIndex = -1;
    private int _selDragLastActiveCharIndex = -2;
    private bool _selDragIsTouchMode;
    private bool _isMouseCrossPageDragActive;
    private bool _isSelectionAutoScrollSubscribed;
    private long _lastSelectionAutoScrollTicks;
    private Point _selectionAutoScrollPointerRoot;



    /// <summary>Gets the localized page prefix text.</summary>
    public string PagePrefixText => ResourceStrings.Get(ResourceKeys.StatusBarPagePrefix);

    /// <summary>Gets the localized page box tooltip.</summary>
    public string PageBoxToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarPageBoxToolTip);

    /// <summary>Gets the localized format tooltip.</summary>
    public string FormatToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarFormatToolTip);

    /// <summary>Gets the localized document properties tooltip.</summary>
    public string PropertiesToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarPropertiesToolTip);

    /// <summary>Gets the localized two-page toggle tooltip.</summary>
    public string DoublePageToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarDoublePageToolTip);

    /// <summary>Gets the localized continuous scroll toggle tooltip.</summary>
    public string ContinuousToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarContinuousToolTip);

    /// <summary>Gets the localized fit vertical tooltip.</summary>
    public string FitVerticalToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarFitVerticalToolTip);

    /// <summary>Gets the localized fit horizontal tooltip.</summary>
    public string FitHorizontalToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarFitHorizontalToolTip);

    /// <summary>Gets the localized zoom preset tooltip.</summary>
    public string ZoomPresetToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarZoomPresetToolTip);

    /// <summary>Gets the localized zoom out tooltip.</summary>
    public string ZoomOutToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarZoomOutToolTip);

    /// <summary>Gets the localized zoom slider tooltip.</summary>
    public string ZoomSliderToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarZoomSliderToolTip);

    /// <summary>Gets the localized zoom in tooltip.</summary>
    public string ZoomInToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarZoomInToolTip);

    /// <summary>Gets the localized slideshow presentation tooltip.</summary>
    public string SlideshowToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarSlideshowToolTip);

    /// <summary>Gets the localized full screen toggle tooltip.</summary>
    public string FullScreenToolTipText => ResourceStrings.Get(ResourceKeys.StatusBarFullScreenToolTip);

    /// <summary>Gets the localized exit presentation button text.</summary>
    public string ExitPresentationText => ResourceStrings.Get(ResourceKeys.PresentationExitButton);

    /// <summary>
    /// Gets the shell view model.
    /// </summary>
    public ShellViewModel ViewModel { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentView"/> class.
    /// </summary>
    public DocumentView()
        : this(
            App.CurrentApp.WindowManager.ActiveSession?.ShellViewModel
                ?? throw new InvalidOperationException("No active window session."),
            App.CurrentApp.WindowManager.ActiveSession?.WindowContext
                ?? throw new InvalidOperationException("No active window session."))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentView"/> class bound to a specific window session.
    /// </summary>
    /// <param name="viewModel">The owning window's shell view model.</param>
    /// <param name="windowContext">The owning window's UI context.</param>
    public DocumentView(ShellViewModel viewModel, IWindowContext windowContext)
    {
        NavigationCacheMode = NavigationCacheMode.Required;
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _windowContext = windowContext ?? throw new ArgumentNullException(nameof(windowContext));
        _pdfService = App.CurrentApp.Services.GetRequiredService<IPdfService>();
        _canvasHost = new PdfCanvasHost(ViewModel, () => ViewModel.CurrentDocument);
        PdfCanvasHost.SetHost(this, _canvasHost);
        _currentSidebarWidthDip = Math.Clamp(ViewModel.SettingsService.Settings.SidebarWidth, 230.0, 480.0);
        InitializeComponent();
        AdjacentLeftPageCanvas.CanvasHost = _canvasHost;
        AdjacentRightPageCanvas.CanvasHost = _canvasHost;
        InitializeAnnotationUiText();

        _wheelHandler = new PointerEventHandler(OnScrollViewerPointerWheelChanged);
        _autoScrollPointerPressedHandler = new PointerEventHandler(OnViewerAutoScrollPointerPressed);
        _autoScrollPointerMovedHandler = new PointerEventHandler(OnViewerAutoScrollPointerMoved);
        _autoScrollPointerReleasedHandler = new PointerEventHandler(OnViewerAutoScrollPointerReleased);
        _slideSwipePointerPressedHandler = new PointerEventHandler(OnSlideSwipePointerPressed);
        _slideSwipePointerMovedHandler = new PointerEventHandler(OnSlideSwipePointerMoved);
        _slideSwipePointerReleasedHandler = new PointerEventHandler(OnSlideSwipePointerReleased);
        _slideSwipePointerCanceledHandler = new PointerEventHandler(OnSlideSwipePointerCanceled);
        _slideSwipePointerCaptureLostHandler = new PointerEventHandler(OnSlideSwipePointerCaptureLost);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerPressedEvent, _autoScrollPointerPressedHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerMovedEvent, _autoScrollPointerMovedHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerReleasedEvent, _autoScrollPointerReleasedHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerPressedEvent, _slideSwipePointerPressedHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerMovedEvent, _slideSwipePointerMovedHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerReleasedEvent, _slideSwipePointerReleasedHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerCanceledEvent, _slideSwipePointerCanceledHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerCaptureLostEvent, _slideSwipePointerCaptureLostHandler, true);
        ScrollViewerContentRoot.AddHandler(UIElement.ManipulationStartingEvent, new ManipulationStartingEventHandler(OnSlideSwipeManipulationStarting), true);
        ScrollViewerContentRoot.AddHandler(UIElement.ManipulationStartedEvent, new ManipulationStartedEventHandler(OnSlideSwipeManipulationStarted), true);
        ScrollViewerContentRoot.AddHandler(UIElement.ManipulationDeltaEvent, new ManipulationDeltaEventHandler(OnSlideSwipeManipulationDelta), true);
        ScrollViewerContentRoot.AddHandler(UIElement.ManipulationCompletedEvent, new ManipulationCompletedEventHandler(OnSlideSwipeManipulationCompleted), true);
        ScrollViewerContentRoot.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ScrollViewerInnerGrid.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ContinuousPagesRepeater.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        PrevPageZone.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        NextPageZone.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ExitPresentationTopZone.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        TouchShapeDrawOverlay.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        TouchInkDrawOverlay.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        TouchHighlightDrawOverlay.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ContinuousScrollViewer.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ContinuousScrollViewer.SizeChanged += OnScrollViewerSizeChanged;

        _presentationHideTimer.Tick += OnPresentationHideTimerTick;
        _topNotificationTimer.Tick += OnTopNotificationTimerTick;
        _viewportDebounceTimer.Tick += OnViewportDebounceTimerTick;
        _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;
        _touchpadSwipeEndTimer.Tick += OnTouchpadSwipeEndTimerTick;
        _touchScrollHideTimer.Tick += OnTouchScrollHideTimerTick;
        _touchScrollCollapseTimer.Tick += OnTouchScrollCollapseTimerTick;

        _canvasHost.CanvasLoaded += OnCanvasLoaded;
        _canvasHost.CanvasUnloaded += OnCanvasUnloaded;
        _canvasHost.TouchSelectionStarted += OnCanvasTouchSelectionStarted;
        _canvasHost.TouchSelectionEnded += OnCanvasTouchSelectionEnded;
        _canvasHost.TouchSelectionCompleted += OnCanvasTouchSelectionCompleted;
        _canvasHost.TouchAnnotationDragStarted += OnCanvasTouchAnnotationDragStarted;
        _canvasHost.TouchAnnotationDragEnded += OnCanvasTouchAnnotationDragEnded;
        _canvasHost.TouchDoubleTapZoomRequested += OnCanvasTouchDoubleTapZoomRequested;
        _canvasHost.TouchSelectionDismissRequested += OnCanvasTouchSelectionDismissRequested;
        _canvasHost.SelectionDragUpdated += OnCanvasSelectionDragUpdated;
        _canvasHost.SelectionDragCompleted += OnCanvasSelectionDragCompleted;
        _canvasHost.SelectionDragCanceled += OnCanvasSelectionDragCanceled;
        _canvasHost.AnnotationClicked += OnCanvasAnnotationClicked;
        _canvasHost.SignatureClicked += OnCanvasSignatureClicked;
        _canvasHost.TouchEmptyHoldRequested += OnCanvasTouchEmptyHoldRequested;
        _canvasHost.PlaceTextNoteRequested += OnCanvasPlaceTextNoteRequested;
        _canvasHost.PlaceTextBoxRequested += OnCanvasPlaceTextBoxRequested;
        _canvasHost.PlaceImageRequested += OnCanvasPlaceImageRequested;
        _canvasHost.ShapeCompleted += OnCanvasShapeCompleted;
        _canvasHost.TouchShapeDrawStarted += OnCanvasTouchShapeDrawStarted;
        _canvasHost.TouchShapeDrawEnded += OnCanvasTouchShapeDrawEnded;
        _canvasHost.AnnotationMoved += OnCanvasAnnotationMoved;
        _canvasHost.MultiAnnotationsMoved += OnCanvasMultiAnnotationsMoved;
        _canvasHost.AnnotationResized += OnCanvasAnnotationResized;
        _canvasHost.DirectStylusStrokeCompleted += OnCanvasDirectStylusStrokeCompleted;
        _canvasHost.DirectStylusEraseSegment += OnCanvasDirectStylusEraseSegment;
        _canvasHost.MouseClickedOnPage -= OnCanvasMouseClickedOnPage;
        _canvasHost.MouseClickedOnPage += OnCanvasMouseClickedOnPage;
        AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(OnDocumentViewKeyUp), true);
        _canvasHost.IsSingleTouchViewerManipulating = () => _isManipulatingSlideSwipe && _activeTouchPointers.Count <= 1;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <inheritdoc/>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ShellViewModel vm)
        {
            ViewModel = vm;
        }

        if (ViewModel.CurrentDocument is not null && (ViewModel.CurrentDocument.LastVerticalOffset > 0 || ViewModel.CurrentDocument.LastHorizontalOffset > 0))
        {
            ContinuousScrollViewer.ChangeView(
                ViewModel.CurrentDocument.LastHorizontalOffset,
                ViewModel.CurrentDocument.LastVerticalOffset,
                (float)ViewModel.CurrentDocument.ZoomFactor,
                disableAnimation: true);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureScrollViewerWheelHook();
        EnsureTouchpadRawInputHook();
        _canvasHost.CanvasLoaded -= OnCanvasLoaded;
        _canvasHost.CanvasLoaded += OnCanvasLoaded;
        _canvasHost.CanvasUnloaded -= OnCanvasUnloaded;
        _canvasHost.CanvasUnloaded += OnCanvasUnloaded;
        _canvasHost.TouchSelectionStarted -= OnCanvasTouchSelectionStarted;
        _canvasHost.TouchSelectionStarted += OnCanvasTouchSelectionStarted;
        _canvasHost.TouchSelectionEnded -= OnCanvasTouchSelectionEnded;
        _canvasHost.TouchSelectionEnded += OnCanvasTouchSelectionEnded;
        _canvasHost.TouchSelectionCompleted -= OnCanvasTouchSelectionCompleted;
        _canvasHost.TouchSelectionCompleted += OnCanvasTouchSelectionCompleted;
        _canvasHost.TouchAnnotationDragStarted -= OnCanvasTouchAnnotationDragStarted;
        _canvasHost.TouchAnnotationDragStarted += OnCanvasTouchAnnotationDragStarted;
        _canvasHost.TouchAnnotationDragEnded -= OnCanvasTouchAnnotationDragEnded;
        _canvasHost.TouchAnnotationDragEnded += OnCanvasTouchAnnotationDragEnded;
        _canvasHost.TouchDoubleTapZoomRequested -= OnCanvasTouchDoubleTapZoomRequested;
        _canvasHost.TouchDoubleTapZoomRequested += OnCanvasTouchDoubleTapZoomRequested;
        _canvasHost.TouchSelectionDismissRequested -= OnCanvasTouchSelectionDismissRequested;
        _canvasHost.TouchSelectionDismissRequested += OnCanvasTouchSelectionDismissRequested;
        _canvasHost.SelectionDragUpdated -= OnCanvasSelectionDragUpdated;
        _canvasHost.SelectionDragUpdated += OnCanvasSelectionDragUpdated;
        _canvasHost.SelectionDragCompleted -= OnCanvasSelectionDragCompleted;
        _canvasHost.SelectionDragCompleted += OnCanvasSelectionDragCompleted;
        _canvasHost.SelectionDragCanceled -= OnCanvasSelectionDragCanceled;
        _canvasHost.SelectionDragCanceled += OnCanvasSelectionDragCanceled;
        _canvasHost.AnnotationClicked -= OnCanvasAnnotationClicked;
        _canvasHost.AnnotationClicked += OnCanvasAnnotationClicked;
        _canvasHost.SignatureClicked -= OnCanvasSignatureClicked;
        _canvasHost.SignatureClicked += OnCanvasSignatureClicked;
        _canvasHost.TouchEmptyHoldRequested -= OnCanvasTouchEmptyHoldRequested;
        _canvasHost.TouchEmptyHoldRequested += OnCanvasTouchEmptyHoldRequested;
        _canvasHost.PlaceTextNoteRequested -= OnCanvasPlaceTextNoteRequested;
        _canvasHost.PlaceTextNoteRequested += OnCanvasPlaceTextNoteRequested;
        _canvasHost.PlaceTextBoxRequested -= OnCanvasPlaceTextBoxRequested;
        _canvasHost.PlaceTextBoxRequested += OnCanvasPlaceTextBoxRequested;
        _canvasHost.PlaceImageRequested -= OnCanvasPlaceImageRequested;
        _canvasHost.PlaceImageRequested += OnCanvasPlaceImageRequested;
        _canvasHost.ShapeCompleted -= OnCanvasShapeCompleted;
        _canvasHost.ShapeCompleted += OnCanvasShapeCompleted;
        _canvasHost.TouchShapeDrawStarted -= OnCanvasTouchShapeDrawStarted;
        _canvasHost.TouchShapeDrawStarted += OnCanvasTouchShapeDrawStarted;
        _canvasHost.TouchShapeDrawEnded -= OnCanvasTouchShapeDrawEnded;
        _canvasHost.TouchShapeDrawEnded += OnCanvasTouchShapeDrawEnded;
        _canvasHost.AnnotationMoved -= OnCanvasAnnotationMoved;
        _canvasHost.AnnotationMoved += OnCanvasAnnotationMoved;
        _canvasHost.MultiAnnotationsMoved -= OnCanvasMultiAnnotationsMoved;
        _canvasHost.MultiAnnotationsMoved += OnCanvasMultiAnnotationsMoved;
        _canvasHost.AnnotationResized -= OnCanvasAnnotationResized;
        _canvasHost.AnnotationResized += OnCanvasAnnotationResized;
        _canvasHost.DirectStylusStrokeCompleted -= OnCanvasDirectStylusStrokeCompleted;
        _canvasHost.DirectStylusStrokeCompleted += OnCanvasDirectStylusStrokeCompleted;
        _canvasHost.DirectStylusEraseSegment -= OnCanvasDirectStylusEraseSegment;
        _canvasHost.DirectStylusEraseSegment += OnCanvasDirectStylusEraseSegment;
        _canvasHost.MouseClickedOnPage -= OnCanvasMouseClickedOnPage;
        _canvasHost.MouseClickedOnPage += OnCanvasMouseClickedOnPage;
        _canvasHost.IsSingleTouchViewerManipulating = () => _isManipulatingSlideSwipe && _activeTouchPointers.Count <= 1;
        _presentationHideTimer.Tick -= OnPresentationHideTimerTick;
        _presentationHideTimer.Tick += OnPresentationHideTimerTick;
        _topNotificationTimer.Tick -= OnTopNotificationTimerTick;
        _topNotificationTimer.Tick += OnTopNotificationTimerTick;
        _viewportDebounceTimer.Tick -= OnViewportDebounceTimerTick;
        _viewportDebounceTimer.Tick += OnViewportDebounceTimerTick;
        _searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;
        _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;
        _touchpadSwipeEndTimer.Tick -= OnTouchpadSwipeEndTimerTick;
        _touchpadSwipeEndTimer.Tick += OnTouchpadSwipeEndTimerTick;
        _touchScrollHideTimer.Tick -= OnTouchScrollHideTimerTick;
        _touchScrollHideTimer.Tick += OnTouchScrollHideTimerTick;
        _touchScrollCollapseTimer.Tick -= OnTouchScrollCollapseTimerTick;
        _touchScrollCollapseTimer.Tick += OnTouchScrollCollapseTimerTick;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.SearchFocusRequested -= OnSearchFocusRequested;
        ViewModel.SearchFocusRequested += OnSearchFocusRequested;
        ViewModel.NotificationRequested -= OnNotificationRequested;
        ViewModel.NotificationRequested += OnNotificationRequested;
        ViewModel.DefaultZoomPreferenceChanged -= OnDefaultZoomPreferenceChanged;
        ViewModel.DefaultZoomPreferenceChanged += OnDefaultZoomPreferenceChanged;
        ViewModel.PrintRequested -= OnPrintRequestedAsync;
        ViewModel.PrintRequested += OnPrintRequestedAsync;
        ViewModel.BackgroundTrimRequested -= OnBackgroundTrimRequested;
        ViewModel.BackgroundTrimRequested += OnBackgroundTrimRequested;
        SubscribeToDocument(ViewModel.CurrentDocument);

        if (ViewModel.TryConsumePendingNotification(out string title, out string message))
        {
            ShowTopNotification(title, message);
        }

        SyncPaneOffsetsImmediate();
        SyncTabBarTopOffset();
        _lastStatusBarCompact = IsStatusBarCompact;
        ApplyStatusBarCompactStateImmediate(_lastStatusBarCompact);

        if (ViewModel.CurrentDocument is { } loadedDoc)
        {
            SyncPagedScrollViewerModes();
            if (ViewModel.SelectedTab is { HasInitializedViewport: true })
            {
                if (DocumentAreaGrid is not null)
                {
                    DocumentAreaGrid.Opacity = 1.0;
                }

                if (DocumentAreaTransform is not null)
                {
                    DocumentAreaTransform.TranslateY = 0.0;
                }

                double targetH = loadedDoc.LastHorizontalOffset;
                double targetV = loadedDoc.LastVerticalOffset;
                float targetZoom = (float)Math.Clamp(loadedDoc.ZoomFactor, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);
                ContinuousScrollViewer.ChangeView(targetH, targetV, targetZoom, disableAnimation: true);
                UpdateViewportPages(targetZoom);
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (ReferenceEquals(ViewModel.CurrentDocument, loadedDoc))
                    {
                        ContinuousScrollViewer.ChangeView(targetH, targetV, targetZoom, disableAnimation: true);
                        UpdateViewportPages(targetZoom);
                        ReturnFocusToViewer();
                    }
                });
            }
            else
            {
                UpdateViewportPages(loadedDoc.ZoomFactor);
            }
        }

        SyncActiveShapeUi();
        SyncActiveEraserUi();
        SyncStrokeThicknessUi();
        SyncTouchShapeDrawOverlayVisibility();
        SyncTouchInkDrawOverlayVisibility();
        SyncTouchHighlightDrawOverlayVisibility();
        if (FloatingSearchBar is not null)
        {
            FloatingSearchBar.Visibility = ViewModel.IsSearchOpen ? Visibility.Visible : Visibility.Collapsed;
        }

        if (FloatingAnnotationToolbar is not null)
        {
            FloatingAnnotationToolbar.Visibility = ViewModel.IsAnnotationToolbarOpen ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void EnsureScrollViewerWheelHook()
    {
        if (_wheelHandler is null)
        {
            return;
        }

        ContinuousScrollViewer.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(ContinuousScrollViewer) > 0 &&
            VisualTreeHelper.GetChild(ContinuousScrollViewer, 0) is UIElement templateRoot &&
            !ReferenceEquals(_hookedScrollTemplateRoot, templateRoot))
        {
            if (_hookedScrollTemplateRoot is not null)
            {
                _hookedScrollTemplateRoot.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
            }

            _hookedScrollTemplateRoot = templateRoot;
            _hookedScrollTemplateRoot.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CleanupForTeardown();
    }

    /// <summary>
    /// Deterministically stops timers, raw-input hooks, and Win2D page canvases when the owning window is closing.
    /// </summary>
    public void PrepareForWindowClose()
    {
        if (_isPreparedForWindowClose)
        {
            return;
        }

        _isPreparedForWindowClose = true;
        CleanupForTeardown();

        foreach (PdfPageCanvas canvas in _activeCanvases.ToArray())
        {
            canvas.DetachForWindowClose();
        }

        _activeCanvases.Clear();
        AdjacentLeftPageCanvas?.DetachForWindowClose();
        AdjacentRightPageCanvas?.DetachForWindowClose();
    }

    private void CleanupForTeardown()
    {
        _presentationHideTimer.Stop();
        _presentationHideTimer.Tick -= OnPresentationHideTimerTick;
        _topNotificationTimer.Stop();
        _topNotificationTimer.Tick -= OnTopNotificationTimerTick;
        _viewportDebounceTimer.Stop();
        _viewportDebounceTimer.Tick -= OnViewportDebounceTimerTick;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;
        _touchpadSwipeEndTimer.Stop();
        _touchpadSwipeEndTimer.Tick -= OnTouchpadSwipeEndTimerTick;
        _touchScrollHideTimer.Stop();
        _touchScrollHideTimer.Tick -= OnTouchScrollHideTimerTick;
        _touchScrollCollapseTimer.Stop();
        _touchScrollCollapseTimer.Tick -= OnTouchScrollCollapseTimerTick;
        HideTouchScrollScrubberImmediate();
        HideTouchSelectionFlyout();
        CancelInteractiveSlideSwipeImmediate();
        CancelTouchSelectionHandleDragImmediate();
        CancelTouchAnnotationMoveHandleDragImmediate();
        CancelTouchAnnotationResizeHandleDragImmediate();
        ResetTouchShapeOverlayState();
        StopTouchAnnotPanPolling();
        _activeTouchSelectingCanvas = null;
        _activeTouchShapeCanvas = null;
        _touchShapePointerId = 0;
        _activeTouchDraggingAnnotCanvas = null;
        _touchDragAnnotPointerId = 0;
        _touchAnnotPanPointerId = 0;
        _firstTouchPointer = null;
        _activeTouchPointers.Clear();
        _canvasHost.IsSingleTouchViewerManipulating = null;
        _canvasHost.CanvasLoaded -= OnCanvasLoaded;
        _canvasHost.CanvasUnloaded -= OnCanvasUnloaded;
        _canvasHost.TouchSelectionStarted -= OnCanvasTouchSelectionStarted;
        _canvasHost.TouchSelectionEnded -= OnCanvasTouchSelectionEnded;
        _canvasHost.TouchSelectionCompleted -= OnCanvasTouchSelectionCompleted;
        _canvasHost.TouchAnnotationDragStarted -= OnCanvasTouchAnnotationDragStarted;
        _canvasHost.TouchAnnotationDragEnded -= OnCanvasTouchAnnotationDragEnded;
        _canvasHost.TouchDoubleTapZoomRequested -= OnCanvasTouchDoubleTapZoomRequested;
        _canvasHost.TouchSelectionDismissRequested -= OnCanvasTouchSelectionDismissRequested;
        _canvasHost.SelectionDragUpdated -= OnCanvasSelectionDragUpdated;
        _canvasHost.SelectionDragCompleted -= OnCanvasSelectionDragCompleted;
        _canvasHost.SelectionDragCanceled -= OnCanvasSelectionDragCanceled;
        _canvasHost.AnnotationClicked -= OnCanvasAnnotationClicked;
        _canvasHost.SignatureClicked -= OnCanvasSignatureClicked;
        _canvasHost.TouchEmptyHoldRequested -= OnCanvasTouchEmptyHoldRequested;
        _canvasHost.PlaceTextNoteRequested -= OnCanvasPlaceTextNoteRequested;
        _canvasHost.PlaceTextBoxRequested -= OnCanvasPlaceTextBoxRequested;
        _canvasHost.PlaceImageRequested -= OnCanvasPlaceImageRequested;
        _canvasHost.ShapeCompleted -= OnCanvasShapeCompleted;
        _canvasHost.TouchShapeDrawStarted -= OnCanvasTouchShapeDrawStarted;
        _canvasHost.TouchShapeDrawEnded -= OnCanvasTouchShapeDrawEnded;
        _canvasHost.AnnotationMoved -= OnCanvasAnnotationMoved;
        _canvasHost.MultiAnnotationsMoved -= OnCanvasMultiAnnotationsMoved;
        _canvasHost.AnnotationResized -= OnCanvasAnnotationResized;
        _canvasHost.DirectStylusStrokeCompleted -= OnCanvasDirectStylusStrokeCompleted;
        _canvasHost.DirectStylusEraseSegment -= OnCanvasDirectStylusEraseSegment;
        _canvasHost.MouseClickedOnPage -= OnCanvasMouseClickedOnPage;
        FlushPendingInkGroup();

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.SearchFocusRequested -= OnSearchFocusRequested;
        ViewModel.NotificationRequested -= OnNotificationRequested;
        ViewModel.DefaultZoomPreferenceChanged -= OnDefaultZoomPreferenceChanged;
        ViewModel.PrintRequested -= OnPrintRequestedAsync;
        ViewModel.BackgroundTrimRequested -= OnBackgroundTrimRequested;
        StopAutoScroll();
        if (_wheelHandler is not null && TouchShapeDrawOverlay is not null)
        {
            TouchShapeDrawOverlay.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
        }

        if (_wheelHandler is not null && TouchInkDrawOverlay is not null)
        {
            TouchInkDrawOverlay.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
        }

        if (_wheelHandler is not null && TouchHighlightDrawOverlay is not null)
        {
            TouchHighlightDrawOverlay.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
        }
        _transitionStoryboard?.Stop();
        _searchBarStoryboard?.Stop();
        _annotationToolbarStoryboard?.Stop();
        _horizontalPushStoryboard?.Stop();
        _statusBarCompactStoryboard?.Stop();
        _isHorizontalPushAnimating = false;
        RemoveTouchpadRawInputHook();
        UnsubscribeFromDocument();
    }

    /// <summary>
    /// Pauses active timers, auto-scroll loops, and in-flight background prefetches when the window is minimized.
    /// Does not stop HoldEnd transition storyboards or wipe realized viewport pages.
    /// </summary>
    public void OnWindowMinimized()
    {
        _activeTouchpadFingerCount = 0;
        _tpFrameExpectedContacts = 0;
        _activeHybridTouchpadContacts.Clear();
        CancelTouchHoldOnAllCanvases();
        if (_activeTouchSelectingCanvas is { } activeSelCanvas)
        {
            activeSelCanvas.CancelTouchSelectionAndHold();
            _activeTouchSelectingCanvas = null;
        }

        CancelTouchSelectionHandleDragImmediate();
        _firstTouchPointer = null;
        _activeTouchPointers.Clear();
        HideTouchScrollScrubberImmediate();
        CancelInteractiveSlideSwipeImmediate();
        StopAutoScroll();
        _viewportDebounceTimer.Stop();
        _searchDebounceTimer.Stop();
        _presentationHideTimer.Stop();
        _topNotificationTimer.Stop();

        foreach (PdfPageCanvas canvas in _activeCanvases.ToArray())
        {
            canvas.SuspendForBackground();
        }
    }

    /// <summary>
    /// Resumes viewport rendering when the window is restored from the taskbar.
    /// </summary>
    public void OnWindowRestored()
    {
        if (DocumentAreaGrid is not null && ViewModel.HasDocument)
        {
            DocumentAreaGrid.Opacity = 1.0;
            if (DocumentAreaTransform is not null)
            {
                DocumentAreaTransform.TranslateY = 0.0;
            }
        }

        if (ViewModel.CurrentDocument is { } doc)
        {
            double activeZoom = ContinuousScrollViewer.ZoomFactor > 0.05
                ? ContinuousScrollViewer.ZoomFactor
                : doc.ZoomFactor;
            UpdateViewportPages(activeZoom);
        }
    }

    private void OnBackgroundTrimRequested()
    {
        int curPage = ViewModel.CurrentDocument?.CurrentPageIndex ?? -1;

        // Trim only non-current prefetched slides in the presentation slide buffer so the active slide is never disposed
        PdfPageCanvas.TrimSlideBuffer(curPage);
        PdfPageCanvas.ReleaseReusableBuffer();
        PdfPageCanvas.TrimSharedGpuDevice();

        if (curPage >= 0 && _activeCanvases.Count > 0)
        {
            foreach (PdfPageCanvas canvas in _activeCanvases.ToArray())
            {
                if (canvas.PageInfo is { } info)
                {
                    int distance = Math.Abs(info.Index - curPage);
                    bool isVisibleInViewport = !canvas.GetVisibleRectInPageDips().IsEmpty;
                    if (!isVisibleInViewport && distance > 1)
                    {
                        // Keep Level 0 base bitmap on all realized canvases in the visual tree so pages never turn blank,
                        // and never trim any page currently visible in the viewport (e.g. Dual-Page or multi-page zoom);
                        // only release off-screen high-resolution detail patches.
                        canvas.TrimForBackground(keepBaseBitmap: true);
                    }
                }
            }
        }
    }

    private void OnCanvasLoaded(PdfPageCanvas canvas)
    {
        _activeCanvases.Add(canvas);
        canvas.SyncTouchManipulationMode();
        double targetZoom = ViewModel.CurrentDocument?.ZoomFactor ?? ContinuousScrollViewer.ZoomFactor;
        if (targetZoom > 0.05)
        {
            ApplyViewportToCanvas(canvas, targetZoom);
        }

        if (_isTouchSelectionHandlesActive)
        {
            UpdateTouchSelectionHandlesLayout();
        }

        UpdateTouchAnnotationResizeHandlesLayout();

        if (_isInlineTextEditorOpen)
        {
            RepositionInlineTextEditor();
        }
    }

    private void OnCanvasUnloaded(PdfPageCanvas canvas)
    {
        _activeCanvases.Remove(canvas);
    }

    private void UpdateViewportPages(double currentZoom)
    {
        if (_activeCanvases.Count > 0)
        {
            foreach (var canvas in _activeCanvases.ToArray())
            {
                ApplyViewportToCanvas(canvas, currentZoom);
            }
        }
        else
        {
            FindAndApplyCanvases(ContinuousPagesRepeater, currentZoom);
        }
    }

    private static void ApplyViewportToCanvas(PdfPageCanvas canvas, double currentZoom)
    {
        canvas.UpdateViewport(currentZoom);
    }

    private static void FindAndApplyCanvases(DependencyObject? parent, double currentZoom)
    {
        if (parent is null)
        {
            return;
        }

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is PdfPageCanvas canvas)
            {
                ApplyViewportToCanvas(canvas, currentZoom);
            }
            else
            {
                FindAndApplyCanvases(child, currentZoom);
            }
        }
    }

    /// <summary>
    /// Refreshes active canvases and restores focus when returning from the Settings overlay.
    /// </summary>
    public void OnReturnedFromSettings()
    {
        EnsureScrollViewerWheelHook();
        if (ViewModel.CurrentDocument is { } doc)
        {
            ApplyNightModeToAllCanvases(doc.IsNightMode);
            double activeZoom = ContinuousScrollViewer.ZoomFactor > 0.05 ? ContinuousScrollViewer.ZoomFactor : doc.ZoomFactor;
            UpdateViewportPages(activeZoom);
            DispatcherQueue.TryEnqueue(ReturnFocusToViewer);
        }
    }

    private void ApplyNightModeToAllCanvases(bool isNightMode)
    {
        foreach (var canvas in _activeCanvases.ToArray())
        {
            canvas.ApplyNightModeImmediate(isNightMode);
        }

        FindAndApplyNightMode(ContinuousPagesRepeater, isNightMode);
        AdjacentLeftPageCanvas?.ApplyNightModeImmediate(isNightMode);
        AdjacentRightPageCanvas?.ApplyNightModeImmediate(isNightMode);
    }

    private static void FindAndApplyNightMode(DependencyObject? parent, bool isNightMode)
    {
        if (parent is null)
        {
            return;
        }

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is PdfPageCanvas canvas)
            {
                canvas.ApplyNightModeImmediate(isNightMode);
            }
            else
            {
                FindAndApplyNightMode(child, isNightMode);
            }
        }
    }

    private void SyncTabBarTopOffset()
    {
        double extraTop = ViewModel.IsTabBarVisible ? 40.0 : 0.0;
        if (FloatingTopContainer is not null)
        {
            FloatingTopContainer.Margin = new Thickness(0, 12.0 + extraTop, 0, 0);
        }

        if (TopNotificationContainer is not null)
        {
            TopNotificationContainer.Margin = new Thickness(16, 24.0 + extraTop, 16, 0);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.IsTabBarVisible))
        {
            SyncTabBarTopOffset();
            return;
        }

        if (e.PropertyName == nameof(ShellViewModel.CurrentDocument))
        {
            _pendingFitHorizontalOnLayout = false;
            _pendingFitVerticalOnLayout = false;
            CancelTouchHoldOnAllCanvases();
            if (_activeTouchSelectingCanvas is { } activeSelCanvas)
            {
                activeSelCanvas.CancelTouchSelectionAndHold();
                _activeTouchSelectingCanvas = null;
            }

            CancelTouchSelectionHandleDragImmediate();
            _firstTouchPointer = null;
            _activeTouchPointers.Clear();
            CancelInteractiveSlideSwipeImmediate();
            StopAutoScroll();
            _searchDebounceTimer.Stop();
            bool isReturningToInitializedTab = ViewModel.SelectedTab is { HasInitializedViewport: true };
            SubscribeToDocument(ViewModel.CurrentDocument);
            if (ViewModel.CurrentDocument is { } newDoc)
            {
                SyncPaneOffsetsImmediate();
                if (isReturningToInitializedTab)
                {
                    double targetH = newDoc.LastHorizontalOffset;
                    double targetV = newDoc.LastVerticalOffset;
                    float targetZoom = (float)Math.Clamp(newDoc.ZoomFactor, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);
                    ContinuousScrollViewer.ChangeView(targetH, targetV, targetZoom, disableAnimation: true);
                    UpdateViewportPages(targetZoom);
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (ReferenceEquals(ViewModel.CurrentDocument, newDoc))
                        {
                            ContinuousScrollViewer.ChangeView(targetH, targetV, targetZoom, disableAnimation: true);
                            UpdateViewportPages(targetZoom);
                            ReturnFocusToViewer();
                        }
                    });
                }
                else
                {
                    if (ViewModel.SelectedTab is { } newTab)
                    {
                        newTab.HasInitializedViewport = true;
                    }

                    ScrollToPage(newDoc.CurrentPageIndex, allowUnclampedOffset: true);
                    PlayDocumentOpenTransitionAnimation();
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (ViewModel.CurrentDocument is { } activeDoc)
                        {
                            Models.SavedDocumentState? savedState = null;
                            bool hasCustomRestoredZoom = ViewModel.SettingsService.Settings.SaveDocumentViewSettings &&
                                !string.IsNullOrWhiteSpace(activeDoc.FilePath) &&
                                ViewModel.SettingsService.TryGetDocumentState(activeDoc.FilePath, out savedState) &&
                                savedState is { HasCustomViewSettings: true, ZoomFactor: { } z } &&
                                z >= ViewModels.DocumentViewModel.MinZoom && z <= ViewModels.DocumentViewModel.MaxZoom;

                            if (hasCustomRestoredZoom && savedState?.ZoomFactor is { } restoredZoom)
                            {
                                ApplyCustomRestoredZoom(activeDoc, restoredZoom);
                            }
                            else
                            {
                                ApplyZoomPreferenceByIndex(ViewModel.DefaultZoomIndex);
                            }
                        }

                        ReturnFocusToViewer();
                    });
                }
            }
            else
            {
                PlayEmptyStateTransitionAnimation();
            }

            ClearActiveTouchHighlight();
            SyncTouchShapeDrawOverlayVisibility();
            SyncTouchInkDrawOverlayVisibility();
            SyncTouchHighlightDrawOverlayVisibility();
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsSearchOpen))
        {
            if (!_isHorizontalPushAnimating && FloatingTopTransform is not null)
            {
                FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
            }

            if (ViewModel.IsSearchOpen)
            {
                PlaySearchBarOpenAnimation();
                FocusSearchBox();
            }
            else
            {
                PlaySearchBarCloseAnimation();
                _searchDebounceTimer.Stop();
                ReturnFocusToViewer();
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsAnnotationToolbarOpen))
        {
            if (!_isHorizontalPushAnimating && FloatingTopTransform is not null)
            {
                FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
            }

            if (ViewModel.IsAnnotationToolbarOpen)
            {
                SyncActiveShapeUi();
                SyncActiveEraserUi();
                SyncStrokeThicknessUi();
                PlayFloatingBarAnimation(FloatingAnnotationToolbar, FloatingAnnotationToolbarTransform, open: true, ref _annotationToolbarStoryboard);
            }
            else
            {
                PlayFloatingBarAnimation(FloatingAnnotationToolbar, FloatingAnnotationToolbarTransform, open: false, ref _annotationToolbarStoryboard);
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.ActiveTool))
        {
            if (ViewModel.ActiveTool != AnnotationTool.Shape)
            {
                CancelShapeDrawingOnAllCanvases();
            }

            ClearActiveTouchHighlight();
            SyncTouchShapeDrawOverlayVisibility();
            SyncTouchInkDrawOverlayVisibility();
            SyncTouchHighlightDrawOverlayVisibility();
            SyncPagedScrollViewerModes();
            foreach (PdfPageCanvas activeCanvas in _activeCanvases)
            {
                activeCanvas.SyncTouchManipulationMode();
            }
            UpdateTouchAnnotationResizeHandlesLayout();
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsTouchDrawingEnabled))
        {
            if (!ViewModel.IsTouchDrawingEnabled)
            {
                ClearActiveTouchHighlight();
            }

            SyncTouchHighlightDrawOverlayVisibility();
        }
        else if (e.PropertyName == nameof(ShellViewModel.ActiveShapeKind))
        {
            CancelShapeDrawingOnAllCanvases();
            SyncActiveShapeUi();
        }
        else if (e.PropertyName == nameof(ShellViewModel.ActiveEraserMode))
        {
            SyncActiveEraserUi();
        }
        else if (e.PropertyName == nameof(ShellViewModel.StrokeThicknessPt))
        {
            SyncStrokeThicknessUi();
            foreach (PdfPageCanvas canvas in _activeCanvases)
            {
                if (canvas.IsDrawingShape)
                {
                    canvas.InvalidateOverlays();
                }
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsNightMode))
        {
            ApplyNightModeToAllCanvases(ViewModel.IsNightMode);
            if (_isInlineTextEditorOpen)
            {
                ApplyInlineTextStyleToUi();
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsPresentationMode))
        {
            ClearActiveTouchHighlight();
            SyncTouchShapeDrawOverlayVisibility();
            SyncTouchInkDrawOverlayVisibility();
            SyncTouchHighlightDrawOverlayVisibility();
            CloseInlineTextEditorImmediate();
            HideTouchScrollScrubberImmediate();
            CancelInteractiveSlideSwipeImmediate();
            if (ViewModel.IsPresentationMode)
            {
                if (!_wasInPresentationMode)
                {
                    _wasInPresentationMode = true;
                    _prePresentationFittedVertically = _isFittedVertically;
                    _prePresentationZoom = ViewModel.ZoomBeforePresentation > 0.05
                        ? ViewModel.ZoomBeforePresentation
                        : (ViewModel.CurrentDocument?.ZoomFactor ?? ContinuousScrollViewer.ZoomFactor);
                }

                _isRestoringFromPresentation = false;
                SetFullScreenInfoBarOpen(true);
                _presentationHideTimer.Stop();
                _presentationHideTimer.Start();

                var (fsWidth, fsHeight) = GetFullScreenDimensionsDip();
                ExecuteFitVertical(fsWidth > 0 ? fsWidth : null, fsHeight > 0 ? fsHeight : null, force: true);
            }
            else if (_wasInPresentationMode)
            {
                _wasInPresentationMode = false;
                _isRestoringFromPresentation = true;
                _isFittedVertically = _prePresentationFittedVertically;

                if (!ViewModel.IsFullScreen)
                {
                    _presentationHideTimer.Stop();
                    SetFullScreenInfoBarOpen(false);
                }

                PdfPageCanvas.ClearSlideBuffer();
                PdfPageCanvas.ReleaseReusableBuffer();

                RestoreAfterPresentationExit();
                SyncPagedScrollViewerModes();
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    _isRestoringFromPresentation = false;
                    RestoreAfterPresentationExit();
                    SyncPagedScrollViewerModes();
                });
                _ = Task.Run(async () =>
                {
                    await Task.Delay(85).ConfigureAwait(false);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!ViewModel.IsPresentationMode && ViewModel.CurrentDocument is { } activeDoc)
                        {
                            _isRestoringFromPresentation = false;
                            if (!activeDoc.IsContinuous && _isFittedVertically)
                            {
                                ExecuteFitVertical(force: true);
                            }

                            SyncPagedScrollViewerModes();
                        }
                    });
                });
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsFullScreen))
        {
            if (ViewModel.IsFullScreen || ViewModel.IsPresentationMode)
            {
                SetFullScreenInfoBarOpen(true);
                _presentationHideTimer.Stop();
                _presentationHideTimer.Start();
            }
            else
            {
                _presentationHideTimer.Stop();
                SetFullScreenInfoBarOpen(false);
            }
        }
        else if (e.PropertyName is nameof(ShellViewModel.IsCompactChrome) or nameof(ShellViewModel.IsDocumentAreaNarrow))
        {
            bool compact = IsStatusBarCompact;
            if (compact != _lastStatusBarCompact)
            {
                _lastStatusBarCompact = compact;
                AnimateStatusBarCompactMode(compact);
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
            _observedDocument.PropertyChanged += OnCurrentDocumentPropertyChanged;
            _observedDocument.FitVerticalRequested += OnFitPageRequested;
            _observedDocument.FitHorizontalRequested += OnFitWidthRequested;
            _observedDocument.ModeChanged += OnDocumentModeChanged;
            _observedDocument.ActiveSearchMatchScrollRequested += OnActiveSearchMatchScrollRequested;
            _observedDocument.AnnotationFocusRequested += OnAnnotationFocusRequested;
            _observedDocument.SignatureInspectRequested += OnSignatureInspectRequested;
            UpdateZoomSlider(doc.ZoomFactor);
            if (StatusBarPageBox is not null)
            {
                StatusBarPageBox.Text = doc.CurrentPageNumber.ToString();
            }
        }

        _hasLastMouseClickPdfPt = false;
        _lastMouseClickPageIndex = -1;
        HideAnnotationPopupsImmediate();
        UpdateStatusBarSignatureIndicator();
        SyncDefaultColorIndicator();
    }

    private void UnsubscribeFromDocument()
    {
        if (_observedDocument is not null)
        {
            _observedDocument.PropertyChanged -= OnCurrentDocumentPropertyChanged;
            _observedDocument.FitVerticalRequested -= OnFitPageRequested;
            _observedDocument.FitHorizontalRequested -= OnFitWidthRequested;
            _observedDocument.ModeChanged -= OnDocumentModeChanged;
            _observedDocument.ActiveSearchMatchScrollRequested -= OnActiveSearchMatchScrollRequested;
            _observedDocument.AnnotationFocusRequested -= OnAnnotationFocusRequested;
            _observedDocument.SignatureInspectRequested -= OnSignatureInspectRequested;
            _observedDocument = null;
        }

        _hasLastMouseClickPdfPt = false;
        _lastMouseClickPageIndex = -1;
        HideAnnotationPopupsImmediate();
        UpdateStatusBarSignatureIndicator();
        SyncDefaultColorIndicator();
    }

    private void OnActiveSearchMatchScrollRequested(PdfSearchMatch match)
    {
        ScrollToSearchMatch(match);
    }

    /// <summary>
    /// Automatically scrolls the active page and viewport so that <paramref name="match"/> is centered in the viewer.
    /// </summary>
    /// <param name="match">The search match to scroll into view.</param>
    private void ScrollToSearchMatch(PdfSearchMatch match)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc ||
            match.PageIndex < 0 || match.PageIndex >= doc.Pages.Count)
        {
            return;
        }

        PdfPageInfo pageInfo = doc.Pages[match.PageIndex];
        PageCoordinateTransform transform = PageCoordinateTransform.FromPage(pageInfo, doc.Rotation);

        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;

        for (int i = 0; i < match.Rects.Count; i++)
        {
            Rect r = transform.ToPageRect(match.Rects[i]);
            minX = Math.Min(minX, r.X);
            minY = Math.Min(minY, r.Y);
            maxX = Math.Max(maxX, r.X + r.Width);
            maxY = Math.Max(maxY, r.Y + r.Height);
        }

        double pageW = GetDisplayedPageWidthDip(pageInfo, doc.Rotation);
        double pageH = GetDisplayedPageHeightDip(pageInfo, doc.Rotation);
        double matchCenterX = minX <= maxX ? (minX + maxX) / 2.0 : pageW / 2.0;
        double matchCenterY = minY <= maxY ? (minY + maxY) / 2.0 : pageH / 2.0;

        _isProgrammaticPageScroll = true;

        if (doc.IsContinuous)
        {
            if (doc.CurrentPageIndex != match.PageIndex)
            {
                _isUpdatingPageFromScroll = true;
                try
                {
                    doc.CurrentPageIndex = match.PageIndex;
                }
                finally
                {
                    _isUpdatingPageFromScroll = false;
                }
            }

            if ( StatusBarPageBox is not null && !_isPageBoxEditing)
            {
                StatusBarPageBox.Text = doc.CurrentPageNumber.ToString();
            }

            double zoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
            double rowTopY = 24.0;
            int step = doc.IsDoublePage ? 2 : 1;
            int targetRow = match.PageIndex / step;
            for (int r = 0; r < targetRow && r * step < doc.Pages.Count; r++)
            {
                int leftIdx = r * step;
                double rowH = GetDisplayedPageHeightDip(doc.Pages[leftIdx], doc.Rotation);
                if (step == 2 && leftIdx + 1 < doc.Pages.Count)
                {
                    rowH = Math.Max(rowH, GetDisplayedPageHeightDip(doc.Pages[leftIdx + 1], doc.Rotation));
                }

                rowTopY += rowH + 16.0;
            }

            double contentMatchY = rowTopY + matchCenterY;
            double viewportH = ContinuousScrollViewer.ViewportHeight > 0 ? ContinuousScrollViewer.ViewportHeight : ContinuousScrollViewer.ActualHeight;
            double rawVOffset = Math.Max(0.0, (contentMatchY * zoom) - (viewportH / 2.0));
            double vOffset = ContinuousScrollViewer.ScrollableHeight > 0.5
                ? Math.Clamp(rawVOffset, 0.0, ContinuousScrollViewer.ScrollableHeight)
                : rawVOffset;

            double? hOffset = null;
            if (ContinuousScrollViewer.ScrollableWidth > 4.0)
            {
                double viewportW = ContinuousScrollViewer.ViewportWidth > 0 ? ContinuousScrollViewer.ViewportWidth : ContinuousScrollViewer.ActualWidth;
                double rawHOffset = Math.Max(0.0, ((24.0 + matchCenterX) * zoom) - (viewportW / 2.0));
                hOffset = Math.Clamp(rawHOffset, 0.0, ContinuousScrollViewer.ScrollableWidth);
            }

            ContinuousScrollViewer.ChangeView(hOffset, vOffset, null, disableAnimation: true);
            doc.LastVerticalOffset = vOffset;
            if (hOffset.HasValue)
            {
                doc.LastHorizontalOffset = hOffset.Value;
            }

            doc.FractionalPageIndex = match.PageIndex + Math.Clamp(matchCenterY / Math.Max(1.0, pageH), 0.0, 1.0);
        }
        else
        {
            if (doc.CurrentPageIndex != match.PageIndex)
            {
                doc.GoToPage(match.PageIndex);
            }

            double zoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
            double? vOffset = 0.0;
            double? hOffset = 0.0;

            if (ContinuousScrollViewer.ScrollableHeight > 4.0)
            {
                double viewportH = ContinuousScrollViewer.ViewportHeight > 0 ? ContinuousScrollViewer.ViewportHeight : ContinuousScrollViewer.ActualHeight;
                vOffset = Math.Clamp((matchCenterY * zoom) - (viewportH / 2.0), 0.0, ContinuousScrollViewer.ScrollableHeight);
            }

            if (ContinuousScrollViewer.ScrollableWidth > 4.0)
            {
                double viewportW = ContinuousScrollViewer.ViewportWidth > 0 ? ContinuousScrollViewer.ViewportWidth : ContinuousScrollViewer.ActualWidth;
                hOffset = Math.Clamp((matchCenterX * zoom) - (viewportW / 2.0), 0.0, ContinuousScrollViewer.ScrollableWidth);
            }

            ContinuousScrollViewer.ChangeView(hOffset, vOffset, null, disableAnimation: true);
            doc.LastVerticalOffset = vOffset ?? 0.0;
            doc.FractionalPageIndex = match.PageIndex;
        }

        ScheduleViewportUpdate();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _isProgrammaticPageScroll = false;
        });
    }

    private static double GetDisplayedPageWidthDip(PdfPageInfo page, int userRotationDegrees)
    {
        int effRot = PageCoordinateTransform.NormalizeRotation(page.Rotation + userRotationDegrees);
        return (effRot is 90 or 270 ? page.HeightPt : page.WidthPt) * (96.0 / 72.0);
    }

    private static double GetDisplayedPageHeightDip(PdfPageInfo page, int userRotationDegrees)
    {
        int effRot = PageCoordinateTransform.NormalizeRotation(page.Rotation + userRotationDegrees);
        return (effRot is 90 or 270 ? page.WidthPt : page.HeightPt) * (96.0 / 72.0);
    }

    private void RestoreAfterPresentationExit()
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc || ViewModel.IsPresentationMode)
        {
            return;
        }

        int targetPage = Math.Clamp(doc.CurrentPageIndex, 0, doc.Pages.Count - 1);
        double restoreZoom = Math.Clamp(_prePresentationZoom > 0.05 ? _prePresentationZoom : ViewModel.ZoomBeforePresentation, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);

        _isSwitchingMode = true;
        _isApplyingZoom = true;
        _isFittedVertically = false;
        _pendingFitHorizontalOnLayout = false;
        _pendingFitVerticalOnLayout = false;
        try
        {
            EnsureScrollModesEnabledForViewChange();
            ContinuousScrollViewer.UpdateLayout();
            doc.ZoomFactor = restoreZoom;
            UpdateZoomSlider(restoreZoom);
            SyncPaneOffsetsImmediate();

            if (doc.IsContinuous)
            {
                double targetY = DocumentRepeaterMarginDip;
                int step = doc.IsDoublePage ? 2 : 1;
                int targetRow = targetPage / step;
                for (int r = 0; r < targetRow && r * step < doc.Pages.Count; r++)
                {
                    targetY += doc.Pages[r * step].DisplayHeightDip + 16.0;
                }

                double vOffset = targetY * restoreZoom;
                ContinuousScrollViewer.ChangeView(0, vOffset, (float)restoreZoom, disableAnimation: true);
                doc.LastVerticalOffset = vOffset;
                doc.FractionalPageIndex = targetPage;
            }
            else
            {
                ContinuousScrollViewer.ChangeView(0, 0, (float)restoreZoom, disableAnimation: true);
                doc.LastVerticalOffset = 0;
                doc.FractionalPageIndex = targetPage;
            }

            SyncPaneOffsetsImmediate();
            UpdateViewportPages(restoreZoom);
            ScheduleViewportUpdate();
        }
        finally
        {
            _isApplyingZoom = false;
            _isSwitchingMode = false;
        }

        if (!doc.IsContinuous && _isFittedVertically)
        {
            ExecuteFitVertical(force: true);
        }

        SyncPagedScrollViewerModes();
    }

    private void OnDocumentModeChanged(object? sender, EventArgs e)
    {
        _isTouchDoubleTapZoomedIn = false;
        _restoreFitAfterSmoothZoom = false;
        CancelTouchHoldOnAllCanvases();
        if (_activeTouchSelectingCanvas is { } activeSelCanvas)
        {
            activeSelCanvas.CancelTouchSelectionAndHold();
            _activeTouchSelectingCanvas = null;
        }

        CancelTouchSelectionHandleDragImmediate();
        CancelTouchAnnotationMoveHandleDragImmediate();
        CancelTouchAnnotationResizeHandleDragImmediate();
        CancelInteractiveSlideSwipeImmediate();
        CloseInlineTextEditorImmediate();
        PdfPageCanvas.ClearSlideBuffer();
        if (_isRestoringFromPresentation || ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        int targetPage = Math.Clamp(doc.CurrentPageIndex, 0, doc.PageCount - 1);
        _isSwitchingMode = true;

        if (!doc.IsContinuous)
        {
            _isFittedVertically = true;
            _isApplyingFitZoom = true;

            if (doc.CurrentPageIndex != targetPage)
            {
                doc.GoToPage(targetPage);
            }

            doc.FractionalPageIndex = targetPage;
            ContinuousScrollViewer.ChangeView(0, 0, null, disableAnimation: true);
            ExecuteFitVertical(force: true);

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    if (doc.CurrentPageIndex != targetPage)
                    {
                        doc.GoToPage(targetPage);
                    }

                    ExecuteFitVertical(force: true);
                    UpdateViewportPages(doc.ZoomFactor);
                }
                finally
                {
                    _isSwitchingMode = false;
                    SyncPagedScrollViewerModes();
                }
            });
        }
        else
        {
            ContinuousScrollViewer.UpdateLayout();
            ScrollToPage(targetPage, allowUnclampedOffset: true);

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    ContinuousScrollViewer.UpdateLayout();
                    if (doc.CurrentPageIndex != targetPage)
                    {
                        doc.GoToPage(targetPage);
                    }

                    ScrollToPage(targetPage, allowUnclampedOffset: true);
                    UpdateViewportPages(doc.ZoomFactor);
                }
                finally
                {
                    _isSwitchingMode = false;
                    _isApplyingFitZoom = false;
                }
            });
        }
    }

    private void OnFitPageRequested()
    {
        _isTouchDoubleTapZoomedIn = false;
        _restoreFitAfterSmoothZoom = false;
        ExecuteFitVertical();
    }

    private void OnFitWidthRequested()
    {
        _isTouchDoubleTapZoomedIn = false;
        _restoreFitAfterSmoothZoom = false;
        ExecuteFitHorizontal();
    }

    private void OnCurrentDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentViewModel.CurrentPageIndex))
        {
            if (!_isCommittingSlideSwipe && (_isSlideSwipeActive || _isSlideSwipeAnimating))
            {
                CancelInteractiveSlideSwipeImmediate();
            }

            if (!_isUpdatingPageFromScroll && !_isApplyingFitZoom && !_isCommittingSlideSwipe && _observedDocument is not null)
            {
                ScrollToPage(_observedDocument.CurrentPageIndex);
            }

            if (!_isPageBoxEditing && StatusBarPageBox is not null && _observedDocument is not null)
            {
                StatusBarPageBox.Text = _observedDocument.CurrentPageNumber.ToString();
            }

            if (_observedDocument is { IsContinuous: false })
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    UpdateViewportPages(ViewModel.CurrentDocument?.ZoomFactor ?? ContinuousScrollViewer.ZoomFactor);
                });
            }
        }
        else if (e.PropertyName == nameof(DocumentViewModel.ActiveSelection))
        {
            if (_observedDocument?.ActiveSelection is { HasContent: true })
            {
                if (UseNonModalAnnotationOverlay || _activeTouchSelectingCanvas is not null || _isDraggingSelectionHandle || _isTouchSelectionHandlesActive)
                {
                    _isTouchSelectionHandlesActive = true;
                }

                UpdateTouchSelectionHandlesLayout();
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTouchSelectionHandlesLayout);
            }
            else
            {
                _isTouchSelectionHandlesActive = false;
                UpdateTouchSelectionHandlesLayout();
                HideTouchSelectionFlyout();
            }
        }
        else if (e.PropertyName == nameof(DocumentViewModel.SelectedAnnotation))
        {
            UpdateTouchAnnotationResizeHandlesLayout();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => UpdateTouchAnnotationResizeHandlesLayout());
        }
        else if (e.PropertyName == nameof(DocumentViewModel.IsNightMode))
        {
            if (_observedDocument is not null)
            {
                ApplyNightModeToAllCanvases(_observedDocument.IsNightMode);
            }
        }
        else if (e.PropertyName is nameof(DocumentViewModel.IsContinuous) or nameof(DocumentViewModel.IsDoublePage))
        {
            if (_observedDocument?.IsContinuous != true)
            {
                HideTouchScrollScrubberImmediate();
            }

            SyncPagedScrollViewerModes();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                SyncPagedScrollViewerModes();
                UpdateViewportPages(ViewModel.CurrentDocument?.ZoomFactor ?? ContinuousScrollViewer.ZoomFactor);
            });
        }
        else if (e.PropertyName is nameof(DocumentViewModel.HasSignatures)
                 or nameof(DocumentViewModel.OverallSignatureStatus)
                 or nameof(DocumentViewModel.SignatureStatusGlyph)
                 or nameof(DocumentViewModel.SignatureStatusTooltip))
        {
            UpdateStatusBarSignatureIndicator();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.ActiveAnnotationColor))
        {
            SyncDefaultColorIndicator();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.ZoomFactor))
        {
            if (_observedDocument is not null)
            {
                UpdateZoomSlider(_observedDocument.ZoomFactor);
            }

            if (_isApplyingZoom || _isUpdatingZoomFromScrollViewer || _isApplyingFitZoom || _isRestoringFromPresentation || (_wasInPresentationMode && !ViewModel.IsPresentationMode))
            {
                return;
            }

            if (_observedDocument is not null)
            {
                if (Math.Abs(ContinuousScrollViewer.ZoomFactor - _observedDocument.ZoomFactor) > 0.01)
                {
                    ApplyZoomAroundCenter((float)_observedDocument.ZoomFactor);
                }
                else
                {
                    UpdateViewportPages(_observedDocument.ZoomFactor);
                    ScheduleViewportUpdate();
                }
            }
        }
    }

    private void OnScrollViewerViewChanging(object? sender, ScrollViewerViewChangingEventArgs e)
    {
        _viewportDebounceTimer.Stop();
        if (_isTouchSelectionFlyoutOpen)
        {
            HideTouchSelectionFlyout();
        }

        if (!_isProgrammaticPageScroll &&
            _activeTouchSelectingCanvas is null &&
            _activeTouchDraggingAnnotCanvas is null &&
            !_isDraggingSelectionHandle &&
            !_isDraggingAnnotationMoveHandle &&
            !_isDraggingAnnotationResizeHandle)
        {
            double dV = Math.Abs(e.NextView.VerticalOffset - ContinuousScrollViewer.VerticalOffset);
            double dH = Math.Abs(e.NextView.HorizontalOffset - ContinuousScrollViewer.HorizontalOffset);
            double dZ = Math.Abs(e.NextView.ZoomFactor - ContinuousScrollViewer.ZoomFactor);
            if (dV > 12.0 || dH > 12.0 || dZ > 0.015)
            {
                CancelTouchHoldOnAllCanvases();
            }
        }

        if (_isTouchSelectionHandlesActive)
        {
            UpdateTouchSelectionHandlesLayout();
        }

        if (_isDraggingAnnotationMoveHandle || _isDraggingAnnotationResizeHandle)
        {
            SyncActiveTouchOverlayDragAfterViewportPan();
        }
        else
        {
            UpdateTouchAnnotationResizeHandlesLayout();
        }

        if (_isInlineTextEditorOpen)
        {
            RepositionInlineTextEditor();
        }

        if (UseNonModalAnnotationOverlay && !_isProgrammaticPageScroll && CanShowTouchScrollScrubber())
        {
            ShowAndSyncTouchScrollScrubber(resetAutoHideTimer: true);
        }
        else if (_isTouchScrollScrubberVisible)
        {
            UpdateTouchScrollScrubberPosition();
        }

        if (_isSwitchingMode || _isRestoringFromPresentation || _isApplyingFitZoom)
        {
            return;
        }

        if (!_isHorizontalPushAnimating && !_isSlideSwipeActive && !_isSlideSwipeAnimating && !_isApplyingZoom && !_isSmoothZoomRenderingSubscribed && PagesRepeaterPushTransform is not null && e.NextView.ZoomFactor > 0.05)
        {
            PagesRepeaterPushTransform.TranslateX = GetTargetDocumentOffsetDip(e.NextView.ZoomFactor) / e.NextView.ZoomFactor;
        }

        if (!_isHorizontalPushAnimating && FloatingTopTransform is not null)
        {
            FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
        }

        if (_isInlineTextEditorOpen)
        {
            RepositionInlineTextEditor();
        }

        if (!_isProgrammaticPageScroll && ViewModel.CurrentDocument is { IsContinuous: true })
        {
            ViewModel.CurrentDocument.NotifyUserDocumentScrollInitiated();
            if (Math.Abs(e.NextView.ZoomFactor - ContinuousScrollViewer.ZoomFactor) < 0.001)
            {
                UpdatePageProgressFromScroll(e.NextView.VerticalOffset);
            }
        }
    }

    private void OnScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isSwitchingMode || _isRestoringFromPresentation)
        {
            if (!e.IsIntermediate)
            {
                SyncPagedScrollViewerModes();
            }

            ScheduleViewportUpdate();
            return;
        }

        if (ViewModel.CurrentDocument is not null)
        {
            ViewModel.CurrentDocument.LastHorizontalOffset = ContinuousScrollViewer.HorizontalOffset;
            ViewModel.CurrentDocument.LastVerticalOffset = ContinuousScrollViewer.VerticalOffset;

            double activeZoom = ContinuousScrollViewer.ZoomFactor;
            if (!_isHorizontalPushAnimating && !_isSlideSwipeActive && !_isSlideSwipeAnimating && !_isApplyingZoom && !_isSmoothZoomRenderingSubscribed && PagesRepeaterPushTransform is not null && activeZoom > 0.05)
            {
                PagesRepeaterPushTransform.TranslateX = GetTargetDocumentOffsetDip(activeZoom) / activeZoom;
            }

            if (!_isHorizontalPushAnimating && FloatingTopTransform is not null)
            {
                FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
            }

            if (_isApplyingFitZoom)
            {
                if (Math.Abs(activeZoom - ViewModel.CurrentDocument.ZoomFactor) < 0.01)
                {
                    _isApplyingFitZoom = false;
                }
            }
            else if (!_isApplyingZoom && activeZoom > 0.05 && Math.Abs(ViewModel.CurrentDocument.ZoomFactor - activeZoom) > 0.005)
            {
                _isFittedVertically = false;
                _isUpdatingZoomFromScrollViewer = true;
                try
                {
                    ViewModel.CurrentDocument.ZoomFactor = activeZoom;
                }
                finally
                {
                    _isUpdatingZoomFromScrollViewer = false;
                }
            }

            if (!_isApplyingFitZoom && !_isApplyingZoom && !e.IsIntermediate)
            {
                UpdatePageProgressFromScroll();
            }
        }

        if (_isTouchSelectionHandlesActive)
        {
            UpdateTouchSelectionHandlesLayout();
        }

        if (_isDraggingAnnotationMoveHandle || _isDraggingAnnotationResizeHandle)
        {
            SyncActiveTouchOverlayDragAfterViewportPan();
        }
        else
        {
            UpdateTouchAnnotationResizeHandlesLayout();
        }

        if (_isInlineTextEditorOpen)
        {
            RepositionInlineTextEditor();
        }

        if (_isTouchScrollScrubberVisible)
        {
            UpdateTouchScrollScrubberPosition();
            if (!e.IsIntermediate && !_isDraggingTouchScrollScrubber)
            {
                _touchScrollHideTimer.Stop();
                _touchScrollHideTimer.Start();
            }
        }

        if (!e.IsIntermediate)
        {
            if (!_isManipulatingSlideSwipe &&
                !_isSmoothZoomRenderingSubscribed &&
                !_isInteractiveViewportFlushSubscribed &&
                !_isApplyingZoom &&
                !_isApplyingFitZoom &&
                ContinuousScrollViewer.ZoomFactor > 0.05)
            {
                SetInteractiveViewportState(
                    ContinuousScrollViewer.ZoomFactor,
                    ContinuousScrollViewer.HorizontalOffset,
                    ContinuousScrollViewer.VerticalOffset);
            }

            if (!_isDraggingTouchScrollScrubber &&
                !_isDraggingAnnotationMoveHandle &&
                !_isDraggingAnnotationResizeHandle &&
                _activeTouchDraggingAnnotCanvas is not { IsTouchDraggingAnnotation: true })
            {
                SyncPagedScrollViewerModes();
            }

            ScheduleViewportUpdate();
        }
        else if (!_isApplyingZoom &&
                 !_isApplyingFitZoom &&
                 !_isSmoothZoomRenderingSubscribed &&
                 !_isManipulatingSlideSwipe &&
                 !_isDraggingTouchScrollScrubber &&
                 !_isDraggingAnnotationMoveHandle &&
                 !_isDraggingAnnotationResizeHandle)
        {
            // While holding the scrollbar thumb (or during continuous intermediate scrolling),
            // settle and render high-res detail patches if the user pauses motionless for 400 ms.
            ScheduleViewportUpdate(IntermediateScrollSettleInterval);
        }
    }

    private void OnScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureScrollViewerWheelHook();
        EnsureTouchpadRawInputHook();
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
        {
            return;
        }

        if (Math.Abs(e.NewSize.Width - _lastHandledScrollViewerSize.Width) < 1.0 &&
            Math.Abs(e.NewSize.Height - _lastHandledScrollViewerSize.Height) < 1.0)
        {
            return;
        }

        _lastHandledScrollViewerSize = e.NewSize;

        if (_pendingFitHorizontalOnLayout)
        {
            _pendingFitHorizontalOnLayout = false;
            DispatcherQueue.TryEnqueue(() => ExecuteFitHorizontal(GetAvailableDocumentWidthDip(e.NewSize.Width), force: true));
            return;
        }

        if (_pendingFitVerticalOnLayout)
        {
            _pendingFitVerticalOnLayout = false;
            DispatcherQueue.TryEnqueue(() => ExecuteFitVertical(GetAvailableDocumentWidthDip(e.NewSize.Width), e.NewSize.Height, force: true));
            return;
        }

        if (_isRestoringFromPresentation)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _isRestoringFromPresentation = false;
                RestoreAfterPresentationExit();
                SyncPagedScrollViewerModes();
            });
            return;
        }

        if (ViewModel?.IsPresentationMode == true || (_isFittedVertically && ViewModel?.CurrentDocument is { IsContinuous: false }))
        {
            DispatcherQueue.TryEnqueue(() => ExecuteFitVertical(GetAvailableDocumentWidthDip(e.NewSize.Width), e.NewSize.Height, force: true));
        }
        else if (ViewModel?.CurrentDocument is { } currentDoc && (Math.Abs(currentDoc.ZoomFactor - 1.0) > 0.01 || currentDoc.Rotation != 0))
        {
            ScheduleViewportUpdate();
        }
    }

    private void ScheduleViewportUpdate(TimeSpan? delay = null)
    {
        _viewportDebounceTimer.Stop();
        _viewportDebounceTimer.Interval = delay ?? ViewportDebounceInterval;
        _viewportDebounceTimer.Start();
    }

    private void OnViewportDebounceTimerTick(object? sender, object e)
    {
        _viewportDebounceTimer.Stop();
        if (ViewModel.CurrentDocument is null)
        {
            return;
        }

        double activeZoom = ContinuousScrollViewer.ZoomFactor;
        if (activeZoom <= 0.05)
        {
            activeZoom = ViewModel.CurrentDocument.ZoomFactor;
        }

        if (!_isApplyingZoom && !_isApplyingFitZoom && Math.Abs(ViewModel.CurrentDocument.ZoomFactor - activeZoom) > 0.01)
        {
            _isUpdatingZoomFromScrollViewer = true;
            try
            {
                ViewModel.CurrentDocument.ZoomFactor = activeZoom;
            }
            finally
            {
                _isUpdatingZoomFromScrollViewer = false;
            }
        }

        if (!_isApplyingFitZoom && !_isApplyingZoom)
        {
            UpdatePageProgressFromScroll();
        }

        UpdateViewportPages(activeZoom);
    }

    private void UpdatePageProgressFromScroll(double? explicitVerticalOffset = null)
    {
        if (_isProgrammaticPageScroll || ViewModel.CurrentDocument is not { IsContinuous: true, Pages.Count: > 0 } doc || ContinuousScrollViewer.ViewportHeight <= 0)
        {
            return;
        }

        double vOffset = explicitVerticalOffset ?? ContinuousScrollViewer.VerticalOffset;
        double zoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
        double centerY = (vOffset + (ContinuousScrollViewer.ViewportHeight / 2.0)) / zoom;

        double currentY = DocumentRepeaterMarginDip;
        var pages = doc.Pages;
        int step = doc.IsDoublePage ? 2 : 1;
        int targetIndex = pages.Count - 1;
        double fractionalIndex = pages.Count - 1;

        for (int i = 0; i < pages.Count; i += step)
        {
            double pageHeight = pages[i].DisplayHeightDip;
            if (centerY < currentY)
            {
                targetIndex = i;
                fractionalIndex = i;
                break;
            }

            if (centerY <= currentY + pageHeight + 8.0)
            {
                targetIndex = i;
                double fraction = Math.Clamp((centerY - currentY) / Math.Max(1.0, pageHeight), 0.0, 1.0);
                fractionalIndex = i + (fraction * step);
                break;
            }

            currentY += pageHeight + 16.0;
        }

        if (doc.CurrentPageIndex != targetIndex)
        {
            _isUpdatingPageFromScroll = true;
            try
            {
                doc.CurrentPageIndex = targetIndex;
            }
            finally
            {
                _isUpdatingPageFromScroll = false;
            }
        }

        if (Math.Abs(doc.FractionalPageIndex - fractionalIndex) > 0.0005)
        {
            doc.FractionalPageIndex = fractionalIndex;
        }
    }

    private void UpdateCurrentPageIndexFromViewport()
    {
        if (_isProgrammaticPageScroll || ViewModel.CurrentDocument is null || !ViewModel.CurrentDocument.IsContinuous || ContinuousScrollViewer.ViewportHeight <= 0)
        {
            return;
        }

        if (ViewModel.CurrentDocument.Pages.Count == 0)
        {
            return;
        }

        int targetIndex = CalculateCurrentPageIndexFromScroll();
        if (ViewModel.CurrentDocument.CurrentPageIndex != targetIndex)
        {
            _isUpdatingPageFromScroll = true;
            try
            {
                ViewModel.CurrentDocument.CurrentPageIndex = targetIndex;
            }
            finally
            {
                _isUpdatingPageFromScroll = false;
            }
        }
    }

    private int CalculateCurrentPageIndexFromScroll(double? explicitVerticalOffset = null)
    {
        if (ViewModel.CurrentDocument is null || ViewModel.CurrentDocument.Pages.Count == 0)
        {
            return 0;
        }

        if (!ViewModel.CurrentDocument.IsContinuous || ContinuousScrollViewer.ViewportHeight <= 0)
        {
            return ViewModel.CurrentDocument.CurrentPageIndex;
        }

        double vOffset = explicitVerticalOffset ?? ContinuousScrollViewer.VerticalOffset;
        double zoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
        double centerY = (vOffset + (ContinuousScrollViewer.ViewportHeight / 2.0)) / zoom;

        double currentY = DocumentRepeaterMarginDip; // Margin.Top
        var pages = ViewModel.CurrentDocument.Pages;
        int step = ViewModel.CurrentDocument.IsDoublePage ? 2 : 1;
        for (int i = 0; i < pages.Count; i += step)
        {
            double pageHeight = pages[i].DisplayHeightDip;
            if (centerY <= currentY + pageHeight + 8.0)
            {
                return i;
            }
            currentY += pageHeight + 16.0; // Spacing = 16
        }

        return pages.Count - 1;
    }

    private double CalculateFractionalPageIndex(double? explicitVerticalOffset = null)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return 0.0;
        }

        if (!doc.IsContinuous || ContinuousScrollViewer.ViewportHeight <= 0)
        {
            return doc.CurrentPageIndex;
        }

        double vOffset = explicitVerticalOffset ?? ContinuousScrollViewer.VerticalOffset;
        double zoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
        double centerY = (vOffset + (ContinuousScrollViewer.ViewportHeight / 2.0)) / zoom;

        double currentY = DocumentRepeaterMarginDip;
        int step = doc.IsDoublePage ? 2 : 1;
        for (int i = 0; i < doc.Pages.Count; i += step)
        {
            double pageHeight = doc.Pages[i].DisplayHeightDip;
            if (centerY < currentY)
            {
                return i;
            }

            if (centerY <= currentY + pageHeight + 8.0)
            {
                double fraction = Math.Clamp((centerY - currentY) / Math.Max(1.0, pageHeight), 0.0, 1.0);
                return i + (fraction * step);
            }

            currentY += pageHeight + 16.0;
        }

        return doc.Pages.Count - 1;
    }

    private void ScrollToPage(int pageIndex, bool allowUnclampedOffset = false)
    {
        if (ViewModel.CurrentDocument is not { } doc || pageIndex < 0 || pageIndex >= doc.Pages.Count)
        {
            return;
        }

        _isProgrammaticPageScroll = true;

        if (ContinuousScrollViewer.VerticalScrollMode != ScrollMode.Enabled)
        {
            ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Enabled;
        }

        if (doc.IsContinuous)
        {
            double zoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
            double targetY = DocumentRepeaterMarginDip;
            var pages = doc.Pages;
            int step = doc.IsDoublePage ? 2 : 1;
            int targetRow = pageIndex / step;
            for (int r = 0; r < targetRow && r * step < pages.Count; r++)
            {
                targetY += pages[r * step].DisplayHeightDip + 16.0;
            }

            double rawOffset = Math.Max(0.0, targetY * zoom);
            double verticalOffset = (allowUnclampedOffset || ContinuousScrollViewer.ScrollableHeight <= 0.5)
                ? rawOffset
                : Math.Clamp(rawOffset, 0.0, ContinuousScrollViewer.ScrollableHeight);
            ContinuousScrollViewer.ChangeView(null, verticalOffset, null, disableAnimation: true);
            SetInteractiveViewportState(zoom, ContinuousScrollViewer.HorizontalOffset, verticalOffset);
            doc.LastVerticalOffset = verticalOffset;
            doc.FractionalPageIndex = pageIndex;
        }
        else
        {
            EnsureScrollModesEnabledForViewChange();
            ContinuousScrollViewer.ChangeView(0, 0, null, disableAnimation: true);
            SetInteractiveViewportState(
                ContinuousScrollViewer.ZoomFactor > 0.05 ? ContinuousScrollViewer.ZoomFactor : doc.ZoomFactor,
                0.0,
                0.0);
            doc.LastVerticalOffset = 0;
            doc.FractionalPageIndex = pageIndex;
            if (_isFittedVertically || ViewModel.IsPresentationMode)
            {
                DispatcherQueue.TryEnqueue(() => ExecuteFitVertical(force: true));
            }
            else
            {
                SyncPagedScrollViewerModes();
            }
        }

        ScheduleViewportUpdate();

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _isProgrammaticPageScroll = false;
        });
    }

    private void ApplyZoomAroundCenter(float newZoom)
    {
        if (_isApplyingZoom)
        {
            return;
        }

        _isApplyingZoom = true;
        _isFittedVertically = false;
        _pendingFitHorizontalOnLayout = false;
        _pendingFitVerticalOnLayout = false;
        try
        {
            double oldZoom = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor);
            double halfViewportW = ContinuousScrollViewer.ViewportWidth / 2.0;
            double halfViewportH = ContinuousScrollViewer.ViewportHeight / 2.0;

            double newOffsetX;
            if (ContinuousScrollViewer.ScrollableWidth > 0.5)
            {
                double viewportCenterX = (ContinuousScrollViewer.HorizontalOffset + halfViewportW) / oldZoom;
                newOffsetX = Math.Max(0, viewportCenterX * newZoom - halfViewportW);
            }
            else
            {
                double unzoomedW = ContinuousPagesRepeater.ActualWidth + ContinuousPagesRepeater.Margin.Left + ContinuousPagesRepeater.Margin.Right;
                newOffsetX = Math.Max(0, (unzoomedW * newZoom - ContinuousScrollViewer.ViewportWidth) / 2.0);
            }

            double viewportCenterY = (ContinuousScrollViewer.VerticalOffset + halfViewportH) / oldZoom;
            double newOffsetY = Math.Max(0, viewportCenterY * newZoom - halfViewportH);

            if (!_isHorizontalPushAnimating && PagesRepeaterPushTransform is not null && newZoom > 0.05f)
            {
                PagesRepeaterPushTransform.TranslateX = GetTargetDocumentOffsetDip(newZoom) / newZoom;
            }

            if (!_isHorizontalPushAnimating && FloatingTopTransform is not null)
            {
                FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
            }

            EnsureScrollModesEnabledForViewChange();
            ContinuousScrollViewer.ChangeView(newOffsetX, newOffsetY, newZoom, disableAnimation: true);
            SetInteractiveViewportState(newZoom, newOffsetX, newOffsetY);

            ViewModel.SetZoom(newZoom);
            SyncPagedScrollViewerModes();
            UpdateViewportPages(newZoom);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                SyncPagedScrollViewerModes();
                double liveZoom = ContinuousScrollViewer.ZoomFactor > 0.05
                    ? ContinuousScrollViewer.ZoomFactor
                    : (ViewModel.CurrentDocument?.ZoomFactor ?? newZoom);
                UpdateViewportPages(liveZoom);
            });
            ScheduleViewportUpdate();
        }
        finally
        {
            _isApplyingZoom = false;
        }
    }

    /// <summary>
    /// Executes vertical fitting, adjusting zoom so the current page (or page pair) fits comfortably within the viewport.
    /// </summary>
    /// <param name="viewportW">Optional explicit viewport width.</param>
    /// <param name="viewportH">Optional explicit viewport height.</param>
    /// <param name="force">If true, overrides any in-flight fit operation.</param>
    public void ExecuteFitVertical(double? viewportW = null, double? viewportH = null, bool force = false)
    {
        if ((_isApplyingFitZoom && !force) || ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        _isApplyingFitZoom = true;
        try
        {
            EnsureScrollModesEnabledForViewChange();
            int cur = Math.Clamp(doc.CurrentPageIndex, 0, doc.Pages.Count - 1);
            var page = doc.Pages[cur];

            bool isPres = ViewModel.IsPresentationMode;
            bool isContinuous = doc.IsContinuous && !isPres;
            bool isDoublePage = doc.IsDoublePage && !isPres;

            // RepeaterMargin in non-presentation modes is 16 on all sides (32 horizontal, 32 vertical).
            // Include page borders and a small viewport safety slack so Fit Page never triggers scrollbars.
            double baseMarginW = isPres ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
            double baseMarginH = isPres ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
            double borderW = isPres ? 0.0 : (isDoublePage ? 4.0 : 2.0);
            double borderH = isPres ? 0.0 : 2.0;
            double safetyW = isPres ? 0.0 : 2.0;
            double safetyH = isPres ? 0.0 : 2.0;

            double rawWidth = ContinuousScrollViewer.ActualWidth > 0
                ? ContinuousScrollViewer.ActualWidth
                : (_lastHandledScrollViewerSize.Width > 0 ? _lastHandledScrollViewerSize.Width : ContinuousScrollViewer.ViewportWidth);

            double vWidth = (viewportW.HasValue && viewportW.Value > 0)
                ? viewportW.Value
                : GetAvailableDocumentWidthDip(rawWidth);

            double vHeight = (viewportH.HasValue && viewportH.Value > 0)
                ? viewportH.Value
                : (ContinuousScrollViewer.ActualHeight > 0
                    ? ContinuousScrollViewer.ActualHeight
                    : (_lastHandledScrollViewerSize.Height > 0 ? _lastHandledScrollViewerSize.Height : ContinuousScrollViewer.ViewportHeight));

            if (isPres)
            {
                var (fsWidth, fsHeight) = GetFullScreenDimensionsDip();
                if (fsWidth > 0 && fsHeight > 0)
                {
                    if (!viewportW.HasValue || viewportW.Value <= 0 || vWidth < fsWidth)
                    {
                        vWidth = fsWidth;
                    }
                    if (!viewportH.HasValue || viewportH.Value <= 0 || vHeight < fsHeight)
                    {
                        vHeight = fsHeight;
                    }
                }
            }

            if (!isPres && ((!viewportW.HasValue && rawWidth < 200.0) || (!viewportH.HasValue && vHeight < 150.0)))
            {
                _pendingFitVerticalOnLayout = true;
                _pendingFitHorizontalOnLayout = false;
                return;
            }

            _pendingFitVerticalOnLayout = false;
            _pendingFitHorizontalOnLayout = false;

            double availW = Math.Max(100.0, vWidth - safetyW);
            double availH = Math.Max(100.0, vHeight - safetyH);
            double pageW = isDoublePage ? (page.DisplayWidthDip * 2.0 + 16.0) : page.DisplayWidthDip;
            double pageH = page.DisplayHeightDip;
            double contentW = pageW + borderW + baseMarginW;
            double contentH = pageH + borderH + baseMarginH;
            double targetZoom = Math.Clamp(Math.Min(availH / contentH, availW / contentW), DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);

            double hOffset = 0.0;
            double vOffset = 0.0;

            if (isContinuous)
            {
                double targetY = DocumentRepeaterMarginDip;
                int step = isDoublePage ? 2 : 1;
                int targetRow = cur / step;
                for (int r = 0; r < targetRow && r * step < doc.Pages.Count; r++)
                {
                    targetY += doc.Pages[r * step].DisplayHeightDip + 16.0;
                }

                double remainingY = Math.Max(0, vHeight - (pageH * targetZoom));
                vOffset = Math.Max(0, (targetY * targetZoom) - (remainingY / 2.0));
                hOffset = Math.Max(0, ((contentW * targetZoom) - vWidth) / 2.0);
                ContinuousScrollViewer.ChangeView(hOffset, vOffset, (float)targetZoom, disableAnimation: true);
            }
            else
            {
                ContinuousScrollViewer.ChangeView(0, 0, (float)targetZoom, disableAnimation: true);
            }

            SetInteractiveViewportState(targetZoom, isContinuous ? hOffset : 0.0, isContinuous ? vOffset : 0.0);

            if (!_isHorizontalPushAnimating && !_isSlideSwipeActive && !_isSlideSwipeAnimating && PagesRepeaterPushTransform is not null && targetZoom > 0.05)
            {
                PagesRepeaterPushTransform.TranslateX = GetTargetDocumentOffsetDip() / targetZoom;
            }

            _isFittedVertically = true;
            doc.ZoomFactor = targetZoom;
            SyncPagedScrollViewerModes();
            UpdateViewportPages(targetZoom);
            ScheduleViewportUpdate();

            bool enqueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    if (isContinuous)
                    {
                        float? deferredZoom = Math.Abs(ContinuousScrollViewer.ZoomFactor - targetZoom) > 0.005
                            ? (float)targetZoom
                            : null;
                        ContinuousScrollViewer.ChangeView(hOffset, vOffset, deferredZoom, disableAnimation: true);
                    }
                    else
                    {
                        ContinuousScrollViewer.ChangeView(0, 0, (float)targetZoom, disableAnimation: true);
                    }
                }
                finally
                {
                    if (Math.Abs(ContinuousScrollViewer.ZoomFactor - targetZoom) < 0.01)
                    {
                        _isApplyingFitZoom = false;
                    }
                }
            });

            if (!enqueued)
            {
                _isApplyingFitZoom = false;
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _isApplyingFitZoom = false;
                    });
                });
            }
        }
        catch
        {
            _isApplyingFitZoom = false;
            throw;
        }
    }

    /// <summary>
    /// Executes horizontal fitting, adjusting zoom so the current page (or page pair) fits width-wise within the viewport.
    /// </summary>
    /// <param name="viewportW">Optional explicit viewport width.</param>
    /// <param name="force">If true, overrides any in-flight fit operation.</param>
    public void ExecuteFitHorizontal(double? viewportW = null, bool force = false)
    {
        if ((_isApplyingFitZoom && !force) || ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        _isApplyingFitZoom = true;
        try
        {
            EnsureScrollModesEnabledForViewChange();
            int cur = Math.Clamp(doc.CurrentPageIndex, 0, doc.Pages.Count - 1);
            var page = doc.Pages[cur];

            bool isPres = ViewModel.IsPresentationMode;
            bool isContinuous = doc.IsContinuous && !isPres;
            bool isDoublePage = doc.IsDoublePage && !isPres;

            // RepeaterMargin in non-presentation modes is 16 on left and 16 on right = 32 DIPs.
            // Include the margin and page border in base content width plus extra safety slack so horizontal scrollbar never appears.
            double baseMargin = isPres ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
            double borderW = isPres ? 0.0 : (isDoublePage ? 4.0 : 2.0);
            double targetW = (isDoublePage ? (page.DisplayWidthDip * 2.0 + 16.0) : page.DisplayWidthDip) + borderW + baseMargin;

            // Extra safety slack (4 DIPs) to guarantee ExtentWidth < ViewportWidth
            double safetyPadding = isPres ? 0.0 : 4.0;

            double rawWidth = ContinuousScrollViewer.ActualWidth > 0
                ? ContinuousScrollViewer.ActualWidth
                : (_lastHandledScrollViewerSize.Width > 0 ? _lastHandledScrollViewerSize.Width : ContinuousScrollViewer.ViewportWidth);

            double vWidth = (viewportW.HasValue && viewportW.Value > 0)
                ? viewportW.Value
                : GetAvailableDocumentWidthDip(rawWidth);

            if (isPres)
            {
                var (fsWidth, _) = GetFullScreenDimensionsDip();
                if (fsWidth > 0 && (!viewportW.HasValue || viewportW.Value <= 0 || vWidth < fsWidth))
                {
                    vWidth = fsWidth;
                }
            }

            if (!isPres && !viewportW.HasValue && rawWidth < 200.0)
            {
                _pendingFitHorizontalOnLayout = true;
                _pendingFitVerticalOnLayout = false;
                return;
            }

            _pendingFitHorizontalOnLayout = false;
            _pendingFitVerticalOnLayout = false;

            double availW = Math.Max(100.0, vWidth - safetyPadding);
            double targetZoom = Math.Clamp(availW / targetW, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);

            double? targetVOffset = null;
            if (isContinuous)
            {
                double targetY = DocumentRepeaterMarginDip;
                int step = doc.IsDoublePage ? 2 : 1;
                int targetRow = cur / step;
                for (int r = 0; r < targetRow && r * step < doc.Pages.Count; r++)
                {
                    targetY += doc.Pages[r * step].DisplayHeightDip + 16.0;
                }
                targetVOffset = targetY * targetZoom;
            }
            else
            {
                targetVOffset = 0;
            }

            if (!_isHorizontalPushAnimating && PagesRepeaterPushTransform is not null && targetZoom > 0.05)
            {
                PagesRepeaterPushTransform.TranslateX = GetTargetDocumentOffsetDip() / targetZoom;
            }

            _isFittedVertically = false;
            ContinuousScrollViewer.ChangeView(0, targetVOffset, (float)targetZoom, disableAnimation: true);
            SetInteractiveViewportState(targetZoom, 0.0, targetVOffset ?? 0.0);
            doc.ZoomFactor = targetZoom;
            SyncPagedScrollViewerModes();
            UpdateViewportPages(targetZoom);
            ScheduleViewportUpdate();

            bool enqueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    if (doc.IsContinuous)
                    {
                        float? deferredZoom = Math.Abs(ContinuousScrollViewer.ZoomFactor - targetZoom) > 0.005
                            ? (float)targetZoom
                            : null;
                        ContinuousScrollViewer.ChangeView(0, targetVOffset, deferredZoom, disableAnimation: true);
                    }
                    else
                    {
                        ContinuousScrollViewer.ChangeView(0, targetVOffset, (float)targetZoom, disableAnimation: true);
                    }
                }
                finally
                {
                    if (Math.Abs(ContinuousScrollViewer.ZoomFactor - targetZoom) < 0.01)
                    {
                        _isApplyingFitZoom = false;
                    }
                }
            });

            if (!enqueued)
            {
                _isApplyingFitZoom = false;
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _isApplyingFitZoom = false;
                    });
                });
            }
        }
        catch
        {
            _isApplyingFitZoom = false;
            throw;
        }
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key)
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private void OnScrollViewerPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        EnsureTouchpadRawInputHook();
        if (_isAutoScrolling)
        {
            StopAutoScroll();
        }

        if (ReferenceEquals(e, _lastProcessedWheelEventArgs) || ViewModel.CurrentDocument is not { } doc)
        {
            return;
        }

        _lastProcessedWheelEventArgs = e;
        _isLastPointerInputTouch = false;
        _isLastPointerInputPen = false;
        if (_isTouchScrollScrubberVisible && !_isDraggingTouchScrollScrubber)
        {
            HideTouchScrollScrubberImmediate();
        }

        doc.NotifyUserDocumentScrollInitiated();

        var currentPt = e.GetCurrentPoint(ContinuousScrollViewer);
        var props = currentPt.Properties;
        bool isCtrlPressed = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Control) != 0
            || IsKeyDown(Windows.System.VirtualKey.Control)
            || IsKeyDown(Windows.System.VirtualKey.LeftControl)
            || IsKeyDown(Windows.System.VirtualKey.RightControl);

        bool isShiftDown = IsKeyDown(Windows.System.VirtualKey.Shift)
            || IsKeyDown(Windows.System.VirtualKey.LeftShift)
            || IsKeyDown(Windows.System.VirtualKey.RightShift);
        bool isShiftKeyHeld = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0
            || isShiftDown;
        bool isTouchpadHorizontalWheel = props.IsHorizontalMouseWheel && !isShiftKeyHeld;
        bool isShiftPressed = isShiftKeyHeld || props.IsHorizontalMouseWheel;

        bool isZoomedInPagedMode = (!doc.IsContinuous || ViewModel.IsPresentationMode) &&
            ShouldUseNativeDirectManipulationInPagedMode();
        bool isOverlayActive = TouchShapeDrawOverlay?.Visibility == Visibility.Visible ||
            TouchInkDrawOverlay?.Visibility == Visibility.Visible ||
            TouchHighlightDrawOverlay?.Visibility == Visibility.Visible;

        if (!isShiftPressed || isCtrlPressed)
        {
            if (doc.IsContinuous && !ViewModel.IsPresentationMode && ContinuousScrollViewer.VerticalScrollMode != ScrollMode.Enabled)
            {
                ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Enabled;
            }
        }

        if (isCtrlPressed)
        {
            if (_isSlideSwipeActive || _isSlideSwipeAnimating || _isTouchpadWheelSwipeActive)
            {
                CancelInteractiveSlideSwipeImmediate(stopSmoothZoom: false);
            }

            EnsureScrollModesEnabledForViewChange();
            _isFittedVertically = false;
            if (!doc.IsContinuous || ViewModel.IsPresentationMode)
            {
                if (isZoomedInPagedMode &&
                    !_isSmoothZoomRenderingSubscribed &&
                    !isOverlayActive &&
                    ScrollViewerInnerGrid?.ManipulationMode == ManipulationModes.System &&
                    Math.Abs(props.MouseWheelDelta) < 120)
                {
                    return;
                }

                e.Handled = true;
                int zoomDelta = props.MouseWheelDelta;
                if (zoomDelta != 0)
                {
                    StartOrUpdateSmoothWheelZoom(currentPt.Position, zoomDelta);
                }

                return;
            }

            if (isOverlayActive)
            {
                e.Handled = true;
                int zoomDelta = props.MouseWheelDelta;
                if (zoomDelta != 0)
                {
                    StartOrUpdateSmoothWheelZoom(currentPt.Position, zoomDelta);
                }

                return;
            }

            return;
        }

        // Precision Touchpad 2-finger horizontal swipe in unzoomed Paged / Presentation mode:
        // In Windows (WM_MOUSEHWHEEL), MouseWheelDelta > 0 means scroll right (content moves left -> swiping 2 fingers left -> Next slide),
        // and MouseWheelDelta < 0 means scroll left (content moves right -> swiping 2 fingers right -> Previous slide).
        if (isTouchpadHorizontalWheel)
        {
            int tpDelta = props.MouseWheelDelta;
            if (tpDelta != 0)
            {
                if (CanUseInteractiveSlideSwipe())
                {
                    bool swipingContentRight = tpDelta < 0;
                    if (_isSlideSwipeActive ||
                        _isSlideSwipeAnimating ||
                        _isDrainingTouchpadInertia ||
                        (!isZoomedInPagedMode && CanStartSwipeInDirection(swipingRight: swipingContentRight)))
                    {
                        e.Handled = true;
                        HandleTouchpadHorizontalSlideSwipe(tpDelta);
                        return;
                    }
                }

                if (isOverlayActive)
                {
                    e.Handled = true;
                    PanPagedScrollViewerBy(-tpDelta * 0.9, 0.0);
                    return;
                }
            }

            // Let ContinuousScrollViewer handle native Precision Touchpad horizontal/2D scrolling & inertia.
            return;
        }

        if (isShiftKeyHeld)
        {
            e.Handled = true;
            int delta = props.MouseWheelDelta;
            if (delta != 0)
            {
                CancelInteractiveSlideSwipeImmediate();
                _isFittedVertically = false;

                if (CanPanHorizontallyInPagedMode() || ContinuousScrollViewer.ScrollableWidth > 1.0)
                {
                    double scrollDelta = props.IsHorizontalMouseWheel
                        ? (delta * 0.9)
                        : (delta > 0 ? -120.0 : 120.0);
                    PanPagedScrollViewerBy(-scrollDelta, 0.0);
                }
                else if (!doc.IsContinuous || ViewModel.IsPresentationMode)
                {
                    if (delta > 0)
                    {
                        doc.PreviousPage();
                    }
                    else
                    {
                        doc.NextPage();
                    }
                }

                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    SyncPagedScrollViewerModes();
                });
            }
            return;
        }

        if (!doc.IsContinuous || ViewModel.IsPresentationMode)
        {
            // If an interactive horizontal touchpad swipe or its inertia drain is active, ignore stray vertical wheel jitter
            if (_isSlideSwipeActive || _isSlideSwipeAnimating || _isDrainingTouchpadInertia)
            {
                e.Handled = true;
                return;
            }

            int delta = props.MouseWheelDelta;
            if (delta != 0)
            {
                EnsureInteractiveViewportStateInitialized(doc);
                double vh = ContinuousScrollViewer.ViewportHeight > 0 ? ContinuousScrollViewer.ViewportHeight : ContinuousScrollViewer.ActualHeight;
                double maxScrollY = Math.Max(
                    ContinuousScrollViewer.ScrollableHeight,
                    (GetUnzoomedScrollContentHeightDip(doc, _interactiveZoomFactor, vh) * _interactiveZoomFactor) - vh);
                double curV = _hasInteractiveViewportState ? _interactiveOffsetY : ContinuousScrollViewer.VerticalOffset;
                bool canScrollVertically = maxScrollY > 4.0 && !_isFittedVertically;
                bool atTop = curV <= 4.0;
                bool atBottom = curV >= maxScrollY - 4.0;

                bool isDiscreteMouseWheel = Math.Abs(delta) >= 120 && (Math.Abs(delta) % 120 == 0);
                if (!isDiscreteMouseWheel && isZoomedInPagedMode)
                {
                    if (isOverlayActive && canScrollVertically)
                    {
                        e.Handled = true;
                        PanPagedScrollViewerBy(0.0, delta * 0.85);
                    }

                    // Let ContinuousScrollViewer handle native Precision Touchpad 2D scrolling & inertia.
                    return;
                }
                else if (!canScrollVertically || (delta > 0 && atTop) || (delta < 0 && atBottom))
                {
                    e.Handled = true;

                    // Distinguish discrete physical mouse wheel detents (multiples of 120) from continuous Precision Touchpad
                    // sub-detent packets so diagonal 2-finger horizontal touchpad swipes are never hijacked by tiny vertical drift.
                    if (!isDiscreteMouseWheel)
                    {
                        const double TouchpadVerticalSlideStep = 60.0;
                        const long TouchpadVerticalMinFlipIntervalMs = 35;

                        long nowTick = Environment.TickCount64;
                        if (nowTick - _lastTouchpadHorizontalPacketTick < 220)
                        {
                            return;
                        }

                        if (nowTick - _lastTouchpadVerticalPacketTick > 140)
                        {
                            _touchpadVerticalWheelAccum = 0.0;
                            _touchpadHorizontalWheelAccum = 0.0;
                        }
                        else if (_touchpadVerticalWheelAccum != 0.0 && Math.Sign(delta) != Math.Sign(_touchpadVerticalWheelAccum))
                        {
                            _touchpadVerticalWheelAccum = 0.0;
                        }

                        _lastTouchpadVerticalPacketTick = nowTick;
                        _touchpadVerticalWheelAccum = Math.Clamp(
                            _touchpadVerticalWheelAccum + delta,
                            -TouchpadVerticalSlideStep * 2.0,
                            TouchpadVerticalSlideStep * 2.0);

                        if (nowTick < _ignoreTouchpadVerticalFlipUntilTick ||
                            Math.Abs(_touchpadVerticalWheelAccum) < TouchpadVerticalSlideStep ||
                            Math.Abs(_touchpadHorizontalWheelAccum) >= Math.Abs(_touchpadVerticalWheelAccum))
                        {
                            return;
                        }

                        _touchpadVerticalWheelAccum -= Math.Sign(_touchpadVerticalWheelAccum) * TouchpadVerticalSlideStep;
                        _ignoreTouchpadVerticalFlipUntilTick = nowTick + TouchpadVerticalMinFlipIntervalMs;
                    }

                    CancelInteractiveSlideSwipeImmediate();
                    if (delta > 0)
                    {
                        doc.PreviousPage();
                    }
                    else
                    {
                        doc.NextPage();
                    }

                    if (_isFittedVertically || ViewModel.IsPresentationMode)
                    {
                        DispatcherQueue.TryEnqueue(() => ExecuteFitVertical());
                    }
                }
                else
                {
                    e.Handled = true;
                    PanPagedScrollViewerBy(0.0, delta * 0.85);
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncPagedScrollViewerModes);
                }
            }
        }
        else if ((TouchShapeDrawOverlay?.Visibility == Visibility.Visible ||
                  TouchInkDrawOverlay?.Visibility == Visibility.Visible ||
                  TouchHighlightDrawOverlay?.Visibility == Visibility.Visible) &&
                 props.MouseWheelDelta != 0)
        {
            e.Handled = true;
            PanPagedScrollViewerBy(0.0, props.MouseWheelDelta * 0.85);
        }
    }

    private void OnPrevZonePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        PrevPageArrowPill.Opacity = 1.0;
    }

    private void OnPrevZonePointerExited(object sender, PointerRoutedEventArgs e)
    {
        PrevPageArrowPill.Opacity = 0.0;
    }

    private void OnPrevZoneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_isSlideSwipeActive || _isSlideSwipeAnimating || (Environment.TickCount64 - _lastSlideSwipeCompletedTick < 180))
        {
            return;
        }

        CancelInteractiveSlideSwipeImmediate();
        ViewModel.CurrentDocument?.PreviousPage();
        if (_isFittedVertically || ViewModel.IsPresentationMode)
        {
            DispatcherQueue.TryEnqueue(() => ExecuteFitVertical());
        }
    }

    private void OnNextZonePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        NextPageArrowPill.Opacity = 1.0;
    }

    private void OnNextZonePointerExited(object sender, PointerRoutedEventArgs e)
    {
        NextPageArrowPill.Opacity = 0.0;
    }

    private void OnNextZoneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_isSlideSwipeActive || _isSlideSwipeAnimating || (Environment.TickCount64 - _lastSlideSwipeCompletedTick < 180))
        {
            return;
        }

        CancelInteractiveSlideSwipeImmediate();
        ViewModel.CurrentDocument?.NextPage();
        if (_isFittedVertically || ViewModel.IsPresentationMode)
        {
            DispatcherQueue.TryEnqueue(() => ExecuteFitVertical());
        }
    }

    private void OnExitPresentationZonePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        ExitPresentationCloseBtnPill.Opacity = 1.0;
    }

    private void OnExitPresentationZonePointerExited(object sender, PointerRoutedEventArgs e)
    {
        ExitPresentationCloseBtnPill.Opacity = 0.0;
    }

    private void OnExitPresentationZonePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsPresentationMode)
        {
            return;
        }

        Microsoft.UI.Input.PointerPoint pt = e.GetCurrentPoint(ExitPresentationTopZone);
        bool isPrimary = e.Pointer.PointerDeviceType is Microsoft.UI.Input.PointerDeviceType.Touch or Microsoft.UI.Input.PointerDeviceType.Pen ||
                         pt.Properties.IsLeftButtonPressed;
        if (!isPrimary)
        {
            return;
        }

        e.Handled = true;
        ViewModel.ExitPresentationCommand.Execute(null);
    }

    private void OnExitPresentationZoneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (!ViewModel.IsPresentationMode)
        {
            return;
        }

        e.Handled = true;
        ViewModel.ExitPresentationCommand.Execute(null);
    }

    private void OnExitPresentationZoneDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnDocumentPointerMoved(object sender, PointerRoutedEventArgs e)
    {
    }

    private void ApplyInitialZoomForDocument()
    {
        if (ViewModel.CurrentDocument is null)
        {
            return;
        }

        ApplyZoomPreferenceByIndex(ViewModel.DefaultZoomIndex);
    }

    private void OnDefaultZoomPreferenceChanged(int zoomIndex)
    {
        if (ViewModel.CurrentDocument is not null && !ViewModel.IsPresentationMode)
        {
            ApplyZoomPreferenceByIndex(zoomIndex);
        }
    }

    private void ApplyCustomRestoredZoom(DocumentViewModel doc, double restoredZoom)
    {
        _isFittedVertically = false;
        _pendingFitHorizontalOnLayout = false;
        _pendingFitVerticalOnLayout = false;
        double? targetVOffset = null;
        if (doc.IsContinuous)
        {
            double targetY = DocumentRepeaterMarginDip;
            var pages = doc.Pages;
            int step = doc.IsDoublePage ? 2 : 1;
            int targetRow = doc.CurrentPageIndex / step;
            for (int r = 0; r < targetRow && r * step < pages.Count; r++)
            {
                targetY += pages[r * step].DisplayHeightDip + 16.0;
            }
            targetVOffset = targetY * restoredZoom;
        }
        else
        {
            targetVOffset = 0;
        }

        EnsureScrollModesEnabledForViewChange();
        ContinuousScrollViewer.ChangeView(0, targetVOffset, (float)restoredZoom, disableAnimation: true);
        doc.ZoomFactor = restoredZoom;
        UpdateZoomSlider(restoredZoom);
        SyncPagedScrollViewerModes();
        UpdateViewportPages(restoredZoom);
        ScheduleViewportUpdate();
    }

    private void ApplyZoomPreferenceByIndex(int zoomIndex)
    {
        switch (zoomIndex)
        {
            case 0:
                ExecuteFitHorizontal(force: true);
                break;
            case 1:
                ExecuteFitVertical(force: true);
                break;
            default:
                _isFittedVertically = false;
                ApplyZoomAroundCenter(1.0f);
                if (ViewModel.CurrentDocument is { } doc)
                {
                    ScrollToPage(doc.CurrentPageIndex, allowUnclampedOffset: true);
                }
                break;
        }
    }

    private void OnNotificationRequested(string title, string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.TryConsumePendingNotification(out string consumedTitle, out string consumedMessage))
            {
                ShowTopNotification(consumedTitle, consumedMessage);
            }
            else
            {
                ShowTopNotification(title, message);
            }
        });
    }

    private void ShowTopNotification(string title, string message)
    {
        if (TopNotificationInfoBar is null)
        {
            return;
        }

        _topNotificationTimer.Stop();
        TopNotificationInfoBar.Title = title;
        TopNotificationInfoBar.Message = message;
        TopNotificationInfoBar.IsOpen = true;
        if (TopNotificationContainer is not null)
        {
            TopNotificationContainer.Visibility = Visibility.Visible;
        }

        _topNotificationTimer.Start();
    }

    private void OnTopNotificationTimerTick(object? sender, object e)
    {
        _topNotificationTimer.Stop();
        if (TopNotificationInfoBar is not null)
        {
            TopNotificationInfoBar.IsOpen = false;
        }

        if (TopNotificationContainer is not null)
        {
            TopNotificationContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTopNotificationInfoBarCloseButtonClick(InfoBar sender, object args)
    {
        DismissTopNotification();
    }

    private void DismissTopNotification()
    {
        _topNotificationTimer.Stop();
        if (TopNotificationInfoBar is not null)
        {
            TopNotificationInfoBar.IsOpen = false;
        }

        if (TopNotificationContainer is not null)
        {
            TopNotificationContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void SetFullScreenInfoBarOpen(bool isOpen)
    {
        if (FullScreenInfoBar is not null)
        {
            FullScreenInfoBar.IsOpen = isOpen;
        }

        if (FullScreenInfoBarContainer is not null)
        {
            FullScreenInfoBarContainer.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnPresentationHideTimerTick(object? sender, object e)
    {
        _presentationHideTimer.Stop();
        SetFullScreenInfoBarOpen(false);
    }

    private void OnFullScreenInfoBarCloseButtonClick(InfoBar sender, object args)
    {
        _presentationHideTimer.Stop();
        SetFullScreenInfoBarOpen(false);
    }

    private void OnAnnotationNoticeCloseButtonClick(InfoBar sender, object args)
    {
        ViewModel.IsAnnotationNoticeOpen = false;
    }

    private void OnEscapeAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (MouseSelectionFlyout?.IsOpen == true)
        {
            args.Handled = true;
            MouseSelectionFlyout.Hide();
            ReturnFocusToViewer();
            return;
        }

        if (ToolbarColorFlyout?.IsOpen == true)
        {
            args.Handled = true;
            ToolbarColorFlyout.Hide();
            ReturnFocusToViewer();
            return;
        }

        if (AnnotationQuickBarFlyout?.IsOpen == true)
        {
            args.Handled = true;
            _quickBarClosedProgrammatically = true;
            AnnotationQuickBarFlyout.Hide();
            ReturnFocusToViewer();
            return;
        }

        if (AnnotationEditorFlyout?.IsOpen == true)
        {
            args.Handled = true;
            AnnotationEditorFlyout.Hide();
            ReturnFocusToViewer();
            return;
        }

        if (TouchEmptyHoldCommandBarFlyout?.IsOpen == true)
        {
            args.Handled = true;
            TouchEmptyHoldCommandBarFlyout.Hide();
            return;
        }

        if (ViewModel.ActiveTool == AnnotationTool.Shape && CancelShapeDrawingOnAllCanvases())
        {
            args.Handled = true;
            return;
        }

        if (ViewModel.ActiveTool != AnnotationTool.Select)
        {
            args.Handled = true;
            DismissTopNotification();
            ViewModel.CancelActiveInsertTool();
            ReturnFocusToViewer();
            return;
        }

        if (ViewModel.IsSearchOpen)
        {
            args.Handled = true;
            ViewModel.CloseSearch();
            ReturnFocusToViewer();
        }
        else if (ViewModel.IsPresentationMode)
        {
            args.Handled = true;
            ViewModel.ExitPresentationCommand.Execute(null);
        }
        else if (ViewModel.IsFullScreen)
        {
            args.Handled = true;
            ViewModel.ToggleFullScreenCommand.Execute(null);
        }
    }

    /// <summary>
    /// Handles window-level tunneling key events for document navigation and classic keyboard shortcuts.
    /// </summary>
    /// <param name="e">Key event arguments.</param>
    public void HandleWindowPreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (_isAutoScrolling)
        {
            StopAutoScroll();
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                return;
            }
        }

        object? focusedObj = XamlRoot is not null ? FocusManager.GetFocusedElement(XamlRoot) : null;
        if (IsInsideContentDialog(focusedObj as DependencyObject))
        {
            return;
        }

        bool isCtrl = IsKeyDown(Windows.System.VirtualKey.Control)
            || IsKeyDown(Windows.System.VirtualKey.LeftControl)
            || IsKeyDown(Windows.System.VirtualKey.RightControl);
        bool isShift = IsKeyDown(Windows.System.VirtualKey.Shift)
            || IsKeyDown(Windows.System.VirtualKey.LeftShift)
            || IsKeyDown(Windows.System.VirtualKey.RightShift);
        bool isAlt = IsKeyDown(Windows.System.VirtualKey.Menu)
            || IsKeyDown(Windows.System.VirtualKey.LeftMenu)
            || IsKeyDown(Windows.System.VirtualKey.RightMenu);

        // Global shortcuts that work even when the search box or page box is focused:
        if (isAlt && !isCtrl && e.Key == Windows.System.VirtualKey.Enter)
        {
            if (ViewModel.HasDocument)
            {
                e.Handled = true;
                _ = ViewModel.TogglePropertiesCommand.ExecuteAsync(null);
                return;
            }
        }

        if (isCtrl && !isAlt)
        {
            if (e.Key == Windows.System.VirtualKey.W || e.Key == Windows.System.VirtualKey.F4)
            {
                if (ViewModel.HasDocument)
                {
                    e.Handled = true;
                    _ = ViewModel.CloseDocumentAsync();
                }
                return;
            }

            if (e.Key == Windows.System.VirtualKey.O && !isShift)
            {
                e.Handled = true;
                _ = ViewModel.OpenFileCommand.ExecuteAsync(null);
                return;
            }

            if (e.Key == Windows.System.VirtualKey.F && !isShift)
            {
                if (ViewModel.HasDocument)
                {
                    e.Handled = true;
                    ViewModel.OpenSearch();
                }
                return;
            }
        }

        if (!isCtrl && !isAlt)
        {
            if (e.Key == Windows.System.VirtualKey.F3 && ViewModel.HasDocument)
            {
                e.Handled = true;
                if (!ViewModel.IsSearchOpen)
                {
                    ViewModel.OpenSearch();
                }
                else if (isShift)
                {
                    _ = ViewModel.FindPreviousMatchAsync();
                }
                else
                {
                    _ = ViewModel.FindNextMatchAsync();
                }
                return;
            }

            if (e.Key == Windows.System.VirtualKey.F5 && ViewModel.HasDocument)
            {
                e.Handled = true;
                ViewModel.StartPresentation();
                return;
            }

            if (e.Key == Windows.System.VirtualKey.F11)
            {
                e.Handled = true;
                ViewModel.ToggleFullScreen();
                return;
            }
        }

        if (isCtrl && !isAlt && !isShift && e.Key == Windows.System.VirtualKey.C && ViewModel.HasTextSelection)
        {
            if (focusedObj is not RichEditBox &&
                (focusedObj is not TextBox focusedTextBox || focusedTextBox.SelectionLength == 0))
            {
                e.Handled = true;
                ViewModel.CopySelectedText();
                return;
            }
        }

        // If a TextBox, RichEditBox (inline PDF text editor), or PasswordBox has focus, let it handle its own text editing and caret navigation.
        if (focusedObj is TextBox or RichEditBox or PasswordBox || _isInlineTextEditorOpen)
        {
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Shift)
        {
            RefreshActiveShapePreviewConstraints();
        }

        if (!isCtrl && !isAlt && e.Key == Windows.System.VirtualKey.Escape)
        {
            if (ViewModel.ActiveTool == AnnotationTool.Shape && CancelShapeDrawingOnAllCanvases())
            {
                e.Handled = true;
                return;
            }

            if (ViewModel.ActiveTool != AnnotationTool.Select)
            {
                e.Handled = true;
                DismissTopNotification();
                ViewModel.CancelActiveInsertTool();
                ReturnFocusToViewer();
                return;
            }

            if (ViewModel.IsSearchOpen)
            {
                e.Handled = true;
                ViewModel.CloseSearch();
                ReturnFocusToViewer();
                return;
            }

            if (ViewModel.CurrentDocument is { SelectedAnnotations.Count: > 0 } multiClearDoc)
            {
                e.Handled = true;
                multiClearDoc.ClearMultiSelection();
                return;
            }

            if (ViewModel.HasTextSelection)
            {
                e.Handled = true;
                ViewModel.CurrentDocument?.ClearSelection();
                return;
            }

            if (ViewModel.IsPresentationMode)
            {
                e.Handled = true;
                ViewModel.ExitPresentation();
                return;
            }

            if (ViewModel.IsFullScreen)
            {
                e.Handled = true;
                ViewModel.ToggleFullScreen();
                return;
            }

            if (ViewModel.IsAnnotationToolbarOpen)
            {
                e.Handled = true;
                ViewModel.IsAnnotationToolbarOpen = false;
                ViewModel.IsAnnotationNoticeOpen = false;
                return;
            }
        }

        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        if (!isCtrl && !isAlt && e.Key is Windows.System.VirtualKey.Delete or Windows.System.VirtualKey.Back &&
            doc.SelectedAnnotations.Count > 1)
        {
            e.Handled = true;
            _ = doc.DeleteSelectedAnnotationsAsync();
            return;
        }

        if (isCtrl && !isAlt)
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.C when !isShift:
                    if (ViewModel.HasTextSelection)
                    {
                        e.Handled = true;
                        ViewModel.CopySelectedText();
                    }
                    else if (doc.SelectedAnnotation is { CanCopyOrCut: true } copySel)
                    {
                        e.Handled = true;
                        HideAnnotationPopupsImmediate();
                        CopyAnnotationToClipboard(copySel);
                    }
                    return;

                case Windows.System.VirtualKey.X when !isShift:
                    if (!ViewModel.HasTextSelection && doc.SelectedAnnotation is { CanCopyOrCut: true } cutSel)
                    {
                        e.Handled = true;
                        HideAnnotationPopupsImmediate();
                        _ = CutAnnotationToClipboardAsync(doc, cutSel);
                    }
                    return;

                case Windows.System.VirtualKey.V when !isShift:
                    if (_copiedAnnotation is not null)
                    {
                        e.Handled = true;
                        _ = PasteCopiedAnnotationFromKeyboardAsync(doc);
                    }
                    return;

                case Windows.System.VirtualKey.Z when !isShift:
                    if (doc.CanUndoAnnotation)
                    {
                        e.Handled = true;
                        ClearActiveTouchHighlight();
                        HideAnnotationPopupsImmediate();
                        _ = doc.UndoAnnotationAsync();
                    }
                    return;

                case Windows.System.VirtualKey.Z when isShift:
                case Windows.System.VirtualKey.Y when !isShift:
                    if (doc.CanRedoAnnotation)
                    {
                        e.Handled = true;
                        ClearActiveTouchHighlight();
                        HideAnnotationPopupsImmediate();
                        _ = doc.RedoAnnotationAsync();
                    }
                    return;

                case Windows.System.VirtualKey.S:
                    e.Handled = true;
                    if (isShift)
                    {
                        _ = ViewModel.SaveAsCommand.ExecuteAsync(null);
                    }
                    else
                    {
                        _ = ViewModel.SaveCommand.ExecuteAsync(null);
                    }

                    return;

                case Windows.System.VirtualKey.P:
                    e.Handled = true;
                    _ = ViewModel.PrintAsync();
                    return;

                case Windows.System.VirtualKey.N when isShift:
                    e.Handled = true;
                    _ = ViewModel.OpenCopyCommand.ExecuteAsync(null);
                    return;

                case Windows.System.VirtualKey.O when isShift:
                    e.Handled = true;
                    _ = ViewModel.OpenWithCommand.ExecuteAsync(null);
                    return;

                case Windows.System.VirtualKey.B:
                    e.Handled = true;
                    ViewModel.ToggleSidebar();
                    return;

                case Windows.System.VirtualKey.I:
                    e.Handled = true;
                    ViewModel.ToggleNightMode();
                    return;

                case Windows.System.VirtualKey.R:
                    e.Handled = true;
                    if (isShift)
                    {
                        ViewModel.RotateCounterClockwise();
                    }
                    else
                    {
                        ViewModel.RotateClockwise();
                    }
                    return;

                case Windows.System.VirtualKey.Right:
                    e.Handled = true;
                    ViewModel.RotateClockwise();
                    return;

                case Windows.System.VirtualKey.Left:
                    e.Handled = true;
                    ViewModel.RotateCounterClockwise();
                    return;

                case Windows.System.VirtualKey.Add:
                case (Windows.System.VirtualKey)187:
                    e.Handled = true;
                    OnZoomInClick(this, new RoutedEventArgs());
                    return;

                case Windows.System.VirtualKey.Subtract:
                case (Windows.System.VirtualKey)189:
                    e.Handled = true;
                    OnZoomOutClick(this, new RoutedEventArgs());
                    return;

                case Windows.System.VirtualKey.Number0:
                case Windows.System.VirtualKey.NumberPad0:
                    e.Handled = true;
                    ExecuteFitVertical(force: true);
                    return;

                case Windows.System.VirtualKey.Number1:
                case Windows.System.VirtualKey.NumberPad1:
                    e.Handled = true;
                    _isFittedVertically = false;
                    ApplyZoomAroundCenter(1.0f);
                    return;

                case Windows.System.VirtualKey.Number2:
                case Windows.System.VirtualKey.NumberPad2:
                    e.Handled = true;
                    ExecuteFitHorizontal(force: true);
                    return;

                case Windows.System.VirtualKey.Home:
                    e.Handled = true;
                    NavigateToDocumentStart();
                    return;

                case Windows.System.VirtualKey.End:
                    e.Handled = true;
                    NavigateToDocumentEnd();
                    return;
            }

            return;
        }

        if (isAlt && !isCtrl && e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _ = ViewModel.ShowPropertiesCommand.ExecuteAsync(null);
            return;
        }

        if (!isCtrl && !isAlt)
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.F9:
                    e.Handled = true;
                    ViewModel.ToggleSidebar();
                    return;

                case Windows.System.VirtualKey.Down:
                    e.Handled = true;
                    HandleDirectionalVertical(down: true, isPageStep: false);
                    return;

                case Windows.System.VirtualKey.Up:
                    e.Handled = true;
                    HandleDirectionalVertical(down: false, isPageStep: false);
                    return;

                case Windows.System.VirtualKey.PageDown:
                    e.Handled = true;
                    HandleDirectionalVertical(down: true, isPageStep: true);
                    return;

                case Windows.System.VirtualKey.PageUp:
                    e.Handled = true;
                    HandleDirectionalVertical(down: false, isPageStep: true);
                    return;

                case Windows.System.VirtualKey.Space:
                    e.Handled = true;
                    HandleDirectionalVertical(down: !isShift, isPageStep: true);
                    return;

                case Windows.System.VirtualKey.Right:
                    e.Handled = true;
                    HandleDirectionalHorizontal(right: true);
                    return;

                case Windows.System.VirtualKey.Left:
                    e.Handled = true;
                    HandleDirectionalHorizontal(right: false);
                    return;

                case Windows.System.VirtualKey.Home:
                    e.Handled = true;
                    NavigateToDocumentStart();
                    return;

                case Windows.System.VirtualKey.End:
                    e.Handled = true;
                    NavigateToDocumentEnd();
                    return;
            }
        }
    }

    private static bool IsInsideContentDialog(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ContentDialog)
            {
                return true;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private void HandleDirectionalVertical(bool down, bool isPageStep)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        if (doc.IsContinuous && !ViewModel.IsPresentationMode)
        {
            double step = isPageStep
                ? Math.Max(160.0, ContinuousScrollViewer.ViewportHeight * 0.85)
                : 84.0;
            ScrollVerticallyBy(down ? step : -step);
            return;
        }

        // Non-continuous mode or Presentation mode:
        if (!isPageStep && !ViewModel.IsPresentationMode && !_isFittedVertically && ContinuousScrollViewer.ScrollableHeight > 4.0)
        {
            bool atTop = ContinuousScrollViewer.VerticalOffset <= 4.0;
            bool atBottom = ContinuousScrollViewer.VerticalOffset >= ContinuousScrollViewer.ScrollableHeight - 4.0;
            if ((down && !atBottom) || (!down && !atTop))
            {
                double newV = Math.Clamp(
                    ContinuousScrollViewer.VerticalOffset + (down ? 84.0 : -84.0),
                    0.0,
                    ContinuousScrollViewer.ScrollableHeight);
                ContinuousScrollViewer.ChangeView(null, newV, null, disableAnimation: true);
                doc.LastVerticalOffset = newV;
                ScheduleViewportUpdate();
                return;
            }
        }

        FlipPagedSlide(forward: down);
    }

    private void HandleDirectionalHorizontal(bool right)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        if (!doc.IsContinuous || ViewModel.IsPresentationMode)
        {
            FlipPagedSlide(forward: right);
            return;
        }

        if (ContinuousScrollViewer.ScrollableWidth > 4.0)
        {
            double newH = Math.Clamp(
                ContinuousScrollViewer.HorizontalOffset + (right ? 84.0 : -84.0),
                0.0,
                ContinuousScrollViewer.ScrollableWidth);
            ContinuousScrollViewer.ChangeView(newH, ContinuousScrollViewer.VerticalOffset, null, disableAnimation: true);
            doc.LastHorizontalOffset = newH;
            ScheduleViewportUpdate();
        }
        else
        {
            if (right)
            {
                doc.NextPage();
            }
            else
            {
                doc.PreviousPage();
            }
        }
    }

    private void ScrollVerticallyBy(double deltaY)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        if (ContinuousScrollViewer.VerticalScrollMode != ScrollMode.Enabled)
        {
            ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Enabled;
        }

        double maxScroll = Math.Max(0.0, ContinuousScrollViewer.ScrollableHeight);
        double newOffset = Math.Clamp(ContinuousScrollViewer.VerticalOffset + deltaY, 0.0, maxScroll);

        ContinuousScrollViewer.ChangeView(null, newOffset, null, disableAnimation: true);
        SyncScrollMetricsFromVerticalOffset(newOffset);
        ScheduleViewportUpdate();
    }

    private void SyncScrollMetricsFromVerticalOffset(double verticalOffset)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        doc.LastVerticalOffset = verticalOffset;
        doc.LastHorizontalOffset = ContinuousScrollViewer.HorizontalOffset;

        if (doc.IsContinuous && ContinuousScrollViewer.ViewportHeight > 0)
        {
            int targetIndex = CalculateCurrentPageIndexFromScroll(verticalOffset);
            if (doc.CurrentPageIndex != targetIndex)
            {
                _isUpdatingPageFromScroll = true;
                try
                {
                    doc.CurrentPageIndex = targetIndex;
                }
                finally
                {
                    _isUpdatingPageFromScroll = false;
                }
            }

            doc.FractionalPageIndex = CalculateFractionalPageIndex(verticalOffset);
        }
    }

    private void FlipPagedSlide(bool forward)
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        CancelInteractiveSlideSwipeImmediate();

        if (forward)
        {
            doc.NextPage();
        }
        else
        {
            doc.PreviousPage();
        }

        if (_isFittedVertically || ViewModel.IsPresentationMode)
        {
            DispatcherQueue.TryEnqueue(() => ExecuteFitVertical(force: true));
        }
        else
        {
            ContinuousScrollViewer.ChangeView(0, 0, null, disableAnimation: true);
            ScheduleViewportUpdate();
        }
    }

    private void NavigateToDocumentStart()
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        if (doc.IsContinuous && !ViewModel.IsPresentationMode)
        {
            _isUpdatingPageFromScroll = true;
            try
            {
                doc.GoToPage(0);
            }
            finally
            {
                _isUpdatingPageFromScroll = false;
            }

            ContinuousScrollViewer.ChangeView(null, 0.0, null, disableAnimation: true);
            doc.LastVerticalOffset = 0.0;
            doc.FractionalPageIndex = 0.0;
            ScheduleViewportUpdate();
        }
        else
        {
            doc.GoToPage(0);
            if (_isFittedVertically || ViewModel.IsPresentationMode)
            {
                DispatcherQueue.TryEnqueue(() => ExecuteFitVertical(force: true));
            }
            else
            {
                ContinuousScrollViewer.ChangeView(0, 0, null, disableAnimation: true);
                ScheduleViewportUpdate();
            }
        }
    }

    private void NavigateToDocumentEnd()
    {
        if (ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        int lastIndex = doc.Pages.Count - 1;
        if (doc.IsContinuous && !ViewModel.IsPresentationMode)
        {
            _isUpdatingPageFromScroll = true;
            try
            {
                doc.GoToPage(lastIndex);
            }
            finally
            {
                _isUpdatingPageFromScroll = false;
            }

            double maxScroll = Math.Max(0.0, ContinuousScrollViewer.ScrollableHeight);
            ContinuousScrollViewer.ChangeView(null, maxScroll, null, disableAnimation: true);
            doc.LastVerticalOffset = maxScroll;
            doc.FractionalPageIndex = lastIndex;
            ScheduleViewportUpdate();
        }
        else
        {
            doc.GoToPage(lastIndex);
            if (_isFittedVertically || ViewModel.IsPresentationMode)
            {
                DispatcherQueue.TryEnqueue(() => ExecuteFitVertical(force: true));
            }
            else
            {
                ContinuousScrollViewer.ChangeView(0, 0, null, disableAnimation: true);
                ScheduleViewportUpdate();
            }
        }
    }

    private void OnSearchFocusRequested()
    {
        FocusSearchBox();
    }

    private void FocusSearchBox()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.IsSearchOpen && DocumentSearchBox is not null)
            {
                DocumentSearchBox.Focus(FocusState.Programmatic);
                DocumentSearchBox.SelectAll();
            }
        });
    }

    private void OnDocumentSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ViewModel.IsSwitchingTab || !ViewModel.IsSearchOpen || ViewModel.CurrentDocument is null)
        {
            return;
        }

        string text = DocumentSearchBox?.Text ?? string.Empty;
        ViewModel.SearchQuery = text;

        _searchDebounceTimer.Stop();
        if (string.IsNullOrEmpty(text))
        {
            ViewModel.CurrentDocument.ClearSearchResults();
            return;
        }

        _searchDebounceTimer.Start();
    }

    private void OnSearchDebounceTimerTick(object? sender, object e)
    {
        _searchDebounceTimer.Stop();
        if (!ViewModel.IsSearchOpen || ViewModel.CurrentDocument is not { } doc)
        {
            return;
        }

        string query = DocumentSearchBox?.Text ?? ViewModel.SearchQuery;
        _ = doc.ExecuteSearchAsync(query, ViewModel.IsSearchMatchCase, jumpToNearestMatch: true);
    }

    private void OnDocumentSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            _searchDebounceTimer.Stop();
            ViewModel.CloseSearch();
            ReturnFocusToViewer();
        }
        else if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _searchDebounceTimer.Stop();
            bool isShift = IsKeyDown(Windows.System.VirtualKey.Shift)
                || IsKeyDown(Windows.System.VirtualKey.LeftShift)
                || IsKeyDown(Windows.System.VirtualKey.RightShift);

            if (isShift)
            {
                _ = ViewModel.FindPreviousMatchAsync();
            }
            else
            {
                _ = ViewModel.FindNextMatchAsync();
            }
        }
        else if (e.Key == Windows.System.VirtualKey.F3)
        {
            e.Handled = true;
            _searchDebounceTimer.Stop();
            bool isShift = IsKeyDown(Windows.System.VirtualKey.Shift)
                || IsKeyDown(Windows.System.VirtualKey.LeftShift)
                || IsKeyDown(Windows.System.VirtualKey.RightShift);

            if (isShift)
            {
                _ = ViewModel.FindPreviousMatchAsync();
            }
            else
            {
                _ = ViewModel.FindNextMatchAsync();
            }
        }
    }

    private void OnSearchPrevClick(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        _ = ViewModel.FindPreviousMatchAsync();
        DocumentSearchBox?.Focus(FocusState.Programmatic);
    }

    private void OnSearchNextClick(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        _ = ViewModel.FindNextMatchAsync();
        DocumentSearchBox?.Focus(FocusState.Programmatic);
    }

    private void OnSearchMatchCaseToggleClick(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        if (ViewModel.CurrentDocument is { } doc && !string.IsNullOrEmpty(ViewModel.SearchQuery))
        {
            _ = doc.ExecuteSearchAsync(ViewModel.SearchQuery, ViewModel.IsSearchMatchCase, jumpToNearestMatch: true);
        }

        DocumentSearchBox?.Focus(FocusState.Programmatic);
    }

    private void OnSearchCloseClick(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        ViewModel.CloseSearch();
        ReturnFocusToViewer();
    }

    private void OnContextPrintClick(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.PrintAsync();
    }

    private void PlayEmptyStateTransitionAnimation()
    {
        if (EmptyStatePanel is null || EmptyStateTransform is null)
        {
            return;
        }

        _transitionStoryboard?.Stop();
        EmptyStatePanel.Opacity = 0.0;
        EmptyStateTransform.TranslateY = 16.0;
        EmptyStateTransform.ScaleX = 0.97;
        EmptyStateTransform.ScaleY = 0.97;

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(260));

        var opacityAnim = new DoubleAnimation { From = 0.0, To = 1.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(opacityAnim, EmptyStatePanel);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        var translateAnim = new DoubleAnimation { From = 16.0, To = 0.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(translateAnim, EmptyStateTransform);
        Storyboard.SetTargetProperty(translateAnim, "TranslateY");
        sb.Children.Add(translateAnim);

        var scaleXAnim = new DoubleAnimation { From = 0.97, To = 1.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(scaleXAnim, EmptyStateTransform);
        Storyboard.SetTargetProperty(scaleXAnim, "ScaleX");
        sb.Children.Add(scaleXAnim);

        var scaleYAnim = new DoubleAnimation { From = 0.97, To = 1.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(scaleYAnim, EmptyStateTransform);
        Storyboard.SetTargetProperty(scaleYAnim, "ScaleY");
        sb.Children.Add(scaleYAnim);

        sb.Completed += (_, _) =>
        {
            if (EmptyStatePanel is not null)
            {
                EmptyStatePanel.Opacity = 1.0;
            }
            if (EmptyStateTransform is not null)
            {
                EmptyStateTransform.TranslateY = 0.0;
                EmptyStateTransform.ScaleX = 1.0;
                EmptyStateTransform.ScaleY = 1.0;
            }
        };

        _transitionStoryboard = sb;
        sb.Begin();
    }

    private void PlayDocumentOpenTransitionAnimation()
    {
        if (DocumentAreaGrid is null || DocumentAreaTransform is null)
        {
            return;
        }

        _transitionStoryboard?.Stop();
        DocumentAreaGrid.Opacity = 0.0;
        DocumentAreaTransform.TranslateY = 10.0;

        var sb = new Storyboard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(200));

        var opacityAnim = new DoubleAnimation { From = 0.0, To = 1.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(opacityAnim, DocumentAreaGrid);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        var translateAnim = new DoubleAnimation { From = 10.0, To = 0.0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(translateAnim, DocumentAreaTransform);
        Storyboard.SetTargetProperty(translateAnim, "TranslateY");
        sb.Children.Add(translateAnim);

        sb.Completed += (_, _) =>
        {
            if (DocumentAreaGrid is not null)
            {
                DocumentAreaGrid.Opacity = 1.0;
            }
            if (DocumentAreaTransform is not null)
            {
                DocumentAreaTransform.TranslateY = 0.0;
            }
        };

        _transitionStoryboard = sb;
        sb.Begin();
    }

    private double GetAvailableDocumentWidthDip(double rawViewerWidth)
    {
        if (ViewModel.IsPresentationMode)
        {
            return Math.Max(100.0, rawViewerWidth);
        }

        double leftW = (ViewModel.HasDocument && ViewModel.IsSidebarOpen) ? _currentSidebarWidthDip : 0.0;
        double appliedMarginLeft = ContinuousScrollViewer?.Margin.Left ?? 0.0;
        double unsubtractedLeftW = Math.Max(0.0, leftW - appliedMarginLeft);
        return Math.Max(120.0, rawViewerWidth - unsubtractedLeftW);
    }

    /// <summary>
    /// Gets the display dimensions in DIPs for the monitor hosting the active window.
    /// Used in presentation mode to eliminate initial render size discrepancy and prevent flicker.
    /// </summary>
    private (double WidthDip, double HeightDip) GetFullScreenDimensionsDip()
    {
        try
        {
            var windowId = _windowContext.WindowId;
            if (windowId.Value == 0 && _windowContext.WindowHandle != 0)
            {
                windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_windowContext.WindowHandle);
            }

            if (windowId.Value != 0)
            {
                var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
                if (displayArea is not null)
                {
                    double scale = (XamlRoot?.RasterizationScale > 0)
                        ? XamlRoot.RasterizationScale
                        : ((_windowContext.XamlRoot?.RasterizationScale > 0) ? _windowContext.XamlRoot.RasterizationScale : 1.0);

                    if (scale <= 0.0)
                    {
                        scale = 1.0;
                    }

                    return (displayArea.OuterBounds.Width / scale, displayArea.OuterBounds.Height / scale);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"DocumentView.GetFullScreenDimensionsDip: Failed to query display bounds: {ex.Message}");
        }

        return (0.0, 0.0);
    }

    private void OnNightModeMenuItemLoaded(object sender, RoutedEventArgs e)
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

    private double GetTargetDocumentOffsetDip(double? explicitZoom = null)
    {
        if (ViewModel is null || !ViewModel.HasDocument || ViewModel.IsPresentationMode)
        {
            return 0.0;
        }

        double leftW = (ViewModel.IsSidebarOpen && !ViewModel.IsPresentationMode) ? _currentSidebarWidthDip : 0.0;
        double appliedMarginLeft = ContinuousScrollViewer?.Margin.Left ?? 0.0;
        return Math.Max(0.0, leftW - appliedMarginLeft) / 2.0;
    }

    private double GetTargetFloatingTopOffsetDip()
    {
        if (ViewModel is null || !ViewModel.HasDocument || ViewModel.IsPresentationMode)
        {
            return 0.0;
        }

        double leftW = (ViewModel.IsSidebarOpen && !ViewModel.IsPresentationMode) ? _currentSidebarWidthDip : 0.0;
        return leftW / 2.0;
    }

    /// <summary>
    /// Synchronizes all pane-dependent transforms immediately without animation (used on startup, document switch, or splitter drag).
    /// </summary>
    /// <param name="sidebarOpen">Whether the left sidebar is open.</param>
    /// <param name="sidebarWidth">Current width of the left sidebar in DIPs.</param>
    public void SetSidebarStateImmediate(bool sidebarOpen, double sidebarWidth)
    {
        if (sidebarWidth > 0)
        {
            _currentSidebarWidthDip = sidebarWidth;
        }

        SyncPaneOffsetsImmediate();
    }

    private void SyncPaneOffsetsImmediate()
    {
        _horizontalPushStoryboard?.Stop();
        _isHorizontalPushAnimating = false;

        double leftW = (ViewModel.HasDocument && ViewModel.IsSidebarOpen && !ViewModel.IsPresentationMode) ? _currentSidebarWidthDip : 0.0;

        // Reserve the sidebar width in ScrollViewer.Margin.Left so zoomed content extents and horizontal scrollbars
        // span strictly the visible document viewport without clipping behind the sidebar or right window edge.
        if (ContinuousScrollViewer is not null && Math.Abs(ContinuousScrollViewer.Margin.Left - leftW) > 0.5)
        {
            ContinuousScrollViewer.Margin = new Thickness(leftW, 0, 0, 0);
        }

        double zoom = ContinuousScrollViewer?.ZoomFactor > 0.05 ? ContinuousScrollViewer.ZoomFactor : (ViewModel.CurrentDocument?.ZoomFactor ?? 1.0);
        double targetDocOffsetDip = GetTargetDocumentOffsetDip(zoom);

        if (PagesRepeaterPushTransform is not null)
        {
            PagesRepeaterPushTransform.TranslateX = targetDocOffsetDip / Math.Max(0.05, zoom);
        }

        if (FloatingTopTransform is not null)
        {
            FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
        }

        if (StatusBarBackdropTransform is not null)
        {
            StatusBarBackdropTransform.TranslateX = leftW;
        }

        if (StatusBarLeftTransform is not null)
        {
            StatusBarLeftTransform.TranslateX = leftW;
        }

        if (PrevPageZoneTransform is not null)
        {
            PrevPageZoneTransform.TranslateX = leftW;
        }

        if (NextPageZoneTransform is not null)
        {
            NextPageZoneTransform.TranslateX = 0.0;
        }
    }

    /// <summary>
    /// Smoothly animates the document, status bar, and navigation zones when the left sidebar opens or closes,
    /// pushing the document once by exactly half of the sidebar width simultaneously with the sidebar animation.
    /// </summary>
    /// <param name="sidebarOpen">Whether the left sidebar is opening.</param>
    /// <param name="sidebarWidth">Width of the left sidebar in DIPs.</param>
    public void AnimateSidebarTransition(bool sidebarOpen, double sidebarWidth)
    {
        if (sidebarWidth > 0)
        {
            _currentSidebarWidthDip = sidebarWidth;
        }

        AnimateDocumentAndChromeToTargetOffsets();
    }

    private void AnimateDocumentAndChromeToTargetOffsets()
    {
        if (PagesRepeaterPushTransform is null)
        {
            return;
        }

        double startRepeaterX = PagesRepeaterPushTransform.TranslateX;
        double startTopX = FloatingTopTransform?.TranslateX ?? 0.0;
        double startBackdropX = StatusBarBackdropTransform?.TranslateX ?? 0.0;
        double startLeftX = StatusBarLeftTransform?.TranslateX ?? 0.0;
        double startPrevX = PrevPageZoneTransform?.TranslateX ?? 0.0;

        _horizontalPushStoryboard?.Stop();
        _isHorizontalPushAnimating = true;

        double leftW = (ViewModel.HasDocument && ViewModel.IsSidebarOpen && !ViewModel.IsPresentationMode) ? _currentSidebarWidthDip : 0.0;
        double zoom = (ContinuousScrollViewer?.ZoomFactor > 0.05) ? ContinuousScrollViewer.ZoomFactor : (ViewModel.CurrentDocument?.ZoomFactor ?? 1.0);

        double oldMarginLeft = ContinuousScrollViewer?.Margin.Left ?? 0.0;
        if (ContinuousScrollViewer is not null && Math.Abs(oldMarginLeft - leftW) > 0.5)
        {
            ContinuousScrollViewer.Margin = new Thickness(leftW, 0, 0, 0);
            double deltaMargin = leftW - oldMarginLeft;
            double layoutShiftDip = ContinuousScrollViewer.ScrollableWidth > 1.0 ? deltaMargin : (deltaMargin * 0.5);
            startRepeaterX -= layoutShiftDip / Math.Max(0.05, zoom);
        }

        double targetDocOffsetDip = GetTargetDocumentOffsetDip(zoom);
        double targetRepeaterX = targetDocOffsetDip / Math.Max(0.05, zoom);
        double targetTopOffsetDip = GetTargetFloatingTopOffsetDip();

        PagesRepeaterPushTransform.TranslateX = startRepeaterX;

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(250));

        var docPush = new DoubleAnimation
        {
            From = startRepeaterX,
            To = targetRepeaterX,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(docPush, PagesRepeaterPushTransform);
        Storyboard.SetTargetProperty(docPush, "TranslateX");
        sb.Children.Add(docPush);

        if (FloatingTopTransform is not null)
        {
            FloatingTopTransform.TranslateX = startTopX;
            var topAnim = new DoubleAnimation
            {
                From = startTopX,
                To = targetTopOffsetDip,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(topAnim, FloatingTopTransform);
            Storyboard.SetTargetProperty(topAnim, "TranslateX");
            sb.Children.Add(topAnim);
        }

        if (StatusBarBackdropTransform is not null)
        {
            StatusBarBackdropTransform.TranslateX = startBackdropX;
            var sbBackdropAnim = new DoubleAnimation
            {
                From = startBackdropX,
                To = leftW,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(sbBackdropAnim, StatusBarBackdropTransform);
            Storyboard.SetTargetProperty(sbBackdropAnim, "TranslateX");
            sb.Children.Add(sbBackdropAnim);
        }

        if (StatusBarLeftTransform is not null)
        {
            StatusBarLeftTransform.TranslateX = startLeftX;
            var sbLeftAnim = new DoubleAnimation
            {
                From = startLeftX,
                To = leftW,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(sbLeftAnim, StatusBarLeftTransform);
            Storyboard.SetTargetProperty(sbLeftAnim, "TranslateX");
            sb.Children.Add(sbLeftAnim);
        }

        if (PrevPageZoneTransform is not null)
        {
            PrevPageZoneTransform.TranslateX = startPrevX;
            var prevAnim = new DoubleAnimation
            {
                From = startPrevX,
                To = leftW,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(prevAnim, PrevPageZoneTransform);
            Storyboard.SetTargetProperty(prevAnim, "TranslateX");
            sb.Children.Add(prevAnim);
        }

        if (NextPageZoneTransform is not null)
        {
            var nextAnim = new DoubleAnimation
            {
                From = NextPageZoneTransform.TranslateX,
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(nextAnim, NextPageZoneTransform);
            Storyboard.SetTargetProperty(nextAnim, "TranslateX");
            sb.Children.Add(nextAnim);
        }

        sb.Completed += (_, _) =>
        {
            SyncPaneOffsetsImmediate();
            ScheduleViewportUpdate();
        };

        _horizontalPushStoryboard = sb;
        sb.Begin();
    }


    private void PlaySearchBarOpenAnimation() =>
        PlayFloatingBarAnimation(FloatingSearchBar, FloatingSearchBarTransform, open: true, ref _searchBarStoryboard);

    private void PlaySearchBarCloseAnimation() =>
        PlayFloatingBarAnimation(FloatingSearchBar, FloatingSearchBarTransform, open: false, ref _searchBarStoryboard);

    private void PlayFloatingBarAnimation(
        Border? bar,
        CompositeTransform? transform,
        bool open,
        ref Storyboard? currentStoryboard)
    {
        if (bar is null || transform is null)
        {
            return;
        }

        if (!_isHorizontalPushAnimating && FloatingTopTransform is not null)
        {
            FloatingTopTransform.TranslateX = GetTargetFloatingTopOffsetDip();
        }

        if (_isInlineTextEditorOpen)
        {
            RepositionInlineTextEditor();
        }

        currentStoryboard?.Stop();
        currentStoryboard = null;

        if (!open && bar.Visibility != Visibility.Visible)
        {
            return;
        }

        var sb = new Storyboard();
        var ease = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn };
        var duration = new Duration(TimeSpan.FromMilliseconds(open ? 160 : 120));

        if (open)
        {
            bar.Visibility = Visibility.Visible;
            bar.Opacity = 0.0;
            transform.TranslateY = -10.0;
        }

        double fromOpacity = open ? 0.0 : bar.Opacity;
        double toOpacity = open ? 1.0 : 0.0;
        double fromY = open ? -10.0 : transform.TranslateY;
        double toY = open ? 0.0 : -10.0;

        var opacityAnim = new DoubleAnimation { From = fromOpacity, To = toOpacity, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(opacityAnim, bar);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        var translateAnim = new DoubleAnimation { From = fromY, To = toY, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(translateAnim, transform);
        Storyboard.SetTargetProperty(translateAnim, "TranslateY");
        sb.Children.Add(translateAnim);

        currentStoryboard = sb;
        sb.Completed += (_, _) =>
        {
            if (open)
            {
                bar.Opacity = 1.0;
                transform.TranslateY = 0.0;
            }
            else
            {
                bar.Visibility = Visibility.Collapsed;
                bar.Opacity = 1.0;
                transform.TranslateY = 0.0;
            }
        };

        sb.Begin();
    }

    private float GetCurrentZoomFactor()
    {
        return (float)(ViewModel.CurrentDocument?.ZoomFactor ?? ContinuousScrollViewer.ZoomFactor);
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        _isFittedVertically = false;
        float currentZoom = GetCurrentZoomFactor();
        float newZoom = Math.Clamp(currentZoom * 1.25f, 0.25f, 8.0f);
        ApplyZoomAroundCenter(newZoom);
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        _isFittedVertically = false;
        float currentZoom = GetCurrentZoomFactor();
        float newZoom = Math.Clamp(currentZoom / 1.25f, 0.25f, 8.0f);
        ApplyZoomAroundCenter(newZoom);
    }

    private void OnZoomPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is string tagStr &&
            double.TryParse(tagStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoomFactor))
        {
            _isFittedVertically = false;
            ApplyZoomAroundCenter((float)zoomFactor);
        }
    }

    private void OnFitWidthClick(object sender, RoutedEventArgs e)
    {
        ExecuteFitHorizontal();
    }

    private void OnFitPageClick(object sender, RoutedEventArgs e)
    {
        ExecuteFitVertical();
    }


    private void OnDocumentDragOver(object sender, DragEventArgs e)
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

    private async void OnDocumentDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var pdfFile = items.OfType<StorageFile>()
                .FirstOrDefault(f => string.Equals(f.FileType, ".pdf", StringComparison.OrdinalIgnoreCase));

            if (pdfFile is not null)
            {
                e.Handled = true;
                await ViewModel.OpenFilePathAsync(pdfFile.Path);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to open dropped PDF file: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnStatusBarPageBoxGotFocus(object sender, RoutedEventArgs e)
    {
        _isPageBoxEditing = true;
        StatusBarPageBox.SelectAll();
    }

    private void OnStatusBarPageBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _isPageBoxEditing = false;
            if (int.TryParse(StatusBarPageBox.Text.Trim(), out int pageNumber) && ViewModel.CurrentDocument is not null)
            {
                int targetIndex = Math.Clamp(pageNumber - 1, 0, ViewModel.CurrentDocument.PageCount - 1);
                ViewModel.CurrentDocument.GoToPage(targetIndex);
                ScrollToPage(targetIndex);
                StatusBarPageBox.Text = (targetIndex + 1).ToString();
            }
            else if (ViewModel.CurrentDocument is not null)
            {
                StatusBarPageBox.Text = ViewModel.CurrentDocument.CurrentPageNumber.ToString();
            }

            ReturnFocusToViewer();
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            _isPageBoxEditing = false;
            if (ViewModel.CurrentDocument is not null)
            {
                StatusBarPageBox.Text = ViewModel.CurrentDocument.CurrentPageNumber.ToString();
            }

            ReturnFocusToViewer();
        }
    }

    private void OnStatusBarPageBoxLostFocus(object sender, RoutedEventArgs e)
    {
        _isPageBoxEditing = false;
        if (ViewModel.CurrentDocument is not null)
        {
            StatusBarPageBox.Text = ViewModel.CurrentDocument.CurrentPageNumber.ToString();
        }
    }

    private void ReturnFocusToViewer()
    {
        ContinuousScrollViewer.Focus(FocusState.Programmatic);
    }

    // =========================================================================
    // Native Browser-Style Middle-Click Free Autoscroll
    // =========================================================================

    private void OnViewerAutoScrollPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel.CurrentDocument is null)
        {
            return;
        }

        ViewModel.CurrentDocument.NotifyUserDocumentScrollInitiated();

        var point = e.GetCurrentPoint(ScrollViewerContentRoot);
        var props = point.Properties;

        if (point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            (props.IsLeftButtonPressed || props.IsRightButtonPressed) &&
            TryFindCanvasAtRootPoint(point.Position, out PdfPageCanvas? clickedCanvas, out Point clickedDip) &&
            clickedCanvas?.PageInfo is { } clickedPage)
        {
            _lastMouseClickPageIndex = clickedPage.Index;
            _lastMouseClickPdfPt = clickedCanvas.ToPdfPoint(clickedDip);
            _hasLastMouseClickPdfPt = true;
        }

        if (_isAutoScrolling)
        {
            StopAutoScroll();
            e.Handled = true;
            return;
        }

        if (point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && props.IsMiddleButtonPressed)
        {
            StartAutoScroll(point.Position, e.Pointer);
            e.Handled = true;
        }
    }

    private void OnViewerAutoScrollPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isAutoScrolling)
        {
            return;
        }

        _autoScrollCurrentPoint = e.GetCurrentPoint(ScrollViewerContentRoot).Position;
    }

    private void OnViewerAutoScrollPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isAutoScrolling || !_autoScrollMiddleButtonDown)
        {
            return;
        }

        var point = e.GetCurrentPoint(ScrollViewerContentRoot);
        var props = point.Properties;
        if (props.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased || !props.IsMiddleButtonPressed)
        {
            _autoScrollMiddleButtonDown = false;
            _autoScrollCurrentPoint = point.Position;

            double dx = _autoScrollCurrentPoint.X - _autoScrollAnchorPoint.X;
            double dy = _autoScrollCurrentPoint.Y - _autoScrollAnchorPoint.Y;
            double distance = Math.Sqrt((dx * dx) + (dy * dy));
            long elapsedMs = Environment.TickCount64 - _autoScrollStartTimestamp;

            // If user held and dragged the middle mouse button, stop on release; if it was a quick click, stay latched.
            if (distance > 10.0 || (elapsedMs > 260 && distance > 4.0))
            {
                StopAutoScroll();
            }

            e.Handled = true;
        }
    }

    private void StartAutoScroll(Point anchorPosition, Pointer pointer)
    {
        if (ViewModel.CurrentDocument is null || AutoScrollOverlayCanvas is null || AutoScrollAnchorBadge is null)
        {
            return;
        }

        _isAutoScrolling = true;
        _autoScrollMiddleButtonDown = true;
        _autoScrollStartTimestamp = Environment.TickCount64;
        _lastAutoScrollRenderTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _lastAutoScrollPageFlipTicks = _lastAutoScrollRenderTicks;
        _autoScrollAnchorPoint = anchorPosition;
        _autoScrollCurrentPoint = anchorPosition;
        _autoScrollAccumulatedX = ContinuousScrollViewer.HorizontalOffset;
        _autoScrollAccumulatedY = ContinuousScrollViewer.VerticalOffset;

        Canvas.SetLeft(AutoScrollAnchorBadge, anchorPosition.X - 14.0);
        Canvas.SetTop(AutoScrollAnchorBadge, anchorPosition.Y - 14.0);
        AutoScrollOverlayCanvas.Visibility = Visibility.Visible;

        try
        {
            ScrollViewerContentRoot.CapturePointer(pointer);
        }
        catch
        {
        }

        if (!_isAutoScrollRenderingSubscribed)
        {
            CompositionTarget.Rendering += OnAutoScrollRendering;
            _isAutoScrollRenderingSubscribed = true;
        }
    }

    private void StopAutoScroll()
    {
        if (_isAutoScrollRenderingSubscribed)
        {
            CompositionTarget.Rendering -= OnAutoScrollRendering;
            _isAutoScrollRenderingSubscribed = false;
        }

        if (!_isAutoScrolling)
        {
            return;
        }

        _isAutoScrolling = false;
        _autoScrollMiddleButtonDown = false;

        if (AutoScrollOverlayCanvas is not null)
        {
            AutoScrollOverlayCanvas.Visibility = Visibility.Collapsed;
        }

        try
        {
            ScrollViewerContentRoot?.ReleasePointerCaptures();
        }
        catch
        {
        }

        ScheduleViewportUpdate();
    }

    private void OnAutoScrollRendering(object? sender, object e)
    {
        if (!_isAutoScrolling || ViewModel.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            StopAutoScroll();
            return;
        }

        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = (double)(nowTicks - _lastAutoScrollRenderTicks) / System.Diagnostics.Stopwatch.Frequency;
        _lastAutoScrollRenderTicks = nowTicks;
        dt = Math.Clamp(dt, 0.001, 0.05);

        double dx = _autoScrollCurrentPoint.X - _autoScrollAnchorPoint.X;
        double dy = _autoScrollCurrentPoint.Y - _autoScrollAnchorPoint.Y;

        const double DeadZoneDip = 8.0;
        double absX = Math.Abs(dx);
        double absY = Math.Abs(dy);

        if (absX <= DeadZoneDip && absY <= DeadZoneDip)
        {
            _autoScrollAccumulatedX = ContinuousScrollViewer.HorizontalOffset;
            _autoScrollAccumulatedY = ContinuousScrollViewer.VerticalOffset;
            return;
        }

        // Smooth browser-style exponential velocity curve (DIPs/second)
        double velX = absX > DeadZoneDip
            ? Math.Sign(dx) * Math.Min(4200.0, Math.Pow(absX - DeadZoneDip, 1.35) * 4.2)
            : 0.0;
        double velY = absY > DeadZoneDip
            ? Math.Sign(dy) * Math.Min(4200.0, Math.Pow(absY - DeadZoneDip, 1.35) * 4.2)
            : 0.0;

        bool canScrollH = ContinuousScrollViewer.ScrollableWidth > 1.0;
        bool canScrollV = ContinuousScrollViewer.ScrollableHeight > 1.0 && (doc.IsContinuous || !_isFittedVertically);

        if (!doc.IsContinuous && !canScrollV && absY > 28.0)
        {
            double elapsedFlipSec = (double)(nowTicks - _lastAutoScrollPageFlipTicks) / System.Diagnostics.Stopwatch.Frequency;
            double flipInterval = Math.Clamp(0.45 - (Math.Min(220.0, absY - 28.0) * 0.0014), 0.12, 0.45);
            if (elapsedFlipSec >= flipInterval)
            {
                _lastAutoScrollPageFlipTicks = nowTicks;
                FlipPagedSlide(forward: dy > 0);
            }
            return;
        }

        double? targetH = null;
        double? targetV = null;

        if (canScrollH && Math.Abs(velX) > 0.01)
        {
            if (Math.Abs(_autoScrollAccumulatedX - ContinuousScrollViewer.HorizontalOffset) > 48.0)
            {
                _autoScrollAccumulatedX = ContinuousScrollViewer.HorizontalOffset;
            }

            _autoScrollAccumulatedX = Math.Clamp(
                _autoScrollAccumulatedX + (velX * dt),
                0.0,
                ContinuousScrollViewer.ScrollableWidth);
            targetH = _autoScrollAccumulatedX;
        }
        else
        {
            _autoScrollAccumulatedX = ContinuousScrollViewer.HorizontalOffset;
        }

        if (canScrollV && Math.Abs(velY) > 0.01)
        {
            if (ContinuousScrollViewer.VerticalScrollMode != ScrollMode.Enabled)
            {
                ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Enabled;
            }

            if (Math.Abs(_autoScrollAccumulatedY - ContinuousScrollViewer.VerticalOffset) > 48.0)
            {
                _autoScrollAccumulatedY = ContinuousScrollViewer.VerticalOffset;
            }

            _autoScrollAccumulatedY = Math.Clamp(
                _autoScrollAccumulatedY + (velY * dt),
                0.0,
                ContinuousScrollViewer.ScrollableHeight);
            targetV = _autoScrollAccumulatedY;
        }
        else
        {
            _autoScrollAccumulatedY = ContinuousScrollViewer.VerticalOffset;
        }

        if (targetH.HasValue || targetV.HasValue)
        {
            ContinuousScrollViewer.ChangeView(targetH, targetV, null, disableAnimation: true);
            if (targetH.HasValue)
            {
                doc.LastHorizontalOffset = targetH.Value;
            }

            if (targetV.HasValue)
            {
                doc.LastVerticalOffset = targetV.Value;
            }

            if (doc.IsContinuous)
            {
                UpdatePageProgressFromScroll();
            }

            ScheduleViewportUpdate();
        }
    }


    private void EnsureScrollModesEnabledForViewChange()
    {
        if (ContinuousScrollViewer is null)
        {
            return;
        }

        if (ContinuousScrollViewer.HorizontalScrollMode != ScrollMode.Enabled)
        {
            ContinuousScrollViewer.HorizontalScrollMode = ScrollMode.Enabled;
        }

        if (ContinuousScrollViewer.VerticalScrollMode != ScrollMode.Enabled)
        {
            ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Enabled;
        }

        if (ContinuousScrollViewer.ZoomMode != ZoomMode.Enabled)
        {
            ContinuousScrollViewer.ZoomMode = ZoomMode.Enabled;
        }
    }

    private void SyncPagedScrollViewerModes()
    {
        if (ContinuousScrollViewer is null || ScrollViewerContentRoot is null)
        {
            return;
        }

        if (_isManipulatingSlideSwipe ||
            _activeTouchSelectingCanvas is { IsTouchSelecting: true } ||
            _activeTouchShapeCanvas is { IsTouchDrawingShape: true } ||
            _activeTouchDraggingAnnotCanvas is { IsTouchDraggingAnnotation: true } ||
            _isDraggingSelectionHandle ||
            _isDraggingAnnotationMoveHandle ||
            _isDraggingAnnotationResizeHandle)
        {
            return;
        }

        // Always keep ScrollViewer ScrollModes and ZoomMode Enabled so WinUI 3 ScrollContentPresenter
        // always divides its arrange slot by ZoomFactor (preserving pixel-perfect centering at all zoom levels)
        // and native DirectManipulation pinch-to-zoom and continuous touch scrolling work at 120Hz.
        EnsureScrollModesEnabledForViewChange();

        bool isPres = ViewModel?.IsPresentationMode == true;
        ScrollBarVisibility targetVBar = isPres ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Visible;
        ScrollBarVisibility targetHBar = isPres ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;

        if (ContinuousScrollViewer.VerticalScrollBarVisibility != targetVBar)
        {
            ContinuousScrollViewer.VerticalScrollBarVisibility = targetVBar;
        }

        if (ContinuousScrollViewer.HorizontalScrollBarVisibility != targetHBar)
        {
            ContinuousScrollViewer.HorizontalScrollBarVisibility = targetHBar;
        }

        bool isPagedOrPres = ViewModel?.CurrentDocument is { Pages.Count: > 0 } doc &&
                             (!doc.IsContinuous || ViewModel.IsPresentationMode);
        if (isPagedOrPres && !_isApplyingFitZoom && !_isApplyingZoom &&
            ContinuousScrollViewer.ScrollableWidth <= 4.0 && ContinuousScrollViewer.ScrollableHeight <= 4.0 &&
            isPres)
        {
            _isFittedVertically = true;
        }

        bool isZoomedInPagedMode = isPagedOrPres && ShouldUseNativeDirectManipulationInPagedMode();
        bool useCustomSwipeManip = isPagedOrPres && !isZoomedInPagedMode;
        ApplyManipulationModeToViewerContent(useCustomSwipeManip);
    }


    private void EnsureInteractiveViewportStateInitialized(DocumentViewModel doc)
    {
        if (!_hasInteractiveViewportState || _interactiveZoomFactor <= 0.05)
        {
            _interactiveZoomFactor = Math.Max(0.1, ContinuousScrollViewer.ZoomFactor > 0.05 ? ContinuousScrollViewer.ZoomFactor : doc.ZoomFactor);
            _interactiveOffsetX = ContinuousScrollViewer.HorizontalOffset;
            _interactiveOffsetY = ContinuousScrollViewer.VerticalOffset;
            _hasInteractiveViewportState = true;
        }
    }

    private void SetInteractiveViewportState(double zoom, double offsetX, double offsetY)
    {
        _interactiveZoomFactor = Math.Clamp(zoom, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);
        _interactiveOffsetX = Math.Max(0.0, offsetX);
        _interactiveOffsetY = Math.Max(0.0, offsetY);
        _hasInteractiveViewportState = true;
    }

    private double GetUnzoomedScrollContentWidthDip(DocumentViewModel doc, double referenceZoom, double viewportWidth)
    {
        bool isPagedOrPres = !doc.IsContinuous || ViewModel.IsPresentationMode;
        if (isPagedOrPres)
        {
            double marginW = ViewModel.IsPresentationMode ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
            return GetDisplayedRowContentWidthDip(doc, doc.CurrentPageIndex) + marginW;
        }

        if (ContinuousPagesRepeater is not null && ContinuousPagesRepeater.ActualWidth > 1.0)
        {
            return ContinuousPagesRepeater.ActualWidth + ContinuousPagesRepeater.Margin.Left + ContinuousPagesRepeater.Margin.Right;
        }

        double safeZoom = Math.Max(0.1, referenceZoom);
        return Math.Max(viewportWidth / safeZoom, ContinuousScrollViewer.ExtentWidth / safeZoom);
    }

    private double GetUnzoomedScrollContentHeightDip(DocumentViewModel doc, double referenceZoom, double viewportHeight)
    {
        bool isPagedOrPres = !doc.IsContinuous || ViewModel.IsPresentationMode;
        if (isPagedOrPres)
        {
            double marginH = ViewModel.IsPresentationMode ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
            return GetDisplayedRowContentHeightDip(doc, doc.CurrentPageIndex) + marginH;
        }

        if (ContinuousPagesRepeater is not null && ContinuousPagesRepeater.ActualHeight > 1.0)
        {
            return ContinuousPagesRepeater.ActualHeight + ContinuousPagesRepeater.Margin.Top + ContinuousPagesRepeater.Margin.Bottom;
        }

        double safeZoom = Math.Max(0.1, referenceZoom);
        return Math.Max(viewportHeight / safeZoom, ContinuousScrollViewer.ExtentHeight / safeZoom);
    }

    private void RequestInteractiveViewportFlush()
    {
        if (!_isInteractiveViewportFlushSubscribed)
        {
            CompositionTarget.Rendering += OnInteractiveViewportFlushRendering;
            _isInteractiveViewportFlushSubscribed = true;
        }
    }

    private void StopInteractiveViewportFlush()
    {
        if (_isInteractiveViewportFlushSubscribed)
        {
            CompositionTarget.Rendering -= OnInteractiveViewportFlushRendering;
            _isInteractiveViewportFlushSubscribed = false;
        }
    }

    private void OnInteractiveViewportFlushRendering(object? sender, object e)
    {
        StopInteractiveViewportFlush();
        FlushInteractiveViewportNow();
    }

    private void FlushInteractiveViewportNow()
    {
        StopInteractiveViewportFlush();
        if (!_hasInteractiveViewportState || _interactiveZoomFactor <= 0.05 || ContinuousScrollViewer is null)
        {
            return;
        }

        _isApplyingZoom = true;
        _isFittedVertically = false;
        _pendingFitHorizontalOnLayout = false;
        _pendingFitVerticalOnLayout = false;
        try
        {
            EnsureScrollModesEnabledForViewChange();
            if (!_isHorizontalPushAnimating && !_isSlideSwipeActive && !_isSlideSwipeAnimating && PagesRepeaterPushTransform is not null)
            {
                PagesRepeaterPushTransform.TranslateX = GetTargetDocumentOffsetDip(_interactiveZoomFactor) / _interactiveZoomFactor;
            }

            ContinuousScrollViewer.ChangeView(_interactiveOffsetX, _interactiveOffsetY, (float)_interactiveZoomFactor, disableAnimation: true);
            if (_isDraggingAnnotationMoveHandle ||
                _isDraggingAnnotationResizeHandle ||
                _activeTouchDraggingAnnotCanvas is { IsTouchDraggingAnnotation: true })
            {
                LockScrollViewerForTouchAnnotationDrag();
                SyncActiveTouchOverlayDragAfterViewportPan();
            }
            ScheduleViewportUpdate();
        }
        finally
        {
            _isApplyingZoom = false;
        }
    }

    private void StartOrUpdateSmoothWheelZoom(Point pivotInViewport, int wheelDelta)
    {
        if (ViewModel?.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        _isTouchToggleZoomAnimation = false;
        _restoreFitAfterSmoothZoom = false;
        EnsureInteractiveViewportStateInitialized(doc);
        double currentZoom = _interactiveZoomFactor;
        if (!_isSmoothZoomRenderingSubscribed || _smoothZoomTargetFactor <= 0.05)
        {
            _smoothZoomTargetFactor = currentZoom;
            _smoothZoomCurrentFactor = currentZoom;
        }

        bool isTouchpadPinch = Math.Abs(wheelDelta) < 120;
        double factorStep = Math.Pow(isTouchpadPinch ? 1.24 : 1.15, wheelDelta / 120.0);
        _smoothZoomTargetFactor = Math.Clamp(_smoothZoomTargetFactor * factorStep, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);
        _smoothZoomPivotPoint = pivotInViewport;
        _lastSmoothZoomRenderTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        if (!_isSmoothZoomRenderingSubscribed)
        {
            CompositionTarget.Rendering += OnSmoothZoomRendering;
            _isSmoothZoomRenderingSubscribed = true;
        }
    }

    private double CalculateFitVerticalZoom(DocumentViewModel doc)
    {
        int cur = Math.Clamp(doc.CurrentPageIndex, 0, doc.Pages.Count - 1);
        var page = doc.Pages[cur];
        bool isPres = ViewModel.IsPresentationMode;
        bool isContinuous = doc.IsContinuous && !isPres;
        bool isDoublePage = doc.IsDoublePage && !isPres;

        double baseMarginW = isPres ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
        double baseMarginH = isPres ? 0.0 : (DocumentRepeaterMarginDip * 2.0);
        double borderW = isPres ? 0.0 : (isDoublePage ? 4.0 : 2.0);
        double borderH = isPres ? 0.0 : 2.0;
        double safetyW = isPres ? 0.0 : 2.0;
        double safetyH = isPres ? 0.0 : 2.0;

        double rawWidth = ContinuousScrollViewer.ActualWidth > 0
            ? ContinuousScrollViewer.ActualWidth
            : (_lastHandledScrollViewerSize.Width > 0 ? _lastHandledScrollViewerSize.Width : ContinuousScrollViewer.ViewportWidth);
        double vWidth = GetAvailableDocumentWidthDip(rawWidth);
        double vHeight = ContinuousScrollViewer.ActualHeight > 0
            ? ContinuousScrollViewer.ActualHeight
            : (_lastHandledScrollViewerSize.Height > 0 ? _lastHandledScrollViewerSize.Height : ContinuousScrollViewer.ViewportHeight);

        double availW = Math.Max(100.0, vWidth - safetyW);
        double availH = Math.Max(100.0, vHeight - safetyH);
        double contentW = (isDoublePage ? (page.DisplayWidthDip * 2.0 + 16.0) : page.DisplayWidthDip) + borderW + baseMarginW;
        double contentH = page.DisplayHeightDip + borderH + baseMarginH;
        return Math.Clamp(Math.Min(availH / contentH, availW / contentW), DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);
    }


    private void StopSmoothWheelZoom()
    {
        if (_isSmoothZoomRenderingSubscribed)
        {
            CompositionTarget.Rendering -= OnSmoothZoomRendering;
            _isSmoothZoomRenderingSubscribed = false;
        }
    }

    private void ComputePivotLockedZoomOffsets(double zoom, out double offsetX, out double offsetY)
    {
        double padX = Math.Max(0.0, (_smoothZoomViewportW - (_smoothZoomUnzoomedW * zoom)) * 0.5);
        double padY = Math.Max(0.0, (_smoothZoomViewportH - (_smoothZoomUnzoomedH * zoom)) * 0.5);
        double maxScrollX = Math.Max(0.0, (_smoothZoomUnzoomedW * zoom) - _smoothZoomViewportW);
        double maxScrollY = Math.Max(0.0, (_smoothZoomUnzoomedH * zoom) - _smoothZoomViewportH);

        offsetX = Math.Clamp((_smoothZoomContentBaseX * zoom) + padX + _smoothZoomDocOffsetDip - _smoothZoomPivotPoint.X, 0.0, maxScrollX);
        offsetY = Math.Clamp((_smoothZoomContentBaseY * zoom) + padY - _smoothZoomPivotPoint.Y, 0.0, maxScrollY);
    }

    private void OnSmoothZoomRendering(object? sender, object e)
    {
        if (ViewModel?.CurrentDocument is not { Pages.Count: > 0 } doc || _isSwitchingMode || _isRestoringFromPresentation)
        {
            StopSmoothWheelZoom();
            return;
        }

        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = (double)(nowTicks - _lastSmoothZoomRenderTicks) / System.Diagnostics.Stopwatch.Frequency;
        _lastSmoothZoomRenderTicks = nowTicks;
        dt = Math.Clamp(dt, 0.002, 0.050);

        if (_isTouchToggleZoomAnimation)
        {
            double elapsedSec = (double)(nowTicks - _smoothZoomAnimStartTicks) / System.Diagnostics.Stopwatch.Frequency;
            double u = _smoothZoomAnimDurationSec > 0.001
                ? Math.Clamp(elapsedSec / _smoothZoomAnimDurationSec, 0.0, 1.0)
                : 1.0;

            if (u >= 1.0 || Math.Abs(_smoothZoomTargetFactor - _smoothZoomStartFactor) < 0.001)
            {
                bool restoreFit = _restoreFitAfterSmoothZoom;
                double finalZoom = _smoothZoomTargetFactor;
                ComputePivotLockedZoomOffsets(finalZoom, out double finalOffsetX, out double finalOffsetY);
                if (restoreFit && !doc.IsContinuous)
                {
                    if (_smoothZoomUnzoomedW * finalZoom <= _smoothZoomViewportW + 1.0)
                    {
                        finalOffsetX = 0.0;
                    }
                    if (_smoothZoomUnzoomedH * finalZoom <= _smoothZoomViewportH + 1.0)
                    {
                        finalOffsetY = 0.0;
                    }
                }

                _restoreFitAfterSmoothZoom = false;
                _isTouchToggleZoomAnimation = false;
                StopSmoothWheelZoom();

                _isApplyingZoom = true;
                try
                {
                    _isFittedVertically = restoreFit && !doc.IsContinuous;
                    EnsureScrollModesEnabledForViewChange();
                    if (!_isHorizontalPushAnimating && !_isSlideSwipeActive && !_isSlideSwipeAnimating && PagesRepeaterPushTransform is not null && finalZoom > 0.05)
                    {
                        PagesRepeaterPushTransform.TranslateX = _smoothZoomDocOffsetDip / finalZoom;
                    }

                    SetInteractiveViewportState(finalZoom, finalOffsetX, finalOffsetY);
                    ContinuousScrollViewer.ChangeView(finalOffsetX, finalOffsetY, (float)finalZoom, disableAnimation: true);
                    doc.LastHorizontalOffset = finalOffsetX;
                    doc.LastVerticalOffset = finalOffsetY;
                    ViewModel.SetZoom((float)finalZoom);
                    SyncPagedScrollViewerModes();
                    UpdateViewportPages(finalZoom);
                    ScheduleViewportUpdate();
                }
                finally
                {
                    _isApplyingZoom = false;
                }

                return;
            }

            double ease = 1.0 - Math.Pow(1.0 - u, 3.0);
            double logStart = Math.Log(Math.Max(0.05, _smoothZoomStartFactor));
            double logTarget = Math.Log(Math.Max(0.05, _smoothZoomTargetFactor));
            double nextZoom = Math.Exp(logStart + (ease * (logTarget - logStart)));
            _smoothZoomCurrentFactor = nextZoom;
            ComputePivotLockedZoomOffsets(nextZoom, out double nextOffsetX, out double nextOffsetY);

            _isApplyingZoom = true;
            try
            {
                _isFittedVertically = false;
                EnsureScrollModesEnabledForViewChange();
                if (!_isHorizontalPushAnimating && !_isSlideSwipeActive && !_isSlideSwipeAnimating && PagesRepeaterPushTransform is not null && nextZoom > 0.05)
                {
                    PagesRepeaterPushTransform.TranslateX = _smoothZoomDocOffsetDip / nextZoom;
                }

                SetInteractiveViewportState(nextZoom, nextOffsetX, nextOffsetY);
                ContinuousScrollViewer.ChangeView(nextOffsetX, nextOffsetY, (float)nextZoom, disableAnimation: true);
            }
            finally
            {
                _isApplyingZoom = false;
            }

            return;
        }

        EnsureInteractiveViewportStateInitialized(doc);
        double currentZoom = _interactiveZoomFactor;
        double wheelDiff = _smoothZoomTargetFactor - currentZoom;
        if (Math.Abs(wheelDiff) < 0.002)
        {
            StopSmoothWheelZoom();
            ApplyInteractiveZoomAroundPoint(_smoothZoomPivotPoint, _smoothZoomTargetFactor / currentZoom, 0.0, 0.0, commitZoomProperty: true, flushImmediate: true);
            SyncPagedScrollViewerModes();
            return;
        }

        double wheelAlpha = 1.0 - Math.Exp(-38.0 * dt);
        double nextWheelZoom = currentZoom + (wheelDiff * wheelAlpha);
        ApplyInteractiveZoomAroundPoint(_smoothZoomPivotPoint, nextWheelZoom / currentZoom, 0.0, 0.0, commitZoomProperty: false, flushImmediate: true);
    }

    private void ApplyInteractiveZoomAroundPoint(
        Point viewportPoint,
        double zoomMultiplier,
        double panDx,
        double panDy,
        bool commitZoomProperty = true,
        bool flushImmediate = false)
    {
        if (_isApplyingZoom || ViewModel?.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        _isFittedVertically = false;
        EnsureInteractiveViewportStateInitialized(doc);

        double oldZoom = _interactiveZoomFactor;
        double newZoom = Math.Clamp(oldZoom * zoomMultiplier, DocumentViewModel.MinZoom, DocumentViewModel.MaxZoom);

        double vw = ContinuousScrollViewer.ViewportWidth > 0 ? ContinuousScrollViewer.ViewportWidth : ContinuousScrollViewer.ActualWidth;
        double vh = ContinuousScrollViewer.ViewportHeight > 0 ? ContinuousScrollViewer.ViewportHeight : ContinuousScrollViewer.ActualHeight;
        double pivotX = vw > 0 ? Math.Clamp(viewportPoint.X, 0.0, vw) : 0.0;
        double pivotY = vh > 0 ? Math.Clamp(viewportPoint.Y, 0.0, vh) : 0.0;

        double unzoomedW = GetUnzoomedScrollContentWidthDip(doc, oldZoom, vw);
        double unzoomedH = GetUnzoomedScrollContentHeightDip(doc, oldZoom, vh);

        double oldPadX = Math.Max(0.0, (vw - (unzoomedW * oldZoom)) * 0.5);
        double oldPadY = Math.Max(0.0, (vh - (unzoomedH * oldZoom)) * 0.5);
        double newPadX = Math.Max(0.0, (vw - (unzoomedW * newZoom)) * 0.5);
        double newPadY = Math.Max(0.0, (vh - (unzoomedH * newZoom)) * 0.5);

        double contentX = (_interactiveOffsetX + pivotX - oldPadX) / oldZoom;
        double contentY = (_interactiveOffsetY + pivotY - oldPadY) / oldZoom;

        double maxScrollX = Math.Max(0.0, (unzoomedW * newZoom) - vw);
        double maxScrollY = Math.Max(0.0, (unzoomedH * newZoom) - vh);

        double newOffsetX = Math.Clamp((contentX * newZoom) + newPadX - pivotX - panDx, 0.0, maxScrollX);
        double newOffsetY = Math.Clamp((contentY * newZoom) + newPadY - pivotY - panDy, 0.0, maxScrollY);

        SetInteractiveViewportState(newZoom, newOffsetX, newOffsetY);
        doc.LastHorizontalOffset = newOffsetX;
        doc.LastVerticalOffset = newOffsetY;

        if (flushImmediate || commitZoomProperty)
        {
            FlushInteractiveViewportNow();
            if (commitZoomProperty)
            {
                ViewModel.SetZoom((float)newZoom);
                UpdateViewportPages(newZoom);
            }
        }
        else
        {
            RequestInteractiveViewportFlush();
        }
    }

    private void PanPagedScrollViewerBy(double deltaX, double deltaY)
    {
        if (ViewModel?.CurrentDocument is not { Pages.Count: > 0 } doc)
        {
            return;
        }

        EnsureInteractiveViewportStateInitialized(doc);

        double vw = ContinuousScrollViewer.ViewportWidth > 0 ? ContinuousScrollViewer.ViewportWidth : ContinuousScrollViewer.ActualWidth;
        double vh = ContinuousScrollViewer.ViewportHeight > 0 ? ContinuousScrollViewer.ViewportHeight : ContinuousScrollViewer.ActualHeight;
        double unzoomedW = GetUnzoomedScrollContentWidthDip(doc, _interactiveZoomFactor, vw);
        double unzoomedH = GetUnzoomedScrollContentHeightDip(doc, _interactiveZoomFactor, vh);
        double maxScrollX = Math.Max(ContinuousScrollViewer.ScrollableWidth, (unzoomedW * _interactiveZoomFactor) - vw);
        double maxScrollY = Math.Max(ContinuousScrollViewer.ScrollableHeight, (unzoomedH * _interactiveZoomFactor) - vh);

        bool isContinuousMode = doc.IsContinuous && !ViewModel.IsPresentationMode;
        bool canH = isContinuousMode ? maxScrollX > 1.0 : CanPanHorizontallyInPagedMode();
        bool canV = isContinuousMode ? maxScrollY > 1.0 : CanPanVerticallyInPagedMode();
        if (!canH && !canV)
        {
            return;
        }

        bool changed = false;
        if (canH && Math.Abs(deltaX) > 0.01 && maxScrollX > 0.5)
        {
            _interactiveOffsetX = Math.Clamp(_interactiveOffsetX - deltaX, 0.0, maxScrollX);
            doc.LastHorizontalOffset = _interactiveOffsetX;
            changed = true;
        }

        if (canV && Math.Abs(deltaY) > 0.01 && maxScrollY > 0.5)
        {
            _interactiveOffsetY = Math.Clamp(_interactiveOffsetY - deltaY, 0.0, maxScrollY);
            doc.LastVerticalOffset = _interactiveOffsetY;
            changed = true;
        }

        if (changed)
        {
            RequestInteractiveViewportFlush();
            if (isContinuousMode)
            {
                SyncScrollMetricsFromVerticalOffset(_interactiveOffsetY);
            }
        }
    }

    private double GetDisplayedRowContentWidthDip(DocumentViewModel doc, int leftPageIndex)
    {
        if (leftPageIndex < 0 || leftPageIndex >= doc.Pages.Count)
        {
            return 612.0;
        }

        double borderAdd = ViewModel.IsPresentationMode ? 0.0 : 2.0;
        double leftW = GetDisplayedPageWidthDip(doc.Pages[leftPageIndex], doc.Rotation) + borderAdd;
        bool isDouble = doc.IsDoublePage && !ViewModel.IsPresentationMode && (leftPageIndex + 1 < doc.Pages.Count);
        if (!isDouble)
        {
            return leftW;
        }

        double rightW = GetDisplayedPageWidthDip(doc.Pages[leftPageIndex + 1], doc.Rotation) + borderAdd;
        return leftW + 16.0 + rightW;
    }

    private double GetDisplayedRowContentHeightDip(DocumentViewModel doc, int leftPageIndex)
    {
        if (leftPageIndex < 0 || leftPageIndex >= doc.Pages.Count)
        {
            return 792.0;
        }

        double borderAdd = ViewModel.IsPresentationMode ? 0.0 : 2.0;
        double leftH = GetDisplayedPageHeightDip(doc.Pages[leftPageIndex], doc.Rotation) + borderAdd;
        bool isDouble = doc.IsDoublePage && !ViewModel.IsPresentationMode && (leftPageIndex + 1 < doc.Pages.Count);
        if (!isDouble)
        {
            return leftH;
        }

        double rightH = GetDisplayedPageHeightDip(doc.Pages[leftPageIndex + 1], doc.Rotation) + borderAdd;
        return Math.Max(leftH, rightH);
    }


    private void OnCanvasSelectionDragUpdated(
        PdfPageCanvas sourceCanvas,
        long sourceSessionId,
        int anchorCharIndex,
        System.Numerics.Vector2 anchorPdfPt,
        Point pointerCanvasDip,
        bool isTouchHoldDrag,
        int initialWordPageIndex,
        int initialWordStart,
        int initialWordEnd)
    {
        if (_isDraggingSelectionHandle || ScrollViewerContentRoot is null || sourceCanvas.PageInfo is not { } srcPageInfo)
        {
            return;
        }

        Point pointerRoot;
        try
        {
            pointerRoot = sourceCanvas.TransformToVisual(ScrollViewerContentRoot).TransformPoint(pointerCanvasDip);
        }
        catch
        {
            return;
        }

        bool isNewSession = !ReferenceEquals(_selDragSourceCanvas, sourceCanvas) ||
                            _selDragSourceSessionId != sourceSessionId ||
                            _selDragAnchorPageIndex != srcPageInfo.Index;

        if (isNewSession)
        {
            _crossPageSelectionSessionId++;
            _isCrossPageSelectionInFlight = false;
            _hasPendingCrossPageSelection = false;
            _selDragSourceCanvas = sourceCanvas;
            _selDragSourceSessionId = sourceSessionId;
            _selDragAnchorPageIndex = srcPageInfo.Index;
            _selDragAnchorCharIndex = anchorCharIndex;
            _selDragAnchorPdfPt = anchorPdfPt;
            _selDragClampMode = PdfSelectionAnchorClamp.None;
            _selDragInitWordPageIndex = isTouchHoldDrag ? initialWordPageIndex : -1;
            _selDragInitWordStart = isTouchHoldDrag ? initialWordStart : -1;
            _selDragInitWordEnd = isTouchHoldDrag ? initialWordEnd : -1;
            _selDragLastActivePageIndex = -1;
            _selDragLastActiveCharIndex = -2;
            _selDragIsTouchMode = isTouchHoldDrag;
            _isMouseCrossPageDragActive = !isTouchHoldDrag;

            UpdateSelectionEdgeAutoScroll(pointerRoot);
            RequestCrossPageSelectionUpdate(pointerRoot, force: true);
            return;
        }

        if (_selDragAnchorCharIndex < 0 && anchorCharIndex >= 0)
        {
            _selDragAnchorCharIndex = anchorCharIndex;
        }

        if (isTouchHoldDrag &&
            initialWordStart >= 0 &&
            initialWordEnd >= initialWordStart &&
            (_selDragInitWordStart != initialWordStart || _selDragInitWordEnd != initialWordEnd))
        {
            _selDragInitWordPageIndex = initialWordPageIndex;
            _selDragInitWordStart = initialWordStart;
            _selDragInitWordEnd = initialWordEnd;
        }

        UpdateSelectionEdgeAutoScroll(pointerRoot);
        RequestCrossPageSelectionUpdate(pointerRoot, force: false);
    }

    private void OnCanvasSelectionDragCompleted(
        PdfPageCanvas sourceCanvas,
        long sourceSessionId,
        int anchorCharIndex,
        System.Numerics.Vector2 anchorPdfPt,
        Point pointerCanvasDip,
        bool isTouchHoldDrag,
        int initialWordPageIndex,
        int initialWordStart,
        int initialWordEnd)
    {
        StopSelectionEdgeAutoScroll();
        _isMouseCrossPageDragActive = false;

        if (_isDraggingSelectionHandle || ScrollViewerContentRoot is null || sourceCanvas.PageInfo is not { } srcPageInfo)
        {
            return;
        }

        Point pointerRoot;
        try
        {
            pointerRoot = sourceCanvas.TransformToVisual(ScrollViewerContentRoot).TransformPoint(pointerCanvasDip);
        }
        catch
        {
            return;
        }

        bool isNewSession = !ReferenceEquals(_selDragSourceCanvas, sourceCanvas) ||
                            _selDragSourceSessionId != sourceSessionId ||
                            _selDragAnchorPageIndex != srcPageInfo.Index;

        if (isNewSession)
        {
            _crossPageSelectionSessionId++;
            _isCrossPageSelectionInFlight = false;
            _hasPendingCrossPageSelection = false;
            _selDragAnchorPageIndex = srcPageInfo.Index;
            _selDragAnchorCharIndex = anchorCharIndex;
            _selDragAnchorPdfPt = anchorPdfPt;
            _selDragClampMode = PdfSelectionAnchorClamp.None;
            _selDragInitWordPageIndex = isTouchHoldDrag ? initialWordPageIndex : -1;
            _selDragInitWordStart = isTouchHoldDrag ? initialWordStart : -1;
            _selDragInitWordEnd = isTouchHoldDrag ? initialWordEnd : -1;
            _selDragLastActivePageIndex = -1;
            _selDragLastActiveCharIndex = -2;
            _selDragIsTouchMode = isTouchHoldDrag;
        }
        else
        {
            if (_selDragAnchorCharIndex < 0 && anchorCharIndex >= 0)
            {
                _selDragAnchorCharIndex = anchorCharIndex;
            }

            if (isTouchHoldDrag &&
                initialWordStart >= 0 &&
                initialWordEnd >= initialWordStart)
            {
                _selDragInitWordPageIndex = initialWordPageIndex;
                _selDragInitWordStart = initialWordStart;
                _selDragInitWordEnd = initialWordEnd;
            }
        }

        long activeSession = _crossPageSelectionSessionId;
        _selDragSourceCanvas = null;
        _selDragSourceSessionId = 0;

        _ = FinalizeCrossPageSelectionAsync(pointerRoot, activeSession, showTouchFlyout: isTouchHoldDrag);
    }

    private void OnCanvasSelectionDragCanceled(PdfPageCanvas sourceCanvas)
    {
        if (ReferenceEquals(_selDragSourceCanvas, sourceCanvas))
        {
            StopSelectionEdgeAutoScroll();
            _crossPageSelectionSessionId++;
            _isCrossPageSelectionInFlight = false;
            _hasPendingCrossPageSelection = false;
            _isMouseCrossPageDragActive = false;
            _selDragSourceCanvas = null;
            _selDragSourceSessionId = 0;
        }
    }

    private bool TryResolvePagePointFromRoot(
        Point rootPos,
        int fallbackPageIndex,
        out int targetPageIndex,
        out System.Numerics.Vector2 targetPdfPt)
    {
        targetPageIndex = fallbackPageIndex;
        targetPdfPt = System.Numerics.Vector2.Zero;

        if (ScrollViewerContentRoot is null)
        {
            return false;
        }

        bool isDoublePage = ViewModel?.CurrentDocument is { IsDoublePage: true } && ViewModel.IsPresentationMode != true;
        PdfPageCanvas? bestCanvas = null;
        double bestScore = double.MaxValue;

        foreach (PdfPageCanvas canvas in _activeCanvases)
        {
            if (canvas.IsSwipePreview || !canvas.IsLoaded || canvas.PageInfo is not { } pageInfo)
            {
                continue;
            }

            double cw = canvas.ActualWidth > 0 ? canvas.ActualWidth : canvas.Width;
            double ch = canvas.ActualHeight > 0 ? canvas.ActualHeight : canvas.Height;
            if (cw <= 0 || ch <= 0)
            {
                continue;
            }

            Rect rootBounds;
            try
            {
                rootBounds = canvas.TransformToVisual(ScrollViewerContentRoot).TransformBounds(new Rect(0, 0, cw, ch));
            }
            catch
            {
                continue;
            }

            if (rootPos.X >= rootBounds.Left && rootPos.X <= rootBounds.Right &&
                rootPos.Y >= rootBounds.Top && rootPos.Y <= rootBounds.Bottom)
            {
                try
                {
                    Point localPt = ScrollViewerContentRoot.TransformToVisual(canvas).TransformPoint(rootPos);
                    Point clamped = new(Math.Clamp(localPt.X, 0.0, cw), Math.Clamp(localPt.Y, 0.0, ch));
                    targetPageIndex = pageInfo.Index;
                    targetPdfPt = canvas.ToPdfPoint(clamped);
                    return true;
                }
                catch
                {
                    continue;
                }
            }

            double dx = rootPos.X < rootBounds.Left
                ? (rootBounds.Left - rootPos.X)
                : (rootPos.X > rootBounds.Right ? (rootPos.X - rootBounds.Right) : 0.0);
            double dy = rootPos.Y < rootBounds.Top
                ? (rootBounds.Top - rootPos.Y)
                : (rootPos.Y > rootBounds.Bottom ? (rootPos.Y - rootBounds.Bottom) : 0.0);
            double score = isDoublePage ? ((dy * dy) + (dx * dx)) : ((dy * dy * 4.0) + (dx * dx));
            if (score < bestScore)
            {
                bestScore = score;
                bestCanvas = canvas;
            }
        }

        if (bestCanvas is null && fallbackPageIndex >= 0)
        {
            bestCanvas = FindRealizedCanvasForPage(fallbackPageIndex);
        }

        if (bestCanvas is not null && bestCanvas.PageInfo is { } bestInfo)
        {
            double bw = bestCanvas.ActualWidth > 0 ? bestCanvas.ActualWidth : bestCanvas.Width;
            double bh = bestCanvas.ActualHeight > 0 ? bestCanvas.ActualHeight : bestCanvas.Height;
            if (bw > 0 && bh > 0)
            {
                try
                {
                    Point localPt = ScrollViewerContentRoot.TransformToVisual(bestCanvas).TransformPoint(rootPos);
                    Point clamped = new(Math.Clamp(localPt.X, 0.0, bw), Math.Clamp(localPt.Y, 0.0, bh));
                    targetPageIndex = bestInfo.Index;
                    targetPdfPt = bestCanvas.ToPdfPoint(clamped);
                    return true;
                }
                catch
                {
                }
            }
        }

        return false;
    }

    private void RequestCrossPageSelectionUpdate(Point rootPos, bool force)
    {
        if (!force)
        {
            double dx = rootPos.X - _selDragLastRootPoint.X;
            double dy = rootPos.Y - _selDragLastRootPoint.Y;
            if (((dx * dx) + (dy * dy)) < 1.0)
            {
                return;
            }
        }

        _selDragLastRootPoint = rootPos;

        if (_isCrossPageSelectionInFlight)
        {
            _pendingCrossPageRootPoint = rootPos;
            _hasPendingCrossPageSelection = true;
            return;
        }

        _ = RunCrossPageSelectionLoopAsync(rootPos, _crossPageSelectionSessionId);
    }

    private async Task RunCrossPageSelectionLoopAsync(Point initialRootPos, long sessionId)
    {
        _isCrossPageSelectionInFlight = true;
        Point currentRoot = initialRootPos;

        try
        {
            while (_crossPageSelectionSessionId == sessionId &&
                   ViewModel?.CurrentDocument is { DocumentId: > 0 } doc)
            {
                long docId = doc.DocumentId;
                int anchorPage = _selDragAnchorPageIndex;
                int anchorChar = _selDragAnchorCharIndex;
                System.Numerics.Vector2 anchorPdf = _selDragAnchorPdfPt;
                PdfSelectionAnchorClamp clampMode = _selDragClampMode;
                int initWordPage = _selDragInitWordPageIndex;
                int initWordStart = _selDragInitWordStart;
                int initWordEnd = _selDragInitWordEnd;
                int prevActivePage = _selDragLastActivePageIndex;
                int prevActiveChar = _selDragLastActiveCharIndex;

                if (!TryResolvePagePointFromRoot(currentRoot, anchorPage, out int activePage, out System.Numerics.Vector2 activePdf))
                {
                    break;
                }

                PdfTextSelection? updated = await _pdfService.SelectTextAcrossPagesAsync(
                    docId,
                    anchorPage,
                    anchorChar,
                    anchorPdf.X,
                    anchorPdf.Y,
                    activePage,
                    activePdf.X,
                    activePdf.Y,
                    clampMode,
                    initWordPage,
                    initWordStart,
                    initWordEnd,
                    prevActivePage,
                    prevActiveChar);

                if (_crossPageSelectionSessionId != sessionId ||
                    !ReferenceEquals(ViewModel?.CurrentDocument, doc) ||
                    doc.DocumentId != docId)
                {
                    break;
                }

                if (updated is { HasContent: true })
                {
                    if (clampMode == PdfSelectionAnchorClamp.None &&
                        initWordPage < 0 &&
                        updated.AnchorCharIndex >= 0)
                    {
                        _selDragAnchorCharIndex = updated.AnchorCharIndex;
                    }

                    _selDragLastActivePageIndex = updated.ActivePageIndex >= 0
                        ? updated.ActivePageIndex
                        : updated.LastPageIndex;
                    _selDragLastActiveCharIndex = updated.ActiveCharIndex >= 0
                        ? updated.ActiveCharIndex
                        : updated.LastPageEndCharIndex;
                    doc.SetSelection(updated);
                }

                if (_hasPendingCrossPageSelection && _crossPageSelectionSessionId == sessionId)
                {
                    currentRoot = _pendingCrossPageRootPoint;
                    _hasPendingCrossPageSelection = false;
                }
                else
                {
                    break;
                }
            }
        }
        catch
        {
        }
        finally
        {
            _isCrossPageSelectionInFlight = false;
            _hasPendingCrossPageSelection = false;
        }
    }

    private async Task FinalizeCrossPageSelectionAsync(Point finalRootPos, long sessionId, bool showTouchFlyout)
    {
        try
        {
            if (ViewModel?.CurrentDocument is not { DocumentId: > 0 } doc ||
                _crossPageSelectionSessionId != sessionId)
            {
                return;
            }

            long docId = doc.DocumentId;
            int anchorPage = _selDragAnchorPageIndex;
            int anchorChar = _selDragAnchorCharIndex;
            System.Numerics.Vector2 anchorPdf = _selDragAnchorPdfPt;
            PdfSelectionAnchorClamp clampMode = _selDragClampMode;
            int initWordPage = _selDragInitWordPageIndex;
            int initWordStart = _selDragInitWordStart;
            int initWordEnd = _selDragInitWordEnd;

            if (!TryResolvePagePointFromRoot(finalRootPos, anchorPage, out int activePage, out System.Numerics.Vector2 activePdf))
            {
                return;
            }

            PdfTextSelection? updated = await _pdfService.SelectTextAcrossPagesAsync(
                docId,
                anchorPage,
                anchorChar,
                anchorPdf.X,
                anchorPdf.Y,
                activePage,
                activePdf.X,
                activePdf.Y,
                clampMode,
                initWordPage,
                initWordStart,
                initWordEnd,
                -1,
                -2);

            if (_crossPageSelectionSessionId != sessionId ||
                !ReferenceEquals(ViewModel?.CurrentDocument, doc) ||
                doc.DocumentId != docId)
            {
                return;
            }

            PdfTextSelection? finalSel = updated is { HasContent: true }
                ? updated
                : doc.ActiveSelection;

            if (updated is { HasContent: true })
            {
                doc.SetSelection(updated);
            }

            if (_activeTouchHighlightAnnotations.Count > 0 && finalSel is { HasContent: true })
            {
                IReadOnlyList<PdfAnnotationInfo> replaced = await doc.ReplaceMarkupAnnotationsAsync(
                    _activeTouchHighlightAnnotations,
                    finalSel,
                    PdfAnnotationSubtype.Highlight,
                    _activeTouchHighlightColor);
                if (replaced.Count > 0)
                {
                    _activeTouchHighlightSelection = finalSel;
                    _activeTouchHighlightAnnotations.Clear();
                    _activeTouchHighlightAnnotations.AddRange(replaced);
                    _isTouchSelectionHandlesActive = true;
                    UpdateTouchSelectionHandlesLayout();
                }
                else
                {
                    ClearActiveTouchHighlight();
                }

                return;
            }

            if (IsTouchHighlighterDrawActive && showTouchFlyout && finalSel is { HasContent: true })
            {
                await ApplyImmediateTouchHighlightAsync(doc, finalSel, doc.ActiveAnnotationColor);
                return;
            }

            if (!showTouchFlyout &&
                ViewModel.ActiveTool == AnnotationTool.Highlighter &&
                finalSel is { HasContent: true })
            {
                _ = doc.AddMarkupForSelectionAsync(
                    finalSel,
                    PdfAnnotationSubtype.Highlight,
                    doc.ActiveAnnotationColor);
                ReturnFocusToViewer();
                return;
            }

            if (showTouchFlyout && finalSel is { HasContent: true })
            {
                _isTouchSelectionHandlesActive = true;
                UpdateTouchSelectionHandlesLayout();
                ShowTouchSelectionCopyFlyout(finalSel);
            }
        }
        catch
        {
        }
    }

    private void UpdateSelectionEdgeAutoScroll(Point pointerRoot)
    {
        _selectionAutoScrollPointerRoot = pointerRoot;

        if (ScrollViewerContentRoot is null ||
            ContinuousScrollViewer is null ||
            ViewModel?.IsPresentationMode == true ||
            ViewModel?.CurrentDocument is not { IsContinuous: true } ||
            ContinuousScrollViewer.ScrollableHeight <= 1.0 ||
            (!_isDraggingSelectionHandle && _activeTouchSelectingCanvas is not { IsTouchSelecting: true } && !_isMouseCrossPageDragActive && !_isHighlightOverlayDragging))
        {
            StopSelectionEdgeAutoScroll();
            return;
        }

        double rootH = ScrollViewerContentRoot.ActualHeight > 0
            ? ScrollViewerContentRoot.ActualHeight
            : ContinuousScrollViewer.ActualHeight;
        if (rootH <= 96.0)
        {
            StopSelectionEdgeAutoScroll();
            return;
        }

        const double edgeZoneDip = 48.0;
        bool inTopZone = pointerRoot.Y < edgeZoneDip && ContinuousScrollViewer.VerticalOffset > 0.5;
        bool inBottomZone = pointerRoot.Y > (rootH - edgeZoneDip) &&
                            ContinuousScrollViewer.VerticalOffset < (ContinuousScrollViewer.ScrollableHeight - 0.5);

        if (inTopZone || inBottomZone)
        {
            if (!_isSelectionAutoScrollSubscribed)
            {
                _lastSelectionAutoScrollTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnSelectionEdgeAutoScrollRendering;
                _isSelectionAutoScrollSubscribed = true;
            }
        }
        else
        {
            StopSelectionEdgeAutoScroll();
        }
    }

    private void StopSelectionEdgeAutoScroll()
    {
        if (_isSelectionAutoScrollSubscribed)
        {
            CompositionTarget.Rendering -= OnSelectionEdgeAutoScrollRendering;
            _isSelectionAutoScrollSubscribed = false;
        }
    }

    private void OnSelectionEdgeAutoScrollRendering(object? sender, object e)
    {
        if (ScrollViewerContentRoot is null ||
            ContinuousScrollViewer is null ||
            ViewModel?.IsPresentationMode == true ||
            ViewModel?.CurrentDocument is not { IsContinuous: true } doc ||
            ContinuousScrollViewer.ScrollableHeight <= 1.0 ||
            (!_isDraggingSelectionHandle && _activeTouchSelectingCanvas is not { IsTouchSelecting: true } && !_isMouseCrossPageDragActive && !_isHighlightOverlayDragging))
        {
            StopSelectionEdgeAutoScroll();
            return;
        }

        double rootH = ScrollViewerContentRoot.ActualHeight > 0
            ? ScrollViewerContentRoot.ActualHeight
            : ContinuousScrollViewer.ActualHeight;
        if (rootH <= 96.0)
        {
            StopSelectionEdgeAutoScroll();
            return;
        }

        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = (double)(nowTicks - _lastSelectionAutoScrollTicks) / System.Diagnostics.Stopwatch.Frequency;
        _lastSelectionAutoScrollTicks = nowTicks;
        dt = Math.Clamp(dt, 0.004, 0.050);

        const double edgeZoneDip = 48.0;
        double py = _selectionAutoScrollPointerRoot.Y;
        double intensity;
        int direction;

        if (py < edgeZoneDip)
        {
            direction = -1;
            intensity = Math.Clamp((edgeZoneDip - py) / edgeZoneDip, 0.05, 1.0);
        }
        else if (py > rootH - edgeZoneDip)
        {
            direction = 1;
            intensity = Math.Clamp((py - (rootH - edgeZoneDip)) / edgeZoneDip, 0.05, 1.0);
        }
        else
        {
            StopSelectionEdgeAutoScroll();
            return;
        }

        double curV = ContinuousScrollViewer.VerticalOffset;
        double maxV = ContinuousScrollViewer.ScrollableHeight;
        double speedDipPerSec = 140.0 + (420.0 * intensity);
        double nextV = Math.Clamp(curV + (direction * speedDipPerSec * dt), 0.0, maxV);
        if (Math.Abs(nextV - curV) < 0.25)
        {
            StopSelectionEdgeAutoScroll();
            return;
        }

        if (ContinuousScrollViewer.VerticalScrollMode != ScrollMode.Enabled)
        {
            ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Enabled;
        }

        ContinuousScrollViewer.ChangeView(null, nextV, null, disableAnimation: true);
        if (_activeTouchSelectingCanvas is { IsTouchSelecting: true } || _isDraggingSelectionHandle)
        {
            ContinuousScrollViewer.VerticalScrollMode = ScrollMode.Disabled;
        }

        doc.LastVerticalOffset = nextV;
        SyncScrollMetricsFromVerticalOffset(nextV);
        ScheduleViewportUpdate();

        Point targetRoot = _isDraggingSelectionHandle
            ? new Point(
                _selectionAutoScrollPointerRoot.X + _handleGrabOffsetRootDip.X,
                _selectionAutoScrollPointerRoot.Y + _handleGrabOffsetRootDip.Y)
            : _selectionAutoScrollPointerRoot;

        if (_isDraggingSelectionHandle)
        {
            _lastHandleTargetRootDip = targetRoot;
        }

        RequestCrossPageSelectionUpdate(targetRoot, force: true);

        if (_isTouchSelectionHandlesActive)
        {
            UpdateTouchSelectionHandlesLayout();
        }

        UpdateTouchAnnotationResizeHandlesLayout();

        if (_isInlineTextEditorOpen)
        {
            RepositionInlineTextEditor();
        }
    }



    // =========================================================================
    // Compact Chrome (< 750 DIPs) Status Bar "Swallowed" Animation
    // =========================================================================

    private void ApplyStatusBarCompactStateImmediate(bool compact)
    {
        _statusBarCompactStoryboard?.Stop();

        if (StatusBarMetadataClipContainer is not null &&
            StatusBarMetadataInnerPanel is not null &&
            StatusBarMetadataTransform is not null &&
            StatusBarMetadataClip is not null)
        {
            if (compact)
            {
                if (StatusBarMetadataInnerPanel.ActualWidth > 1.0)
                {
                    _statusBarMetadataExpandedWidth = StatusBarMetadataInnerPanel.ActualWidth;
                }

                StatusBarMetadataClipContainer.Width = 0.0;
                StatusBarMetadataClipContainer.Opacity = 0.0;
                StatusBarMetadataClipContainer.Visibility = Visibility.Collapsed;
                StatusBarMetadataTransform.TranslateX = -_statusBarMetadataExpandedWidth;
            }
            else
            {
                StatusBarMetadataClipContainer.Visibility = Visibility.Visible;
                StatusBarMetadataClipContainer.Width = double.NaN;
                StatusBarMetadataClipContainer.Opacity = 1.0;
                StatusBarMetadataTransform.TranslateX = 0.0;
                StatusBarMetadataClip.Rect = new Rect(0, 0, 700, 32);
            }
        }

        if (StatusBarCompactInfoButton is not null)
        {
            StatusBarCompactInfoButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        }

        if (StatusBarZoomInlinePanel is not null)
        {
            StatusBarZoomInlinePanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        }

        if (StatusBarZoomFlyoutButton is not null)
        {
            StatusBarZoomFlyoutButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        }

        if (StatusBarPresentationClipContainer is not null &&
            StatusBarPresentationInnerPanel is not null &&
            StatusBarPresentationTransform is not null &&
            StatusBarPresentationClip is not null)
        {
            if (compact)
            {
                if (StatusBarPresentationInnerPanel.ActualWidth > 1.0)
                {
                    _statusBarPresentationExpandedWidth = StatusBarPresentationInnerPanel.ActualWidth;
                }

                StatusBarPresentationClipContainer.Width = 0.0;
                StatusBarPresentationClipContainer.Opacity = 0.0;
                StatusBarPresentationClipContainer.Visibility = Visibility.Collapsed;
                StatusBarPresentationTransform.TranslateX = -_statusBarPresentationExpandedWidth;
            }
            else
            {
                StatusBarPresentationClipContainer.Visibility = Visibility.Visible;
                StatusBarPresentationClipContainer.Width = double.NaN;
                StatusBarPresentationClipContainer.Opacity = 1.0;
                StatusBarPresentationTransform.TranslateX = 0.0;
                StatusBarPresentationClip.Rect = new Rect(0, 0, 200, 32);
            }
        }
    }

    private void AnimateStatusBarCompactMode(bool collapse)
    {
        if (StatusBarMetadataClipContainer is null ||
            StatusBarMetadataInnerPanel is null ||
            StatusBarMetadataTransform is null ||
            StatusBarMetadataClip is null ||
            StatusBarPresentationClipContainer is null ||
            StatusBarPresentationInnerPanel is null ||
            StatusBarPresentationTransform is null ||
            StatusBarPresentationClip is null)
        {
            return;
        }

        _statusBarCompactStoryboard?.Stop();

        if (StatusBarCompactInfoButton is not null)
        {
            StatusBarCompactInfoButton.Visibility = collapse ? Visibility.Visible : Visibility.Collapsed;
        }

        if (StatusBarZoomInlinePanel is not null)
        {
            StatusBarZoomInlinePanel.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        }

        if (StatusBarZoomFlyoutButton is not null)
        {
            StatusBarZoomFlyoutButton.Visibility = collapse ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!collapse)
        {
            StatusBarMetadataClipContainer.Visibility = Visibility.Visible;
            StatusBarPresentationClipContainer.Visibility = Visibility.Visible;
        }

        StatusBarMetadataInnerPanel.Measure(new Size(double.PositiveInfinity, 32));
        if (StatusBarMetadataInnerPanel.DesiredSize.Width > 1.0)
        {
            _statusBarMetadataExpandedWidth = StatusBarMetadataInnerPanel.DesiredSize.Width;
        }
        else if (StatusBarMetadataInnerPanel.ActualWidth > 1.0)
        {
            _statusBarMetadataExpandedWidth = StatusBarMetadataInnerPanel.ActualWidth;
        }

        StatusBarPresentationInnerPanel.Measure(new Size(double.PositiveInfinity, 32));
        if (StatusBarPresentationInnerPanel.DesiredSize.Width > 1.0)
        {
            _statusBarPresentationExpandedWidth = StatusBarPresentationInnerPanel.DesiredSize.Width;
        }
        else if (StatusBarPresentationInnerPanel.ActualWidth > 1.0)
        {
            _statusBarPresentationExpandedWidth = StatusBarPresentationInnerPanel.ActualWidth;
        }

        StatusBarMetadataClip.Rect = new Rect(0, 0, Math.Max(700.0, _statusBarMetadataExpandedWidth + 32.0), 32);
        StatusBarPresentationClip.Rect = new Rect(0, 0, Math.Max(200.0, _statusBarPresentationExpandedWidth + 32.0), 32);

        double fromMetaW = collapse
            ? (StatusBarMetadataClipContainer.ActualWidth > 0.5 ? StatusBarMetadataClipContainer.ActualWidth : _statusBarMetadataExpandedWidth)
            : (double.IsNaN(StatusBarMetadataClipContainer.Width) ? 0.0 : StatusBarMetadataClipContainer.Width);
        double toMetaW = collapse ? 0.0 : _statusBarMetadataExpandedWidth;

        double fromPresW = collapse
            ? (StatusBarPresentationClipContainer.ActualWidth > 0.5 ? StatusBarPresentationClipContainer.ActualWidth : _statusBarPresentationExpandedWidth)
            : (double.IsNaN(StatusBarPresentationClipContainer.Width) ? 0.0 : StatusBarPresentationClipContainer.Width);
        double toPresW = collapse ? 0.0 : _statusBarPresentationExpandedWidth;

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(220));

        var metaWidthAnim = new DoubleAnimation
        {
            From = fromMetaW,
            To = toMetaW,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(metaWidthAnim, StatusBarMetadataClipContainer);
        Storyboard.SetTargetProperty(metaWidthAnim, "Width");
        sb.Children.Add(metaWidthAnim);

        var metaTranslateAnim = new DoubleAnimation
        {
            From = collapse ? StatusBarMetadataTransform.TranslateX : -_statusBarMetadataExpandedWidth,
            To = collapse ? -_statusBarMetadataExpandedWidth : 0.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(metaTranslateAnim, StatusBarMetadataTransform);
        Storyboard.SetTargetProperty(metaTranslateAnim, "TranslateX");
        sb.Children.Add(metaTranslateAnim);

        var metaOpacityAnim = new DoubleAnimation
        {
            From = collapse ? StatusBarMetadataClipContainer.Opacity : 0.0,
            To = collapse ? 0.0 : 1.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(metaOpacityAnim, StatusBarMetadataClipContainer);
        Storyboard.SetTargetProperty(metaOpacityAnim, "Opacity");
        sb.Children.Add(metaOpacityAnim);

        var presWidthAnim = new DoubleAnimation
        {
            From = fromPresW,
            To = toPresW,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(presWidthAnim, StatusBarPresentationClipContainer);
        Storyboard.SetTargetProperty(presWidthAnim, "Width");
        sb.Children.Add(presWidthAnim);

        var presTranslateAnim = new DoubleAnimation
        {
            From = collapse ? StatusBarPresentationTransform.TranslateX : -_statusBarPresentationExpandedWidth,
            To = collapse ? -_statusBarPresentationExpandedWidth : 0.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(presTranslateAnim, StatusBarPresentationTransform);
        Storyboard.SetTargetProperty(presTranslateAnim, "TranslateX");
        sb.Children.Add(presTranslateAnim);

        var presOpacityAnim = new DoubleAnimation
        {
            From = collapse ? StatusBarPresentationClipContainer.Opacity : 0.0,
            To = collapse ? 0.0 : 1.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(presOpacityAnim, StatusBarPresentationClipContainer);
        Storyboard.SetTargetProperty(presOpacityAnim, "Opacity");
        sb.Children.Add(presOpacityAnim);

        sb.Completed += (_, _) =>
        {
            if (IsStatusBarCompact)
            {
                StatusBarMetadataClipContainer.Visibility = Visibility.Collapsed;
                StatusBarPresentationClipContainer.Visibility = Visibility.Collapsed;
            }
            else
            {
                StatusBarMetadataClipContainer.Width = double.NaN;
                StatusBarMetadataClipContainer.Opacity = 1.0;
                StatusBarMetadataTransform.TranslateX = 0.0;
                StatusBarPresentationClipContainer.Width = double.NaN;
                StatusBarPresentationClipContainer.Opacity = 1.0;
                StatusBarPresentationTransform.TranslateX = 0.0;
            }
        };

        _statusBarCompactStoryboard = sb;
        sb.Begin();
    }

    private void OnStatusBarZoomSliderValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        ApplyZoomFromSliderValue(StatusBarZoomSlider, e.OldValue, e.NewValue);
    }

    private void OnCompactZoomSliderValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        ApplyZoomFromSliderValue(CompactZoomSlider, e.OldValue, e.NewValue);
    }

    private void OnCompactZoomFlyoutOpened(object sender, object e)
    {
        if (ViewModel.CurrentDocument is { } doc)
        {
            UpdateZoomSlider(doc.ZoomFactor);
        }
    }

    private void ApplyZoomFromSliderValue(Slider? slider, double oldValue, double newValue)
    {
        if (_isUpdatingSliderFromZoom ||
            ViewModel.CurrentDocument is null ||
            !IsLoaded ||
            slider is null ||
            !slider.IsLoaded ||
            _isApplyingFitZoom ||
            _isApplyingZoom ||
            oldValue <= 0.0)
        {
            return;
        }

        _isFittedVertically = false;
        double newFactor = Math.Clamp(newValue / 100.0, 0.25, 5.0);
        if (Math.Abs(ViewModel.CurrentDocument.ZoomFactor - newFactor) > 0.01)
        {
            ApplyZoomAroundCenter((float)newFactor);
        }
    }

    private void UpdateZoomSlider(double zoomFactor)
    {
        if (StatusBarZoomSlider is null && CompactZoomSlider is null)
        {
            return;
        }

        _isUpdatingSliderFromZoom = true;
        try
        {
            if (StatusBarZoomSlider is not null)
            {
                double percentage = Math.Clamp(zoomFactor * 100.0, StatusBarZoomSlider.Minimum, StatusBarZoomSlider.Maximum);
                StatusBarZoomSlider.Value = percentage;
            }

            if (CompactZoomSlider is not null)
            {
                double percentage = Math.Clamp(zoomFactor * 100.0, CompactZoomSlider.Minimum, CompactZoomSlider.Maximum);
                CompactZoomSlider.Value = percentage;
            }
        }
        finally
        {
            _isUpdatingSliderFromZoom = false;
        }
    }
}
