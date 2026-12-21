using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using WinPDF.Models;
using WinPDF.Rendering;
using WinPDF.ViewModels;

namespace WinPDF.Services;

/// <summary>
/// Manages active <see cref="WindowSession"/> instances across all open <see cref="MainWindow"/> windows.
/// </summary>
public sealed class WindowManager
{
    private readonly List<WindowSession> _sessions = new();
    private IServiceProvider? _rootServices;
    private Guid? _lastClaimedTransferTabId;

    /// <summary>
    /// Gets the read-only list of currently open window sessions.
    /// </summary>
    public IReadOnlyList<WindowSession> Sessions => _sessions;

    /// <summary>
    /// Gets the most recently focused or active <see cref="WindowSession"/>, if any.
    /// </summary>
    public WindowSession? ActiveSession { get; private set; }

    /// <summary>
    /// Gets or sets the pending tab currently being dragged between windows.
    /// </summary>
    public (WindowSession SourceSession, DocumentTabItem Tab)? PendingDraggedTab { get; set; }

    /// <summary>
    /// Records the start of a tab drag operation originating from <paramref name="sourceSession"/>.
    /// </summary>
    /// <param name="sourceSession">The window session from which the drag started.</param>
    /// <param name="tab">The tab being dragged.</param>
    public void BeginTabDrag(WindowSession sourceSession, DocumentTabItem tab)
    {
        ArgumentNullException.ThrowIfNull(sourceSession);
        ArgumentNullException.ThrowIfNull(tab);
        PendingDraggedTab = (sourceSession, tab);
        _lastClaimedTransferTabId = null;
    }

    /// <summary>
    /// Clears the pending tab drag if it belongs to <paramref name="sourceSession"/>
    /// and optionally matches <paramref name="tab"/>.
    /// </summary>
    /// <param name="sourceSession">The originating window session.</param>
    /// <param name="tab">Optional dragged tab to match.</param>
    public void ClearTabDrag(WindowSession sourceSession, DocumentTabItem? tab = null)
    {
        ArgumentNullException.ThrowIfNull(sourceSession);
        if (PendingDraggedTab is { SourceSession: var src, Tab: var pendingTab } &&
            ReferenceEquals(src, sourceSession) &&
            (tab is null || ReferenceEquals(pendingTab, tab)))
        {
            PendingDraggedTab = null;
        }
    }

    /// <summary>
    /// Atomically claims the pending dragged tab for transfer into <paramref name="targetSession"/>.
    /// </summary>
    /// <param name="targetSession">The destination window session receiving the drop.</param>
    /// <param name="sourceSession">The source window session that started the drag, when claimed.</param>
    /// <param name="tab">The dragged tab, when claimed.</param>
    /// <returns><see langword="true"/> if a cross-window drag transfer was claimed; otherwise <see langword="false"/>.</returns>
    public bool TryClaimPendingDraggedTab(WindowSession targetSession, out WindowSession? sourceSession, out DocumentTabItem? tab)
    {
        ArgumentNullException.ThrowIfNull(targetSession);
        if (PendingDraggedTab is { SourceSession: var src, Tab: var pendingTab } &&
            !ReferenceEquals(src, targetSession))
        {
            _lastClaimedTransferTabId = pendingTab.Id;
            PendingDraggedTab = null;
            sourceSession = src;
            tab = pendingTab;
            return true;
        }

        sourceSession = null;
        tab = null;
        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="tabId"/> has already been claimed by a cross-window strip drop.
    /// </summary>
    /// <param name="tabId">The identifier of the dragged tab.</param>
    /// <returns><see langword="true"/> if already claimed; otherwise <see langword="false"/>.</returns>
    public bool IsTabTransferAlreadyClaimed(Guid tabId) => _lastClaimedTransferTabId == tabId;

    /// <summary>
    /// Clears the claimed transfer marker for <paramref name="tabId"/> after deferred transfer completes.
    /// </summary>
    /// <param name="tabId">The identifier of the transferred tab.</param>
    public void ClearClaimedTransfer(Guid tabId)
    {
        if (_lastClaimedTransferTabId == tabId)
        {
            _lastClaimedTransferTabId = null;
        }
    }

    /// <summary>
    /// Creates and registers a new per-window <see cref="WindowSession"/> using shared root singletons.
    /// </summary>
    /// <param name="rootServices">The application-wide service provider.</param>
    /// <returns>The newly created <see cref="WindowSession"/>.</returns>
    public WindowSession CreateSession(IServiceProvider rootServices)
    {
        ArgumentNullException.ThrowIfNull(rootServices);
        _rootServices ??= rootServices;

        ISettingsService settingsService = rootServices.GetRequiredService<ISettingsService>();
        ISignatureStoreService signatureStoreService = rootServices.GetRequiredService<ISignatureStoreService>();
        IDiagnosticLogService diagnosticLogService = rootServices.GetRequiredService<IDiagnosticLogService>();
        IPdfService pdfService = rootServices.GetRequiredService<IPdfService>();
        TileCache tileCache = rootServices.GetRequiredService<TileCache>();

        IWindowContext windowContext = new WindowContext();
        IFilePickerService filePickerService = new FilePickerService(windowContext);
        IDialogService dialogService = new DialogService(windowContext, signatureStoreService, filePickerService);
        ShellViewModel shellViewModel = new(
            filePickerService,
            dialogService,
            pdfService,
            tileCache,
            windowContext,
            settingsService,
            signatureStoreService);
        SettingsViewModel settingsViewModel = new(
            shellViewModel,
            settingsService,
            diagnosticLogService,
            filePickerService);

        WindowSession session = new(
            windowContext,
            filePickerService,
            dialogService,
            shellViewModel,
            settingsViewModel);

        _sessions.Add(session);
        ActiveSession ??= session;
        return session;
    }

    /// <summary>
    /// Marks <paramref name="session"/> as the active focused window session.
    /// </summary>
    /// <param name="session">The session to mark active.</param>
    public void SetActiveSession(WindowSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_sessions.Contains(session))
        {
            ActiveSession = session;
        }
    }

    /// <summary>
    /// Unregisters and disposes <paramref name="session"/> when its host window closes.
    /// </summary>
    /// <param name="session">The closing window session.</param>
    public void UnregisterSession(WindowSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessions.Remove(session);
        if (ReferenceEquals(ActiveSession, session))
        {
            ActiveSession = _sessions.Count > 0 ? _sessions[^1] : null;
        }

        if (PendingDraggedTab is { SourceSession: var src } && ReferenceEquals(src, session))
        {
            PendingDraggedTab = null;
            _lastClaimedTransferTabId = null;
        }

        session.Dispose();
    }

    /// <summary>
    /// Opens a new <see cref="MainWindow"/> hosting the transferred <paramref name="tab"/>.
    /// </summary>
    /// <param name="tab">The detached tab to adopt into the new window.</param>
    /// <param name="dropPositionPx">Optional screen-space drop point in physical pixels.</param>
    /// <returns>The newly created and activated <see cref="MainWindow"/>.</returns>
    public MainWindow OpenWindowWithTab(DocumentTabItem tab, PointInt32? dropPositionPx = null)
    {
        ArgumentNullException.ThrowIfNull(tab);
        IServiceProvider services = _rootServices
            ?? throw new InvalidOperationException("WindowManager has not been initialized with root services.");

        WindowSession newSession = CreateSession(services);
        newSession.ShellViewModel.AdoptTab(tab);

        MainWindow newWindow = new(newSession);
        if (dropPositionPx is { } pt)
        {
            try
            {
                DisplayArea? display = DisplayArea.GetFromPoint(pt, DisplayAreaFallback.Primary);
                if (display is not null)
                {
                    RectInt32 work = display.WorkArea;
                    SizeInt32 size = newWindow.AppWindow.Size;
                    int x = Math.Clamp(pt.X - (size.Width / 4), work.X, Math.Max(work.X, work.X + work.Width - size.Width));
                    int y = Math.Clamp(pt.Y - 24, work.Y, Math.Max(work.Y, work.Y + work.Height - size.Height));
                    newWindow.AppWindow.Move(new PointInt32(x, y));
                }
            }
            catch
            {
            }
        }

        newWindow.BringToForeground();
        SetActiveSession(newSession);
        newWindow.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            newWindow.BringToForeground();
            SetActiveSession(newSession);
        });
        return newWindow;
    }

    /// <summary>
    /// Opens a new <see cref="MainWindow"/> and loads the specified PDF files as tabs inside it.
    /// </summary>
    /// <param name="filePaths">PDF file paths to open in the new window.</param>
    /// <returns>The newly created and activated <see cref="MainWindow"/>.</returns>
    public MainWindow OpenNewWindowWithFiles(IReadOnlyList<string> filePaths)
    {
        IServiceProvider services = _rootServices
            ?? throw new InvalidOperationException("WindowManager has not been initialized with root services.");

        WindowSession newSession = CreateSession(services);
        MainWindow newWindow = new(newSession);
        newWindow.BringToForeground();
        SetActiveSession(newSession);

        if (filePaths is { Count: > 0 })
        {
            List<string> copy = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            newWindow.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _ = OpenFilesSequentiallyAsync(newSession.ShellViewModel, copy);
                newWindow.BringToForeground();
                SetActiveSession(newSession);
            });
        }

        return newWindow;
    }

    private static async Task OpenFilesSequentiallyAsync(ShellViewModel shellViewModel, IReadOnlyList<string> filePaths)
    {
        foreach (string path in filePaths)
        {
            await shellViewModel.OpenFilePathAsync(path, default, openInNewTab: true);
        }
    }
}
