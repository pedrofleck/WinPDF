using Microsoft.Extensions.DependencyInjection;
using WinPDF.Rendering;
using WinPDF.ViewModels;

namespace WinPDF.Services;

/// <summary>
/// Manages active <see cref="WindowSession"/> instances across all open <see cref="MainWindow"/> windows.
/// </summary>
public sealed class WindowManager
{
    private readonly List<WindowSession> _sessions = new();

    /// <summary>
    /// Gets the read-only list of currently open window sessions.
    /// </summary>
    public IReadOnlyList<WindowSession> Sessions => _sessions;

    /// <summary>
    /// Gets the most recently focused or active <see cref="WindowSession"/>, if any.
    /// </summary>
    public WindowSession? ActiveSession { get; private set; }

    /// <summary>
    /// Creates and registers a new per-window <see cref="WindowSession"/> using shared root singletons.
    /// </summary>
    /// <param name="rootServices">The application-wide service provider.</param>
    /// <returns>The newly created <see cref="WindowSession"/>.</returns>
    public WindowSession CreateSession(IServiceProvider rootServices)
    {
        ArgumentNullException.ThrowIfNull(rootServices);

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

        session.Dispose();
    }
}
