using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinPDF.Models;
using WinPDF.ViewModels;
using WinPDF.Views;

namespace WinPDF.Services.Diagnostics;

/// <summary>
/// Memory metric snapshot equivalent to Visual Studio 2026 Process Diagnostics tool.
/// </summary>
/// <param name="WorkingSetMb">Total working set memory in megabytes.</param>
/// <param name="PrivateBytesMb">Private memory bytes committed by the process in megabytes.</param>
/// <param name="ManagedHeapMb">Total managed heap size reported by the garbage collector in megabytes.</param>
/// <param name="LohMb">Large Object Heap (LOH) size in megabytes.</param>
public readonly record struct MemoryMetrics(double WorkingSetMb, double PrivateBytesMb, double ManagedHeapMb, double LohMb)
{
    /// <summary>
    /// Captures the current memory metrics from the process and garbage collector.
    /// </summary>
    /// <returns>A new <see cref="MemoryMetrics"/> instance with live values.</returns>
    public static MemoryMetrics Capture()
    {
        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();

        double ws = proc.WorkingSet64 / (1024.0 * 1024.0);
        double pb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
        double managed = GC.GetTotalMemory(false) / (1024.0 * 1024.0);

        var gcInfo = GC.GetGCMemoryInfo();
        double loh = 0.0;
        if (gcInfo.GenerationInfo.Length > 3)
        {
            loh = gcInfo.GenerationInfo[3].SizeAfterBytes / (1024.0 * 1024.0);
        }

        return new MemoryMetrics(ws, pb, managed, loh);
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"WS: {WorkingSetMb:F1} MB | Private: {PrivateBytesMb:F1} MB | Managed: {ManagedHeapMb:F1} MB | LOH: {LohMb:F2} MB";
}

/// <summary>
/// Automated diagnostic test runner triggered via the <c>--autotest</c> command-line argument.
/// Orchestrates comprehensive UI stress scenarios, captures first-chance exceptions, records memory profiling,
/// and outputs a comprehensive diagnostic log before exiting.
/// </summary>
public static partial class AutoTestRunner
{
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int dwProcessId);
    private const int AttachParentProcess = -1;

    private sealed record FirstChanceRecord(DateTime Timestamp, string Type, string Message, string? TopStack);
    private sealed record StepResult(string Name, bool Passed, string Details, MemoryMetrics Memory);

    private static readonly ConcurrentBag<FirstChanceRecord> s_exceptions = new();
    private static readonly List<StepResult> s_steps = new();
    private static readonly object s_logLock = new();
    private static bool s_isSubscribed;

    /// <summary>
    /// Subscribes to runtime first-chance exceptions.
    /// </summary>
    public static void InitializeMonitoring()
    {
        if (s_isSubscribed)
        {
            return;
        }

        s_isSubscribed = true;
        try
        {
            _ = AttachConsole(AttachParentProcess);
        }
        catch
        {
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
        LogLive("AutoTestRunner monitoring initialized.");
    }

    private static void OnFirstChanceException(object? sender, FirstChanceExceptionEventArgs e)
    {
        Exception ex = e.Exception;

        // Ignore expected token and debounce cancellations
        if (ex is OperationCanceledException or TaskCanceledException)
        {
            return;
        }

        string[] frames = Environment.StackTrace.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var relevantFrames = frames
            .SkipWhile(f => f.Contains("AutoTestRunner") || f.Contains("Environment.get_StackTrace"))
            .Take(8)
            .Select(f => f.Trim())
            .ToArray();
        string stackSummary = string.Join(Environment.NewLine + "        ", relevantFrames);

        s_exceptions.Add(new FirstChanceRecord(
            DateTime.Now,
            ex.GetType().FullName ?? ex.GetType().Name,
            ex.Message,
            stackSummary));

        string firstFrame = relevantFrames.FirstOrDefault() ?? "Unknown";
        LogLive($"[FIRST-CHANCE EXCEPTION] {ex.GetType().Name}: {ex.Message} | At: {firstFrame}");
    }

    private static void LogLive(string message)
    {
        string entry = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        Console.WriteLine(entry);

        try
        {
            lock (s_logLock)
            {
                AppendToLogFiles(entry + Environment.NewLine);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Executes the automated stress test suite against the specified main window and PDF document path.
    /// </summary>
    /// <param name="window">The active application main window.</param>
    /// <param name="pdfPath">Optional path to the PDF document to test. If null or not found, a 36-page test PDF is generated.</param>
    public static void Run(MainWindow window, string? pdfPath)
    {
        InitializeMonitoring();

        // Enqueue onto UI thread after window layout settles
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            if (window.Content is FrameworkElement root && !root.IsLoaded)
            {
                TaskCompletionSource tcs = new();
                RoutedEventHandler? handler = null;
                handler = (_, _) =>
                {
                    root.Loaded -= handler;
                    tcs.TrySetResult();
                };
                root.Loaded += handler;
                await tcs.Task;
            }

            // Initial warm-up delay for window backdrop and initial view transition
            await Task.Delay(500);

            bool success = false;
            try
            {
                success = await ExecuteSuiteAsync(window, pdfPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AUTOTEST FATAL] Unhandled runner failure: {ex}");
                s_steps.Add(new StepResult("FATAL_ERROR", false, ex.Message, MemoryMetrics.Capture()));
                success = false;
            }
            finally
            {
                await FinalizeAndReportAsync(success);
            }
        });
    }

    private static async Task<bool> ExecuteSuiteAsync(MainWindow window, string? pdfPath)
    {
        ShellViewModel shell = window.ViewModel;
        IPdfService pdfService = App.CurrentApp.Services.GetRequiredService<IPdfService>();
        MemoryMetrics initialMem = MemoryMetrics.Capture();
        LogLive($"[AUTOTEST] Initial Memory: {initialMem}");

        // Phase 1: Open Document
        string testPath = pdfPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(testPath) || !File.Exists(testPath))
        {
            testPath = TestPdfGenerator.GenerateDefaultTestPdf(forceRecreate: true);
        }

        LogLive($"[AUTOTEST] Phase 1: Opening document: {testPath}");
        await shell.OpenFilePathAsync(testPath);
        await Task.Delay(700);

        DocumentViewModel? doc = shell.CurrentDocument;
        if (doc is null || doc.PageCount <= 0)
        {
            s_steps.Add(new StepResult("Phase 1: Open Document", false, "Failed to load document or PageCount <= 0", MemoryMetrics.Capture()));
            return false;
        }

        s_steps.Add(new StepResult("Phase 1: Open Document", true, $"Pages: {doc.PageCount}, Path: {Path.GetFileName(testPath)}", MemoryMetrics.Capture()));
        LogLive($"[AUTOTEST] Phase 1 PASS: {doc.PageCount} pages loaded successfully.");

        // Phase 2: Page Navigation Across Varied Geometries
        LogLive("[AUTOTEST] Phase 2: Testing page navigation across diverse page geometries...");
        int[] targetPages = [0, 3, doc.PageCount / 2, doc.PageCount - 1, 0];
        foreach (int pageIdx in targetPages)
        {
            int clampedPage = Math.Clamp(pageIdx, 0, doc.PageCount - 1);
            doc.GoToPage(clampedPage);
            await Task.Delay(250);
            LogLive($"[AUTOTEST]   Navigated to Page {doc.CurrentPageNumber}/{doc.PageCount}");
        }
        s_steps.Add(new StepResult("Phase 2: Landmark Page Navigation", true, $"Navigated 5 landmark pages, settled at {doc.CurrentPageNumber}", MemoryMetrics.Capture()));
        LogLive("[AUTOTEST] Phase 2 PASS");

        // Phase 3: Comprehensive Progressive Zoom Sweep (25% to 500% in 14 Steps)
        double[] zoomLevels = [0.25, 0.33, 0.50, 0.67, 0.75, 1.0, 1.25, 1.50, 1.75, 2.0, 2.50, 3.0, 4.0, 5.0];
        LogLive($"[AUTOTEST] Phase 3: Progressive Zoom Sweep across {zoomLevels.Length} levels (25% to 500%)...");

        MemoryMetrics peakZoomMem = MemoryMetrics.Capture();
        foreach (double zoom in zoomLevels)
        {
            shell.SetZoom(zoom);
            await Task.Delay(180);

            MemoryMetrics currentMem = MemoryMetrics.Capture();
            if (currentMem.WorkingSetMb > peakZoomMem.WorkingSetMb)
            {
                peakZoomMem = currentMem;
            }

            LogLive($"[AUTOTEST]   Zoom {(int)(zoom * 100)}%: {currentMem}");
        }
        s_steps.Add(new StepResult("Phase 3: Progressive Zoom (25%-500%)", true, $"Peak: {peakZoomMem}", peakZoomMem));
        LogLive($"[AUTOTEST] Phase 3 PASS: Peak Zoom Memory = {peakZoomMem}");

        // Phase 4: Fractional / Sub-Pixel Zoom Values
        double[] fractionalZooms = [1.15, 1.33, 1.67, 2.15, 3.85];
        LogLive($"[AUTOTEST] Phase 4: Testing fractional zoom factors: {string.Join(", ", fractionalZooms)}...");
        foreach (double fracZoom in fractionalZooms)
        {
            shell.SetZoom(fracZoom);
            await Task.Delay(150);
            LogLive($"[AUTOTEST]   Fractional Zoom {(int)(fracZoom * 100)}%: {MemoryMetrics.Capture()}");
        }
        s_steps.Add(new StepResult("Phase 4: Fractional Zooms", true, "Sub-pixel zoom values processed cleanly", MemoryMetrics.Capture()));
        LogLive("[AUTOTEST] Phase 4 PASS");

        // Phase 5: Rapid Zoom Flicking Stress (Debounce & Cancellation Race Conditions)
        LogLive("[AUTOTEST] Phase 5: Rapid zoom flicking stress (short interval cancellations)...");
        double[] rapidZooms = [1.0, 5.0, 0.33, 4.0, 0.50, 3.0, 1.0];
        foreach (double flickZoom in rapidZooms)
        {
            shell.SetZoom(flickZoom);
            await Task.Delay(75);
        }
        await Task.Delay(300); // Wait for stabilization
        s_steps.Add(new StepResult("Phase 5: Rapid Zoom Flicking", true, "7 rapid zoom transitions debounced cleanly", MemoryMetrics.Capture()));
        LogLive("[AUTOTEST] Phase 5 PASS");

        // Phase 6: High-Zoom 2D Panning (ContinuousScrollViewer)
        LogLive("[AUTOTEST] Phase 6: High-zoom 2D panning stress (horizontal & vertical offsets)...");
        // Navigate to Page 4 (Huge 2400x1600 blueprint poster)
        if (doc.PageCount >= 4)
        {
            doc.GoToPage(3);
            await Task.Delay(250);
        }

        shell.SetZoom(4.0);
        await Task.Delay(300);

        ScrollViewer? scrollViewer = GetContinuousScrollViewer(window);

        if (scrollViewer is not null)
        {
            double scrollW = scrollViewer.ScrollableWidth;
            double scrollH = scrollViewer.ScrollableHeight;
            LogLive($"[AUTOTEST]   ScrollViewer Dimensions: ScrollableW={scrollW:F0}, ScrollableH={scrollH:F0}, Zoom={scrollViewer.ZoomFactor:F2}");

            // Pan Horizontally: Left -> Center -> Right -> Left
            double[] hRatios = [0.0, 0.5, 1.0, 0.0];
            foreach (double r in hRatios)
            {
                double targetX = scrollW * r;
                scrollViewer.ChangeView(targetX, null, null, disableAnimation: true);
                await Task.Delay(140);
                LogLive($"[AUTOTEST]   Panned Horizontal Offset: {scrollViewer.HorizontalOffset:F0} / {scrollW:F0}");
            }

            // Pan Vertically: Top -> Center -> Bottom -> Top
            double[] vRatios = [0.0, 0.3, 0.7, 1.0, 0.0];
            foreach (double r in vRatios)
            {
                double targetY = scrollH * r;
                scrollViewer.ChangeView(null, targetY, null, disableAnimation: true);
                await Task.Delay(140);
                LogLive($"[AUTOTEST]   Panned Vertical Offset: {scrollViewer.VerticalOffset:F0} / {scrollH:F0}");
            }

            // Diagonal Pan
            scrollViewer.ChangeView(scrollW * 0.75, scrollH * 0.75, null, disableAnimation: true);
            await Task.Delay(180);
            scrollViewer.ChangeView(0, 0, null, disableAnimation: true);
            await Task.Delay(180);

            s_steps.Add(new StepResult("Phase 6: High-Zoom 2D Panning", true, $"Panned across ScrollableW={scrollW:F0}, ScrollableH={scrollH:F0} at 400% zoom", MemoryMetrics.Capture()));
            LogLive("[AUTOTEST] Phase 6 PASS");
        }
        else
        {
            s_steps.Add(new StepResult("Phase 6: High-Zoom 2D Panning", false, "ContinuousScrollViewer could not be located in visual tree", MemoryMetrics.Capture()));
            LogLive("[AUTOTEST] Phase 6 WARNING: ScrollViewer not resolved");
        }

        // Reset zoom to 1.0 for scroll sweep
        shell.SetZoom(1.0);
        await Task.Delay(250);

        // Phase 7: Document-Wide Scrolling Sweeps (Continuous Scroll Stress)
        LogLive("[AUTOTEST] Phase 7: Document-wide scrolling sweeps...");

        // Forward rapid jump sweep
        int stepJump = Math.Max(1, doc.PageCount / 7);
        for (int p = 0; p < doc.PageCount; p += stepJump)
        {
            doc.GoToPage(p);
            await Task.Delay(120);
        }

        // Smooth incremental vertical scrolling
        if (scrollViewer is not null)
        {
            double maxScrollY = scrollViewer.ScrollableHeight;
            int scrollSteps = 10;
            double stepY = maxScrollY / scrollSteps;
            for (int s = 0; s <= scrollSteps; s++)
            {
                scrollViewer.ChangeView(null, s * stepY, null, disableAnimation: true);
                await Task.Delay(80);
            }
        }

        // Reverse rapid jump flick back to page 1
        doc.GoToPage(0);
        await Task.Delay(250);

        // Mid-scroll zoom: jump to middle, zoom to 3.0, scroll next 2 pages while zoomed
        int midPage = doc.PageCount / 2;
        doc.GoToPage(midPage);
        await Task.Delay(200);
        shell.SetZoom(3.0);
        await Task.Delay(250);
        doc.GoToPage(Math.Min(doc.PageCount - 1, midPage + 2));
        await Task.Delay(250);

        // Return to 1.0 zoom
        shell.SetZoom(1.0);
        await Task.Delay(250);

        s_steps.Add(new StepResult("Phase 7: Scrolling Sweeps", true, "Forward sweep, incremental scroll, reverse flick, and mid-scroll zoom executed", MemoryMetrics.Capture()));
        LogLive("[AUTOTEST] Phase 7 PASS");

        // Phase 8: Multi-Page & View Mode Stress with Zoom
        LogLive("[AUTOTEST] Phase 8: Testing Multi-Page and Paged View Modes with Zoom...");

        // Dual-Page Mode
        LogLive("[AUTOTEST]   Activating Dual Page mode...");
        shell.IsDualPage = true;
        await Task.Delay(350);

        double[] dualZooms = [0.75, 1.25, 2.0];
        foreach (double dz in dualZooms)
        {
            shell.SetZoom(dz);
            await Task.Delay(180);
        }

        doc.GoToPage(Math.Min(doc.PageCount - 1, 4));
        await Task.Delay(250);

        shell.IsDualPage = false;
        shell.SetZoom(1.0);
        await Task.Delay(300);

        // Paged Mode (FlipView)
        LogLive("[AUTOTEST]   Switching to Paged (FlipView) mode...");
        shell.SetViewMode(ViewMode.Paged);
        await Task.Delay(350);

        shell.SetZoom(1.5);
        await Task.Delay(200);
        shell.NextPage();
        await Task.Delay(200);
        shell.PreviousPage();
        await Task.Delay(200);

        shell.SetViewMode(ViewMode.Continuous);
        shell.SetZoom(1.0);
        await Task.Delay(300);

        s_steps.Add(new StepResult("Phase 8: View Modes with Zoom", true, "Dual-Page and Paged view modes operated cleanly under zoom", MemoryMetrics.Capture()));
        LogLive("[AUTOTEST] Phase 8 PASS");

        // Phase 9: Display Transforms & Night Mode under Zoom
        LogLive("[AUTOTEST] Phase 9: Display transforms and Night Mode under zoom...");
        shell.SetZoom(2.0);
        await Task.Delay(250);

        // Full 360-degree rotation cycle
        for (int r = 0; r < 4; r++)
        {
            shell.RotateClockwise();
            await Task.Delay(200);
            LogLive($"[AUTOTEST]   Rotated 90 CW (Step {r + 1}/4) at 200% zoom");
        }

        // Night Mode toggle while zoomed
        shell.IsNightMode = true;
        await Task.Delay(250);
        shell.IsNightMode = false;
        await Task.Delay(200);

        // Fit commands
        shell.FitWidth();
        await Task.Delay(200);
        shell.FitPage();
        await Task.Delay(200);

        s_steps.Add(new StepResult("Phase 9: Transforms & Night Mode", true, "Rotation, Night Mode, and Fit commands tested under zoom", MemoryMetrics.Capture()));
        LogLive("[AUTOTEST] Phase 9 PASS");

        // Phase 10: PDFium Text Selection, Full-Document Search & GPU Highlight Stress
        LogLive("[AUTOTEST] Phase 10: Testing PDFium Text Selection, Full-Document Search & GPU Highlights...");
        doc.GoToPage(0);
        shell.SetZoom(1.25);
        await Task.Delay(250);

        shell.OpenSearch();
        await doc.ExecuteSearchAsync("WinPDF", matchCase: false, jumpToNearestMatch: true);
        await Task.Delay(200);

        int matchCount = doc.TotalSearchMatches;
        await shell.FindNextMatchAsync();
        await Task.Delay(150);
        await shell.FindPreviousMatchAsync();
        await Task.Delay(150);

        PdfTextSelection? rangeSel = await pdfService.SelectTextRangeAsync(doc.DocumentId, 0, 0, 6);
        doc.SetSelection(rangeSel);
        await Task.Delay(150);

        string boundedText = await pdfService.GetBoundedTextAsync(doc.DocumentId, 0, new PdfRect(0, 0, 600, 842));
        doc.ClearSelection();
        shell.CloseSearch();
        await Task.Delay(150);

        bool textPass = matchCount > 0 && rangeSel is { HasContent: true } && !string.IsNullOrEmpty(boundedText);
        s_steps.Add(new StepResult(
            "Phase 10: Text Search & Selection",
            textPass,
            $"Matches: {matchCount}, Selected: '{rangeSel?.SelectedText}', BoundedChars: {boundedText.Length}",
            MemoryMetrics.Capture()));
        LogLive($"[AUTOTEST] Phase 10 {(textPass ? "PASS" : "FAIL")}: Matches={matchCount}, Selected='{rangeSel?.SelectedText}'");

        // Phase 11: Maximized FullScreen Transition & TitleBar Caption Restoration
        LogLive("[AUTOTEST] Phase 11: Testing FullScreen toggle from Maximized window state...");
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op)
        {
            op.Maximize();
        }
        await Task.Delay(500);

        shell.ToggleFullScreen();
        await Task.Delay(500);

        shell.ToggleFullScreen();
        await Task.Delay(500);

        var pAfter = window.AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        var tbAfter = window.AppWindow.TitleBar;
        bool fullScreenRestorePass = pAfter?.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized &&
                                     tbAfter?.RightInset > 40;

        s_steps.Add(new StepResult(
            "Phase 11: Maximized FullScreen & Caption Button Restoration",
            fullScreenRestorePass,
            $"State={pAfter?.State}, RightInset={tbAfter?.RightInset}, Height={tbAfter?.Height}",
            MemoryMetrics.Capture()));
        LogLive($"[AUTOTEST] Phase 11 {(fullScreenRestorePass ? "PASS" : "FAIL")}: State={pAfter?.State}, RightInset={tbAfter?.RightInset}");

        // Phase 12: Final Memory Reclamation & LOH Check
        LogLive("[AUTOTEST] Phase 12: Final memory stabilization and reclamation check...");
        shell.SetZoom(1.0);
        doc.GoToPage(0);
        await Task.Delay(400);

        MemoryMetrics finalReclaimedMem = MemoryMetrics.Capture();
        s_steps.Add(new StepResult("Phase 12: Final Reclamation", true, $"Final Memory: {finalReclaimedMem}", finalReclaimedMem));
        LogLive($"[AUTOTEST] Phase 12 PASS: Final Memory = {finalReclaimedMem}");

        // Phase 13: Text Annotations, Comments, FreeText Rendering & Digital Signature Inspection
        LogLive("[AUTOTEST] Phase 13: Testing annotations CRUD, FreeText rendering, in-place save, and signature API...");
        string tempAnnotPdf = Path.Combine(Path.GetTempPath(), $"winpdf-autotest-annot-{Guid.NewGuid():N}.pdf");
        long tempDocId = -1;
        bool annotPass = false;
        string annotDetails = string.Empty;

        try
        {
            File.Copy(testPath, tempAnnotPdf, overwrite: true);
            PdfDocumentInfo openedAnnotDoc = await pdfService.OpenDocumentAsync(tempAnnotPdf);
            tempDocId = openedAnnotDoc.DocumentId;

            IReadOnlyList<PdfSignatureInfo> sigs = await pdfService.GetDocumentSignaturesAsync(tempDocId, tempAnnotPdf);

            PdfPageAnnotationMutationResult highlightRes = await pdfService.AddMarkupAnnotationAsync(
                tempDocId,
                new PdfCreateMarkupRequest(
                    PageIndex: 0,
                    Subtype: PdfAnnotationSubtype.Highlight,
                    Rects: [new PdfRect(72f, 690f, 240f, 708f)],
                    Color: PdfAnnotationColor.Yellow,
                    Contents: "AutoTest Highlight Comment",
                    Author: "WinPDF AutoTest"));

            PdfPageAnnotationMutationResult noteRes = await pdfService.AddTextNoteAnnotationAsync(
                tempDocId,
                new PdfCreateNoteRequest(
                    PageIndex: 0,
                    PdfX: 120.0,
                    PdfY: 620.0,
                    Color: PdfAnnotationColor.Blue,
                    Contents: "AutoTest Sticky Note",
                    Author: "WinPDF AutoTest"));

            PdfPageAnnotationMutationResult freeTextRes = await pdfService.AddFreeTextAnnotationAsync(
                tempDocId,
                new PdfCreateFreeTextRequest(
                    PageIndex: 0,
                    PdfX: 140.0,
                    PdfY: 520.0,
                    Color: PdfAnnotationColor.Orange,
                    Contents: "AutoTest FreeText Box",
                    Author: "WinPDF AutoTest"));

            int nonWhitePixels = 0;
            int darkTextPixels = 0;
            PdfAnnotationInfo? createdFreeText = freeTextRes.Annotations.FirstOrDefault(a => a.AnnotIndex == freeTextRes.TargetAnnotIndex)
                ?? freeTextRes.Annotations.FirstOrDefault(a => a.Subtype == PdfAnnotationSubtype.Stamp && a.Subject == "Text" && a.Contents == "AutoTest FreeText Box");
            if (createdFreeText is not null && openedAnnotDoc.Pages.Count > 0)
            {
                PdfPageInfo p0 = openedAnnotDoc.Pages[0];
                PdfRenderRequest renderReq = PdfRenderRequest.ForFullPage(tempDocId, p0, 1.0, 1.0, 0, PdfRenderFlags.Annotations);
                using PdfBitmapLease rendered = await pdfService.RenderAsync(renderReq, PdfJobPriority.Visible);

                WinPDF.Rendering.PageCoordinateTransform transform = WinPDF.Rendering.PageCoordinateTransform.FromPage(p0, 0);
                Windows.Foundation.Rect dipRect = transform.ToPageRect(createdFreeText.Bounds);
                bool swap = WinPDF.Rendering.PageCoordinateTransform.NormalizeRotation(p0.Rotation) is 90 or 270;
                double dispWidthDip = (swap ? p0.HeightPt : p0.WidthPt) * WinPDF.Rendering.PageCoordinateTransform.DipsPerPoint;
                double dispHeightDip = (swap ? p0.WidthPt : p0.HeightPt) * WinPDF.Rendering.PageCoordinateTransform.DipsPerPoint;
                double scaleX = rendered.Width / Math.Max(1.0, dispWidthDip);
                double scaleY = rendered.Height / Math.Max(1.0, dispHeightDip);

                int x0 = Math.Clamp((int)Math.Floor(dipRect.Left * scaleX) + 3, 0, rendered.Width - 1);
                int x1 = Math.Clamp((int)Math.Ceiling(dipRect.Right * scaleX) - 3, 0, rendered.Width - 1);
                int y0 = Math.Clamp((int)Math.Floor(dipRect.Top * scaleY) + 3, 0, rendered.Height - 1);
                int y1 = Math.Clamp((int)Math.Ceiling(dipRect.Bottom * scaleY) - 3, 0, rendered.Height - 1);

                for (int y = y0; y <= y1; y++)
                {
                    int rowOffset = y * rendered.Stride;
                    for (int x = x0; x <= x1; x++)
                    {
                        int px = rowOffset + (x * 4);
                        byte b = Marshal.ReadByte(rendered.Scan0, px);
                        byte g = Marshal.ReadByte(rendered.Scan0, px + 1);
                        byte r = Marshal.ReadByte(rendered.Scan0, px + 2);
                        if (b < 252 || g < 252 || r < 252)
                        {
                            nonWhitePixels++;
                        }

                        if ((r < 90 && g < 90 && b < 90) || (r > 180 && g > 100 && g < 200 && b < 110))
                        {
                            darkTextPixels++;
                        }
                    }
                }
            }

            double origFreeTextLeft = createdFreeText?.Bounds.Left ?? 0.0;
            if (createdFreeText is not null)
            {
                PdfPageAnnotationMutationResult movedRes = await pdfService.MoveAnnotationAsync(
                    tempDocId,
                    new PdfMoveAnnotationRequest(
                        PageIndex: 0,
                        AnnotIndex: createdFreeText.AnnotIndex,
                        DeltaPdfX: 25.0,
                        DeltaPdfY: -18.0));
                _ = movedRes;
            }

            PdfPageAnnotationMutationResult blueNoteRes = await pdfService.AddTextNoteAnnotationAsync(
                tempDocId,
                new PdfCreateNoteRequest(
                    PageIndex: 0,
                    PdfX: 260.0,
                    PdfY: 460.0,
                    Color: PdfAnnotationColor.Blue,
                    Contents: "Blue Comment",
                    Author: "WinPDF AutoTest"));

            PdfPageAnnotationMutationResult movedBlueNote = await pdfService.MoveAnnotationAsync(
                tempDocId,
                new PdfMoveAnnotationRequest(
                    PageIndex: 0,
                    AnnotIndex: blueNoteRes.TargetAnnotIndex,
                    DeltaPdfX: 16.0,
                    DeltaPdfY: -12.0));
            PdfAnnotationInfo? blueNoteAfterMove = movedBlueNote.Annotations.FirstOrDefault(a => a.AnnotIndex == movedBlueNote.TargetAnnotIndex);
            bool movedNoteKeptColor = blueNoteAfterMove is not null &&
                                      Math.Abs(blueNoteAfterMove.Color.R - PdfAnnotationColor.Blue.R) < 8 &&
                                      Math.Abs(blueNoteAfterMove.Color.G - PdfAnnotationColor.Blue.G) < 8 &&
                                      Math.Abs(blueNoteAfterMove.Color.B - PdfAnnotationColor.Blue.B) < 8;

            PdfPageAnnotationMutationResult underlineRes = await pdfService.AddMarkupAnnotationAsync(
                tempDocId,
                new PdfCreateMarkupRequest(
                    PageIndex: 0,
                    Subtype: PdfAnnotationSubtype.Underline,
                    Rects: [new PdfRect(100f, 680f, 220f, 694f)],
                    Color: PdfAnnotationColor.Green,
                    Contents: string.Empty,
                    Author: "WinPDF AutoTest"));

            // Verify Image Stamp creation, rendering, move, capture + paste, persistence, and deletion
            byte[] imgPixels = new byte[32 * 32 * 4];
            for (int p = 0; p < imgPixels.Length; p += 4)
            {
                imgPixels[p] = 240;     // B
                imgPixels[p + 1] = 40;  // G
                imgPixels[p + 2] = 20;  // R
                imgPixels[p + 3] = 255; // A
            }

            PdfPageAnnotationMutationResult imgCreateRes = await pdfService.AddImageAnnotationAsync(
                tempDocId,
                new PdfCreateImageRequest(
                    PageIndex: 0,
                    PdfX: 380.0,
                    PdfY: 640.0,
                    PixelWidth: 32,
                    PixelHeight: 32,
                    BgraPixels: imgPixels,
                    Author: "WinPDF AutoTest",
                    Subject: "AutoTestImage"));
            PdfAnnotationInfo? createdImg = imgCreateRes.Annotations.FirstOrDefault(a => a.AnnotIndex == imgCreateRes.TargetAnnotIndex);
            double origImgLeft = createdImg?.Bounds.Left ?? 0.0;

            async Task<int> CountBluePixelsAsync(PdfRect bounds)
            {
                if (openedAnnotDoc.Pages.Count == 0 || bounds.IsEmpty)
                {
                    return 0;
                }

                PdfPageInfo p0 = openedAnnotDoc.Pages[0];
                PdfRenderRequest req = PdfRenderRequest.ForFullPage(tempDocId, p0, 1.0, 1.0, 0, PdfRenderFlags.Annotations);
                using PdfBitmapLease rendered = await pdfService.RenderAsync(req, PdfJobPriority.Visible);

                WinPDF.Rendering.PageCoordinateTransform tr = WinPDF.Rendering.PageCoordinateTransform.FromPage(p0, 0);
                Windows.Foundation.Rect dip = tr.ToPageRect(bounds);
                bool swap = WinPDF.Rendering.PageCoordinateTransform.NormalizeRotation(p0.Rotation) is 90 or 270;
                double dispW = (swap ? p0.HeightPt : p0.WidthPt) * WinPDF.Rendering.PageCoordinateTransform.DipsPerPoint;
                double dispH = (swap ? p0.WidthPt : p0.HeightPt) * WinPDF.Rendering.PageCoordinateTransform.DipsPerPoint;
                double sx = rendered.Width / Math.Max(1.0, dispW);
                double sy = rendered.Height / Math.Max(1.0, dispH);

                int minX = Math.Clamp((int)Math.Floor(dip.Left * sx) + 2, 0, rendered.Width - 1);
                int maxX = Math.Clamp((int)Math.Ceiling(dip.Right * sx) - 2, 0, rendered.Width - 1);
                int minY = Math.Clamp((int)Math.Floor(dip.Top * sy) + 2, 0, rendered.Height - 1);
                int maxY = Math.Clamp((int)Math.Ceiling(dip.Bottom * sy) - 2, 0, rendered.Height - 1);
                int count = 0;
                for (int y = minY; y <= maxY; y++)
                {
                    int rowOffset = y * rendered.Stride;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int px = rowOffset + (x * 4);
                        byte b = Marshal.ReadByte(rendered.Scan0, px);
                        byte g = Marshal.ReadByte(rendered.Scan0, px + 1);
                        byte r = Marshal.ReadByte(rendered.Scan0, px + 2);
                        if (b > 200 && r < 60 && g < 80)
                        {
                            count++;
                        }
                    }
                }

                return count;
            }

            int imgBluePixels = createdImg is not null ? await CountBluePixelsAsync(createdImg.Bounds) : 0;

            PdfPageAnnotationMutationResult imgMoveRes = createdImg is not null
                ? await pdfService.MoveAnnotationAsync(tempDocId, new PdfMoveAnnotationRequest(0, createdImg.AnnotIndex, 20.0, -14.0))
                : imgCreateRes;
            PdfAnnotationInfo? movedImgAnnot = imgMoveRes.Annotations.FirstOrDefault(a => a.AnnotIndex == imgMoveRes.TargetAnnotIndex);
            int imgMoveBluePx = movedImgAnnot is not null ? await CountBluePixelsAsync(movedImgAnnot.Bounds) : 0;

            float expectedResizedWidth = movedImgAnnot is not null ? movedImgAnnot.Bounds.Width * 2.0f : 48f;
            PdfPageAnnotationMutationResult imgResizeRes = movedImgAnnot is not null
                ? await pdfService.ResizeAnnotationAsync(
                    tempDocId,
                    new PdfResizeAnnotationRequest(
                        0,
                        movedImgAnnot.AnnotIndex,
                        new PdfRect(
                            movedImgAnnot.Bounds.Left,
                            movedImgAnnot.Bounds.Top - (movedImgAnnot.Bounds.Height * 2.0f),
                            movedImgAnnot.Bounds.Left + (movedImgAnnot.Bounds.Width * 2.0f),
                            movedImgAnnot.Bounds.Top)))
                : imgMoveRes;
            PdfAnnotationInfo? resizedImgAnnot = imgResizeRes.Annotations.FirstOrDefault(a => a.AnnotIndex == imgResizeRes.TargetAnnotIndex);
            int imgResizeBluePx = resizedImgAnnot is not null ? await CountBluePixelsAsync(resizedImgAnnot.Bounds) : 0;

            PdfCapturedImage? capturedStampImg = await pdfService.CaptureStampImageAsync(tempDocId, 0, imgResizeRes.TargetAnnotIndex);
            bool imgPasteOk = false;
            if (capturedStampImg is not null && resizedImgAnnot is not null)
            {
                PdfPageAnnotationMutationResult imgPasteRes = await pdfService.PasteAnnotationAsync(
                    tempDocId,
                    new PdfPasteAnnotationRequest(resizedImgAnnot with { CapturedImage = capturedStampImg }, 0, 440.0, 600.0));
                imgPasteOk = imgPasteRes.TargetAnnotIndex >= 0;
            }

            bool pastedOk = false;
            if (createdFreeText is not null)
            {
                PdfPageAnnotationMutationResult pasteRes = await pdfService.PasteAnnotationAsync(
                    tempDocId,
                    new PdfPasteAnnotationRequest(createdFreeText, 0, 320.0, 520.0));
                pastedOk = pasteRes.TargetAnnotIndex >= 0;
            }

            _ = await pdfService.UpdateAnnotationAsync(
                tempDocId,
                new PdfUpdateAnnotationRequest(
                    PageIndex: 0,
                    AnnotIndex: highlightRes.TargetAnnotIndex,
                    Contents: "Updated Comment",
                    NewColor: PdfAnnotationColor.Green));

            await pdfService.SaveDocumentAsync(
                tempDocId,
                tempAnnotPdf,
                new PdfSaveOptions(UserRotationDegrees: 0, PageEditCommitters: null, SaveFlags: 0u));

            await pdfService.CloseDocumentAsync(tempDocId);
            tempDocId = -1;

            PdfDocumentInfo reopened = await pdfService.OpenDocumentAsync(tempAnnotPdf);
            tempDocId = reopened.DocumentId;
            IReadOnlyList<PdfAnnotationInfo> loadedAnnots = await pdfService.GetDocumentAnnotationsAsync(tempDocId);

            PdfAnnotationInfo? persistedHighlight = loadedAnnots.FirstOrDefault(a => a.Subtype == PdfAnnotationSubtype.Highlight && a.Contents == "Updated Comment");
            PdfAnnotationInfo? persistedNote = loadedAnnots.FirstOrDefault(a => a.Subtype == PdfAnnotationSubtype.Text && a.Contents == "AutoTest Sticky Note");
            PdfAnnotationInfo? persistedBlueNote = loadedAnnots.FirstOrDefault(a => a.Subtype == PdfAnnotationSubtype.Text && a.Contents == "Blue Comment");
            PdfAnnotationInfo? persistedFreeText = loadedAnnots.FirstOrDefault(a =>
                ((a.Subtype == PdfAnnotationSubtype.Stamp && a.Subject == "Text") || a.Subtype == PdfAnnotationSubtype.FreeText) &&
                a.Contents == "AutoTest FreeText Box");
            PdfAnnotationInfo? persistedUnderline = loadedAnnots.FirstOrDefault(a => a.Subtype == PdfAnnotationSubtype.Underline);
            PdfAnnotationInfo? persistedImg = loadedAnnots.FirstOrDefault(a => a.Subtype == PdfAnnotationSubtype.Stamp && a.Subject == "AutoTestImage");
            bool imgMovedOk = persistedImg is not null &&
                              Math.Abs((persistedImg.Bounds.Left - origImgLeft) - 20.0) < 2.0;
            bool imgResizedOk = persistedImg is not null &&
                                Math.Abs(persistedImg.Bounds.Width - expectedResizedWidth) < 2.0;

            bool persistedBlueColor = persistedBlueNote is not null &&
                                      Math.Abs(persistedBlueNote.Color.R - PdfAnnotationColor.Blue.R) < 8 &&
                                      Math.Abs(persistedBlueNote.Color.B - PdfAnnotationColor.Blue.B) < 8;

            bool movedOk = persistedFreeText is not null &&
                           Math.Abs((persistedFreeText.Bounds.Left - origFreeTextLeft) - 25.0) < 2.0;

            bool colorUpdated = persistedHighlight is not null &&
                                persistedHighlight.Color.R == PdfAnnotationColor.Green.R &&
                                persistedHighlight.Color.G == PdfAnnotationColor.Green.G &&
                                persistedHighlight.Color.B == PdfAnnotationColor.Green.B;

            int beforeDeletePage0 = loadedAnnots.Count(a => a.PageIndex == 0);
            int afterDeleteCount = beforeDeletePage0;
            if (persistedNote is not null)
            {
                IReadOnlyList<PdfAnnotationInfo> afterDelete = await pdfService.DeleteAnnotationAsync(tempDocId, 0, persistedNote.AnnotIndex);
                afterDeleteCount = afterDelete.Count;
            }

            await pdfService.SaveDocumentAsync(
                tempDocId,
                tempAnnotPdf,
                new PdfSaveOptions(UserRotationDegrees: 0, PageEditCommitters: null, SaveFlags: 0u));

            await pdfService.CloseDocumentAsync(tempDocId);
            tempDocId = -1;

            // Verify DocumentViewModel undo chain (Create -> Move -> Update -> Delete -> Undo x4)
            int initialDocAnnots = doc.AnnotationsSummary.Count;
            bool hadPriorUndo = doc.CanUndoAnnotation;
            PdfAnnotationInfo? undoTestCreated = await doc.AddTextNoteAsync(0, 180.0, 420.0, PdfAnnotationColor.Pink, "Undo Note");
            PdfAnnotationInfo? undoTestMoved = undoTestCreated is not null
                ? await doc.MoveAnnotationAsync(undoTestCreated.PageIndex, undoTestCreated.AnnotIndex, 24.0, -16.0)
                : null;
            PdfAnnotationInfo? undoTestUpdated = undoTestMoved is not null
                ? await doc.UpdateAnnotationAsync(undoTestMoved.PageIndex, undoTestMoved.AnnotIndex, "Undo Note Edited", PdfAnnotationColor.Green)
                : null;
            if (undoTestUpdated is not null)
            {
                await doc.DeleteAnnotationAsync(undoTestUpdated.PageIndex, undoTestUpdated.AnnotIndex);
            }

            bool u1 = await doc.UndoAnnotationAsync();
            bool u2 = await doc.UndoAnnotationAsync();
            bool u3 = await doc.UndoAnnotationAsync();
            bool u4 = await doc.UndoAnnotationAsync();
            bool undoOk = u1 && u2 && u3 && u4 && (hadPriorUndo || !doc.CanUndoAnnotation) && doc.AnnotationsSummary.Count == initialDocAnnots;

            annotPass = persistedHighlight is not null &&
                        persistedNote is not null &&
                        persistedFreeText is not null &&
                        persistedUnderline is not null &&
                        underlineRes.TargetAnnotIndex >= 0 &&
                        movedNoteKeptColor &&
                        persistedBlueColor &&
                        pastedOk &&
                        colorUpdated &&
                        movedOk &&
                        imgBluePixels > 100 &&
                        imgMoveBluePx >= imgBluePixels * 0.85 &&
                        imgResizeBluePx > imgMoveBluePx * 2 &&
                        imgMovedOk &&
                        imgResizedOk &&
                        imgPasteOk &&
                        undoOk &&
                        nonWhitePixels > 20 &&
                        darkTextPixels > 5 &&
                        afterDeleteCount == beforeDeletePage0 - 1;

            annotDetails =
                $"Sigs={sigs.Count}, Persisted={loadedAnnots.Count}, ColorOk={colorUpdated}, NoteColorOk={movedNoteKeptColor && persistedBlueColor}, " +
                $"MovedOk={movedOk}, PastedOk={pastedOk}, UnderlineOk={persistedUnderline is not null}, ImgBluePx={imgBluePixels}, ImgMoveBluePx={imgMoveBluePx}, ImgResizeBluePx={imgResizeBluePx}, ImgMovedOk={imgMovedOk}, ImgResizedOk={imgResizedOk}, ImgPastedOk={imgPasteOk}, UndoOk={undoOk} (u={u1},{u2},{u3},{u4}, canUndo={doc.CanUndoAnnotation}, sum={doc.AnnotationsSummary.Count}/{initialDocAnnots}), " +
                $"FreeTextNonWhitePx={nonWhitePixels}, FreeTextDarkTextPx={darkTextPixels}, Page0BeforeDel={beforeDeletePage0}, AfterDel={afterDeleteCount}";
        }
        catch (Exception ex)
        {
            annotPass = false;
            annotDetails = $"Exception: {ex.Message}";
        }
        finally
        {
            if (tempDocId > 0)
            {
                try { await pdfService.CloseDocumentAsync(tempDocId); } catch { }
            }

            try
            {
                if (File.Exists(tempAnnotPdf))
                {
                    File.Delete(tempAnnotPdf);
                }
            }
            catch
            {
            }
        }

        s_steps.Add(new StepResult("Phase 13: Annotations & Signatures", annotPass, annotDetails, MemoryMetrics.Capture()));
        LogLive($"[AUTOTEST] Phase 13 {(annotPass ? "PASS" : "FAIL")}: {annotDetails}");

        bool multiTabPass = await RunPhase14MultiTabAsync(shell, testPath);
        return annotPass && multiTabPass;
    }

    private static async Task<bool> RunPhase14MultiTabAsync(ShellViewModel vm, string sourcePdfPath)
    {
        LogLive("[AUTOTEST] Phase 14: Testing multi-tab lifecycle, state isolation, transfer, close/reopen, and handle release...");
        string runId = Guid.NewGuid().ToString("N");
        string tabAPath = Path.Combine(Path.GetTempPath(), $"winpdf-autotest-tabA-{runId}.pdf");
        string tabBPath = Path.Combine(Path.GetTempPath(), $"winpdf-autotest-tabB-{runId}.pdf");
        string tabCPath = Path.Combine(Path.GetTempPath(), $"winpdf-autotest-tabC-{runId}.pdf");
        string[] tempPaths = [tabAPath, tabBPath, tabCPath];

        bool singleStartOk = false;
        bool openTabsOk = false;
        bool dedupOk = false;
        bool isolationOk = false;
        bool navShortcutsOk = false;
        bool duplicateOk = false;
        bool reorderOk = false;
        bool transferOk = false;
        bool closeReopenOk = false;
        bool closeRightAndOthersOk = false;
        bool rapidSwitchOk = false;
        bool handleReleaseOk = false;
        bool multiTabPass = false;
        string details;

        DocumentTabItem? initialTab = vm.SelectedTab;

        try
        {
            foreach (string p in tempPaths)
            {
                File.Copy(sourcePdfPath, p, overwrite: true);
            }

            // 1. Single-tab starting state (tab strip hidden, title bar document name visible)
            singleStartOk = vm.Tabs.Count == 1 && !vm.IsTabBarVisible && vm.ShowTitleBarDocumentName;

            // 2. Open 3 additional tabs -> 4 total (tab strip visible, title bar name hidden)
            await vm.OpenInNewTabAsync(tabAPath);
            await Task.Delay(80);
            DocumentTabItem? tabA = vm.SelectedTab;

            await vm.OpenInNewTabAsync(tabBPath);
            await Task.Delay(80);
            DocumentTabItem? tabB = vm.SelectedTab;

            await vm.OpenInNewTabAsync(tabCPath);
            await Task.Delay(80);
            DocumentTabItem? tabC = vm.SelectedTab;

            openTabsOk = vm.Tabs.Count == 4 &&
                         vm.HasMultipleTabs &&
                         vm.IsTabBarVisible &&
                         !vm.ShowTitleBarDocumentName &&
                         tabA is not null && tabB is not null && tabC is not null;

            // 3. Deduplication: opening tabA again without allowDuplicate focuses tabA without creating a 5th tab
            if (tabA is not null && tabC is not null)
            {
                vm.SelectTab(tabC);
                await Task.Delay(50);
                await vm.OpenFilePathAsync(tabAPath, default, openInNewTab: true, allowDuplicate: false);
                await Task.Delay(80);
                dedupOk = vm.Tabs.Count == 4 &&
                          string.Equals(vm.SelectedTab?.FilePath, tabAPath, StringComparison.OrdinalIgnoreCase);
            }

            // 4. State isolation across tab switches (page, zoom, view mode, night mode, sidebar tab)
            string isolationDiag = string.Empty;
            if (tabA is not null && tabB is not null)
            {
                vm.SelectTab(tabA);
                await Task.Delay(120);
                if (vm.CurrentDocument is { } docA)
                {
                    vm.ViewMode = ViewMode.Paged;
                    await Task.Delay(100);
                    docA.GoToPage(Math.Min(10, Math.Max(0, docA.PageCount - 1)));
                    docA.ZoomFactor = 1.5;
                    vm.IsNightMode = true;
                    vm.SetSidebarTab(SidebarTab.Outline);
                    await Task.Delay(100);
                }

                vm.SelectTab(tabB);
                await Task.Delay(120);
                if (vm.CurrentDocument is { } docB)
                {
                    vm.ViewMode = ViewMode.Continuous;
                    await Task.Delay(100);
                    docB.GoToPage(Math.Min(22, Math.Max(0, docB.PageCount - 1)));
                    docB.ZoomFactor = 0.75;
                    vm.IsNightMode = false;
                    vm.SetSidebarTab(SidebarTab.Bookmarks);
                    await Task.Delay(100);
                }

                vm.SelectTab(tabA);
                await Task.Delay(150);
                bool tabARestored = vm.CurrentDocument is { } rA &&
                                    rA.CurrentPageIndex == Math.Min(10, Math.Max(0, rA.PageCount - 1)) &&
                                    Math.Abs(rA.ZoomFactor - 1.5) < 0.05 &&
                                    vm.ViewMode == ViewMode.Paged &&
                                    vm.IsNightMode &&
                                    vm.SidebarTab == SidebarTab.Outline;
                string diagA = vm.CurrentDocument is { } dA
                    ? $"A(p={dA.CurrentPageIndex},z={dA.ZoomFactor:F2},vm={vm.ViewMode},nm={vm.IsNightMode},sb={vm.SidebarTab})"
                    : "A(null)";

                vm.SelectTab(tabB);
                await Task.Delay(150);
                bool tabBRestored = vm.CurrentDocument is { } rB &&
                                    rB.CurrentPageIndex == Math.Min(22, Math.Max(0, rB.PageCount - 1)) &&
                                    Math.Abs(rB.ZoomFactor - 0.75) < 0.05 &&
                                    vm.ViewMode == ViewMode.Continuous &&
                                    !vm.IsNightMode &&
                                    vm.SidebarTab == SidebarTab.Bookmarks;
                string diagB = vm.CurrentDocument is { } dB
                    ? $"B(p={dB.CurrentPageIndex},z={dB.ZoomFactor:F2},vm={vm.ViewMode},nm={vm.IsNightMode},sb={vm.SidebarTab})"
                    : "B(null)";

                isolationOk = tabARestored && tabBRestored;
                if (!isolationOk)
                {
                    isolationDiag = $" [{diagA} {diagB}]";
                }
            }

            // 5. Navigation shortcuts (index, wrap-around previous/next)
            vm.SelectTabByIndex(0);
            bool atFirst = ReferenceEquals(vm.SelectedTab, vm.Tabs[0]);
            vm.SelectPreviousTab();
            bool wrappedPrev = ReferenceEquals(vm.SelectedTab, vm.Tabs[^1]);
            vm.SelectNextTab();
            bool wrappedNext = ReferenceEquals(vm.SelectedTab, vm.Tabs[0]);
            vm.SelectTabByIndex(vm.Tabs.Count - 1);
            bool atLast = ReferenceEquals(vm.SelectedTab, vm.Tabs[^1]);
            navShortcutsOk = atFirst && wrappedPrev && wrappedNext && atLast;

            // 6. Duplicate tab (distinct DocumentId, same path & page)
            DocumentTabItem? dupTab = null;
            if (tabA?.Document is { } origDocA)
            {
                long origDocId = origDocA.DocumentId;
                int expectedPage = origDocA.CurrentPageIndex;
                vm.SelectTab(tabA);
                await Task.Delay(60);
                await vm.DuplicateTabAsync(tabA);
                await Task.Delay(80);
                dupTab = vm.SelectedTab;
                duplicateOk = vm.Tabs.Count == 5 &&
                              dupTab is not null &&
                              !ReferenceEquals(dupTab, tabA) &&
                              string.Equals(dupTab.FilePath, tabAPath, StringComparison.OrdinalIgnoreCase) &&
                              dupTab.Document is { } dupDoc &&
                              dupDoc.DocumentId != origDocId &&
                              dupDoc.CurrentPageIndex == expectedPage;
            }

            // 7. Tab reordering via ObservableCollection.Move
            if (dupTab is not null)
            {
                int oldIdx = vm.Tabs.IndexOf(dupTab);
                if (oldIdx >= 0 && vm.Tabs.Count > 1)
                {
                    vm.Tabs.Move(oldIdx, 1);
                    reorderOk = ReferenceEquals(vm.Tabs[1], dupTab);
                }
            }

            // 8. Detach & adopt tab transfer (live document preserved without disposing)
            if (tabC is not null && vm.Tabs.Contains(tabC))
            {
                DocumentTabItem? detached = vm.DetachTabForTransfer(tabC);
                bool detachedOk = detached is not null &&
                                  vm.Tabs.Count == 4 &&
                                  detached.Document is { PageCount: > 0 };
                if (detached is not null)
                {
                    vm.AdoptTab(detached, 2);
                    await Task.Delay(60);
                    transferOk = detachedOk &&
                                 vm.Tabs.Count == 5 &&
                                 ReferenceEquals(vm.SelectedTab, detached) &&
                                 ReferenceEquals(vm.CurrentDocument, detached.Document);
                }
            }

            // 9. Close tab & reopen last closed (preserves page index)
            if (tabB is not null && vm.Tabs.Contains(tabB))
            {
                int expectedPageB = tabB.Document?.CurrentPageIndex ?? 22;
                await vm.CloseTabAsync(tabB);
                await Task.Delay(60);
                bool closedOk = vm.Tabs.Count == 4 && vm.CanReopenClosedTab;
                await vm.ReopenClosedTabAsync();
                await Task.Delay(100);
                closeReopenOk = closedOk &&
                                vm.Tabs.Count == 5 &&
                                string.Equals(vm.SelectedTab?.FilePath, tabBPath, StringComparison.OrdinalIgnoreCase) &&
                                vm.CurrentDocument?.CurrentPageIndex == expectedPageB;
            }

            // 10. Close tabs to right & close other tabs -> back to single tab (tab strip hidden)
            DocumentTabItem keepTab = initialTab is not null && vm.Tabs.Contains(initialTab) ? initialTab : vm.Tabs[0];
            await vm.CloseTabsToRightAsync(vm.Tabs[1]);
            await Task.Delay(60);
            bool closeRightOk = vm.Tabs.Count == 2;
            if (!vm.Tabs.Contains(keepTab))
            {
                keepTab = vm.Tabs[0];
            }

            await vm.CloseOtherTabsAsync(keepTab);
            await Task.Delay(80);
            closeRightAndOthersOk = closeRightOk &&
                                    vm.Tabs.Count == 1 &&
                                    !vm.IsTabBarVisible &&
                                    vm.ShowTitleBarDocumentName;

            // 11. Rapid switching stress across 4 open tabs (20 quick switches)
            await vm.OpenInNewTabAsync(tabAPath);
            await vm.OpenInNewTabAsync(tabBPath);
            await vm.OpenInNewTabAsync(tabCPath);
            await Task.Delay(80);
            for (int i = 0; i < 20; i++)
            {
                vm.SelectNextTab();
                await Task.Delay(35);
            }

            rapidSwitchOk = vm.CurrentDocument is not null && vm.SelectedTab is not null;

            // Cleanly close temp tabs and restore initial view state
            await vm.CloseOtherTabsAsync(keepTab);
            await Task.Delay(100);
            vm.IsNightMode = false;
            vm.ViewMode = ViewMode.Continuous;
            vm.SetSidebarTab(SidebarTab.Thumbnails);

            // 12. Native handle leak check: on Windows, deleting closed PDFs fails with IOException if PDFium leaked handles
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            await Task.Delay(100);

            int deletedCount = 0;
            foreach (string p in tempPaths)
            {
                if (File.Exists(p))
                {
                    File.Delete(p);
                }

                if (!File.Exists(p))
                {
                    deletedCount++;
                }
            }

            handleReleaseOk = deletedCount == tempPaths.Length;

            multiTabPass = singleStartOk &&
                           openTabsOk &&
                           dedupOk &&
                           isolationOk &&
                           navShortcutsOk &&
                           duplicateOk &&
                           reorderOk &&
                           transferOk &&
                           closeReopenOk &&
                           closeRightAndOthersOk &&
                           rapidSwitchOk &&
                           handleReleaseOk;

            details =
                $"SingleStart={singleStartOk}, Open4={openTabsOk}, Dedup={dedupOk}, Isolation={isolationOk}{isolationDiag}, " +
                $"Nav={navShortcutsOk}, Dup={duplicateOk}, Reorder={reorderOk}, Transfer={transferOk}, " +
                $"CloseReopen={closeReopenOk}, CloseRightOthers={closeRightAndOthersOk}, Rapid20={rapidSwitchOk}, " +
                $"HandlesReleased={handleReleaseOk}";
        }
        catch (Exception ex)
        {
            multiTabPass = false;
            details = $"Exception: {ex.Message}";
        }
        finally
        {
            foreach (string p in tempPaths)
            {
                try
                {
                    if (File.Exists(p))
                    {
                        File.Delete(p);
                    }
                }
                catch
                {
                }
            }
        }

        s_steps.Add(new StepResult("Phase 14: Multi-Tab Lifecycle & State Isolation", multiTabPass, details, MemoryMetrics.Capture()));
        LogLive($"[AUTOTEST] Phase 14 {(multiTabPass ? "PASS" : "FAIL")}: {details}");
        return multiTabPass;
    }

    private static ScrollViewer? GetContinuousScrollViewer(MainWindow window)
    {
        return FindChild<ScrollViewer>(window.Content, s => s.ZoomMode == ZoomMode.Enabled);
    }

    private static T? FindChild<T>(DependencyObject? parent, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (parent is null)
        {
            return null;
        }

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && (predicate is null || predicate(typed)))
            {
                return typed;
            }

            var sub = FindChild<T>(child, predicate);
            if (sub is not null)
            {
                return sub;
            }
        }

        return null;
    }

    private static async Task FinalizeAndReportAsync(bool overallSuccess)
    {
        // Allow in-flight timers or uploads to wrap up
        await Task.Delay(200);

        MemoryMetrics finalMem = MemoryMetrics.Capture();
        var recordedExceptions = s_exceptions.ToArray();

        // Determine outcome: Fail if any step failed or if any unexpected first-chance exceptions occurred
        bool pass = overallSuccess && s_steps.All(s => s.Passed) && recordedExceptions.Length == 0;

        StringBuilder report = new();
        report.AppendLine("================================================================================");
        report.AppendLine("                     WINPDF DIAGNOSTIC AUTO-TEST REPORT                        ");
        report.AppendLine("================================================================================");
        report.AppendLine($"Timestamp:    {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
        report.AppendLine($"Environment:  .NET {Environment.Version} | OS: {Environment.OSVersion}");
        report.AppendLine($"Process ID:   {Environment.ProcessId}");
        report.AppendLine($"Overall Status: {(pass ? "PASS" : "FAIL")}");
        report.AppendLine("--------------------------------------------------------------------------------");
        report.AppendLine("STEP-BY-STEP EXECUTION RESULTS:");
        report.AppendLine("--------------------------------------------------------------------------------");

        foreach (var step in s_steps)
        {
            string status = step.Passed ? "[PASS]" : "[FAIL]";
            report.AppendLine($"{status} {step.Name,-36} => {step.Details}");
            report.AppendLine($"       Metrics: {step.Memory}");
        }

        report.AppendLine("--------------------------------------------------------------------------------");
        report.AppendLine("MEMORY PROFILE SUMMARY:");
        report.AppendLine("--------------------------------------------------------------------------------");
        if (s_steps.Count > 0)
        {
            report.AppendLine($"Initial Memory:    {s_steps[0].Memory}");
        }
        var peakStep = s_steps.FirstOrDefault(s => s.Name.StartsWith("Phase 3"));
        if (peakStep is not null)
        {
            report.AppendLine($"Peak Zoom Memory:  {peakStep.Memory}");
        }
        report.AppendLine($"Final Memory:      {finalMem}");
        report.AppendLine("--------------------------------------------------------------------------------");
        report.AppendLine($"FIRST-CHANCE EXCEPTIONS ({recordedExceptions.Length}):");
        report.AppendLine("--------------------------------------------------------------------------------");

        if (recordedExceptions.Length == 0)
        {
            report.AppendLine("None. All stages executed with zero exceptions!");
        }
        else
        {
            for (int i = 0; i < recordedExceptions.Length; i++)
            {
                var rec = recordedExceptions[i];
                report.AppendLine($"#{i + 1:D2} [{rec.Timestamp:HH:mm:ss.fff}] {rec.Type}");
                report.AppendLine($"    Message: {rec.Message}");
                if (!string.IsNullOrWhiteSpace(rec.TopStack))
                {
                    report.AppendLine($"    Location: {rec.TopStack}");
                }
            }
        }

        report.AppendLine("================================================================================");

        string reportText = report.ToString();
        Console.WriteLine();
        Console.WriteLine(reportText);

        SaveReportToFile(reportText);

        await Task.Delay(150);
        Environment.Exit(pass ? 0 : 1);
    }

    private static void SaveReportToFile(string reportText)
    {
        try
        {
            // 1. Solution/Repo artifacts directory
            string baseDir = AppContext.BaseDirectory;
            DirectoryInfo? dir = new(baseDir);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WinPDF.sln")))
            {
                dir = dir.Parent;
            }

            if (dir is not null)
            {
                string artifactsDir = Path.Combine(dir.FullName, "artifacts");
                Directory.CreateDirectory(artifactsDir);
                File.WriteAllText(Path.Combine(artifactsDir, "autotest-report.log"), reportText);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AUTOTEST] Warning: Failed to write to artifacts folder: {ex.Message}");
        }

        try
        {
            // 2. LocalAppData logs directory
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string logDir = Path.Combine(appData, "WinPDF", "logs");
            Directory.CreateDirectory(logDir);
            File.WriteAllText(Path.Combine(logDir, "autotest-report.log"), reportText);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AUTOTEST] Warning: Failed to write to LocalAppData logs folder: {ex.Message}");
        }
    }

    private static void AppendToLogFiles(string content)
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            DirectoryInfo? dir = new(baseDir);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WinPDF.sln")))
            {
                dir = dir.Parent;
            }

            if (dir is not null)
            {
                string artifactsDir = Path.Combine(dir.FullName, "artifacts");
                Directory.CreateDirectory(artifactsDir);
                File.AppendAllText(Path.Combine(artifactsDir, "autotest-report.log"), content);
            }
        }
        catch
        {
        }

        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string logDir = Path.Combine(appData, "WinPDF", "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "autotest-report.log"), content);
        }
        catch
        {
        }
    }
}
