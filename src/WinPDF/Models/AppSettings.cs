namespace WinPDF.Models;

/// <summary>
/// Represents user preferences and session state persisted to <c>%LOCALAPPDATA%\WinPDF\settings.json</c>.
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// Gets or sets the application visual theme preference.
    /// </summary>
    public AppThemePreference Theme { get; set; } = AppThemePreference.System;

    /// <summary>
    /// Gets or sets the default document viewing mode when opening files.
    /// </summary>
    public ViewMode DefaultViewMode { get; set; } = ViewMode.Continuous;

    /// <summary>
    /// Gets or sets the default initial zoom option index (0: Fit Width, 1: Fit Page, 2: 100%).
    /// </summary>
    public int DefaultZoomIndex { get; set; }

    /// <summary>
    /// Gets or sets an explicit user override for whether touch contacts draw annotations by default.
    /// When <see langword="null"/>, defaults to <see langword="true"/> on touch-only devices and
    /// <see langword="false"/> when a pen/stylus digitizer is detected.
    /// </summary>
    public bool? DefaultTouchDrawing { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the stylus barrel/side button always acts as an eraser regardless of active tool.
    /// </summary>
    public bool PenButtonAlwaysEraser { get; set; }

    /// <summary>
    /// Gets or sets the interval in milliseconds within which consecutive pen strokes are grouped into one ink annotation (0 = disabled).
    /// </summary>
    public int InkStrokeGroupingTimeoutMs { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether edits are automatically saved to disk.
    /// </summary>
    public bool AutoSaveEnabled { get; set; }

    /// <summary>
    /// Gets or sets the auto-save delay interval in seconds when <see cref="AutoSaveEnabled"/> is active.
    /// </summary>
    public int AutoSaveIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets the last geometric shape kind selected by the user on the annotation toolbar.
    /// </summary>
    public PdfAnnotationShapeKind LastUsedShape { get; set; } = PdfAnnotationShapeKind.Line;

    /// <summary>
    /// Gets or sets the last eraser mode selected by the user on the annotation toolbar.
    /// </summary>
    public PdfEraserMode LastUsedEraserMode { get; set; } = PdfEraserMode.Stroke;

    /// <summary>
    /// Gets or sets the preferred line/border thickness in PDF points for shapes and ink strokes.
    /// </summary>
    public double DefaultStrokeWidthPt { get; set; } = 2.0;

    /// <summary>
    /// Gets or sets the default destination when opening a PDF file (new tab or new window).
    /// </summary>
    public DocumentOpenTarget DefaultOpenBehavior { get; set; } = DocumentOpenTarget.NewTab;

    /// <summary>
    /// Gets or sets a value indicating whether the last open document(s) should be reopened on startup.
    /// </summary>
    public bool ReopenLastDocument { get; set; }

    /// <summary>
    /// Gets or sets the full file system path of the last opened PDF document.
    /// </summary>
    public string? LastOpenedFilePath { get; set; }

    /// <summary>
    /// Gets or sets the zero-based page index of the last opened PDF document.
    /// </summary>
    public int LastOpenedPageIndex { get; set; }

    /// <summary>
    /// Gets or sets the ordered list of tabs that were open when the last window closed.
    /// </summary>
    public List<SavedOpenTab> LastOpenedTabs { get; set; } = [];

    /// <summary>
    /// Gets or sets the zero-based index of the active tab within <see cref="LastOpenedTabs"/>.
    /// </summary>
    public int LastOpenedTabIndex { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether recent documents are shown on the Home screen and in the Open dropdown menu.
    /// </summary>
    public bool ShowRecentFiles { get; set; } = true;

    /// <summary>
    /// Gets or sets the ordered list of pinned favorite PDF file paths (up to 10).
    /// </summary>
    public List<string> PinnedFiles { get; set; } = [];

    /// <summary>
    /// Gets or sets the ordered list of recently opened PDF file paths (newest first, up to 20).
    /// </summary>
    public List<string> RecentFiles { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the navigation sidebar is open by default.
    /// </summary>
    public bool IsSidebarOpen { get; set; } = true;

    /// <summary>
    /// Gets or sets the user-configured width of the navigation sidebar in DIPs.
    /// </summary>
    public double SidebarWidth { get; set; } = 260.0;

    /// <summary>
    /// Gets or sets the application language override code (e.g. "", "en-US", "pt-BR"). An empty string denotes the system default.
    /// </summary>
    public string AppLanguage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether experimental AI-translated (Beta) languages
    /// are shown in the Settings language selector on Alpha/Beta builds.
    /// </summary>
    public bool EnableAiBetaTranslations { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the last viewed page of each document should be remembered and restored.
    /// </summary>
    public bool RememberDocumentPage { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether each document's custom view settings (zoom level and continuous/paged mode) should be remembered and restored.
    /// </summary>
    public bool SaveDocumentViewSettings { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether window size and maximized state should be remembered per document.
    /// </summary>
    public bool RememberDocumentWindowBounds { get; set; } = true;

    /// <summary>
    /// Gets or sets the unsharp-mask intensity applied to non-image text regions.
    /// Hidden setting configurable via <c>settings.json</c> (<c>textSharpenAmount</c>, range <c>0.0</c>–<c>2.0</c>, default <c>0.45</c>; <c>0.0</c> disables sharpening).
    /// </summary>
    public double TextSharpenAmount { get; set; } = 0.45;

    /// <summary>
    /// Gets or sets a value indicating whether each document's custom zoom level should be remembered and restored.
    /// </summary>
    [Obsolete("Use SaveDocumentViewSettings instead")]
    public bool KeepDocumentZoomLevel
    {
        get => SaveDocumentViewSettings;
        set => SaveDocumentViewSettings = value;
    }

    /// <summary>
    /// Gets or sets the per-document persisted bookmarks keyed by full PDF file path.
    /// </summary>
    public Dictionary<string, List<SavedBookmarkItem>> DocumentBookmarks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the per-document persisted reading state (page index, zoom factor, and view mode) keyed by normalized PDF file path.
    /// </summary>
    public Dictionary<string, SavedDocumentState> DocumentStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Specifies the default destination when opening a PDF document.
/// </summary>
public enum DocumentOpenTarget
{
    /// <summary>
    /// Opens the document in a new tab within the active window.
    /// </summary>
    NewTab = 0,

    /// <summary>
    /// Opens the document in a new window.
    /// </summary>
    NewWindow = 1
}

/// <summary>
/// Represents a single open tab snapshot persisted for startup session restore.
/// </summary>
public sealed class SavedOpenTab
{
    /// <summary>
    /// Gets or sets the full file system path of the PDF document.
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the zero-based page index last displayed in this tab.
    /// </summary>
    public int PageIndex { get; set; }
}

/// <summary>
/// Represents individual per-document reading state persisted across sessions.
/// </summary>
public sealed class SavedDocumentState
{
    /// <summary>
    /// Gets or sets the zero-based page index last viewed by the user.
    /// </summary>
    public int PageIndex { get; set; }

    /// <summary>
    /// Gets or sets the custom zoom factor last applied by the user.
    /// </summary>
    public double? ZoomFactor { get; set; }

    /// <summary>
    /// Gets or sets the view mode (continuous or paged) last used for this document.
    /// </summary>
    public ViewMode? ViewMode { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this document has custom view settings explicitly saved by the user on document close.
    /// </summary>
    public bool HasCustomViewSettings { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when this document was last opened.
    /// </summary>
    public DateTime LastOpenedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Gets or sets the restored (non-maximized) window width in DIPs when this document was last viewed.
    /// </summary>
    public double? WindowWidthDip { get; set; }

    /// <summary>
    /// Gets or sets the restored (non-maximized) window height in DIPs when this document was last viewed.
    /// </summary>
    public double? WindowHeightDip { get; set; }

    /// <summary>
    /// Gets or sets whether the window was maximized when this document was last viewed.
    /// </summary>
    public bool? IsWindowMaximized { get; set; }
}

/// <summary>
/// Snapshot of the application window bounds (restored DIP size and maximized flag) for a document.
/// </summary>
/// <param name="WidthDip">Restored window width in DIPs.</param>
/// <param name="HeightDip">Restored window height in DIPs.</param>
/// <param name="IsMaximized">Whether the window is maximized.</param>
public readonly record struct DocumentWindowBounds(double WidthDip, double HeightDip, bool IsMaximized);

/// <summary>
/// Represents a persisted page bookmark entry with an optional user-defined custom title.
/// </summary>
public sealed class SavedBookmarkItem
{
    /// <summary>
    /// Gets or sets the zero-based page index of the bookmarked page.
    /// </summary>
    public int PageIndex { get; set; }

    /// <summary>
    /// Gets or sets the custom user-defined title for this bookmark, or <see langword="null"/> for the default page label.
    /// </summary>
    public string? CustomTitle { get; set; }
}
