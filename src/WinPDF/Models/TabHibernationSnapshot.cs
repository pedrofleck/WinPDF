namespace WinPDF.Models;

/// <summary>
/// Immutable snapshot of an open or recently closed tab's reading state,
/// allowing background hibernation or tab reopening without retaining native PDFium handles.
/// </summary>
/// <param name="FilePath">Absolute path to the PDF file on disk.</param>
/// <param name="FileName">Display file name.</param>
/// <param name="PageCount">Total page count.</param>
/// <param name="CurrentPageIndex">Zero-based active page index.</param>
/// <param name="LastHorizontalOffset">ScrollViewer horizontal offset in DIPs.</param>
/// <param name="LastVerticalOffset">ScrollViewer vertical offset in DIPs.</param>
/// <param name="ZoomFactor">Active zoom factor.</param>
/// <param name="Rotation">User rotation angle in degrees (0, 90, 180, 270).</param>
/// <param name="IsContinuous">Whether continuous vertical scrolling is enabled.</param>
/// <param name="IsDoublePage">Whether two-page spread mode is enabled.</param>
/// <param name="IsNightMode">Whether document night reading mode is enabled.</param>
/// <param name="SidebarTab">Active sidebar tab for this document.</param>
/// <param name="IsSearchOpen">Whether the search bar was open.</param>
/// <param name="SearchQuery">Last search query text.</param>
/// <param name="IsSearchMatchCase">Whether search case sensitivity was enabled.</param>
public sealed record TabHibernationSnapshot(
    string FilePath,
    string FileName,
    int PageCount,
    int CurrentPageIndex,
    double LastHorizontalOffset,
    double LastVerticalOffset,
    double ZoomFactor,
    int Rotation,
    bool IsContinuous,
    bool IsDoublePage,
    bool IsNightMode,
    SidebarTab SidebarTab,
    bool IsSearchOpen,
    string SearchQuery,
    bool IsSearchMatchCase);
