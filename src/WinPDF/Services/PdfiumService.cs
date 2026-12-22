using System.Threading.Channels;
using WinPDF.Interop.Pdfium;
using WinPDF.Interop.Printing;
using WinPDF.Models;

namespace WinPDF.Services;

/// <summary>
/// PDFium-backed <see cref="IPdfService"/>.
/// </summary>
/// <remarks>
/// <para>
/// PDFium is not thread-safe, so every <c>FPDF_*</c> call runs on <b>one dedicated thread</b>. Callers enqueue
/// jobs through dual priority channels: <c>_highPriorityChannel</c> (document loading, outline, metadata,
/// interactive text/link hit-testing, search, and main visible renders) and <c>_lowPriorityChannel</c>
/// (background sidebar thumbnails).
/// </para>
/// <para>
/// <b>Zero idle cost:</b> when no job is pending the thread blocks on <see cref="SemaphoreSlim.Wait(CancellationToken)"/>
/// (a kernel wait): no polling, timers, spin-waits or sleeps. The thread and the PDFium library are created lazily
/// on the first job.
/// </para>
/// </remarks>
public sealed class PdfiumService : IPdfService, IPdfiumBitmapOwner
{
    private const int WorkerStackSizeBytes = 8 * 1024 * 1024;

    private readonly Channel<IPdfiumJob> _highPriorityChannel = Channel.CreateUnbounded<IPdfiumJob>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    private readonly Channel<IPdfiumJob> _lowPriorityChannel = Channel.CreateUnbounded<IPdfiumJob>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _startGate = new();

    private Thread? _thread;
    private long _sequence;
    private volatile bool _disposed;
    private volatile Exception? _fatalError;
    private readonly ISettingsService? _settingsService;

    /// <summary>
    /// Initializes a new instance of the <see cref="PdfiumService"/> class.
    /// </summary>
    /// <param name="settingsService">Optional settings service used to read text rendering preferences.</param>
    public PdfiumService(ISettingsService? settingsService = null)
    {
        _settingsService = settingsService;
    }

    /// <inheritdoc/>
    public Task<PdfDocumentInfo> OpenDocumentAsync(string filePath, string? password = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        LoadDocumentJob job = new(filePath, password, cancellationToken);
        return Enqueue<PdfDocumentInfo>(job, highPriority: true);
    }

    /// <inheritdoc/>
    public Task CloseDocumentAsync(long documentId, CancellationToken cancellationToken = default)
        => Enqueue<bool>(
            new PdfiumJob<bool>(
                PdfJobPriority.Critical,
                (engine, _) =>
                {
                    engine.CloseDocument(documentId);
                    return true;
                },
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task SetPageCacheCapacityAsync(int capacity, CancellationToken cancellationToken = default)
        => Enqueue<bool>(
            new PdfiumJob<bool>(
                PdfJobPriority.Critical,
                (engine, _) =>
                {
                    engine.SetPageCacheCapacity(capacity);
                    return true;
                },
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task TrimPageCacheAsync(
        long documentId,
        int currentPage,
        int margin = 1,
        CancellationToken cancellationToken = default)
        => Enqueue<bool>(
            new PdfiumJob<bool>(
                PdfJobPriority.Critical,
                (engine, _) =>
                {
                    engine.TrimPagesOutside(documentId, currentPage, margin);
                    return true;
                },
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public void CancelPendingBackgroundJobs()
    {
        while (_lowPriorityChannel.Reader.TryRead(out IPdfiumJob? job))
        {
            job.Cancel();
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<OutlineItem>> GetOutlineAsync(long documentId, CancellationToken cancellationToken = default)
        => Enqueue<IReadOnlyList<OutlineItem>>(
            new PdfiumJob<IReadOnlyList<OutlineItem>>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ReadOutline(documentId, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> GetAttachmentNamesAsync(long documentId, CancellationToken cancellationToken = default)
        => Enqueue<IReadOnlyList<string>>(
            new PdfiumJob<IReadOnlyList<string>>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ReadAttachmentNames(documentId, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfMetadata> GetDocumentMetadataAsync(long documentId, CancellationToken cancellationToken = default)
        => Enqueue<PdfMetadata>(
            new PdfiumJob<PdfMetadata>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ReadDocumentMetadata(documentId, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task SaveDocumentAsync(
        long documentId,
        string targetFilePath,
        PdfSaveOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFilePath);
        return Enqueue<bool>(
            new PdfiumJob<bool>(
                PdfJobPriority.Critical,
                (engine, token) =>
                {
                    engine.SaveDocument(documentId, targetFilePath, options ?? PdfSaveOptions.Default, token);
                    return true;
                },
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<bool> PrintDocumentAsync(
        long documentId,
        PdfPrintJobOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Enqueue<bool>(
            new PrintDocumentJob(documentId, options, cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<PdfSearchMatch>> SearchDocumentAsync(
        long documentId,
        string query,
        bool matchCase = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Task.FromResult<IReadOnlyList<PdfSearchMatch>>(Array.Empty<PdfSearchMatch>());
        }

        return Enqueue<IReadOnlyList<PdfSearchMatch>>(
            new PdfiumJob<IReadOnlyList<PdfSearchMatch>>(
                PdfJobPriority.Visible,
                (engine, token) => engine.SearchDocument(documentId, query, matchCase, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPointerHitResult> HitTestPagePointAsync(
        long documentId,
        int pageIndex,
        double pdfX,
        double pdfY,
        double tolerancePt = 5.0,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfPointerHitResult>(
            new PdfiumJob<PdfPointerHitResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.HitTestPagePoint(documentId, pageIndex, pdfX, pdfY, tolerancePt, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfLinkTarget> GetLinkAtPointAsync(
        long documentId,
        int pageIndex,
        double pdfX,
        double pdfY,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfLinkTarget>(
            new PdfiumJob<PdfLinkTarget>(
                PdfJobPriority.Critical,
                (engine, token) => engine.GetLinkAtPoint(documentId, pageIndex, pdfX, pdfY, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfTextSelection?> SelectTextByPointAsync(
        long documentId,
        int pageIndex,
        int anchorCharIndex,
        double anchorPdfX,
        double anchorPdfY,
        double currentPdfX,
        double currentPdfY,
        int previousEndCharIndex = -2,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfTextSelection?>(
            new PdfiumJob<PdfTextSelection?>(
                PdfJobPriority.Critical,
                (engine, token) => engine.SelectTextByPoint(
                    documentId,
                    pageIndex,
                    anchorCharIndex,
                    anchorPdfX,
                    anchorPdfY,
                    currentPdfX,
                    currentPdfY,
                    previousEndCharIndex,
                    token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfTextSelection?> SelectTextAcrossPagesAsync(
        long documentId,
        int anchorPageIndex,
        int anchorCharIndex,
        double anchorPdfX,
        double anchorPdfY,
        int activePageIndex,
        double activePdfX,
        double activePdfY,
        PdfSelectionAnchorClamp clampMode = PdfSelectionAnchorClamp.None,
        int initialWordPageIndex = -1,
        int initialWordStartCharIndex = -1,
        int initialWordEndCharIndex = -1,
        int previousActivePageIndex = -1,
        int previousActiveCharIndex = -2,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfTextSelection?>(
            new PdfiumJob<PdfTextSelection?>(
                PdfJobPriority.Critical,
                (engine, token) => engine.SelectTextAcrossPages(
                    documentId,
                    anchorPageIndex,
                    anchorCharIndex,
                    anchorPdfX,
                    anchorPdfY,
                    activePageIndex,
                    activePdfX,
                    activePdfY,
                    clampMode,
                    initialWordPageIndex,
                    initialWordStartCharIndex,
                    initialWordEndCharIndex,
                    previousActivePageIndex,
                    previousActiveCharIndex,
                    token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfTextSelection?> SelectWordAtPointAsync(
        long documentId,
        int pageIndex,
        double pdfX,
        double pdfY,
        double tolerancePt = 8.0,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfTextSelection?>(
            new PdfiumJob<PdfTextSelection?>(
                PdfJobPriority.Critical,
                (engine, token) => engine.SelectWordAtPoint(documentId, pageIndex, pdfX, pdfY, tolerancePt, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfTextSelection?> SelectSentenceAtPointAsync(
        long documentId,
        int pageIndex,
        double pdfX,
        double pdfY,
        double tolerancePt = 10.0,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfTextSelection?>(
            new PdfiumJob<PdfTextSelection?>(
                PdfJobPriority.Critical,
                (engine, token) => engine.SelectSentenceAtPoint(documentId, pageIndex, pdfX, pdfY, tolerancePt, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfTextSelection?> SelectTextRangeAsync(
        long documentId,
        int pageIndex,
        int startCharIndex,
        int charCount,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfTextSelection?>(
            new PdfiumJob<PdfTextSelection?>(
                PdfJobPriority.Critical,
                (engine, token) => engine.SelectTextRange(documentId, pageIndex, startCharIndex, charCount, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<string> GetBoundedTextAsync(
        long documentId,
        int pageIndex,
        PdfRect bounds,
        CancellationToken cancellationToken = default)
        => Enqueue<string>(
            new PdfiumJob<string>(
                PdfJobPriority.Critical,
                (engine, token) => engine.GetBoundedText(documentId, pageIndex, bounds, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfBitmapLease> RenderPageAsync(
        long documentId,
        int pageIndex,
        int widthPx,
        int heightPx,
        bool highPriority = true,
        CancellationToken cancellationToken = default)
    {
        WinPDF.Rendering.TileCache.IncrementRenderJobsCount();
        PdfRenderRequest request = new(
            documentId,
            pageIndex,
            widthPx,
            heightPx,
            widthPx,
            heightPx,
            0,
            0,
            0,
            PdfRenderFlags.Annotations | PdfRenderFlags.LcdText);
        RenderPageJob job = new(request, this, highPriority, cancellationToken);
        return Enqueue<PdfBitmapLease>(job, highPriority);
    }

    /// <inheritdoc/>
    public Task<PdfBitmapLease> RenderRegionAsync(
        long documentId,
        int pageIndex,
        int startXPx,
        int startYPx,
        int widthPx,
        int heightPx,
        int totalWidthPx,
        int totalHeightPx,
        bool highPriority = true,
        CancellationToken cancellationToken = default)
    {
        WinPDF.Rendering.TileCache.IncrementRenderJobsCount();
        PdfRenderRequest request = new(
            documentId,
            pageIndex,
            widthPx,
            heightPx,
            totalWidthPx,
            totalHeightPx,
            -startXPx,
            -startYPx,
            0,
            PdfRenderFlags.Annotations | PdfRenderFlags.LcdText);
        RenderRegionJob job = new(request, this, highPriority, cancellationToken);
        return Enqueue<PdfBitmapLease>(job, highPriority);
    }

    /// <inheritdoc/>
    public Task<PdfBitmapLease> RenderAsync(PdfRenderRequest request, PdfJobPriority priority, CancellationToken cancellationToken = default)
    {
        WinPDF.Rendering.TileCache.IncrementRenderJobsCount();
        bool highPriority = priority is PdfJobPriority.Critical or PdfJobPriority.Visible;
        RenderPageJob job = new(request, this, highPriority, cancellationToken);
        return Enqueue<PdfBitmapLease>(job, highPriority);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<PdfSignatureInfo>> GetDocumentSignaturesAsync(
        long documentId,
        string filePath,
        CancellationToken cancellationToken = default)
        => Enqueue<IReadOnlyList<PdfSignatureInfo>>(
            new PdfiumJob<IReadOnlyList<PdfSignatureInfo>>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ReadDocumentSignatures(documentId, filePath, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<IReadOnlyList<PdfAnnotationInfo>> GetDocumentAnnotationsAsync(
        long documentId,
        CancellationToken cancellationToken = default)
        => Enqueue<IReadOnlyList<PdfAnnotationInfo>>(
            new PdfiumJob<IReadOnlyList<PdfAnnotationInfo>>(
                PdfJobPriority.Background,
                (engine, token) => engine.ReadDocumentAnnotations(documentId, token),
                cancellationToken),
            highPriority: false);

    /// <inheritdoc/>
    public Task<IReadOnlyList<PdfAnnotationInfo>> GetPageAnnotationsAsync(
        long documentId,
        int pageIndex,
        CancellationToken cancellationToken = default)
        => Enqueue<IReadOnlyList<PdfAnnotationInfo>>(
            new PdfiumJob<IReadOnlyList<PdfAnnotationInfo>>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ReadPageAnnotations(documentId, pageIndex, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> AddMarkupAnnotationAsync(
        long documentId,
        PdfCreateMarkupRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.AddMarkupAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> AddTextNoteAnnotationAsync(
        long documentId,
        PdfCreateNoteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.AddTextNoteAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> AddFreeTextAnnotationAsync(
        long documentId,
        PdfCreateFreeTextRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.AddFreeTextAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> AddImageAnnotationAsync(
        long documentId,
        PdfCreateImageRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.AddImageAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> AddShapeAnnotationAsync(
        long documentId,
        PdfCreateShapeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.AddShapeAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> AddInkAnnotationAsync(
        long documentId,
        PdfCreateInkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.AddInkAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> ReplaceInkStrokesAsync(
        long documentId,
        PdfReplaceInkStrokesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ReplaceInkAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfCapturedImage?> CaptureStampImageAsync(
        long documentId,
        int pageIndex,
        int annotIndex,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfCapturedImage?>(
            new PdfiumJob<PdfCapturedImage?>(
                PdfJobPriority.Critical,
                (engine, token) => engine.CaptureStampImage(documentId, pageIndex, annotIndex, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> UpdateAnnotationAsync(
        long documentId,
        PdfUpdateAnnotationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.UpdateAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> MoveAnnotationAsync(
        long documentId,
        PdfMoveAnnotationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.MoveAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> ResizeAnnotationAsync(
        long documentId,
        PdfResizeAnnotationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.ResizeAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<PdfPageAnnotationMutationResult> PasteAnnotationAsync(
        long documentId,
        PdfPasteAnnotationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Enqueue<PdfPageAnnotationMutationResult>(
            new PdfiumJob<PdfPageAnnotationMutationResult>(
                PdfJobPriority.Critical,
                (engine, token) => engine.PasteAnnotation(documentId, request, token),
                cancellationToken),
            highPriority: true);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<PdfAnnotationInfo>> DeleteAnnotationAsync(
        long documentId,
        int pageIndex,
        int annotIndex,
        CancellationToken cancellationToken = default)
        => Enqueue<IReadOnlyList<PdfAnnotationInfo>>(
            new PdfiumJob<IReadOnlyList<PdfAnnotationInfo>>(
                PdfJobPriority.Critical,
                (engine, token) => engine.DeleteAnnotation(documentId, pageIndex, annotIndex, token),
                cancellationToken),
            highPriority: true);

    /// <inheritdoc/>
    public Task<PdfRenderedThumbnail?> RenderFileThumbnailAsync(
        string filePath,
        int pageIndex,
        int maxWidthPx,
        int maxHeightPx,
        CancellationToken cancellationToken = default)
        => Enqueue<PdfRenderedThumbnail?>(
            new PdfiumJob<PdfRenderedThumbnail?>(
                PdfJobPriority.Prefetch,
                (engine, token) => engine.RenderFileThumbnail(filePath, pageIndex, maxWidthPx, maxHeightPx, token),
                cancellationToken),
            highPriority: false);

    /// <inheritdoc/>
    void IPdfiumBitmapOwner.ReleaseBitmap(PdfiumBitmapHandle bitmap)
    {
        BitmapReleaseJob job = new(bitmap);
        if (_disposed || !_highPriorityChannel.Writer.TryWrite(job))
        {
            bitmap.Dispose();
        }
        else
        {
            _signal.Release();
        }
    }

    /// <summary>
    /// Stops accepting jobs, lets the worker finish its current job, closes every document and destroys PDFium.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _highPriorityChannel.Writer.TryComplete();
        _lowPriorityChannel.Writer.TryComplete();
        _shutdownCts.Cancel();

        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }

        Thread? thread = _thread;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(5));
        }

        _shutdownCts.Dispose();
        _signal.Dispose();
    }

    private Task<T> Enqueue<T>(IPdfiumJob job, bool highPriority)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureStarted();

        job.Sequence = Interlocked.Increment(ref _sequence);

        Channel<IPdfiumJob> targetChannel = highPriority ? _highPriorityChannel : _lowPriorityChannel;

        if (!targetChannel.Writer.TryWrite(job))
        {
            Exception reason = _fatalError ?? new ObjectDisposedException(nameof(PdfiumService));
            job.Abort(reason);
        }
        else
        {
            _signal.Release();
        }

        if (job is PdfiumJob<T> typedJob)
        {
            return typedJob.Task;
        }

        throw new InvalidOperationException("Unexpected job type.");
    }

    private void EnsureStarted()
    {
        if (_thread is not null)
        {
            return;
        }

        lock (_startGate)
        {
            if (_thread is not null)
            {
                return;
            }

            Thread thread = new(WorkerMain, WorkerStackSizeBytes)
            {
                IsBackground = true,
                Name = "WinPDF.Pdfium",
            };

            _thread = thread;
            thread.Start();
        }
    }

    private void WorkerMain()
    {
        WorkerLoopAsync(_shutdownCts.Token);
    }

    private void WorkerLoopAsync(CancellationToken cancellationToken)
    {
        PdfiumEngine? engine = null;
        try
        {
            engine = new PdfiumEngine(_settingsService);
        }
        catch (Exception ex)
        {
            _fatalError = ex;
            DiagnosticLogService.Instance.LogError("PdfiumService", "Fatal failure initializing PDFium engine", ex);
            _highPriorityChannel.Writer.TryComplete();
            _lowPriorityChannel.Writer.TryComplete();
        }

        try
        {
            while (!_disposed && !cancellationToken.IsCancellationRequested)
            {
                // Always drain ALL high priority jobs first
                while (_highPriorityChannel.Reader.TryRead(out IPdfiumJob? highJob))
                {
                    ExecuteJob(highJob, engine);
                }

                // If high priority is clear, drain ONE low priority job, then loop back to check high priority again
                if (_lowPriorityChannel.Reader.TryRead(out IPdfiumJob? lowJob))
                {
                    ExecuteJob(lowJob, engine);
                    continue;
                }

                // Drain any extra signal permits since we already drained both channels
                while (_signal.CurrentCount > 0 && _signal.Wait(0)) { }

                // Check again in case a job arrived just before draining the signal
                if (_highPriorityChannel.Reader.TryRead(out IPdfiumJob? arrivedHigh))
                {
                    ExecuteJob(arrivedHigh, engine);
                    continue;
                }

                if (_lowPriorityChannel.Reader.TryRead(out IPdfiumJob? arrivedLow))
                {
                    ExecuteJob(arrivedLow, engine);
                    continue;
                }

                // Idle: wait in the kernel until signaled with 0.0% CPU
                try
                {
                    _signal.Wait(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            // Cleanly cancel all remaining pending jobs in both channels so no caller Task hangs
            while (_highPriorityChannel.Reader.TryRead(out IPdfiumJob? job))
            {
                job.Cancel();
            }

            while (_lowPriorityChannel.Reader.TryRead(out IPdfiumJob? job))
            {
                job.Cancel();
            }

            engine?.Dispose();
        }
    }

    private void ExecuteJob(IPdfiumJob job, PdfiumEngine? engine)
    {
        if (engine is null)
        {
            job.Abort(_fatalError);
        }
        else
        {
            job.Execute(engine);
        }
    }

    private sealed class PrintDocumentJob : PdfiumJob<bool>
    {
        private readonly PdfPrintJobOptions _options;
        private int _dcReleased;

        internal PrintDocumentJob(long documentId, PdfPrintJobOptions options, CancellationToken cancellationToken)
            : base(
                PdfJobPriority.Critical,
                (engine, token) => engine.PrintDocument(documentId, options, token),
                cancellationToken)
        {
            _options = options;
        }

        public override void Execute(PdfiumEngine engine)
        {
            Interlocked.Exchange(ref _dcReleased, 1);
            base.Execute(engine);
        }

        public override void Cancel()
        {
            ReleaseDcIfNeeded();
            base.Cancel();
        }

        public override void Abort(Exception? reason)
        {
            ReleaseDcIfNeeded();
            base.Abort(reason);
        }

        private void ReleaseDcIfNeeded()
        {
            if (Interlocked.Exchange(ref _dcReleased, 1) == 0 && _options.PrinterDc != nint.Zero)
            {
                _ = Win32PrintInterop.DeleteDC(_options.PrinterDc);
            }
        }
    }

    private sealed class BitmapReleaseJob : PdfiumJob
    {
        private readonly PdfiumBitmapHandle _bitmap;

        internal BitmapReleaseJob(PdfiumBitmapHandle bitmap)
            : base(PdfJobPriority.Critical)
        {
            _bitmap = bitmap;
        }

        public override void Execute(PdfiumEngine engine) => _bitmap.Dispose();

        public override void Cancel() => _bitmap.Dispose();

        public override void Abort(Exception? reason) => _bitmap.Dispose();
    }
}
