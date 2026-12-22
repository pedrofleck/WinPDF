using System.Numerics;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using WinPDF.Models;
using WinPDF.ViewModels;

namespace WinPDF.Controls;

/// <summary>
/// Per-viewer mediator connecting <see cref="PdfPageCanvas"/> instances to their owning <see cref="Views.DocumentView"/>
/// and <see cref="ShellViewModel"/>, replacing static events and global service-locator lookups.
/// </summary>
public sealed class PdfCanvasHost
{
    private readonly Func<DocumentViewModel?> _getTargetDocument;

    /// <summary>
    /// Identifies the <see cref="HostProperty"/> attached dependency property.
    /// </summary>
    public static readonly DependencyProperty HostProperty =
        DependencyProperty.RegisterAttached(
            "Host",
            typeof(PdfCanvasHost),
            typeof(PdfCanvasHost),
            new PropertyMetadata(null));

    /// <summary>
    /// Gets the <see cref="PdfCanvasHost"/> attached to the specified <see cref="DependencyObject"/>.
    /// </summary>
    /// <param name="obj">The target dependency object.</param>
    /// <returns>The attached <see cref="PdfCanvasHost"/>, or <see langword="null"/> if none is set.</returns>
    public static PdfCanvasHost? GetHost(DependencyObject obj)
        => (PdfCanvasHost?)obj.GetValue(HostProperty);

    /// <summary>
    /// Sets the <see cref="PdfCanvasHost"/> attached to the specified <see cref="DependencyObject"/>.
    /// </summary>
    /// <param name="obj">The target dependency object.</param>
    /// <param name="value">The host to attach.</param>
    public static void SetHost(DependencyObject obj, PdfCanvasHost? value)
        => obj.SetValue(HostProperty, value);

    /// <summary>
    /// Initializes a new instance of the <see cref="PdfCanvasHost"/> class.
    /// </summary>
    /// <param name="shellViewModel">The owning window's shell view model.</param>
    /// <param name="getTargetDocument">Delegate returning the active <see cref="DocumentViewModel"/> for this viewer.</param>
    public PdfCanvasHost(ShellViewModel shellViewModel, Func<DocumentViewModel?> getTargetDocument)
    {
        ShellViewModel = shellViewModel ?? throw new ArgumentNullException(nameof(shellViewModel));
        _getTargetDocument = getTargetDocument ?? throw new ArgumentNullException(nameof(getTargetDocument));
    }

    /// <summary>
    /// Gets the owning window's <see cref="ShellViewModel"/>.
    /// </summary>
    public ShellViewModel ShellViewModel { get; }

    /// <summary>
    /// Gets the active <see cref="DocumentViewModel"/> targeted by this viewer.
    /// </summary>
    public DocumentViewModel? TargetDocument => _getTargetDocument();

    /// <summary>
    /// Gets or sets a value indicating whether the touch scroll scrubber pill is currently being dragged.
    /// </summary>
    public bool IsTouchScrubberDragging { get; set; }

    /// <summary>
    /// Gets or sets an optional predicate indicating whether the parent viewer is currently executing
    /// a single-touch interactive horizontal slide swipe.
    /// </summary>
    public Func<bool>? IsSingleTouchViewerManipulating { get; set; }

    /// <summary>Event raised when a <see cref="PdfPageCanvas"/> is loaded into the visual tree.</summary>
    public event Action<PdfPageCanvas>? CanvasLoaded;

    /// <summary>Event raised when a <see cref="PdfPageCanvas"/> is unloaded from the visual tree.</summary>
    public event Action<PdfPageCanvas>? CanvasUnloaded;

    /// <summary>Event raised when a geometric shape drawing interaction completes on a page canvas.</summary>
    public event Action<PdfPageCanvas, PdfAnnotationShapeKind, Vector2, Vector2>? ShapeCompleted;

    /// <summary>Event raised during an active mouse or touch text selection drag.</summary>
    public event Action<PdfPageCanvas, long, int, Vector2, Point, bool, int, int, int>? SelectionDragUpdated;

    /// <summary>Event raised when an active mouse or touch text selection drag completes.</summary>
    public event Action<PdfPageCanvas, long, int, Vector2, Point, bool, int, int, int>? SelectionDragCompleted;

    /// <summary>Event raised when an active mouse or touch text selection drag is canceled or reset.</summary>
    public event Action<PdfPageCanvas>? SelectionDragCanceled;

    /// <summary>Event raised when the user taps or clicks an existing annotation on the page.</summary>
    public event Action<PdfPageCanvas, PdfAnnotationInfo, Point>? AnnotationClicked;

    /// <summary>Event raised when the user taps or clicks an embedded digital signature stamp/widget on the page.</summary>
    public event Action<PdfPageCanvas, PdfSignatureInfo, Point>? SignatureClicked;

    /// <summary>Event raised when the user taps or clicks a page while the Text Note tool is active.</summary>
    public event Action<PdfPageCanvas, Vector2, Point>? PlaceTextNoteRequested;

    /// <summary>Event raised when the user taps or clicks a page while the Insert Image tool is active.</summary>
    public event Action<PdfPageCanvas, Vector2, Point>? PlaceImageRequested;

    /// <summary>Event raised when the user taps or clicks a page while the Insert Text tool is active.</summary>
    public event Action<PdfPageCanvas, Vector2, Point>? PlaceTextBoxRequested;

    /// <summary>Event raised when the user finishes dragging a movable annotation to a new location on the page.</summary>
    public event Action<PdfPageCanvas, PdfAnnotationInfo, Vector2>? AnnotationMoved;

    /// <summary>Event raised when the user finishes dragging a multi-selected group of annotations on a page.</summary>
    public event Action<PdfPageCanvas, int, IReadOnlyList<PdfAnnotationInfo>, Vector2>? MultiAnnotationsMoved;

    /// <summary>Event raised when the user finishes resizing a resizable annotation via a corner handle.</summary>
    public event Action<PdfPageCanvas, PdfAnnotationInfo, PdfRect>? AnnotationResized;

    /// <summary>Event raised when the user presses a mouse button over a page canvas, reporting the PDF-space point.</summary>
    public event Action<PdfPageCanvas, Vector2>? MouseClickedOnPage;

    /// <summary>Event raised when a direct stylus pen stroke completes on a page canvas.</summary>
    public event Action<PdfPageCanvas, PdfInkStrokeData, int>? DirectStylusStrokeCompleted;

    /// <summary>Event raised continuously while a direct stylus eraser drags across a page canvas.</summary>
    public event Action<PdfPageCanvas, Point, Point, long>? DirectStylusEraseSegment;

    /// <summary>Event raised when an active touch shape-draw session starts on a page canvas.</summary>
    public event Action<PdfPageCanvas, uint>? TouchShapeDrawStarted;

    /// <summary>Event raised when an active touch shape-draw session ends on a page canvas.</summary>
    public event Action<PdfPageCanvas>? TouchShapeDrawEnded;

    /// <summary>Event raised when an active touch annotation drag session starts on a page canvas.</summary>
    public event Action<PdfPageCanvas, uint>? TouchAnnotationDragStarted;

    /// <summary>Event raised when an active touch annotation drag session ends on a page canvas.</summary>
    public event Action<PdfPageCanvas>? TouchAnnotationDragEnded;

    /// <summary>Event raised when a touch long-press text selection session starts on a page canvas.</summary>
    public event Action<PdfPageCanvas>? TouchSelectionStarted;

    /// <summary>Event raised when a touch long-press text selection session ends on a page canvas.</summary>
    public event Action<PdfPageCanvas>? TouchSelectionEnded;

    /// <summary>Event raised when a touch long-press text selection session finishes with selected text.</summary>
    public event Action<PdfPageCanvas, PdfTextSelection>? TouchSelectionCompleted;

    /// <summary>Event raised when the user double-taps a page canvas with touch to zoom in or reset zoom.</summary>
    public event Action<PdfPageCanvas, Point>? TouchDoubleTapZoomRequested;

    /// <summary>Event raised when touch input taps a non-interactive area to dismiss any active selection or flyout.</summary>
    public event Action? TouchSelectionDismissRequested;

    /// <summary>Event raised when the user long-presses empty page area to offer quick note creation.</summary>
    public event Action<PdfPageCanvas, Vector2, Point>? TouchEmptyHoldRequested;

    internal void RaiseCanvasLoaded(PdfPageCanvas canvas) => CanvasLoaded?.Invoke(canvas);
    internal void RaiseCanvasUnloaded(PdfPageCanvas canvas) => CanvasUnloaded?.Invoke(canvas);
    internal void RaiseShapeCompleted(PdfPageCanvas canvas, PdfAnnotationShapeKind kind, Vector2 start, Vector2 end)
        => ShapeCompleted?.Invoke(canvas, kind, start, end);
    internal void RaiseSelectionDragUpdated(PdfPageCanvas canvas, long docId, int pageIndex, Vector2 anchorPdf, Point rootPt, bool isTouch, int wordPage, int wordStart, int wordEnd)
        => SelectionDragUpdated?.Invoke(canvas, docId, pageIndex, anchorPdf, rootPt, isTouch, wordPage, wordStart, wordEnd);
    internal void RaiseSelectionDragCompleted(PdfPageCanvas canvas, long docId, int pageIndex, Vector2 anchorPdf, Point rootPt, bool isTouch, int wordPage, int wordStart, int wordEnd)
        => SelectionDragCompleted?.Invoke(canvas, docId, pageIndex, anchorPdf, rootPt, isTouch, wordPage, wordStart, wordEnd);
    internal void RaiseSelectionDragCanceled(PdfPageCanvas canvas) => SelectionDragCanceled?.Invoke(canvas);
    internal void RaiseAnnotationClicked(PdfPageCanvas canvas, PdfAnnotationInfo annot, Point pt)
        => AnnotationClicked?.Invoke(canvas, annot, pt);
    internal void RaiseSignatureClicked(PdfPageCanvas canvas, PdfSignatureInfo sig, Point pt)
        => SignatureClicked?.Invoke(canvas, sig, pt);
    internal void RaisePlaceTextNoteRequested(PdfPageCanvas canvas, Vector2 pdfPt, Point pt)
        => PlaceTextNoteRequested?.Invoke(canvas, pdfPt, pt);
    internal void RaisePlaceImageRequested(PdfPageCanvas canvas, Vector2 pdfPt, Point pt)
        => PlaceImageRequested?.Invoke(canvas, pdfPt, pt);
    internal void RaisePlaceTextBoxRequested(PdfPageCanvas canvas, Vector2 pdfPt, Point pt)
        => PlaceTextBoxRequested?.Invoke(canvas, pdfPt, pt);
    internal void RaiseAnnotationMoved(PdfPageCanvas canvas, PdfAnnotationInfo annot, Vector2 delta)
        => AnnotationMoved?.Invoke(canvas, annot, delta);
    internal void RaiseMultiAnnotationsMoved(PdfPageCanvas canvas, int pageIndex, IReadOnlyList<PdfAnnotationInfo> items, Vector2 delta)
        => MultiAnnotationsMoved?.Invoke(canvas, pageIndex, items, delta);
    internal void RaiseAnnotationResized(PdfPageCanvas canvas, PdfAnnotationInfo annot, PdfRect rect)
        => AnnotationResized?.Invoke(canvas, annot, rect);
    internal void RaiseMouseClickedOnPage(PdfPageCanvas canvas, Vector2 pdfPt)
        => MouseClickedOnPage?.Invoke(canvas, pdfPt);
    internal void RaiseDirectStylusStrokeCompleted(PdfPageCanvas canvas, PdfInkStrokeData stroke, int pageIndex)
        => DirectStylusStrokeCompleted?.Invoke(canvas, stroke, pageIndex);
    internal void RaiseDirectStylusEraseSegment(PdfPageCanvas canvas, Point prev, Point curr, long docId)
        => DirectStylusEraseSegment?.Invoke(canvas, prev, curr, docId);
    internal void RaiseTouchShapeDrawStarted(PdfPageCanvas canvas, uint pointerId)
        => TouchShapeDrawStarted?.Invoke(canvas, pointerId);
    internal void RaiseTouchShapeDrawEnded(PdfPageCanvas canvas) => TouchShapeDrawEnded?.Invoke(canvas);
    internal void RaiseTouchAnnotationDragStarted(PdfPageCanvas canvas, uint pointerId)
        => TouchAnnotationDragStarted?.Invoke(canvas, pointerId);
    internal void RaiseTouchAnnotationDragEnded(PdfPageCanvas canvas) => TouchAnnotationDragEnded?.Invoke(canvas);
    internal void RaiseTouchSelectionStarted(PdfPageCanvas canvas) => TouchSelectionStarted?.Invoke(canvas);
    internal void RaiseTouchSelectionEnded(PdfPageCanvas canvas) => TouchSelectionEnded?.Invoke(canvas);
    internal void RaiseTouchSelectionCompleted(PdfPageCanvas canvas, PdfTextSelection selection)
        => TouchSelectionCompleted?.Invoke(canvas, selection);
    internal void RaiseTouchDoubleTapZoomRequested(PdfPageCanvas canvas, Point pt)
        => TouchDoubleTapZoomRequested?.Invoke(canvas, pt);
    internal void RaiseTouchSelectionDismissRequested() => TouchSelectionDismissRequested?.Invoke();
    internal void RaiseTouchEmptyHoldRequested(PdfPageCanvas canvas, Vector2 pdfPt, Point pt)
        => TouchEmptyHoldRequested?.Invoke(canvas, pdfPt, pt);
}
