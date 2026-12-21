using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WinPDF.Helpers;
using WinPDF.ViewModels;

namespace WinPDF.Models;

/// <summary>
/// Represents a single document tab hosted inside a <see cref="ShellViewModel"/>,
/// owning either a live <see cref="DocumentViewModel"/> or a <see cref="TabHibernationSnapshot"/> when hibernated.
/// </summary>
public sealed partial class DocumentTabItem : ObservableObject
{
    private DocumentViewModel? _subscribedDocument;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentTabItem"/> class for a live document.
    /// </summary>
    /// <param name="document">The live document view model.</param>
    public DocumentTabItem(DocumentViewModel document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
        LastActivatedUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentTabItem"/> class from a hibernated snapshot.
    /// </summary>
    /// <param name="snapshot">The hibernated reading state snapshot.</param>
    public DocumentTabItem(TabHibernationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        HibernatedState = snapshot;
        IsHibernated = true;
        SidebarTab = snapshot.SidebarTab;
        IsSearchOpen = snapshot.IsSearchOpen;
        SearchQuery = snapshot.SearchQuery;
        IsSearchMatchCase = snapshot.IsSearchMatchCase;
        LastActivatedUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Gets the unique identifier of this tab.
    /// </summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>
    /// Gets or sets the live document view model, or <see langword="null"/> when hibernated.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilePath))]
    [NotifyPropertyChangedFor(nameof(FileName))]
    [NotifyPropertyChangedFor(nameof(DisplayFileName))]
    [NotifyPropertyChangedFor(nameof(TabToolTip))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    public partial DocumentViewModel? Document { get; set; }

    partial void OnDocumentChanged(DocumentViewModel? value)
    {
        if (_subscribedDocument is not null)
        {
            _subscribedDocument.PropertyChanged -= OnDocumentPropertyChanged;
            _subscribedDocument = null;
        }

        if (value is not null)
        {
            _subscribedDocument = value;
            _subscribedDocument.PropertyChanged += OnDocumentPropertyChanged;
            IsHibernated = false;
        }
    }

    /// <summary>
    /// Gets or sets the hibernated reading state snapshot when <see cref="IsHibernated"/> is <see langword="true"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilePath))]
    [NotifyPropertyChangedFor(nameof(FileName))]
    [NotifyPropertyChangedFor(nameof(DisplayFileName))]
    [NotifyPropertyChangedFor(nameof(TabToolTip))]
    public partial TabHibernationSnapshot? HibernatedState { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this tab is currently hibernated (native document closed to save RAM).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabToolTip))]
    [NotifyPropertyChangedFor(nameof(HeaderOpacity))]
    public partial bool IsHibernated { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this tab is currently loading or waking from hibernation.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when this tab was last activated.
    /// </summary>
    public DateTime LastActivatedUtc { get; set; }

    /// <summary>
    /// Gets or sets the active sidebar tab remembered for this tab.
    /// </summary>
    public SidebarTab SidebarTab { get; set; } = SidebarTab.Thumbnails;

    /// <summary>
    /// Gets or sets a value indicating whether the search bar was open for this tab.
    /// </summary>
    public bool IsSearchOpen { get; set; }

    /// <summary>
    /// Gets or sets the search query text remembered for this tab.
    /// </summary>
    public string SearchQuery { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether case-sensitive search was active for this tab.
    /// </summary>
    public bool IsSearchMatchCase { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this tab's initial viewport zoom/scroll has already been applied.
    /// </summary>
    public bool HasInitializedViewport { get; set; }

    /// <summary>
    /// Gets the absolute file path of the document represented by this tab.
    /// </summary>
    public string FilePath => Document?.FilePath ?? HibernatedState?.FilePath ?? string.Empty;

    /// <summary>
    /// Gets the file name of the document represented by this tab.
    /// </summary>
    public string FileName => Document?.FileName ?? HibernatedState?.FileName ?? string.Empty;

    /// <summary>
    /// Gets the display title for the tab header, including an unsaved indicator dot when modified.
    /// </summary>
    public string DisplayFileName => Document?.DisplayFileName ?? HibernatedState?.FileName ?? string.Empty;

    /// <summary>
    /// Gets the tooltip text shown when hovering over the tab header.
    /// </summary>
    public string TabToolTip => IsHibernated
        ? $"{FilePath}\n{ResourceStrings.Get(ResourceKeys.TabHibernatedTooltipSuffix)}"
        : FilePath;

    /// <summary>
    /// Gets the opacity applied to the tab header text (dimmed when hibernated).
    /// </summary>
    public double HeaderOpacity => IsHibernated ? 0.6 : 1.0;

    /// <summary>
    /// Gets a value indicating whether the live document has unsaved annotation or rotation changes.
    /// </summary>
    public bool HasUnsavedChanges => Document?.HasUnsavedChanges == true;

    /// <summary>
    /// Captures a <see cref="TabHibernationSnapshot"/> from the current live or hibernated state.
    /// </summary>
    /// <returns>A snapshot representing this tab's reading state.</returns>
    public TabHibernationSnapshot CreateSnapshot()
    {
        if (Document is { } doc)
        {
            return new TabHibernationSnapshot(
                doc.FilePath,
                doc.FileName,
                doc.PageCount,
                doc.CurrentPageIndex,
                doc.LastHorizontalOffset,
                doc.LastVerticalOffset,
                doc.ZoomFactor,
                doc.Rotation,
                doc.IsContinuous,
                doc.IsDoublePage,
                doc.IsNightMode,
                SidebarTab,
                IsSearchOpen,
                SearchQuery,
                IsSearchMatchCase);
        }

        if (HibernatedState is { } snap)
        {
            return snap;
        }

        return new TabHibernationSnapshot(
            string.Empty,
            string.Empty,
            0,
            0,
            0,
            0,
            1.0,
            0,
            true,
            false,
            false,
            SidebarTab,
            IsSearchOpen,
            SearchQuery,
            IsSearchMatchCase);
    }

    /// <summary>
    /// Unsubscribes from the live <see cref="DocumentViewModel"/> and clears the reference.
    /// </summary>
    public void DetachDocument()
    {
        if (_subscribedDocument is not null)
        {
            _subscribedDocument.PropertyChanged -= OnDocumentPropertyChanged;
            _subscribedDocument = null;
        }

        Document = null;
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentViewModel.FileName) or nameof(DocumentViewModel.DisplayFileName))
        {
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(DisplayFileName));
        }
        else if (e.PropertyName == nameof(DocumentViewModel.FilePath))
        {
            OnPropertyChanged(nameof(FilePath));
            OnPropertyChanged(nameof(TabToolTip));
        }
        else if (e.PropertyName == nameof(DocumentViewModel.HasUnsavedChanges))
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(DisplayFileName));
        }
    }
}
