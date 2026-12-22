using WinPDF.Models;

namespace WinPDF.Services;

/// <summary>
/// Service responsible for loading and persisting user settings to <c>%LOCALAPPDATA%\WinPDF\settings.json</c>.
/// </summary>
public interface ISettingsService
{
    /// <summary>
    /// Gets the current in-memory application settings instance.
    /// </summary>
    AppSettings Settings { get; }

    /// <summary>
    /// Gets the absolute path to the persisted <c>settings.json</c> file on disk.
    /// </summary>
    string SettingsFilePath { get; }

    /// <summary>
    /// Loads settings from disk into <see cref="Settings"/>, or initializes defaults if the file does not exist.
    /// </summary>
    void Load();

    /// <summary>
    /// Persists the current <see cref="Settings"/> state to <c>%LOCALAPPDATA%\WinPDF\settings.json</c>.
    /// </summary>
    void Save();

    /// <summary>
    /// Applies a mutation to <see cref="Settings"/> and immediately saves the updated configuration to disk.
    /// </summary>
    /// <param name="updateAction">Callback that modifies the settings object.</param>
    void Update(Action<AppSettings> updateAction);

    /// <summary>
    /// Attempts to retrieve the persisted reading state for a specific document file path.
    /// </summary>
    /// <param name="filePath">Full file system path of the PDF.</param>
    /// <param name="state">The persisted document state if found, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a state entry exists; otherwise <see langword="false"/>.</returns>
    bool TryGetDocumentState(string filePath, out SavedDocumentState? state);

    /// <summary>
    /// Updates or creates the persisted reading state and window bounds for a document.
    /// </summary>
    /// <param name="filePath">Full file system path of the PDF.</param>
    /// <param name="pageIndex">Optional zero-based page index to update.</param>
    /// <param name="zoomFactor">Optional zoom factor to update.</param>
    /// <param name="viewMode">Optional view mode (continuous or paged) to update.</param>
    /// <param name="hasCustomViewSettings">Optional flag indicating whether custom view settings are explicitly saved.</param>
    /// <param name="windowWidthDip">Optional restored window width in DIPs.</param>
    /// <param name="windowHeightDip">Optional restored window height in DIPs.</param>
    /// <param name="isWindowMaximized">Optional flag indicating whether the window is maximized.</param>
    void UpdateDocumentState(
        string filePath,
        int? pageIndex,
        double? zoomFactor,
        ViewMode? viewMode = null,
        bool? hasCustomViewSettings = null,
        double? windowWidthDip = null,
        double? windowHeightDip = null,
        bool? isWindowMaximized = null);

    /// <summary>
    /// Returns a snapshot of recently opened PDF file paths ordered newest first.
    /// </summary>
    IReadOnlyList<string> GetRecentFiles();

    /// <summary>
    /// Records a PDF file path as most recently opened and persists the updated list.
    /// </summary>
    /// <param name="filePath">Full file system path of the opened PDF.</param>
    void AddRecentFile(string filePath);

    /// <summary>
    /// Removes a PDF file path from the recent-files list and persists the change.
    /// </summary>
    /// <param name="filePath">Full file system path to remove.</param>
    void RemoveRecentFile(string filePath);

    /// <summary>
    /// Clears all entries from the recent-files list and persists the change.
    /// </summary>
    void ClearRecentFiles();

    /// <summary>
    /// Returns a snapshot of pinned favorite PDF file paths in user-defined order.
    /// </summary>
    IReadOnlyList<string> GetPinnedFiles();

    /// <summary>
    /// Pins a PDF file path to Favorites (up to 10) and persists the change.
    /// </summary>
    /// <param name="filePath">Full file system path of the PDF.</param>
    /// <returns><see langword="true"/> if pinned (or already pinned); <see langword="false"/> if the 10-item limit is reached.</returns>
    bool TryPinFile(string filePath);

    /// <summary>
    /// Unpins a PDF file path from Favorites and persists the change.
    /// </summary>
    /// <param name="filePath">Full file system path of the PDF.</param>
    void UnpinFile(string filePath);

    /// <summary>
    /// Moves a pinned PDF file path to <paramref name="newIndex"/> and persists the new order.
    /// </summary>
    /// <param name="filePath">Full file system path of the pinned PDF.</param>
    /// <param name="newIndex">Zero-based destination index.</param>
    void ReorderPinnedFile(string filePath, int newIndex);
}
