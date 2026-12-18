using WinPDF.ViewModels;

namespace WinPDF.Services;

/// <summary>
/// Owns the per-window service and view-model scope for a single <see cref="MainWindow"/> instance.
/// </summary>
public sealed class WindowSession : IDisposable
{
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WindowSession"/> class.
    /// </summary>
    /// <param name="windowContext">Per-window UI dispatcher and handle context.</param>
    /// <param name="filePickerService">Per-window file picker service.</param>
    /// <param name="dialogService">Per-window modal dialog service.</param>
    /// <param name="shellViewModel">Per-window shell view model.</param>
    /// <param name="settingsViewModel">Per-window settings view model.</param>
    public WindowSession(
        IWindowContext windowContext,
        IFilePickerService filePickerService,
        IDialogService dialogService,
        ShellViewModel shellViewModel,
        SettingsViewModel settingsViewModel)
    {
        WindowContext = windowContext ?? throw new ArgumentNullException(nameof(windowContext));
        FilePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        DialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        ShellViewModel = shellViewModel ?? throw new ArgumentNullException(nameof(shellViewModel));
        SettingsViewModel = settingsViewModel ?? throw new ArgumentNullException(nameof(settingsViewModel));
    }

    /// <summary>
    /// Gets the unique identifier of this window session.
    /// </summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>
    /// Gets the window context bound to this session.
    /// </summary>
    public IWindowContext WindowContext { get; }

    /// <summary>
    /// Gets the file picker service bound to this window.
    /// </summary>
    public IFilePickerService FilePickerService { get; }

    /// <summary>
    /// Gets the dialog service bound to this window.
    /// </summary>
    public IDialogService DialogService { get; }

    /// <summary>
    /// Gets the shell view model for this window.
    /// </summary>
    public ShellViewModel ShellViewModel { get; }

    /// <summary>
    /// Gets the settings view model for this window.
    /// </summary>
    public SettingsViewModel SettingsViewModel { get; }

    /// <summary>
    /// Gets the attached <see cref="MainWindow"/> instance, or <see langword="null"/> before attachment.
    /// </summary>
    public MainWindow? Window { get; private set; }

    /// <summary>
    /// Attaches the host <see cref="MainWindow"/> to this session and initializes its <see cref="IWindowContext"/>.
    /// </summary>
    /// <param name="window">The host window.</param>
    internal void AttachWindow(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        Window = window;
        WindowContext.Initialize(window);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ShellViewModel.DisposeAllTabs();
        Window = null;
    }
}
