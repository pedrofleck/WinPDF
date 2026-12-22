using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using WinPDF.Models;
using WinPDF.Rendering;
using WinPDF.ViewModels;

namespace WinPDF.Controls;

public sealed partial class PdfPageCanvas
{
    // ------------------------------------------------------------------------------------------
    // Interactive Text Selection & Link Hit-Testing (Mouse / Pen / Multi-Tap in Select Mode)
    // ------------------------------------------------------------------------------------------

    private bool IsSelectInteractionAllowed()
    {
        if (_isUnloaded || PageInfo is null || EffectiveDocumentId <= 0)
        {
            return false;
        }

        ShellViewModel? shell = _shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>();
        if (shell is null || shell.IsPresentationMode)
        {
            return false;
        }

        return shell.ActiveTool is AnnotationTool.Select or AnnotationTool.LassoSelect or AnnotationTool.Highlighter or AnnotationTool.TextNote or AnnotationTool.InsertText or AnnotationTool.InsertImage or AnnotationTool.Shape;
    }

    private void FocusParentViewerIfNeeded()
    {
        try
        {
            var sv = _cachedScrollViewer ??= FindAncestor<ScrollViewer>(this);
            sv?.Focus(FocusState.Programmatic);
        }
        catch
        {
        }
    }

    private void SetCursorShape(InputSystemCursorShape shape)
    {
        if (_currentCursorShape == shape)
        {
            return;
        }

        _currentCursorShape = shape;
        ProtectedCursor = shape switch
        {
            InputSystemCursorShape.IBeam => s_iBeamCursor,
            InputSystemCursorShape.Hand => s_handCursor,
            InputSystemCursorShape.SizeAll => s_sizeAllCursor,
            InputSystemCursorShape.Cross => s_crossCursor,
            InputSystemCursorShape.SizeNorthwestSoutheast => s_sizeNwSeCursor,
            InputSystemCursorShape.SizeNortheastSouthwest => s_sizeNeSwCursor,
            _ => s_arrowCursor,
        };
    }

    /// <summary>
    /// Converts a point in local page DIPs to PDF user-space coordinates (points).
    /// </summary>
    /// <param name="pageDipPoint">Point in local canvas DIPs.</param>
    /// <returns>The corresponding point in PDF user space.</returns>
    internal Vector2 ToPdfPoint(Point pageDipPoint)
    {
        if (PageInfo is null)
        {
            return Vector2.Zero;
        }

        PageCoordinateTransform transform = PageCoordinateTransform.FromPage(PageInfo, RotationAngle);
        return transform.ToPdf(new Vector2((float)pageDipPoint.X, (float)pageDipPoint.Y));
    }


    private bool _isPenManipulationLocked;
    private bool _isDrawingMarquee;
    private uint _marqueePointerId;
    private Point _marqueeStartDip;
    private Point _marqueeCurrentDip;
    private bool _isDraggingMultiSelection;
    private uint _multiDragPointerId;
    private Point _multiDragStartDip;
    private Point _multiDragDeltaDip;
    private int _multiDragPageIndex = -1;
    private IReadOnlyList<PdfAnnotationInfo>? _multiDragItems;

    /// <summary>
    /// Raised when a multi-selected group of annotations finishes being dragged to a new offset on a page.
    /// </summary>
    public static event Action<PdfPageCanvas, int, IReadOnlyList<PdfAnnotationInfo>, Vector2>? MultiAnnotationsMoved;

    private bool TryGetMultiSelectionBoundsDip(int pageIndex, out Rect boundsDip, out List<PdfAnnotationInfo> pageItems)
    {
        boundsDip = Rect.Empty;
        pageItems = [];
        if (PageInfo is null || _observedDocument is not { SelectedAnnotations.Count: > 1 } doc)
        {
            return false;
        }

        PageCoordinateTransform transform = PageCoordinateTransform.FromPage(PageInfo, RotationAngle);
        double minL = double.MaxValue;
        double minT = double.MaxValue;
        double maxR = double.MinValue;
        double maxB = double.MinValue;

        for (int i = 0; i < doc.SelectedAnnotations.Count; i++)
        {
            PdfAnnotationInfo item = doc.SelectedAnnotations[i];
            if (item.PageIndex != pageIndex || item.Bounds.IsEmpty)
            {
                continue;
            }

            pageItems.Add(item);
            Rect r = transform.ToPageRect(item.Bounds);
            minL = Math.Min(minL, r.Left);
            minT = Math.Min(minT, r.Top);
            maxR = Math.Max(maxR, r.Right);
            maxB = Math.Max(maxB, r.Bottom);
        }

        if (pageItems.Count <= 1 || maxR <= minL || maxB <= minT)
        {
            return false;
        }

        boundsDip = new Rect(minL - 4.0, minT - 4.0, (maxR - minL) + 8.0, (maxB - minT) + 8.0);
        return true;
    }
    private bool _isDraggingAnnotWithPen;
    private bool _hasAnnotDragUsedBarrelPan;
    private Point _annotDragPressSvDip;
    private Point _lastAnnotDragSvDip;
    private double _annotDragPressSvOffsetX;
    private double _annotDragPressSvOffsetY;

    private static bool IsPenBarrelHeld(PointerPoint pt)
        => WinPDF.Helpers.PenEraserStateResolver.ResolveIsEraser(pt);

    private void LockManipulationForPenPress()
    {
        _isPenManipulationLocked = true;
        SetHierarchyManipulationMode(ManipulationModes.None);
        try
        {
            (_cachedScrollViewer ??= FindAncestor<ScrollViewer>(this))?.CancelDirectManipulations();
        }
        catch
        {
        }
    }

    private void UnlockManipulationForPenPress()
    {
        if (!_isPenManipulationLocked)
        {
            return;
        }

        _isPenManipulationLocked = false;
        SyncTouchManipulationMode();
    }

    private void ResetPointerSelectionState()
    {
        UnlockManipulationForPenPress();
        bool wasSelecting = _hasDraggedSelection || _isTouchSelecting;
        _selectionSessionId++;
        _isPointerDown = false;
        _hasDraggedSelection = false;
        _isReleasingCapture = false;
        _selectionAnchorCharIndex = -1;
        _lastDragEndCharIndex = -2;
        _pressedLink = PdfLinkTarget.None;
        _hasPendingHoverPoint = false;
        _hasPendingDragPoint = false;
        _isAwaitingInitialTouchWord = false;
        _touchHoldReleasedBeforeWordResolved = false;
        CancelTouchSelectionAndHold();
        _activeCanvasTouchPointerTicks.Clear();
        SetCursorShape(InputSystemCursorShape.Arrow);
        if (wasSelecting)
        {
            SelectionDragCanceled?.Invoke(this);
        }
    }


    private static bool IsShiftKeyDown() =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift) &
         Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private Point ClampToCanvasDip(Point posDip)
    {
        if (PageInfo is null)
        {
            return posDip;
        }

        bool swap = PageCoordinateTransform.NormalizeRotation(PageInfo.Rotation + RotationAngle) is 90 or 270;
        double pageW = ActualWidth > 1.0 ? ActualWidth : (swap ? PageInfo.HeightPt : PageInfo.WidthPt) * PageCoordinateTransform.DipsPerPoint;
        double pageH = ActualHeight > 1.0 ? ActualHeight : (swap ? PageInfo.WidthPt : PageInfo.HeightPt) * PageCoordinateTransform.DipsPerPoint;
        return new Point(
            Math.Clamp(posDip.X, 0.0, Math.Max(1.0, pageW)),
            Math.Clamp(posDip.Y, 0.0, Math.Max(1.0, pageH)));
    }

    private Point ConstrainShapeEndPointDip(
        PdfAnnotationShapeKind kind,
        Point startDip,
        Point rawEndDip,
        bool constrain)
    {
        if (!constrain || PageInfo is null)
        {
            return ClampToCanvasDip(rawEndDip);
        }

        bool swap = PageCoordinateTransform.NormalizeRotation(PageInfo.Rotation + RotationAngle) is 90 or 270;
        double pageW = ActualWidth > 1.0 ? ActualWidth : (swap ? PageInfo.HeightPt : PageInfo.WidthPt) * PageCoordinateTransform.DipsPerPoint;
        double pageH = ActualHeight > 1.0 ? ActualHeight : (swap ? PageInfo.WidthPt : PageInfo.HeightPt) * PageCoordinateTransform.DipsPerPoint;
        double dx = rawEndDip.X - startDip.X;
        double dy = rawEndDip.Y - startDip.Y;

        if (kind is PdfAnnotationShapeKind.Line or PdfAnnotationShapeKind.Arrow)
        {
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            if (len < 0.5)
            {
                return startDip;
            }

            double snappedRad = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4.0)) * (Math.PI / 4.0);
            double ux = Math.Cos(snappedRad);
            double uy = Math.Sin(snappedRad);
            if (Math.Abs(ux) < 1e-6)
            {
                ux = 0.0;
            }
            if (Math.Abs(uy) < 1e-6)
            {
                uy = 0.0;
            }

            double maxLen = len;
            if (ux > 0.0)
            {
                maxLen = Math.Min(maxLen, Math.Max(0.0, (pageW - startDip.X) / ux));
            }
            else if (ux < 0.0)
            {
                maxLen = Math.Min(maxLen, Math.Max(0.0, startDip.X / (-ux)));
            }

            if (uy > 0.0)
            {
                maxLen = Math.Min(maxLen, Math.Max(0.0, (pageH - startDip.Y) / uy));
            }
            else if (uy < 0.0)
            {
                maxLen = Math.Min(maxLen, Math.Max(0.0, startDip.Y / (-uy)));
            }

            return new Point(startDip.X + (ux * maxLen), startDip.Y + (uy * maxLen));
        }

        double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
        double sx = dx >= 0.0 ? 1.0 : -1.0;
        double sy = dy >= 0.0 ? 1.0 : -1.0;
        double maxSideX = sx > 0.0 ? Math.Max(0.0, pageW - startDip.X) : startDip.X;
        double maxSideY = sy > 0.0 ? Math.Max(0.0, pageH - startDip.Y) : startDip.Y;
        side = Math.Min(side, Math.Min(maxSideX, maxSideY));
        return new Point(startDip.X + (sx * side), startDip.Y + (sy * side));
    }

    internal bool HandleExternalMouseShapeClick(PdfAnnotationShapeKind kind, Point posInCanvasDip)
    {
        if (_isUnloaded || PageInfo is null)
        {
            return false;
        }

        SubscribeToActiveDocument();
        _observedDocument?.ClearSelection();
        if (_observedDocument is not null)
        {
            _observedDocument.SelectedAnnotation = null;
        }

        Point clampedPt = ClampToCanvasDip(posInCanvasDip);
        if (!_isDrawingShape || _shapeDrawIsTouch)
        {
            _isDrawingShape = true;
            _shapeDrawIsTouch = false;
            _shapeDrawKind = kind;
            _shapeDrawStartDip = clampedPt;
            _shapeDrawRawEndDip = clampedPt;
            _shapeDrawEndDip = clampedPt;
            InvalidateOverlays();
            return true;
        }

        _shapeDrawRawEndDip = clampedPt;
        Point finalEndDip = ConstrainShapeEndPointDip(_shapeDrawKind, _shapeDrawStartDip, clampedPt, IsShiftKeyDown());
        PdfAnnotationShapeKind commitKind = _shapeDrawKind;
        Point commitStart = _shapeDrawStartDip;
        _isDrawingShape = false;
        _shapeDrawIsTouch = false;
        InvalidateOverlays();

        if (double.Hypot(finalEndDip.X - commitStart.X, finalEndDip.Y - commitStart.Y) >= 4.0)
        {
            ShapeCompleted?.Invoke(this, commitKind, ToPdfPoint(commitStart), ToPdfPoint(finalEndDip));
        }

        return false;
    }

    internal void UpdateExternalMouseShapePreview(Point posInCanvasDip)
    {
        if (!_isDrawingShape || _shapeDrawIsTouch || _isUnloaded || PageInfo is null)
        {
            return;
        }

        _shapeDrawRawEndDip = ClampToCanvasDip(posInCanvasDip);
        _shapeDrawEndDip = ConstrainShapeEndPointDip(_shapeDrawKind, _shapeDrawStartDip, _shapeDrawRawEndDip, IsShiftKeyDown());
        InvalidateOverlays();
    }

    internal void RefreshShapePreviewConstraint()
    {
        if (!_isDrawingShape || PageInfo is null)
        {
            return;
        }

        Point updated = ConstrainShapeEndPointDip(_shapeDrawKind, _shapeDrawStartDip, _shapeDrawRawEndDip, IsShiftKeyDown());
        if (Math.Abs(updated.X - _shapeDrawEndDip.X) > 0.2 || Math.Abs(updated.Y - _shapeDrawEndDip.Y) > 0.2)
        {
            _shapeDrawEndDip = updated;
            InvalidateOverlays();
        }
    }


    internal void CancelShapeDrawing()
    {
        if (!_isDrawingShape)
        {
            return;
        }

        bool wasTouch = _shapeDrawIsTouch;
        _isDrawingShape = false;
        _shapeDrawIsTouch = false;
        _shapeTouchPointerId = 0;
        if (wasTouch)
        {
            StopTouchSelectionPolling();
            if (_touchPointerRef is not null)
            {
                _isReleasingCapture = true;
                try
                {
                    ReleasePointerCapture(_touchPointerRef);
                }
                catch
                {
                }
                finally
                {
                    _isReleasingCapture = false;
                    _touchPointerRef = null;
                }
            }
        }

        InvalidateOverlays();
        if (wasTouch)
        {
            TouchShapeDrawEnded?.Invoke(this);
        }
    }


    private bool IsWithinMultiClickDistance(Point p1, Point p2)
    {
        double dx = p1.X - p2.X;
        double dy = p1.Y - p2.Y;
        return ((dx * dx) + (dy * dy)) <= (MultiClickMaxDistanceDip * MultiClickMaxDistanceDip);
    }


    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (TryHandleDirectStylusPressed(e))
        {
            return;
        }

        if (PageInfo is not null)
        {
            PointerPoint rawPt = e.GetCurrentPoint(this);
            PointerDeviceType devType = e.Pointer.PointerDeviceType;
            if (devType == PointerDeviceType.Mouse)
            {
                if (rawPt.Properties.IsLeftButtonPressed || rawPt.Properties.IsRightButtonPressed)
                {
                    MouseClickedOnPage?.Invoke(this, ToPdfPoint(rawPt.Position));
                }
            }
            else if (devType == PointerDeviceType.Pen)
            {
                (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.NotifyPenDetected();
                MouseClickedOnPage?.Invoke(this, ToPdfPoint(rawPt.Position));
            }
            else if (devType == PointerDeviceType.Touch)
            {
                (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.NotifyTouchDetected();
                if (!_isTouchDraggingAnnotation &&
                    !_isTouchResizingAnnotation &&
                    _activeCanvasTouchPointerTicks.Count == 0)
                {
                    MouseClickedOnPage?.Invoke(this, ToPdfPoint(rawPt.Position));
                }
            }
        }

        if (!IsSelectInteractionAllowed() || PageInfo is null)
        {
            return;
        }

        PointerPoint pt = e.GetCurrentPoint(this);
        bool isTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        bool isPen = e.Pointer.PointerDeviceType == PointerDeviceType.Pen;

        if (isTouch && (_isTouchDraggingAnnotation || _isTouchResizingAnnotation))
        {
            // Keep Finger 1's active annotation drag/resize intact while Finger 2 pans the viewport in DocumentView.
            return;
        }

        ShellViewModel? activeShell = _shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>();
        if (activeShell?.ActiveTool == AnnotationTool.LassoSelect)
        {
            if (!isTouch && !isPen && !pt.Properties.IsLeftButtonPressed)
            {
                return;
            }

            if (isPen && (pt.Properties.IsRightButtonPressed || pt.Properties.IsBarrelButtonPressed || pt.Properties.IsEraser))
            {
                return;
            }

            SubscribeToActiveDocument();
            _observedDocument?.ClearSelection();
            if (isPen)
            {
                LockManipulationForPenPress();
            }

            Point clampedStart = ClampToCanvasDip(pt.Position);
            if (TryGetMultiSelectionBoundsDip(PageInfo.Index, out Rect groupBoundsDip, out List<PdfAnnotationInfo> groupItems) &&
                groupBoundsDip.Contains(clampedStart))
            {
                _isDraggingMultiSelection = true;
                _multiDragPointerId = e.Pointer.PointerId;
                _multiDragStartDip = clampedStart;
                _multiDragDeltaDip = default;
                _multiDragPageIndex = PageInfo.Index;
                _multiDragItems = groupItems;
                SetCursorShape(InputSystemCursorShape.SizeAll);
            }
            else
            {
                _isDrawingMarquee = true;
                _marqueePointerId = e.Pointer.PointerId;
                _marqueeStartDip = clampedStart;
                _marqueeCurrentDip = clampedStart;
                SetCursorShape(InputSystemCursorShape.Cross);
            }

            try
            {
                _ = CapturePointer(e.Pointer);
            }
            catch
            {
            }

            InvalidateOverlays();
            e.Handled = true;
            return;
        }

        if (activeShell?.ActiveTool == AnnotationTool.Shape)
        {
            if (isTouch)
            {
                long shapeNow = Environment.TickCount64;
                PruneStaleCanvasTouchPointers(shapeNow);
                _activeCanvasTouchPointerTicks[e.Pointer.PointerId] = shapeNow;
                if (_activeCanvasTouchPointerTicks.Count > 1)
                {
                    CancelShapeDrawing();
                    return;
                }

                SubscribeToActiveDocument();
                TouchSelectionDismissRequested?.Invoke();
                _observedDocument?.ClearSelection();
                if (_observedDocument is not null)
                {
                    _observedDocument.SelectedAnnotation = null;
                }

                Point clampedStart = ClampToCanvasDip(pt.Position);
                _isDrawingShape = true;
                _shapeDrawIsTouch = true;
                _shapeDrawKind = activeShell.ActiveShapeKind;
                _shapeDrawStartDip = clampedStart;
                _shapeDrawRawEndDip = clampedStart;
                _shapeDrawEndDip = clampedStart;
                _shapeTouchPointerId = e.Pointer.PointerId;
                _touchPointerId = e.Pointer.PointerId;
                _touchPointerRef = e.Pointer;
                _touchPressRootDipPoint = XamlRoot?.Content is { } sRootElem
                    ? e.GetCurrentPoint(sRootElem).Position
                    : clampedStart;
                _hasTouchStartScreenPx = GetPointerInfo(_shapeTouchPointerId, out POINTER_INFO shapeStartPi);
                _touchStartScreenPx = _hasTouchStartScreenPx ? shapeStartPi.ptPixelLocation : default;
                _touchPollingMissingInfoCount = 0;

                TouchShapeDrawStarted?.Invoke(this, _shapeTouchPointerId);
                try
                {
                    _ = CapturePointer(e.Pointer);
                }
                catch
                {
                }

                StartTouchSelectionPolling();
                InvalidateOverlays();
                e.Handled = true;
                return;
            }

            if (pt.Properties.IsRightButtonPressed)
            {
                if (_isDrawingShape)
                {
                    CancelShapeDrawing();
                    e.Handled = true;
                    return;
                }

                return;
            }

            if (pt.Properties.IsLeftButtonPressed)
            {
                if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
                {
                    LockManipulationForPenPress();
                }

                SubscribeToActiveDocument();
                _observedDocument?.ClearSelection();
                if (_observedDocument is not null)
                {
                    _observedDocument.SelectedAnnotation = null;
                }

                Point clampedPt = ClampToCanvasDip(pt.Position);
                if (!_isDrawingShape || _shapeDrawIsTouch)
                {
                    // Click 1: anchor start point; mouse move renders live Win2D preview until Click 2.
                    _isDrawingShape = true;
                    _shapeDrawIsTouch = false;
                    _shapeDrawKind = activeShell.ActiveShapeKind;
                    _shapeDrawStartDip = clampedPt;
                    _shapeDrawRawEndDip = clampedPt;
                    _shapeDrawEndDip = clampedPt;
                    SetCursorShape(InputSystemCursorShape.Cross);
                    InvalidateOverlays();
                    e.Handled = true;
                    return;
                }

                // Click 2: constrain end point if Shift held and commit the shape.
                _shapeDrawRawEndDip = clampedPt;
                Point finalEndDip = ConstrainShapeEndPointDip(_shapeDrawKind, _shapeDrawStartDip, clampedPt, IsShiftKeyDown());
                PdfAnnotationShapeKind commitKind = _shapeDrawKind;
                Point commitStart = _shapeDrawStartDip;
                _isDrawingShape = false;
                _shapeDrawIsTouch = false;
                InvalidateOverlays();

                double dist = double.Hypot(finalEndDip.X - commitStart.X, finalEndDip.Y - commitStart.Y);
                if (dist >= 4.0)
                {
                    ShapeCompleted?.Invoke(this, commitKind, ToPdfPoint(commitStart), ToPdfPoint(finalEndDip));
                }

                e.Handled = true;
                return;
            }
        }

        if (!isTouch && !pt.Properties.IsLeftButtonPressed)
        {
            // Right-click opens the context menu while preserving any existing text selection for "Copy".
            return;
        }

        SubscribeToActiveDocument();
        TouchSelectionDismissRequested?.Invoke();

        // Immediately clear any existing text selection when touching or left-clicking on the page outside the selection handles
        if (_observedDocument?.ActiveSelection is { HasContent: true })
        {
            _observedDocument.ClearSelection();
        }

        if (isTouch && _observedDocument?.SelectedAnnotation is { } currentSelected)
        {
            bool hitResizeCorner = currentSelected.IsResizable &&
                                   currentSelected.PageIndex == PageInfo.Index &&
                                   HitTestResizeHandle(currentSelected, pt.Position, out _, hitRadiusDip: 24.0) != AnnotationResizeHandle.None;
            if (!hitResizeCorner)
            {
                Vector2 touchPdf = ToPdfPoint(pt.Position);
                PdfAnnotationInfo? hitAtTouch = _observedDocument.HitTestAnnotation(PageInfo.Index, touchPdf.X, touchPdf.Y, tolerancePt: GetTouchAnnotationTolerancePt());
                if (hitAtTouch is null ||
                    hitAtTouch.PageIndex != currentSelected.PageIndex ||
                    hitAtTouch.AnnotIndex != currentSelected.AnnotIndex)
                {
                    _observedDocument.SelectedAnnotation = null;
                }
            }
        }

        if (!isTouch &&
            (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.ActiveTool is AnnotationTool.TextNote or AnnotationTool.InsertText or AnnotationTool.InsertImage)
        {
            AnnotationTool activeTool = _shellViewModel!.ActiveTool;
            Vector2 notePdfPt = ToPdfPoint(pt.Position);
            if (activeTool == AnnotationTool.InsertImage)
            {
                PlaceImageRequested?.Invoke(this, notePdfPt, pt.Position);
                e.Handled = true;
                return;
            }

            if (activeTool == AnnotationTool.InsertText)
            {
                PlaceTextBoxRequested?.Invoke(this, notePdfPt, pt.Position);
                e.Handled = true;
                return;
            }

            PdfAnnotationInfo? hitAnnot = _observedDocument?.HitTestAnnotation(PageInfo.Index, notePdfPt.X, notePdfPt.Y, tolerancePt: 6.0);
            if (hitAnnot is not null)
            {
                if (hitAnnot.IsSignatureWidget && _observedDocument?.GetSignatureByIndex(hitAnnot.SignatureIndex) is { } sig)
                {
                    SignatureClicked?.Invoke(this, sig, pt.Position);
                }
                else
                {
                    if (_observedDocument is not null)
                    {
                        _observedDocument.SelectedAnnotation = hitAnnot;
                    }

                    AnnotationClicked?.Invoke(this, hitAnnot, pt.Position);
                }
            }
            else
            {
                PlaceTextNoteRequested?.Invoke(this, notePdfPt, pt.Position);
            }

            e.Handled = true;
            return;
        }

        if (!isTouch &&
            (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.ActiveTool == AnnotationTool.Select &&
            _observedDocument is not null)
        {
            bool isPenInput = e.Pointer.PointerDeviceType == PointerDeviceType.Pen;

            if (_observedDocument.SelectedAnnotation is { IsResizable: true } selectedResizable &&
                selectedResizable.PageIndex == PageInfo.Index)
            {
                double handleRadiusDip = isPenInput ? 14.0 : 10.0;
                AnnotationResizeHandle handle = HitTestResizeHandle(selectedResizable, pt.Position, out Rect origRectDip, hitRadiusDip: handleRadiusDip);
                if (handle != AnnotationResizeHandle.None)
                {
                    if (isPenInput)
                    {
                        LockManipulationForPenPress();
                    }

                    _resizingAnnotation = selectedResizable;
                    _activeResizeHandle = handle;
                    _isResizingAnnotation = true;
                    _resizeOrigRectDip = origRectDip;
                    _annotationResizePreviewDip = origRectDip;
                    _isPointerDown = true;
                    _hasDraggedSelection = false;
                    _pressedLink = PdfLinkTarget.None;
                    _pressDipPoint = pt.Position;
                    try
                    {
                        _ = CapturePointer(e.Pointer);
                    }
                    catch
                    {
                    }

                    SetCursorShape(GetResizeCursorShape(handle));
                    InvalidateOverlays();
                    e.Handled = true;
                    return;
                }
            }

            Vector2 pressPdf = ToPdfPoint(pt.Position);
            double annotTolerancePt = isPenInput ? 12.0 : 9.0;
            PdfAnnotationInfo? hitMovable = _observedDocument.HitTestAnnotation(PageInfo.Index, pressPdf.X, pressPdf.Y, tolerancePt: annotTolerancePt);
            if (hitMovable is { IsMovable: true })
            {
                if (isPenInput)
                {
                    LockManipulationForPenPress();
                }

                _pressedMovableAnnotation = hitMovable;
                _isDraggingAnnotation = false;
                _isDraggingAnnotWithPen = isPenInput;
                _hasAnnotDragUsedBarrelPan = false;
                if (isPenInput)
                {
                    ScrollViewer? sv = _cachedScrollViewer ??= FindAncestor<ScrollViewer>(this);
                    if (sv is not null)
                    {
                        Point svPt = e.GetCurrentPoint(sv).Position;
                        _annotDragPressSvDip = svPt;
                        _lastAnnotDragSvDip = svPt;
                        _annotDragPressSvOffsetX = sv.HorizontalOffset;
                        _annotDragPressSvOffsetY = sv.VerticalOffset;
                    }
                }
                _annotationDragDeltaDip = default;
                _isPointerDown = true;
                _hasDraggedSelection = false;
                _pressedLink = PdfLinkTarget.None;
                _pressDipPoint = pt.Position;
                _pressPdfPoint = pressPdf;
                try
                {
                    _ = CapturePointer(e.Pointer);
                }
                catch
                {
                }

                e.Handled = true;
                return;
            }
        }

        long now = Environment.TickCount64;
        bool sameSpot = IsWithinMultiClickDistance(pt.Position, _lastClickDipPoint);

        if (isTouch)
        {
            PruneStaleCanvasTouchPointers(now);
            _activeCanvasTouchPointerTicks[e.Pointer.PointerId] = now;
            if (_activeCanvasTouchPointerTicks.Count > 1)
            {
                // 2+ fingers on canvas (2-finger tap to zoom or pinch-to-zoom): immediately cancel touch selection/hold
                CancelTouchSelectionAndHold();
                return;
            }
        }

        bool isPenPrimaryTipPress = isPen &&
                                    !pt.Properties.IsRightButtonPressed &&
                                    !pt.Properties.IsBarrelButtonPressed &&
                                    !pt.Properties.IsEraser;
        bool useHoldToSelect = isTouch || isPenPrimaryTipPress;

        // Detect Triple-Click (Mouse only; Touch and Pen use 300ms hold + drag for selection)
        if (!useHoldToSelect &&
            sameSpot &&
            ((now - _lastDoubleTapTick <= MultiClickMaxIntervalMs) ||
             (_clickCount >= 2 && now - _lastClickTick <= MultiClickMaxIntervalMs)))
        {
            _clickCount = 0;
            _lastClickTick = now;
            _lastTripleTapTick = now;
            _isPointerDown = false;
            _hasDraggedSelection = false;
            _pressedLink = PdfLinkTarget.None;
            e.Handled = true;

            long sessionId = ++_selectionSessionId;
            Vector2 triplePdfPt = ToPdfPoint(pt.Position);
            _ = SelectSentenceOnTripleClickAsync(EffectiveDocumentId, PageInfo.Index, triplePdfPt, sessionId);
            return;
        }

        if (sameSpot && (now - _lastClickTick <= MultiClickMaxIntervalMs))
        {
            _clickCount++;
        }
        else
        {
            _clickCount = 1;
        }

        _lastClickTick = now;
        _lastClickDipPoint = pt.Position;

        if (useHoldToSelect)
        {
            Point rootPt = XamlRoot?.Content is { } rootElem
                ? e.GetCurrentPoint(rootElem).Position
                : pt.Position;

            if (!IsTouchSelectInteractionAllowed())
            {
                return;
            }

            StopTouchSelectionPolling();
            _touchHoldTimer.Stop();
            _touchHoldSessionId = ++_selectionSessionId;
            _touchPointerId = e.Pointer.PointerId;
            _touchPointerRef = e.Pointer;
            _isTouchHoldPointerTouch = isTouch;
            _touchPressTick = now;
            _touchPressDipPoint = pt.Position;
            _touchCurrentDipPoint = pt.Position;
            _touchHoldActivatedDipPoint = pt.Position;
            _touchPressPdfPoint = ToPdfPoint(pt.Position);
            _touchPressRootDipPoint = rootPt;
            _hasTouchStartScreenPx = GetPointerInfo(_touchPointerId, out POINTER_INFO startPi);
            _touchStartScreenPx = _hasTouchStartScreenPx ? startPi.ptPixelLocation : default;
            _isTouchWaitingForHold = true;
            _isTouchWaitingForCanceledTap = false;
            _pendingTouchHoldOpenAnnot = null;
            _isTouchSelecting = false;
            _hasTouchDraggedAfterHold = false;
            _touchInitialWordStartCharIndex = -1;
            _touchInitialWordEndCharIndex = -1;
            _touchHoldHitResult = default;
            _hasTouchHoldHitResult = false;
            _pendingTouchReleaseSelection = null;
            _isAwaitingInitialTouchWord = false;
            _touchHoldReleasedBeforeWordResolved = false;

            AnnotationTool touchTool = (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.ActiveTool ?? AnnotationTool.Select;
            bool isTouchPlacementTool = touchTool is AnnotationTool.TextNote or AnnotationTool.InsertText or AnnotationTool.InsertImage;
            if (!isTouchPlacementTool)
            {
                _touchHoldMovableCandidate = isTouch && _observedDocument?.HitTestAnnotation(PageInfo.Index, _touchPressPdfPoint.X, _touchPressPdfPoint.Y, tolerancePt: GetTouchAnnotationTolerancePt()) is { IsMovable: true } cand
                    ? cand
                    : null;
                _touchHoldTimer.Start();
                _ = ResolveTouchHoldCandidateAsync(EffectiveDocumentId, PageInfo.Index, _touchPressPdfPoint, _touchHoldSessionId);
            }
            else
            {
                _touchHoldMovableCandidate = null;
            }

            return;
        }

        if (isPen)
        {
            // Secondary pen contacts (barrel/right button or eraser tip) must not fall through to mouse drag selection.
            return;
        }

        long dragSession = ++_selectionSessionId;
        _isPointerDown = true;
        _hasDraggedSelection = false;
        _pressDipPoint = pt.Position;
        _pressPdfPoint = ToPdfPoint(pt.Position);
        _lastDragDipPoint = pt.Position;
        _selectionAnchorCharIndex = -1;
        _lastDragEndCharIndex = -2;
        _pressedLink = PdfLinkTarget.None;

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            LockManipulationForPenPress();
        }

        // Capture the pointer immediately on PointerPressed so ScrollViewer does not steal the mouse drag gesture.
        try
        {
            _ = CapturePointer(e.Pointer);
        }
        catch
        {
        }

        e.Handled = true;
        _ = ResolvePressAnchorAsync(EffectiveDocumentId, PageInfo.Index, _pressPdfPoint, dragSession);
    }


    private async Task SelectSentenceOnTripleClickAsync(long docId, int pageIndex, Vector2 pdfPt, long sessionId)
    {
        try
        {
            PdfTextSelection? sentenceSelection = await _pdfService.SelectSentenceAtPointAsync(
                docId,
                pageIndex,
                pdfPt.X,
                pdfPt.Y,
                tolerancePt: 12.0);

            if (!_isUnloaded &&
                _selectionSessionId == sessionId &&
                PageInfo?.Index == pageIndex &&
                EffectiveDocumentId == docId)
            {
                _observedDocument?.SetSelection(sentenceSelection);
                if (sentenceSelection is { HasContent: true })
                {
                    SetCursorShape(InputSystemCursorShape.IBeam);
                    FocusParentViewerIfNeeded();
                }
            }
        }
        catch
        {
        }
    }

    private async Task ResolvePressAnchorAsync(long docId, int pageIndex, Vector2 pdfPt, long sessionId)
    {
        try
        {
            PdfPointerHitResult hit = await _pdfService.HitTestPagePointAsync(
                docId,
                pageIndex,
                pdfPt.X,
                pdfPt.Y,
                tolerancePt: 8.0);

            if (_isUnloaded ||
                _selectionSessionId != sessionId ||
                PageInfo?.Index != pageIndex ||
                EffectiveDocumentId != docId)
            {
                return;
            }

            if (hit.CharIndex >= 0)
            {
                _selectionAnchorCharIndex = hit.CharIndex;
            }

            if (!_hasDraggedSelection && _isPointerDown)
            {
                _pressedLink = hit.Link;
                AnnotationTool? pressTool = (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.ActiveTool;
                if (pressTool is AnnotationTool.TextNote or AnnotationTool.InsertImage)
                {
                    SetCursorShape(InputSystemCursorShape.Cross);
                }
                else if (pressTool == AnnotationTool.InsertText)
                {
                    SetCursorShape(InputSystemCursorShape.IBeam);
                }
                else if (hit.Link.IsValid)
                {
                    SetCursorShape(InputSystemCursorShape.Hand);
                }
                else if (hit.CharIndex >= 0)
                {
                    SetCursorShape(InputSystemCursorShape.IBeam);
                }
            }
            else if (_hasDraggedSelection)
            {
                if (SelectionDragUpdated is not null)
                {
                    SelectionDragUpdated.Invoke(
                        this,
                        sessionId,
                        _selectionAnchorCharIndex,
                        _pressPdfPoint,
                        _lastDragDipPoint,
                        false,
                        -1,
                        -1,
                        -1);
                }
                else
                {
                    RequestDragSelectionUpdate(_lastDragDipPoint, force: true, sessionId);
                }
            }
        }
        catch
        {
        }
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (TryHandleDirectStylusMoved(e))
        {
            return;
        }

        if (!IsSelectInteractionAllowed())
        {
            SetCursorShape(InputSystemCursorShape.Arrow);
            return;
        }

        if (_isDrawingMarquee && e.Pointer.PointerId == _marqueePointerId)
        {
            _marqueeCurrentDip = ClampToCanvasDip(e.GetCurrentPoint(this).Position);
            SetCursorShape(InputSystemCursorShape.Cross);
            InvalidateOverlays();
            e.Handled = true;
            return;
        }

        if (_isDraggingMultiSelection && e.Pointer.PointerId == _multiDragPointerId)
        {
            Point cur = ClampToCanvasDip(e.GetCurrentPoint(this).Position);
            _multiDragDeltaDip = new Point(cur.X - _multiDragStartDip.X, cur.Y - _multiDragStartDip.Y);
            SetCursorShape(InputSystemCursorShape.SizeAll);
            InvalidateOverlays();
            e.Handled = true;
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            if (_isDrawingShape && _shapeDrawIsTouch && e.Pointer.PointerId == _shapeTouchPointerId)
            {
                e.Handled = true;
                UpdateTouchShapeDrawPoint(e.GetCurrentPoint(this).Position);
                return;
            }

            if (e.Pointer.PointerId == _touchPointerId)
            {
                Point touchPosDip = e.GetCurrentPoint(this).Position;
                if (_isTouchDraggingAnnotation || _isTouchResizingAnnotation)
                {
                    e.Handled = true;
                    UpdateTouchAnnotationDragPoint(touchPosDip);
                    return;
                }

                if (_isTouchSelecting)
                {
                    e.Handled = true;
                }

                UpdateTouchSelectionDragPoint(touchPosDip);
            }

            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen &&
            !_isPointerDown &&
            e.Pointer.PointerId == _touchPointerId &&
            (_isTouchWaitingForHold || _isTouchSelecting))
        {
            Point penPosDip = e.GetCurrentPoint(this).Position;
            if (_isTouchSelecting)
            {
                e.Handled = true;
            }

            UpdateTouchSelectionDragPoint(penPosDip);
            return;
        }

        Point posDip = e.GetCurrentPoint(this).Position;

        if ((_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.ActiveTool == AnnotationTool.Shape)
        {
            SetCursorShape(InputSystemCursorShape.Cross);
            if (_isDrawingShape && !_shapeDrawIsTouch)
            {
                bool barrelConstrain = e.Pointer.PointerDeviceType == PointerDeviceType.Pen &&
                                       (_shellViewModel?.IsPenButtonAlwaysEraserEnabled != true) &&
                                       IsPenBarrelHeld(e.GetCurrentPoint(this));
                _shapeDrawRawEndDip = ClampToCanvasDip(posDip);
                _shapeDrawEndDip = ConstrainShapeEndPointDip(_shapeDrawKind, _shapeDrawStartDip, _shapeDrawRawEndDip, IsShiftKeyDown() || barrelConstrain);
                InvalidateOverlays();
                e.Handled = true;
            }

            return;
        }

        if (_isPointerDown && _isResizingAnnotation && _resizingAnnotation is not null && PageInfo is not null)
        {
            UpdateAnnotationResizePreview(posDip);
            SetCursorShape(GetResizeCursorShape(_activeResizeHandle));
            InvalidateOverlays();
            e.Handled = true;
            return;
        }

        if (_isPointerDown && _pressedMovableAnnotation is not null)
        {
            double adx = posDip.X - _pressDipPoint.X;
            double ady = posDip.Y - _pressDipPoint.Y;

            ShellViewModel? moveShell = _shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>();
            if (_isDraggingAnnotWithPen &&
                moveShell?.IsPenButtonAlwaysEraserEnabled != true &&
                (_cachedScrollViewer ??= FindAncestor<ScrollViewer>(this)) is { } moveSv)
            {
                PointerPoint penMovePt = e.GetCurrentPoint(moveSv);
                Point svPt = penMovePt.Position;
                if (IsPenBarrelHeld(penMovePt))
                {
                    _hasAnnotDragUsedBarrelPan = true;
                    double stepX = svPt.X - _lastAnnotDragSvDip.X;
                    double stepY = svPt.Y - _lastAnnotDragSvDip.Y;
                    double targetH = Math.Clamp(moveSv.HorizontalOffset + stepX, 0.0, moveSv.ScrollableWidth);
                    double targetV = Math.Clamp(moveSv.VerticalOffset + stepY, 0.0, moveSv.ScrollableHeight);
                    _ = moveSv.ChangeView(targetH, targetV, null, disableAnimation: true);

                    double zoom = Math.Max(0.1, moveSv.ZoomFactor);
                    adx = ((svPt.X - _annotDragPressSvDip.X) + (targetH - _annotDragPressSvOffsetX)) / zoom;
                    ady = ((svPt.Y - _annotDragPressSvDip.Y) + (targetV - _annotDragPressSvOffsetY)) / zoom;
                    _lastAnnotDragSvDip = svPt;
                }
                else if (_hasAnnotDragUsedBarrelPan)
                {
                    double zoom = Math.Max(0.1, moveSv.ZoomFactor);
                    adx = ((svPt.X - _annotDragPressSvDip.X) + (moveSv.HorizontalOffset - _annotDragPressSvOffsetX)) / zoom;
                    ady = ((svPt.Y - _annotDragPressSvDip.Y) + (moveSv.VerticalOffset - _annotDragPressSvOffsetY)) / zoom;
                    _lastAnnotDragSvDip = svPt;
                }
                else
                {
                    _lastAnnotDragSvDip = svPt;
                }
            }

            if (!_isDraggingAnnotation && ((adx * adx) + (ady * ady)) >= (DragStartThresholdDip * DragStartThresholdDip))
            {
                _isDraggingAnnotation = true;
            }

            if (_isDraggingAnnotation)
            {
                _annotationDragDeltaDip = new Point(adx, ady);
                SetCursorShape(InputSystemCursorShape.SizeAll);
                InvalidateOverlays();
            }

            e.Handled = true;
            return;
        }

        if (_isPointerDown)
        {
            double dx = posDip.X - _pressDipPoint.X;
            double dy = posDip.Y - _pressDipPoint.Y;
            if (!_hasDraggedSelection && ((dx * dx) + (dy * dy)) >= (DragStartThresholdDip * DragStartThresholdDip))
            {
                _hasDraggedSelection = true;
                _pressedLink = PdfLinkTarget.None;
            }

            if (_hasDraggedSelection)
            {
                e.Handled = true;
                SetCursorShape(InputSystemCursorShape.IBeam);
                if (SelectionDragUpdated is not null)
                {
                    _lastDragDipPoint = posDip;
                    SelectionDragUpdated.Invoke(
                        this,
                        _selectionSessionId,
                        _selectionAnchorCharIndex,
                        _pressPdfPoint,
                        posDip,
                        false,
                        -1,
                        -1,
                        -1);
                }
                else
                {
                    RequestDragSelectionUpdate(posDip, force: false, _selectionSessionId);
                }
            }

            return;
        }

        if (PageInfo is not null &&
            _observedDocument?.SelectedAnnotation is { IsResizable: true } hoverResizable &&
            hoverResizable.PageIndex == PageInfo.Index)
        {
            AnnotationResizeHandle hoverHandle = HitTestResizeHandle(hoverResizable, posDip, out _);
            if (hoverHandle != AnnotationResizeHandle.None)
            {
                SetCursorShape(GetResizeCursorShape(hoverHandle));
                return;
            }
        }

        ShellViewModel? hoverShell = _shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>();
        if (hoverShell?.ActiveTool == AnnotationTool.LassoSelect && PageInfo is not null)
        {
            if (TryGetMultiSelectionBoundsDip(PageInfo.Index, out Rect groupDip, out _) &&
                groupDip.Contains(posDip))
            {
                SetCursorShape(InputSystemCursorShape.SizeAll);
            }
            else
            {
                SetCursorShape(InputSystemCursorShape.Cross);
            }

            return;
        }

        if (PageInfo is not null &&
            hoverShell?.ActiveTool == AnnotationTool.Select &&
            _observedDocument is { } hoverDoc)
        {
            Vector2 hoverPdf = ToPdfPoint(posDip);
            double hoverTolPt = e.Pointer.PointerDeviceType == PointerDeviceType.Pen ? 12.0 : 9.0;
            if (hoverDoc.HitTestAnnotation(PageInfo.Index, hoverPdf.X, hoverPdf.Y, tolerancePt: hoverTolPt) is { } hoverAnnot &&
                (hoverAnnot.IsSignatureWidget || hoverAnnot.IsMovable || hoverAnnot.HasComment))
            {
                SetCursorShape(InputSystemCursorShape.Hand);
                return;
            }
        }

        RequestHoverHitTest(posDip);
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            UnlockManipulationForPenPress();
        }

        if (TryHandleDirectStylusReleasedOrCanceled(e, commit: true))
        {
            return;
        }

        if (_isDrawingMarquee && e.Pointer.PointerId == _marqueePointerId)
        {
            Point endDip = ClampToCanvasDip(e.GetCurrentPoint(this).Position);
            _isDrawingMarquee = false;
            _marqueePointerId = 0;

            _isReleasingCapture = true;
            try
            {
                ReleasePointerCapture(e.Pointer);
            }
            catch
            {
            }
            finally
            {
                _isReleasingCapture = false;
            }

            if (PageInfo is not null && _observedDocument is not null)
            {
                double left = Math.Min(_marqueeStartDip.X, endDip.X);
                double top = Math.Min(_marqueeStartDip.Y, endDip.Y);
                double width = Math.Abs(endDip.X - _marqueeStartDip.X);
                double height = Math.Abs(endDip.Y - _marqueeStartDip.Y);
                if (width < 4.0 && height < 4.0)
                {
                    _observedDocument.SetMultiSelection(Array.Empty<PdfAnnotationInfo>());
                }
                else
                {
                    PageCoordinateTransform transform = PageCoordinateTransform.FromPage(PageInfo, RotationAngle);
                    PdfRect rectPdf = transform.ToPdfRect(new Rect(left, top, width, height));
                    IReadOnlyList<PdfAnnotationInfo> matches = _observedDocument.FindAnnotationsInRect(PageInfo.Index, rectPdf);
                    _observedDocument.SetMultiSelection(matches);
                }
            }

            SetCursorShape(InputSystemCursorShape.Cross);
            InvalidateOverlays();
            e.Handled = true;
            return;
        }

        if (_isDraggingMultiSelection && e.Pointer.PointerId == _multiDragPointerId)
        {
            Point endDip = ClampToCanvasDip(e.GetCurrentPoint(this).Position);
            Point deltaDip = new(endDip.X - _multiDragStartDip.X, endDip.Y - _multiDragStartDip.Y);
            IReadOnlyList<PdfAnnotationInfo>? items = _multiDragItems;
            int pageIdx = _multiDragPageIndex;
            _isDraggingMultiSelection = false;
            _multiDragPointerId = 0;
            _multiDragDeltaDip = default;
            _multiDragItems = null;
            _multiDragPageIndex = -1;

            _isReleasingCapture = true;
            try
            {
                ReleasePointerCapture(e.Pointer);
            }
            catch
            {
            }
            finally
            {
                _isReleasingCapture = false;
            }

            if (PageInfo is not null && items is { Count: > 1 } && (Math.Abs(deltaDip.X) > 1.0 || Math.Abs(deltaDip.Y) > 1.0))
            {
                Vector2 startPdf = ToPdfPoint(_multiDragStartDip);
                Vector2 endPdf = ToPdfPoint(endDip);
                MultiAnnotationsMoved?.Invoke(this, pageIdx, items, endPdf - startPdf);
            }

            SetCursorShape(InputSystemCursorShape.Arrow);
            InvalidateOverlays();
            e.Handled = true;
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            _activeCanvasTouchPointerTicks.Remove(e.Pointer.PointerId);
            if (_isDrawingShape && _shapeDrawIsTouch && e.Pointer.PointerId == _shapeTouchPointerId)
            {
                e.Handled = true;
                CompleteTouchShapeDrawSession(e.GetCurrentPoint(this).Position);
                return;
            }

            if (e.Pointer.PointerId == _touchPointerId)
            {
                Point touchReleaseDip = e.GetCurrentPoint(this).Position;
                _touchCurrentDipPoint = touchReleaseDip;

                if (_isTouchDraggingAnnotation || _isTouchResizingAnnotation)
                {
                    e.Handled = true;
                    CompleteTouchAnnotationDragSession(touchReleaseDip);
                    return;
                }

                if (_pendingTouchHoldOpenAnnot is { } pendingAnnot)
                {
                    _pendingTouchHoldOpenAnnot = null;
                    StopTouchSelectionPolling();
                    e.Handled = true;
                    if (pendingAnnot.IsSignatureWidget && _observedDocument?.GetSignatureByIndex(pendingAnnot.SignatureIndex) is { } sig)
                    {
                        SignatureClicked?.Invoke(this, sig, touchReleaseDip);
                    }
                    else
                    {
                        if (_observedDocument is not null)
                        {
                            _observedDocument.SelectedAnnotation = pendingAnnot;
                        }

                        AnnotationClicked?.Invoke(this, pendingAnnot, touchReleaseDip);
                    }

                    return;
                }

                if (_isTouchSelecting)
                {
                    e.Handled = true;
                    CompleteTouchSelectionSession(touchReleaseDip);
                    return;
                }

                if (HandleTouchQuickRelease(touchReleaseDip))
                {
                    e.Handled = true;
                }
            }

            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen &&
            !_isPointerDown &&
            e.Pointer.PointerId == _touchPointerId &&
            (_isTouchWaitingForHold || _isTouchSelecting || _pendingTouchHoldOpenAnnot is not null))
        {
            Point penReleaseDip = e.GetCurrentPoint(this).Position;
            _touchCurrentDipPoint = penReleaseDip;

            if (_pendingTouchHoldOpenAnnot is { } pendingPenAnnot)
            {
                _pendingTouchHoldOpenAnnot = null;
                StopTouchSelectionPolling();
                e.Handled = true;
                if (pendingPenAnnot.IsSignatureWidget && _observedDocument?.GetSignatureByIndex(pendingPenAnnot.SignatureIndex) is { } sig)
                {
                    SignatureClicked?.Invoke(this, sig, penReleaseDip);
                }
                else
                {
                    if (_observedDocument is not null)
                    {
                        _observedDocument.SelectedAnnotation = pendingPenAnnot;
                    }

                    AnnotationClicked?.Invoke(this, pendingPenAnnot, penReleaseDip);
                }

                return;
            }

            if (_isTouchSelecting)
            {
                e.Handled = true;
                CompleteTouchSelectionSession(penReleaseDip);
                return;
            }

            if (HandleTouchQuickRelease(penReleaseDip))
            {
                e.Handled = true;
            }

            return;
        }

        if (!_isPointerDown)
        {
            return;
        }

        // Capture local state BEFORE calling ReleasePointerCapture, because ReleasePointerCapture
        // synchronously raises OnCanvasPointerCaptureLost in WinUI 3!
        bool wasDragged = _hasDraggedSelection;
        bool wasAnnotDragged = _isDraggingAnnotation;
        bool usedPenBarrelPan = _hasAnnotDragUsedBarrelPan;
        Point savedDragDeltaDip = _annotationDragDeltaDip;
        Point savedPressDip = _pressDipPoint;
        bool wasResizing = _isResizingAnnotation;
        PdfAnnotationInfo? resizedAnnot = _resizingAnnotation;
        Rect resizePreviewDip = _annotationResizePreviewDip;
        PdfAnnotationInfo? pressedMovableAnnot = _pressedMovableAnnotation;
        PdfLinkTarget pressedLink = _pressedLink;
        long activeSession = _selectionSessionId;
        int anchorChar = _selectionAnchorCharIndex;
        Vector2 anchorPdf = _pressPdfPoint;
        Point releasePosDip = e.GetCurrentPoint(this).Position;

        _isPointerDown = false;
        _hasDraggedSelection = false;
        _isDraggingAnnotation = false;
        _isDraggingAnnotWithPen = false;
        _hasAnnotDragUsedBarrelPan = false;
        _pressedMovableAnnotation = null;
        _annotationDragDeltaDip = default;
        _isResizingAnnotation = false;
        _resizingAnnotation = null;
        _activeResizeHandle = AnnotationResizeHandle.None;
        _annotationResizePreviewDip = default;
        _pressedLink = PdfLinkTarget.None;

        _isReleasingCapture = true;
        try
        {
            ReleasePointerCapture(e.Pointer);
        }
        catch
        {
        }
        finally
        {
            _isReleasingCapture = false;
        }

        if (wasResizing && resizedAnnot is not null && PageInfo is not null)
        {
            e.Handled = true;
            SetCursorShape(InputSystemCursorShape.Arrow);
            InvalidateOverlays();

            PageCoordinateTransform transform = PageCoordinateTransform.FromPage(PageInfo, RotationAngle);
            PdfRect newPdfBounds = transform.ToPdfRect(resizePreviewDip);
            if (Math.Abs(newPdfBounds.Width - resizedAnnot.Bounds.Width) > 0.5f ||
                Math.Abs(newPdfBounds.Height - resizedAnnot.Bounds.Height) > 0.5f ||
                Math.Abs(newPdfBounds.Left - resizedAnnot.Bounds.Left) > 0.5f ||
                Math.Abs(newPdfBounds.Bottom - resizedAnnot.Bounds.Bottom) > 0.5f)
            {
                AnnotationResized?.Invoke(this, resizedAnnot, newPdfBounds);
            }

            return;
        }

        if (pressedMovableAnnot is not null)
        {
            e.Handled = true;
            SetCursorShape(InputSystemCursorShape.Arrow);
            InvalidateOverlays();

            if (wasAnnotDragged)
            {
                Point effectiveReleaseDip = usedPenBarrelPan
                    ? new Point(savedPressDip.X + savedDragDeltaDip.X, savedPressDip.Y + savedDragDeltaDip.Y)
                    : releasePosDip;
                Vector2 releasePdf = ToPdfPoint(effectiveReleaseDip);
                Vector2 deltaPdf = releasePdf - anchorPdf;
                if (MathF.Abs(deltaPdf.X) > 0.5f || MathF.Abs(deltaPdf.Y) > 0.5f)
                {
                    AnnotationMoved?.Invoke(this, pressedMovableAnnot, deltaPdf);
                }
            }
            else if (_observedDocument is { } clickedAnnotDoc)
            {
                clickedAnnotDoc.ClearSelection();
                clickedAnnotDoc.SelectedAnnotation = pressedMovableAnnot;
                AnnotationClicked?.Invoke(this, pressedMovableAnnot, releasePosDip);
            }

            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastDoubleTapTick <= MultiClickMaxIntervalMs ||
            now - _lastTripleTapTick <= MultiClickMaxIntervalMs)
        {
            return;
        }

        if (wasDragged)
        {
            // Ensure the final release coordinate is processed and keep the selection active on screen.
            e.Handled = true;
            FocusParentViewerIfNeeded();
            if (SelectionDragCompleted is not null)
            {
                SelectionDragCompleted.Invoke(
                    this,
                    activeSession,
                    anchorChar,
                    anchorPdf,
                    releasePosDip,
                    false,
                    -1,
                    -1,
                    -1);
            }
            else
            {
                RequestDragSelectionUpdate(releasePosDip, force: true, activeSession);
            }

            return;
        }

        if (pressedLink.IsValid)
        {
            e.Handled = true;
            ShellViewModel? shell = _shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>();
            if (shell is not null)
            {
                _ = shell.HandleLinkClickedAsync(pressedLink);
            }
        }
        else if (PageInfo is not null && _observedDocument is { } clickedDoc)
        {
            PdfAnnotationInfo? hitAnnot = clickedDoc.HitTestAnnotation(PageInfo.Index, anchorPdf.X, anchorPdf.Y, tolerancePt: 6.0);
            if (hitAnnot is not null)
            {
                e.Handled = true;
                clickedDoc.ClearSelection();
                if (hitAnnot.IsSignatureWidget && clickedDoc.GetSignatureByIndex(hitAnnot.SignatureIndex) is { } sig)
                {
                    SignatureClicked?.Invoke(this, sig, releasePosDip);
                }
                else
                {
                    clickedDoc.SelectedAnnotation = hitAnnot;
                    AnnotationClicked?.Invoke(this, hitAnnot, releasePosDip);
                }
            }
            else
            {
                clickedDoc.ClearSelection();
                clickedDoc.SelectedAnnotation = null;
            }
        }
        else
        {
            _observedDocument?.ClearSelection();
        }
    }

    private void OnCanvasPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            UnlockManipulationForPenPress();
        }

        if (TryHandleDirectStylusReleasedOrCanceled(e, commit: true))
        {
            return;
        }

        if (_isDrawingMarquee && e.Pointer.PointerId == _marqueePointerId)
        {
            _isDrawingMarquee = false;
            _marqueePointerId = 0;
            InvalidateOverlays();
            return;
        }

        if (_isDraggingMultiSelection && e.Pointer.PointerId == _multiDragPointerId)
        {
            _isDraggingMultiSelection = false;
            _multiDragPointerId = 0;
            _multiDragDeltaDip = default;
            _multiDragItems = null;
            _multiDragPageIndex = -1;
            InvalidateOverlays();
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen &&
            !_isPointerDown &&
            e.Pointer.PointerId == _touchPointerId &&
            (_isTouchWaitingForHold || _isTouchSelecting || _pendingTouchHoldOpenAnnot is not null))
        {
            if (GetPointerInfo(_touchPointerId, out POINTER_INFO penPi) &&
                (penPi.pointerFlags & POINTER_FLAG_INCONTACT) != 0 &&
                (penPi.pointerFlags & POINTER_FLAG_UP) == 0)
            {
                if (_isTouchWaitingForHold && !_isTouchSelecting && _pendingTouchHoldOpenAnnot is null)
                {
                    _isTouchWaitingForCanceledTap = true;
                    StartTouchSelectionPolling();
                }

                return;
            }

            _pendingTouchHoldOpenAnnot = null;
            CancelTouchSelectionAndHold();
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            uint canceledId = e.Pointer.PointerId;
            if (_isDrawingShape && _shapeDrawIsTouch && canceledId == _shapeTouchPointerId)
            {
                if (GetPointerInfo(_shapeTouchPointerId, out POINTER_INFO shapePi) &&
                    (shapePi.pointerFlags & POINTER_FLAG_INCONTACT) != 0 &&
                    (shapePi.pointerFlags & POINTER_FLAG_UP) == 0)
                {
                    StartTouchSelectionPolling();
                    return;
                }

                _activeCanvasTouchPointerTicks.Remove(canceledId);
                CompleteTouchShapeDrawSession(_shapeDrawRawEndDip);
                return;
            }

            bool isDraggingAnnot = _isTouchDraggingAnnotation || _isTouchResizingAnnotation;
            if (isDraggingAnnot && canceledId != _touchPointerId)
            {
                // Ignore Finger 2 cancel while Finger 1 drags/resizes an annotation.
                return;
            }

            bool isTrackedActiveTouch = canceledId == _touchPointerId &&
                (_isTouchSelecting || _isTouchWaitingForHold || isDraggingAnnot || _pendingTouchHoldOpenAnnot is not null) &&
                (isDraggingAnnot || _activeCanvasTouchPointerTicks.Count <= 1);
            if (isTrackedActiveTouch)
            {
                // If the finger is still physically in contact with the touchscreen (DirectManipulation or
                // CancelDirectManipulations merely changed pointer capture), keep the hold timer / active drag polling alive!
                if (GetPointerInfo(_touchPointerId, out POINTER_INFO pi) &&
                    (pi.pointerFlags & POINTER_FLAG_INCONTACT) != 0 &&
                    (pi.pointerFlags & POINTER_FLAG_UP) == 0)
                {
                    if (_isTouchWaitingForHold && !_isTouchSelecting && !isDraggingAnnot && _pendingTouchHoldOpenAnnot is null)
                    {
                        // DirectManipulation took capture while waiting for a quick tap:
                        // poll GetPointerInfo so lifting the finger cleanly still fires HandleTouchQuickRelease!
                        _isTouchWaitingForCanceledTap = true;
                        StartTouchSelectionPolling();
                    }

                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isUnloaded || _touchPointerId != canceledId)
                    {
                        return;
                    }

                    if (!(_isTouchDraggingAnnotation || _isTouchResizingAnnotation) &&
                        IsSingleTouchViewerManipulating?.Invoke() == true)
                    {
                        return;
                    }

                    if (GetPointerInfo(canceledId, out POINTER_INFO delayedPi) &&
                        (delayedPi.pointerFlags & POINTER_FLAG_INCONTACT) != 0 &&
                        (delayedPi.pointerFlags & POINTER_FLAG_UP) == 0)
                    {
                        return;
                    }

                    _activeCanvasTouchPointerTicks.Remove(canceledId);
                    if (_isTouchDraggingAnnotation || _isTouchResizingAnnotation)
                    {
                        CompleteTouchAnnotationDragSession(_lastTouchAnnotDragCanvasDip);
                    }
                    else if (_pendingTouchHoldOpenAnnot is { } delayedAnnot)
                    {
                        _pendingTouchHoldOpenAnnot = null;
                        StopTouchSelectionPolling();
                        if (delayedAnnot.IsSignatureWidget && _observedDocument?.GetSignatureByIndex(delayedAnnot.SignatureIndex) is { } sig)
                        {
                            SignatureClicked?.Invoke(this, sig, _touchCurrentDipPoint);
                        }
                        else
                        {
                            if (_observedDocument is not null)
                            {
                                _observedDocument.SelectedAnnotation = delayedAnnot;
                            }

                            AnnotationClicked?.Invoke(this, delayedAnnot, _touchCurrentDipPoint);
                        }
                    }
                    else if (_isTouchSelecting)
                    {
                        CompleteTouchSelectionSession(_touchCurrentDipPoint);
                    }
                    else if (_isTouchWaitingForHold)
                    {
                        _ = HandleTouchQuickRelease(_touchCurrentDipPoint);
                    }
                });
                return;
            }

            _activeCanvasTouchPointerTicks.Remove(canceledId);
            if (canceledId == _touchPointerId)
            {
                CancelTouchSelectionAndHold();
            }

            return;
        }

        bool hadMouseDrag = _hasDraggedSelection;
        _isPointerDown = false;
        _hasDraggedSelection = false;
        _pressedLink = PdfLinkTarget.None;
        if (hadMouseDrag)
        {
            SelectionDragCanceled?.Invoke(this);
        }
    }

    private void OnCanvasPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isReleasingCapture)
        {
            return;
        }

        if (TryHandleDirectStylusReleasedOrCanceled(e, commit: true))
        {
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch ||
            (e.Pointer.PointerDeviceType == PointerDeviceType.Pen &&
             e.Pointer.PointerId == _touchPointerId &&
             (_isTouchWaitingForHold || _isTouchSelecting || _pendingTouchHoldOpenAnnot is not null)))
        {
            // Do NOT remove the touch/pen hold pointer on PointerCaptureLost while still pressed down
            // (XAML Manipulation or ScrollViewer takes capture a few ms after PointerPressed).
            return;
        }

        // Do NOT clear _hasDraggedSelection or _observedDocument.ActiveSelection here so any selection
        // already made by the user remains intact.
        _isPointerDown = false;
        if (_pressedMovableAnnotation is not null || _isDraggingAnnotation || _isResizingAnnotation || _resizingAnnotation is not null)
        {
            _pressedMovableAnnotation = null;
            _isDraggingAnnotation = false;
            _isDraggingAnnotWithPen = false;
            _hasAnnotDragUsedBarrelPan = false;
            _annotationDragDeltaDip = default;
            _resizingAnnotation = null;
            _isResizingAnnotation = false;
            _activeResizeHandle = AnnotationResizeHandle.None;
            _annotationResizePreviewDip = default;
            SetCursorShape(InputSystemCursorShape.Arrow);
            InvalidateOverlays();
        }
    }

    private void OnCanvasPointerExited(object sender, PointerRoutedEventArgs e)
    {
        HandleDirectStylusExited(e);
        if (!_isPointerDown)
        {
            SetCursorShape(InputSystemCursorShape.Arrow);
        }
    }

    private async void OnCanvasDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!IsSelectInteractionAllowed() || PageInfo is null)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastTripleTapTick <= MultiClickMaxIntervalMs)
        {
            return;
        }

        bool isTouch = e.PointerDeviceType == PointerDeviceType.Touch;
        bool isPen = e.PointerDeviceType == PointerDeviceType.Pen;
        _lastClickTick = now;
        _clickCount = 2;
        _isPointerDown = false;
        _hasDraggedSelection = false;
        _pressedLink = PdfLinkTarget.None;

        if (isTouch)
        {
            // Touch double-tap zoom is handled deterministically on clean stationary tap releases in HandleTouchQuickRelease
            e.Handled = true;
            return;
        }

        _lastDoubleTapTick = now;

        e.Handled = true;

        SubscribeToActiveDocument();
        Point posDip = e.GetPosition(this);
        _lastClickDipPoint = posDip;
        Vector2 pdfPt = ToPdfPoint(posDip);
        long docId = EffectiveDocumentId;
        int pageIndex = PageInfo.Index;
        long sessionId = ++_selectionSessionId;

        try
        {
            PdfTextSelection? wordSelection = await _pdfService.SelectWordAtPointAsync(
                docId,
                pageIndex,
                pdfPt.X,
                pdfPt.Y,
                tolerancePt: 10.0);

            if (!_isUnloaded &&
                _selectionSessionId == sessionId &&
                PageInfo?.Index == pageIndex &&
                EffectiveDocumentId == docId)
            {
                _observedDocument?.SetSelection(wordSelection);
                if (wordSelection is { HasContent: true })
                {
                    SetCursorShape(InputSystemCursorShape.IBeam);
                    FocusParentViewerIfNeeded();
                    if (isPen)
                    {
                        TouchSelectionCompleted?.Invoke(this, wordSelection);
                    }
                }
            }
        }
        catch
        {
        }
    }

    private void RequestHoverHitTest(Point posDip)
    {
        double dx = posDip.X - _lastHoverDipPoint.X;
        double dy = posDip.Y - _lastHoverDipPoint.Y;
        if (((dx * dx) + (dy * dy)) < (HoverMoveMinDeltaDip * HoverMoveMinDeltaDip))
        {
            return;
        }

        _lastHoverDipPoint = posDip;
        if (_isHoverHitTestInFlight)
        {
            _pendingHoverDipPoint = posDip;
            _hasPendingHoverPoint = true;
            return;
        }

        _ = RunHoverHitTestLoopAsync(posDip);
    }

    private async Task RunHoverHitTestLoopAsync(Point initialPointDip)
    {
        _isHoverHitTestInFlight = true;
        Point currentDip = initialPointDip;

        try
        {
            while (!_isUnloaded && !_isPointerDown && PageInfo is { } pageInfo && EffectiveDocumentId > 0)
            {
                long docId = EffectiveDocumentId;
                int pageIndex = pageInfo.Index;
                Vector2 pdfPt = ToPdfPoint(currentDip);

                PdfPointerHitResult hit = await _pdfService.HitTestPagePointAsync(
                    docId,
                    pageIndex,
                    pdfPt.X,
                    pdfPt.Y,
                    tolerancePt: 4.5);

                if (_isUnloaded || _isPointerDown || PageInfo?.Index != pageIndex || EffectiveDocumentId != docId)
                {
                    break;
                }

                AnnotationTool? hoverTool = (_shellViewModel ??= App.CurrentApp.Services.GetService<ShellViewModel>())?.ActiveTool;
                if (hoverTool is AnnotationTool.TextNote or AnnotationTool.InsertImage)
                {
                    SetCursorShape(InputSystemCursorShape.Cross);
                }
                else if (hoverTool == AnnotationTool.InsertText)
                {
                    SetCursorShape(InputSystemCursorShape.IBeam);
                }
                else if (hit.Link.IsValid)
                {
                    SetCursorShape(InputSystemCursorShape.Hand);
                }
                else if (_observedDocument?.HitTestAnnotation(pageIndex, pdfPt.X, pdfPt.Y, tolerancePt: 9.0) is { } hoverAnnot &&
                         (hoverAnnot.IsSignatureWidget ||
                          hoverAnnot.IsMovable ||
                          hoverAnnot.HasComment))
                {
                    SetCursorShape(InputSystemCursorShape.Hand);
                }
                else if (hit.CharIndex >= 0)
                {
                    SetCursorShape(InputSystemCursorShape.IBeam);
                }
                else
                {
                    SetCursorShape(InputSystemCursorShape.Arrow);
                }

                if (_hasPendingHoverPoint)
                {
                    currentDip = _pendingHoverDipPoint;
                    _hasPendingHoverPoint = false;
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
            _isHoverHitTestInFlight = false;
            _hasPendingHoverPoint = false;
        }
    }

    private void RequestDragSelectionUpdate(Point posDip, bool force, long sessionId)
    {
        double clampedX = Math.Clamp(posDip.X, 0.0, Math.Max(1.0, ActualWidth > 0 ? ActualWidth : Width));
        double clampedY = Math.Clamp(posDip.Y, 0.0, Math.Max(1.0, ActualHeight > 0 ? ActualHeight : Height));
        Point clampedDip = new(clampedX, clampedY);

        if (!force)
        {
            double dx = clampedDip.X - _lastDragDipPoint.X;
            double dy = clampedDip.Y - _lastDragDipPoint.Y;
            if (((dx * dx) + (dy * dy)) < (DragMoveMinDeltaDip * DragMoveMinDeltaDip))
            {
                return;
            }
        }

        _lastDragDipPoint = clampedDip;

        if (_isDragSelectionInFlight)
        {
            _pendingDragDipPoint = clampedDip;
            _hasPendingDragPoint = true;
            return;
        }

        _ = RunDragSelectionLoopAsync(clampedDip, sessionId);
    }

    private async Task RunDragSelectionLoopAsync(Point initialPointDip, long sessionId)
    {
        _isDragSelectionInFlight = true;
        Point currentDip = initialPointDip;

        try
        {
            while (!_isUnloaded &&
                   _selectionSessionId == sessionId &&
                   _hasDraggedSelection &&
                   PageInfo is { } pageInfo &&
                   EffectiveDocumentId > 0)
            {
                long docId = EffectiveDocumentId;
                int pageIndex = pageInfo.Index;
                int anchor = _selectionAnchorCharIndex;
                Vector2 anchorPdf = _pressPdfPoint;
                Vector2 pdfPt = ToPdfPoint(currentDip);
                int prevEndChar = _lastDragEndCharIndex;

                int initWordPage = _isTouchSelecting ? pageIndex : -1;
                int initWordStart = _isTouchSelecting ? _touchInitialWordStartCharIndex : -1;
                int initWordEnd = _isTouchSelecting ? _touchInitialWordEndCharIndex : -1;

                PdfTextSelection? updated = await _pdfService.SelectTextAcrossPagesAsync(
                    docId,
                    pageIndex,
                    anchor,
                    anchorPdf.X,
                    anchorPdf.Y,
                    pageIndex,
                    pdfPt.X,
                    pdfPt.Y,
                    PdfSelectionAnchorClamp.None,
                    initWordPage,
                    initWordStart,
                    initWordEnd,
                    pageIndex,
                    prevEndChar);

                if (_isUnloaded ||
                    _selectionSessionId != sessionId ||
                    PageInfo?.Index != pageIndex ||
                    EffectiveDocumentId != docId)
                {
                    break;
                }

                if (updated is { HasContent: true })
                {
                    if (!_isTouchSelecting && updated.AnchorCharIndex >= 0)
                    {
                        _selectionAnchorCharIndex = updated.AnchorCharIndex;
                    }

                    _lastDragEndCharIndex = updated.ActiveCharIndex >= 0
                        ? updated.ActiveCharIndex
                        : updated.EndCharIndex;
                    _observedDocument?.SetSelection(updated);
                }

                if (_hasPendingDragPoint && _selectionSessionId == sessionId)
                {
                    currentDip = _pendingDragDipPoint;
                    _hasPendingDragPoint = false;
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
            _isDragSelectionInFlight = false;
            _hasPendingDragPoint = false;
        }
    }

}
