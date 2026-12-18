using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinPDF.ViewModels;

namespace WinPDF.Views.Sidebar;

/// <summary>
/// Sidebar tab page presenting embedded document attachments.
/// </summary>
public sealed partial class AttachmentsTabPage : Page
{
    /// <summary>
    /// Gets the shell view model.
    /// </summary>
    public ShellViewModel ViewModel { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="AttachmentsTabPage"/> class.
    /// </summary>
    public AttachmentsTabPage()
        : this(App.CurrentApp.WindowManager.ActiveSession?.ShellViewModel
            ?? throw new InvalidOperationException("No active window session."))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AttachmentsTabPage"/> class bound to the specified shell view model.
    /// </summary>
    /// <param name="viewModel">The owning window's shell view model.</param>
    public AttachmentsTabPage(ShellViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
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
}
