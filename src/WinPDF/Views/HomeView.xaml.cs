using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using WinPDF.Helpers;
using WinPDF.Models;
using WinPDF.Services;
using WinPDF.ViewModels;

namespace WinPDF.Views;

/// <summary>
/// Home screen displaying pinned favorite and recently opened PDF documents in justified
/// responsive grids over Mica with disk-cached page thumbnails and cloud/network location indicators.
/// </summary>
public sealed partial class HomeView : UserControl
{
    private const double CardWidthDip = 196.0;
    private const double CardHeightDip = 296.0;
    private const double MinColumnSpacingDip = 16.0;
    private const double RowSpacingDip = 16.0;
    private const double HorizontalPaddingDip = 64.0;
    private const double MouseDragStartThresholdDip = 6.0;
    private const double TapMoveToleranceDip = 10.0;
    private const int TouchDragHoldDurationMs = 320;

    private readonly IPdfService _pdfService;
    private readonly RecentThumbnailCacheService _thumbnailCache;
    private readonly DispatcherTimer _touchDragHoldTimer;
    private ShellViewModel? _viewModel;
    private CancellationTokenSource? _loadCts;
    private bool _isTouchInteractionActive;

    // Recent card tap tracking (ensures touch scrolling never opens a PDF)
    private uint? _recentPressedPointerId;
    private Point _recentPressStartPt;
    private RecentDocumentItem? _recentPressedItem;

    // Pinned card drag-to-reorder state (unified mouse + touch long-press)
    private uint? _pinnedPressedPointerId;
    private Pointer? _pinnedPressedPointer;
    private bool _pinnedPressIsTouch;
    private bool _isDraggingPinnedCard;
    private bool _pinnedDragMovedSignificantly;
    private Point _pinnedPressStartInRepeater;
    private RecentDocumentItem? _draggedPinnedItem;
    private Border? _draggedPinnedSurface;
    private Grid? _draggedPinnedGrid;
    private int _dragSourceIndex = -1;
    private int _dragTargetIndex = -1;
    private readonly Dictionary<int, Vector3> _activeMakeWayOffsets = [];

    /// <summary>
    /// Gets the observable collection of pinned favorite document cards (up to 10).
    /// </summary>
    public ObservableCollection<RecentDocumentItem> PinnedItems { get; } = [];

    /// <summary>
    /// Gets the observable collection of recent (unpinned) document cards currently displayed.
    /// </summary>
    public ObservableCollection<RecentDocumentItem> RecentItems { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether at least one favorite document is pinned.
    /// </summary>
    public bool HasPinnedItems
    {
        get => (bool)GetValue(HasPinnedItemsProperty);
        set => SetValue(HasPinnedItemsProperty, value);
    }

    /// <summary>
    /// Dependency property backing <see cref="HasPinnedItems"/>.
    /// </summary>
    public static readonly DependencyProperty HasPinnedItemsProperty =
        DependencyProperty.Register(
            nameof(HasPinnedItems),
            typeof(bool),
            typeof(HomeView),
            new PropertyMetadata(false));

    /// <summary>
    /// Gets or sets a value indicating whether at least one recent document is displayed.
    /// </summary>
    public bool HasRecentItems
    {
        get => (bool)GetValue(HasRecentItemsProperty);
        set => SetValue(HasRecentItemsProperty, value);
    }

    /// <summary>
    /// Dependency property backing <see cref="HasRecentItems"/>.
    /// </summary>
    public static readonly DependencyProperty HasRecentItemsProperty =
        DependencyProperty.Register(
            nameof(HasRecentItems),
            typeof(bool),
            typeof(HomeView),
            new PropertyMetadata(false));

    /// <summary>
    /// Gets or sets a value indicating whether the Home screen close button is visible.
    /// </summary>
    public bool CanCloseHome
    {
        get => (bool)GetValue(CanCloseHomeProperty);
        set => SetValue(CanCloseHomeProperty, value);
    }

    /// <summary>
    /// Dependency property backing <see cref="CanCloseHome"/>.
    /// </summary>
    public static readonly DependencyProperty CanCloseHomeProperty =
        DependencyProperty.Register(
            nameof(CanCloseHome),
            typeof(bool),
            typeof(HomeView),
            new PropertyMetadata(false));

    /// <summary>
    /// Initializes a new instance of the <see cref="HomeView"/> class.
    /// </summary>
    public HomeView()
    {
        _pdfService = App.CurrentApp.Services.GetRequiredService<IPdfService>();
        _thumbnailCache = App.CurrentApp.Services.GetRequiredService<RecentThumbnailCacheService>();
        _touchDragHoldTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(TouchDragHoldDurationMs)
        };
        _touchDragHoldTimer.Tick += OnTouchDragHoldTimerTick;
        InitializeComponent();
        AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnHomeRootPointerPressed), handledEventsToo: true);
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// Binds this view to its owning window's <see cref="ShellViewModel"/>.
    /// </summary>
    /// <param name="viewModel">The window's shell view model.</param>
    public void Initialize(ShellViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        CanCloseHome = viewModel.CanCloseHomeView;
    }

    /// <summary>
    /// Loads pinned favorite and recent document metadata and decodes cached (or freshly rendered) thumbnails asynchronously.
    /// </summary>
    public async Task LoadRecentDocumentsAsync()
    {
        if (_viewModel is null)
        {
            return;
        }

        CancelLoad();
        CanCloseHome = _viewModel.CanCloseHomeView;
        HidePinnedLimitNotice();

        CancellationTokenSource cts = new();
        _loadCts = cts;
        CancellationToken ct = cts.Token;

        IReadOnlyList<string> pinnedPaths = _viewModel.SettingsService.GetPinnedFiles();
        IReadOnlyList<string> recentPaths = _viewModel.SettingsService.GetRecentFiles();

        PinnedItems.Clear();
        RecentItems.Clear();

        HashSet<string> pinnedSet = new(StringComparer.OrdinalIgnoreCase);
        List<RecentDocumentItem> allItems = [];

        foreach (string path in pinnedPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !pinnedSet.Add(path))
            {
                continue;
            }

            RecentDocumentItem item = CreateItem(path, isPinned: true);
            PinnedItems.Add(item);
            allItems.Add(item);
        }

        foreach (string path in recentPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || pinnedSet.Contains(path))
            {
                continue;
            }

            RecentDocumentItem item = CreateItem(path, isPinned: false);
            RecentItems.Add(item);
            allItems.Add(item);
        }

        UpdateSectionVisibility();
        UpdateDynamicColumnSpacing(HomeScrollViewer.ActualWidth);

        double scale = XamlRoot?.RasterizationScale is > 0.1 ? XamlRoot.RasterizationScale : 1.0;
        int maxW = Math.Clamp((int)Math.Round(180 * scale), 180, 360);
        int maxH = Math.Clamp((int)Math.Round(204 * scale), 204, 408);

        using SemaphoreSlim gate = new(4, 4);
        List<Task> tasks = [];
        foreach (RecentDocumentItem item in allItems)
        {
            tasks.Add(LoadThumbnailForItemAsync(item, maxW, maxH, gate, ct));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private RecentDocumentItem CreateItem(string path, bool isPinned)
    {
        int lastPage = 0;
        if (_viewModel is not null &&
            _viewModel.SettingsService.TryGetDocumentState(path, out SavedDocumentState? state) &&
            state is not null)
        {
            lastPage = Math.Max(0, state.PageIndex);
        }

        RecentDocumentItem item = RecentDocumentItem.FromPath(path, lastPage);
        item.IsPinned = isPinned;
        return item;
    }

    private void UpdateSectionVisibility()
    {
        HasPinnedItems = PinnedItems.Count > 0;
        HasRecentItems = RecentItems.Count > 0;
    }

    private void OnHomeScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDynamicColumnSpacing(e.NewSize.Width);
    }

    private void UpdateDynamicColumnSpacing(double scrollViewerWidth)
    {
        if (scrollViewerWidth <= 0)
        {
            return;
        }

        double availW = Math.Max(CardWidthDip, scrollViewerWidth - HorizontalPaddingDip);
        int cols = Math.Max(1, (int)Math.Floor((availW + MinColumnSpacingDip) / (CardWidthDip + MinColumnSpacingDip)));
        double spacing = cols > 1
            ? Math.Max(MinColumnSpacingDip, Math.Floor((availW - (cols * CardWidthDip)) / (cols - 1)))
            : MinColumnSpacingDip;

        if (PinnedGridLayout is not null && Math.Abs(PinnedGridLayout.MinColumnSpacing - spacing) > 0.5)
        {
            PinnedGridLayout.MinColumnSpacing = spacing;
        }

        if (RecentGridLayout is not null && Math.Abs(RecentGridLayout.MinColumnSpacing - spacing) > 0.5)
        {
            RecentGridLayout.MinColumnSpacing = spacing;
        }
    }

    private async Task LoadThumbnailForItemAsync(
        RecentDocumentItem item,
        int maxW,
        int maxH,
        SemaphoreSlim gate,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            string? cachedPath = await _thumbnailCache.GetOrRenderThumbnailPathAsync(
                item.FilePath,
                item.LastPageIndex,
                maxW,
                maxH,
                _pdfService,
                ct);

            if (string.IsNullOrEmpty(cachedPath) || ct.IsCancellationRequested)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    BitmapImage bitmap = new()
                    {
                        DecodePixelWidth = maxW,
                        CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                        UriSource = new Uri(cachedPath)
                    };
                    item.ThumbnailImage = bitmap;
                }
                catch
                {
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Cancels in-flight thumbnail work and releases all decoded thumbnail images immediately (0 MB idle RAM).
    /// </summary>
    public void ReleaseThumbnails()
    {
        CancelLoad();
        AbortPinnedDragState();
        _recentPressedPointerId = null;
        _recentPressedItem = null;
        HidePinnedLimitNotice();

        foreach (RecentDocumentItem item in PinnedItems)
        {
            item.ThumbnailImage = null;
        }

        foreach (RecentDocumentItem item in RecentItems)
        {
            item.ThumbnailImage = null;
        }

        PinnedItems.Clear();
        RecentItems.Clear();
        UpdateSectionVisibility();
    }

    private void CancelLoad()
    {
        if (_loadCts is not null)
        {
            _loadCts.Cancel();
            _loadCts.Dispose();
            _loadCts = null;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ReleaseThumbnails();
    }

    private void OnCardElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        UIElement element = args.Element;
        if (ReferenceEquals(sender, RecentDocumentsRepeater) && element is Grid recentGrid)
        {
            ApplyRecentCardActionButtonVisibility(recentGrid, show: _isTouchInteractionActive);
        }

        try
        {
            ElementCompositionPreview.GetElementVisual(element).ImplicitAnimations = null;
        }
        catch
        {
        }

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (element is not FrameworkElement { IsLoaded: true })
                {
                    return;
                }

                AttachOffsetImplicitAnimation(element);
            }
            catch
            {
            }
        });
    }

    private static void AttachOffsetImplicitAnimation(UIElement element)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(element);
        Compositor compositor = visual.Compositor;

        Vector3KeyFrameAnimation offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.Target = "Offset";
        offsetAnim.Duration = TimeSpan.FromMilliseconds(280);
        CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1.0f),
            new Vector2(0.3f, 1.0f));
        offsetAnim.InsertExpressionKeyFrame(1.0f, "this.FinalValue", ease);

        ImplicitAnimationCollection implicitAnims = compositor.CreateImplicitAnimationCollection();
        implicitAnims["Offset"] = offsetAnim;
        visual.ImplicitAnimations = implicitAnims;
    }

    private void OnHomeRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        bool isTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        if (isTouch == _isTouchInteractionActive)
        {
            return;
        }

        _isTouchInteractionActive = isTouch;
        UpdateAllRecentCardActionButtons();
    }

    private void UpdateAllRecentCardActionButtons()
    {
        int count = RecentItems.Count;
        for (int i = 0; i < count; i++)
        {
            if (RecentDocumentsRepeater.TryGetElement(i) is Grid grid)
            {
                ApplyRecentCardActionButtonVisibility(grid, show: _isTouchInteractionActive);
            }
        }
    }

    private static void ApplyRecentCardActionButtonVisibility(Grid grid, bool show)
    {
        double opacity = show ? 0.92 : 0.0;
        if (grid.FindName("CardPinButton") is Button pinBtn)
        {
            pinBtn.Opacity = opacity;
            pinBtn.IsHitTestVisible = show;
        }

        if (grid.FindName("CardRemoveButton") is Button removeBtn)
        {
            removeBtn.Opacity = opacity;
            removeBtn.IsHitTestVisible = show;
        }
    }

    private void OnOverlayActionButtonPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnCardElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        try
        {
            ElementCompositionPreview.GetElementVisual(args.Element).ImplicitAnimations = null;
            SetElementTranslationImmediate(args.Element, Vector3.Zero);
        }
        catch
        {
        }
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingPinnedCard || sender is not Grid grid)
        {
            return;
        }

        if (grid.FindName("CardSurface") is Border surface)
        {
            SetCardSurfaceHoverBackground(surface, hovered: true);
        }

        if (grid.FindName("CardPinButton") is Button pinBtn)
        {
            pinBtn.Opacity = 1.0;
            pinBtn.IsHitTestVisible = true;
        }

        if (grid.FindName("CardRemoveButton") is Button removeBtn)
        {
            removeBtn.Opacity = 1.0;
            removeBtn.IsHitTestVisible = true;
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid grid)
        {
            return;
        }

        if (grid.FindName("CardSurface") is Border surface)
        {
            SetCardSurfaceHoverBackground(surface, hovered: false);
        }

        if (grid.Tag is RecentDocumentItem item && !item.IsPinned)
        {
            ApplyRecentCardActionButtonVisibility(grid, show: _isTouchInteractionActive);
        }
    }

    private void SetCardSurfaceHoverBackground(Border surface, bool hovered)
    {
        string key = hovered ? "CardBackgroundFillColorSecondaryBrush" : "CardBackgroundFillColorDefaultBrush";
        if (TryGetThemeBrush(key) is Brush brush)
        {
            surface.Background = brush;
        }
    }

    private Brush? TryGetThemeBrush(string key)
    {
        if (Resources.TryGetValue(key, out object? localBrush) && localBrush is Brush lb)
        {
            return lb;
        }

        if (Application.Current.Resources.TryGetValue(key, out object? appBrush) && appBrush is Brush ab)
        {
            return ab;
        }

        return null;
    }

    private void OnCardPinClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not FrameworkElement { Tag: RecentDocumentItem item })
        {
            return;
        }

        TogglePin(item);
    }

    private void OnCardRemoveClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not FrameworkElement { Tag: RecentDocumentItem item })
        {
            return;
        }

        RemoveFromRecent(item);
    }

    private void TogglePin(RecentDocumentItem item)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (item.IsPinned)
        {
            _viewModel.SettingsService.UnpinFile(item.FilePath);
            item.IsPinned = false;
            PinnedItems.Remove(item);

            IReadOnlyList<string> recentPaths = _viewModel.SettingsService.GetRecentFiles();
            if (recentPaths.Contains(item.FilePath, StringComparer.OrdinalIgnoreCase) &&
                !RecentItems.Any(r => string.Equals(r.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                RecentItems.Insert(0, item);
            }
            else
            {
                item.ThumbnailImage = null;
            }

            HidePinnedLimitNotice();
        }
        else
        {
            if (!_viewModel.SettingsService.TryPinFile(item.FilePath))
            {
                ShowPinnedLimitNotice();
                return;
            }

            item.IsPinned = true;
            RecentItems.Remove(item);
            if (!PinnedItems.Any(p => string.Equals(p.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                PinnedItems.Add(item);
            }
        }

        UpdateSectionVisibility();
    }

    private void RemoveFromRecent(RecentDocumentItem item)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SettingsService.RemoveRecentFile(item.FilePath);
        item.ThumbnailImage = null;
        RecentItems.Remove(item);
        UpdateSectionVisibility();
    }

    private void ShowPinnedLimitNotice()
    {
        PinnedLimitInfoBar.Title = ResourceStrings.Get(ResourceKeys.HomePinnedLimitTitle);
        PinnedLimitInfoBar.Message = ResourceStrings.Get(ResourceKeys.HomePinnedLimitMessage);
        PinnedLimitInfoBar.IsOpen = true;
        PinnedLimitNoticeContainer.Visibility = Visibility.Visible;
    }

    private void HidePinnedLimitNotice()
    {
        PinnedLimitInfoBar.IsOpen = false;
        PinnedLimitNoticeContainer.Visibility = Visibility.Collapsed;
    }

    private void OnPinnedLimitInfoBarClose(InfoBar sender, object args)
    {
        PinnedLimitNoticeContainer.Visibility = Visibility.Collapsed;
    }

    private void OnPinnedCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_viewModel is null ||
            sender is not Border surface ||
            surface.Tag is not RecentDocumentItem item ||
            surface.Parent is not Grid grid)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(PinnedDocumentsRepeater);
        bool isTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        if (!isTouch && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        AbortPinnedDragState();
        _pinnedPressedPointerId = e.Pointer.PointerId;
        _pinnedPressedPointer = e.Pointer;
        _pinnedPressIsTouch = isTouch;
        _isDraggingPinnedCard = false;
        _pinnedDragMovedSignificantly = false;
        _pinnedPressStartInRepeater = point.Position;
        _draggedPinnedItem = item;
        _draggedPinnedSurface = surface;
        _draggedPinnedGrid = grid;
        _dragSourceIndex = PinnedItems.IndexOf(item);
        _dragTargetIndex = _dragSourceIndex;

        if (isTouch)
        {
            _touchDragHoldTimer.Start();
        }
        else
        {
            surface.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnTouchDragHoldTimerTick(object? sender, object e)
    {
        _touchDragHoldTimer.Stop();
        if (!_pinnedPressIsTouch ||
            _draggedPinnedSurface is null ||
            _draggedPinnedGrid is null ||
            _draggedPinnedItem is null ||
            _pinnedPressedPointerId is null)
        {
            return;
        }

        try
        {
            HomeScrollViewer.CancelDirectManipulations();
        }
        catch
        {
        }

        BeginPinnedCardDrag(capturePointer: true);
    }

    private void BeginPinnedCardDrag(bool capturePointer)
    {
        if (_isDraggingPinnedCard || _draggedPinnedGrid is null || _draggedPinnedSurface is null)
        {
            return;
        }

        _isDraggingPinnedCard = true;
        if (capturePointer && _pinnedPressedPointer is not null)
        {
            _draggedPinnedSurface.CapturePointer(_pinnedPressedPointer);
        }

        try
        {
            ElementCompositionPreview.GetElementVisual(_draggedPinnedGrid).ImplicitAnimations = null;
        }
        catch
        {
        }

        Canvas.SetZIndex(_draggedPinnedGrid, 100);
        _draggedPinnedGrid.Opacity = 0.92;
        if (_draggedPinnedGrid.RenderTransform is CompositeTransform transform)
        {
            transform.ScaleX = 1.03;
            transform.ScaleY = 1.03;
        }

        if (TryGetThemeBrush("AccentFillColorDefaultBrush") is Brush accent)
        {
            _draggedPinnedSurface.BorderBrush = accent;
            _draggedPinnedSurface.BorderThickness = new Thickness(2);
        }

        _activeMakeWayOffsets.Clear();
        (double slotX, double slotY) = GetPinnedSlotOrigin(Math.Max(0, _dragTargetIndex));
        PinnedDropSlotTransform.X = slotX;
        PinnedDropSlotTransform.Y = slotY;
        PinnedDropSlotPlaceholder.Visibility = Visibility.Visible;
    }

    private void OnPinnedCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_pinnedPressedPointerId != e.Pointer.PointerId ||
            _draggedPinnedItem is null ||
            _draggedPinnedGrid is null ||
            _draggedPinnedSurface is null)
        {
            return;
        }

        Point current = e.GetCurrentPoint(PinnedDocumentsRepeater).Position;
        double dx = current.X - _pinnedPressStartInRepeater.X;
        double dy = current.Y - _pinnedPressStartInRepeater.Y;
        double dist = Math.Sqrt((dx * dx) + (dy * dy));

        if (!_isDraggingPinnedCard)
        {
            if (_pinnedPressIsTouch)
            {
                if (dist > TapMoveToleranceDip)
                {
                    AbortPinnedDragState();
                }

                return;
            }

            if (dist > MouseDragStartThresholdDip)
            {
                BeginPinnedCardDrag(capturePointer: false);
            }
            else
            {
                return;
            }
        }

        if (dist > TapMoveToleranceDip)
        {
            _pinnedDragMovedSignificantly = true;
        }

        if (_draggedPinnedGrid.RenderTransform is CompositeTransform transform)
        {
            transform.TranslateX = dx;
            transform.TranslateY = dy;
        }

        int targetIndex = ComputePinnedDropIndex(current);
        if (targetIndex != _dragTargetIndex)
        {
            _dragTargetIndex = targetIndex;
            UpdateMakeWayAnimations(targetIndex);
        }

        e.Handled = true;
    }

    private (double X, double Y) GetPinnedSlotOrigin(int slotIndex)
    {
        double colSpacing = PinnedGridLayout?.MinColumnSpacing ?? MinColumnSpacingDip;
        double colStep = CardWidthDip + colSpacing;
        double rowStep = CardHeightDip + RowSpacingDip;
        double repeaterWidth = Math.Max(CardWidthDip, PinnedDocumentsRepeater.ActualWidth);
        int cols = Math.Max(1, (int)Math.Floor((repeaterWidth + colSpacing + 1.0) / colStep));

        int clamped = Math.Max(0, slotIndex);
        return ((clamped % cols) * colStep, (clamped / cols) * rowStep);
    }

    private int ComputePinnedDropIndex(Point ptInRepeater)
    {
        int count = PinnedItems.Count;
        if (count <= 1)
        {
            return 0;
        }

        double colSpacing = PinnedGridLayout?.MinColumnSpacing ?? MinColumnSpacingDip;
        double colStep = CardWidthDip + colSpacing;
        double rowStep = CardHeightDip + RowSpacingDip;
        double repeaterWidth = Math.Max(CardWidthDip, PinnedDocumentsRepeater.ActualWidth);
        int cols = Math.Max(1, (int)Math.Floor((repeaterWidth + colSpacing + 1.0) / colStep));

        int col = Math.Clamp((int)Math.Floor((ptInRepeater.X + (colSpacing * 0.5)) / colStep), 0, cols - 1);
        int row = Math.Max(0, (int)Math.Floor((ptInRepeater.Y + (RowSpacingDip * 0.5)) / rowStep));
        return Math.Clamp((row * cols) + col, 0, count - 1);
    }

    private void UpdateMakeWayAnimations(int targetIndex)
    {
        (double slotX, double slotY) = GetPinnedSlotOrigin(targetIndex);
        PinnedDropSlotTransform.X = slotX;
        PinnedDropSlotTransform.Y = slotY;

        int sourceIndex = _dragSourceIndex;
        int count = PinnedItems.Count;
        for (int i = 0; i < count; i++)
        {
            if (i == sourceIndex)
            {
                continue;
            }

            int visualSlot;
            if (targetIndex > sourceIndex && i > sourceIndex && i <= targetIndex)
            {
                visualSlot = i - 1;
            }
            else if (targetIndex < sourceIndex && i >= targetIndex && i < sourceIndex)
            {
                visualSlot = i + 1;
            }
            else
            {
                visualSlot = i;
            }

            (double srcX, double srcY) = GetPinnedSlotOrigin(i);
            (double dstX, double dstY) = GetPinnedSlotOrigin(visualSlot);
            Vector3 delta = new((float)(dstX - srcX), (float)(dstY - srcY), 0f);

            if (_activeMakeWayOffsets.TryGetValue(i, out Vector3 prev) && prev == delta)
            {
                continue;
            }

            _activeMakeWayOffsets[i] = delta;
            if (PinnedDocumentsRepeater.TryGetElement(i) is Grid cardGrid)
            {
                AnimateElementTranslation(cardGrid, delta, durationMs: 220);
            }
        }
    }

    private static void AnimateElementTranslation(UIElement element, Vector3 target, int durationMs = 220)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor compositor = visual.Compositor;

            Vector3KeyFrameAnimation anim = compositor.CreateVector3KeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.3f, 1.0f));
            anim.InsertKeyFrame(1.0f, target, ease);
            visual.StartAnimation("Translation", anim);
        }
        catch
        {
        }
    }

    private static void SetElementTranslationImmediate(UIElement element, Vector3 value)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", value);
        }
        catch
        {
        }
    }

    private void ReattachPinnedImplicitAnimationsLater()
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            int count = PinnedItems.Count;
            for (int i = 0; i < count; i++)
            {
                if (PinnedDocumentsRepeater.TryGetElement(i) is Grid cardGrid && cardGrid.IsLoaded)
                {
                    try
                    {
                        AttachOffsetImplicitAnimation(cardGrid);
                    }
                    catch
                    {
                    }
                }
            }
        });
    }

    private void OnPinnedCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pinnedPressedPointerId != e.Pointer.PointerId)
        {
            return;
        }

        _touchDragHoldTimer.Stop();

        RecentDocumentItem? item = _draggedPinnedItem;
        Border? surface = _draggedPinnedSurface;
        Grid? draggedGrid = _draggedPinnedGrid;
        bool wasDragging = _isDraggingPinnedCard;
        bool movedSignificantly = _pinnedDragMovedSignificantly;
        bool wasTouch = _pinnedPressIsTouch;
        int oldIndex = _dragSourceIndex;
        int targetIndex = _dragTargetIndex;

        Point current = e.GetCurrentPoint(PinnedDocumentsRepeater).Position;
        double dx = current.X - _pinnedPressStartInRepeater.X;
        double dy = current.Y - _pinnedPressStartInRepeater.Y;
        double dist = Math.Sqrt((dx * dx) + (dy * dy));

        surface?.ReleasePointerCapture(e.Pointer);
        PinnedDropSlotPlaceholder.Visibility = Visibility.Collapsed;

        if (_viewModel is null || item is null)
        {
            AbortPinnedDragState();
            return;
        }

        if (wasDragging)
        {
            e.Handled = true;
            if (movedSignificantly && oldIndex >= 0 && targetIndex >= 0 && oldIndex != targetIndex)
            {
                (double oldX, double oldY) = GetPinnedSlotOrigin(oldIndex);
                (double newX, double newY) = GetPinnedSlotOrigin(targetIndex);
                Vector3 residual = new((float)((oldX + dx) - newX), (float)((oldY + dy) - newY), 0f);

                int count = PinnedItems.Count;
                for (int i = 0; i < count; i++)
                {
                    if (PinnedDocumentsRepeater.TryGetElement(i) is Grid cardGrid)
                    {
                        try
                        {
                            ElementCompositionPreview.GetElementVisual(cardGrid).ImplicitAnimations = null;
                        }
                        catch
                        {
                        }

                        SetElementTranslationImmediate(cardGrid, Vector3.Zero);
                    }
                }

                ResetDraggedCardVisual(surface, draggedGrid);
                ClearPinnedDragFields();

                PinnedItems.Move(oldIndex, targetIndex);
                _viewModel.SettingsService.ReorderPinnedFile(item.FilePath, targetIndex);

                if ((PinnedDocumentsRepeater.TryGetElement(targetIndex) as Grid ?? draggedGrid) is Grid movedGrid)
                {
                    SetElementTranslationImmediate(movedGrid, residual);
                    AnimateElementTranslation(movedGrid, Vector3.Zero, durationMs: 180);
                }

                ReattachPinnedImplicitAnimationsLater();
            }
            else
            {
                ResetDraggedCardVisual(surface, draggedGrid);
                ClearPinnedDragFields();

                if (draggedGrid is not null)
                {
                    SetElementTranslationImmediate(draggedGrid, new Vector3((float)dx, (float)dy, 0f));
                    AnimateElementTranslation(draggedGrid, Vector3.Zero, durationMs: 180);
                }

                int count = PinnedItems.Count;
                for (int i = 0; i < count; i++)
                {
                    if (i != oldIndex && PinnedDocumentsRepeater.TryGetElement(i) is Grid cardGrid)
                    {
                        AnimateElementTranslation(cardGrid, Vector3.Zero, durationMs: 180);
                    }
                }

                ReattachPinnedImplicitAnimationsLater();

                if (!movedSignificantly && wasTouch && surface is not null)
                {
                    ShowCardContextFlyout(surface, item);
                }
            }

            return;
        }

        AbortPinnedDragState();
        if (dist < TapMoveToleranceDip)
        {
            e.Handled = true;
            OpenCardDocument(item);
        }
    }

    private void OnPinnedCardPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pinnedPressedPointerId == e.Pointer.PointerId)
        {
            AbortPinnedDragState();
        }
    }

    private void OnPinnedCardPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pinnedPressedPointerId == e.Pointer.PointerId && !_isDraggingPinnedCard)
        {
            AbortPinnedDragState();
        }
    }

    private void ResetDraggedCardVisual(Border? surface, Grid? grid)
    {
        if (surface is not null)
        {
            surface.ReleasePointerCaptures();
            RestoreCardBorder(surface);
            SetCardSurfaceHoverBackground(surface, hovered: false);
        }

        if (grid is not null)
        {
            Canvas.SetZIndex(grid, 0);
            grid.Opacity = 1.0;
            if (grid.RenderTransform is CompositeTransform transform)
            {
                transform.TranslateX = 0;
                transform.TranslateY = 0;
                transform.ScaleX = 1.0;
                transform.ScaleY = 1.0;
            }
        }
    }

    private void ClearPinnedDragFields()
    {
        _activeMakeWayOffsets.Clear();
        _draggedPinnedSurface = null;
        _draggedPinnedGrid = null;
        _pinnedPressedPointerId = null;
        _pinnedPressedPointer = null;
        _pinnedPressIsTouch = false;
        _isDraggingPinnedCard = false;
        _pinnedDragMovedSignificantly = false;
        _draggedPinnedItem = null;
        _dragSourceIndex = -1;
        _dragTargetIndex = -1;
    }

    private void AbortPinnedDragState()
    {
        _touchDragHoldTimer.Stop();
        PinnedDropSlotPlaceholder.Visibility = Visibility.Collapsed;

        int count = PinnedItems.Count;
        for (int i = 0; i < count; i++)
        {
            if (PinnedDocumentsRepeater.TryGetElement(i) is Grid cardGrid)
            {
                SetElementTranslationImmediate(cardGrid, Vector3.Zero);
            }
        }

        Grid? draggedGrid = _draggedPinnedGrid;
        ResetDraggedCardVisual(_draggedPinnedSurface, draggedGrid);

        if (draggedGrid is not null)
        {
            try
            {
                if (draggedGrid.IsLoaded)
                {
                    AttachOffsetImplicitAnimation(draggedGrid);
                }
            }
            catch
            {
            }
        }

        ClearPinnedDragFields();
    }

    private void RestoreCardBorder(Border border)
    {
        if (TryGetThemeBrush("CardStrokeColorDefaultBrush") is Brush stroke)
        {
            border.BorderBrush = stroke;
        }

        border.BorderThickness = new Thickness(1);
    }

    private void OnRecentCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_viewModel is null ||
            sender is not Border surface ||
            surface.Tag is not RecentDocumentItem item)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(HomeScrollViewer);
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _recentPressedPointerId = e.Pointer.PointerId;
        _recentPressStartPt = point.Position;
        _recentPressedItem = item;
    }

    private void OnRecentCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_recentPressedPointerId != e.Pointer.PointerId)
        {
            return;
        }

        RecentDocumentItem? item = _recentPressedItem;
        Point start = _recentPressStartPt;
        _recentPressedPointerId = null;
        _recentPressedItem = null;

        if (_viewModel is null || item is null)
        {
            return;
        }

        Point end = e.GetCurrentPoint(HomeScrollViewer).Position;
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        if (Math.Sqrt((dx * dx) + (dy * dy)) < TapMoveToleranceDip)
        {
            e.Handled = true;
            OpenCardDocument(item);
        }
    }

    private void OnRecentCardPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_recentPressedPointerId == e.Pointer.PointerId)
        {
            _recentPressedPointerId = null;
            _recentPressedItem = null;
        }
    }

    private void OpenCardDocument(RecentDocumentItem item)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.IsHomeViewOpen = false;
        _ = _viewModel.OpenFilePathAsync(item.FilePath, default, openInNewTab: _viewModel.HasDocument);
    }

    private void OnHomeCloseClick(object sender, RoutedEventArgs e)
    {
        _viewModel?.CloseHomeView();
    }

    private void OnRecentCardContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_viewModel is null || sender is not FrameworkElement { Tag: RecentDocumentItem item } fe)
        {
            return;
        }

        args.Handled = true;
        ShowCardContextFlyout(fe, item);
    }

    private void ShowCardContextFlyout(FrameworkElement fe, RecentDocumentItem item)
    {
        if (_viewModel is null)
        {
            return;
        }

        MenuFlyout flyout = new();

        var openItem = new MenuFlyoutItem
        {
            Text = ResourceStrings.Get(ResourceKeys.HomeContextOpen),
            Icon = new FontIcon { Glyph = "\uE8E5" }
        };
        openItem.Click += (_, _) =>
        {
            _viewModel.IsHomeViewOpen = false;
            _ = _viewModel.OpenFilePathAsync(item.FilePath, default, openInNewTab: _viewModel.HasDocument);
        };
        flyout.Items.Add(openItem);

        var openNewWindowItem = new MenuFlyoutItem
        {
            Text = ResourceStrings.Get(ResourceKeys.HomeContextOpenNewWindow),
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        openNewWindowItem.Click += (_, _) =>
        {
            App.CurrentApp.WindowManager.OpenNewWindowWithFiles([item.FilePath]);
        };
        flyout.Items.Add(openNewWindowItem);

        var openLocationItem = new MenuFlyoutItem
        {
            Text = ResourceStrings.Get(ResourceKeys.HomeContextOpenLocation),
            Icon = new FontIcon { Glyph = "\uE838" }
        };
        openLocationItem.Click += (_, _) =>
        {
            try
            {
                if (File.Exists(item.FilePath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"")
                    {
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
            }
        };
        flyout.Items.Add(openLocationItem);

        var pinItem = new MenuFlyoutItem
        {
            Text = item.PinTooltip,
            Icon = new FontIcon { Glyph = item.PinGlyph }
        };
        pinItem.Click += (_, _) => TogglePin(item);
        flyout.Items.Add(pinItem);

        if (!item.IsPinned)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());

            var removeItem = new MenuFlyoutItem
            {
                Text = ResourceStrings.Get(ResourceKeys.HomeContextRemove),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            removeItem.Click += (_, _) => RemoveFromRecent(item);
            flyout.Items.Add(removeItem);
        }

        flyout.ShowAt(fe);
    }
}
