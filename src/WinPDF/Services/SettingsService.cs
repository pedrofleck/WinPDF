using System.IO;
using System.Text.Json;
using WinPDF.Models;

namespace WinPDF.Services;

/// <summary>
/// Thread-safe JSON persistence service storing user settings in <c>%LOCALAPPDATA%\WinPDF\settings.json</c>.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private const int MaxRecentFiles = 20;
    private const int MaxPinnedFiles = 10;
    private readonly object _syncLock = new();

    /// <inheritdoc/>
    public AppSettings Settings { get; private set; } = new();

    /// <inheritdoc/>
    public string SettingsFilePath { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsService"/> class and loads persisted settings from disk.
    /// </summary>
    public SettingsService()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appDir = Path.Combine(localAppData, "WinPDF");
        SettingsFilePath = Path.Combine(appDir, "settings.json");
        Load();
    }

    /// <inheritdoc/>
    public void Load()
    {
        lock (_syncLock)
        {
            try
            {
                if (!File.Exists(SettingsFilePath))
                {
                    Settings = new AppSettings();
                    SaveInternal();
                    return;
                }

                byte[] bytes = File.ReadAllBytes(SettingsFilePath);
                if (bytes.Length == 0)
                {
                    Settings = new AppSettings();
                    SaveInternal();
                    return;
                }

                using JsonDocument doc = JsonDocument.Parse(bytes);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    Settings = new AppSettings();
                    return;
                }

                AppSettings loaded = new();

                if (TryGetPropertyIgnoreCase(root, "theme", out JsonElement themeEl))
                {
                    if (themeEl.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<AppThemePreference>(themeEl.GetString(), ignoreCase: true, out var parsedTheme))
                    {
                        loaded.Theme = parsedTheme;
                    }
                    else if (themeEl.ValueKind == JsonValueKind.Number && themeEl.TryGetInt32(out int themeInt) &&
                             Enum.IsDefined(typeof(AppThemePreference), themeInt))
                    {
                        loaded.Theme = (AppThemePreference)themeInt;
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "defaultViewMode", out JsonElement modeEl))
                {
                    if (modeEl.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<ViewMode>(modeEl.GetString(), ignoreCase: true, out var parsedMode))
                    {
                        loaded.DefaultViewMode = parsedMode;
                    }
                    else if (modeEl.ValueKind == JsonValueKind.Number && modeEl.TryGetInt32(out int modeInt) &&
                             Enum.IsDefined(typeof(ViewMode), modeInt))
                    {
                        loaded.DefaultViewMode = (ViewMode)modeInt;
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "defaultZoomIndex", out JsonElement zoomEl) &&
                    zoomEl.ValueKind == JsonValueKind.Number && zoomEl.TryGetInt32(out int zoomIdx))
                {
                    loaded.DefaultZoomIndex = Math.Clamp(zoomIdx, 0, 2);
                }

                bool hasLegacyKey = TryGetPropertyIgnoreCase(root, "defaultTouchDrawing", out _) ||
                                    TryGetPropertyIgnoreCase(root, "stylusAsPen", out _);

                if (TryGetPropertyIgnoreCase(root, "defaultTouchDrawingOverride", out JsonElement touchEl) &&
                    (touchEl.ValueKind == JsonValueKind.True || touchEl.ValueKind == JsonValueKind.False))
                {
                    loaded.DefaultTouchDrawing = touchEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "defaultOpenBehavior", out JsonElement openBehaviorEl))
                {
                    if (openBehaviorEl.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<DocumentOpenTarget>(openBehaviorEl.GetString(), ignoreCase: true, out var parsedTarget))
                    {
                        loaded.DefaultOpenBehavior = parsedTarget;
                    }
                    else if (openBehaviorEl.ValueKind == JsonValueKind.Number && openBehaviorEl.TryGetInt32(out int targetInt) &&
                             Enum.IsDefined(typeof(DocumentOpenTarget), targetInt))
                    {
                        loaded.DefaultOpenBehavior = (DocumentOpenTarget)targetInt;
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "penButtonAlwaysEraser", out JsonElement penBtnEl) &&
                    (penBtnEl.ValueKind == JsonValueKind.True || penBtnEl.ValueKind == JsonValueKind.False))
                {
                    loaded.PenButtonAlwaysEraser = penBtnEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "reopenLastDocument", out JsonElement reopenEl) &&
                    (reopenEl.ValueKind == JsonValueKind.True || reopenEl.ValueKind == JsonValueKind.False))
                {
                    loaded.ReopenLastDocument = reopenEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "lastOpenedFilePath", out JsonElement pathEl))
                {
                    loaded.LastOpenedFilePath = pathEl.ValueKind == JsonValueKind.String ? pathEl.GetString() : null;
                }

                if (TryGetPropertyIgnoreCase(root, "lastOpenedPageIndex", out JsonElement pageEl) &&
                    pageEl.ValueKind == JsonValueKind.Number && pageEl.TryGetInt32(out int pageIdx))
                {
                    loaded.LastOpenedPageIndex = Math.Max(0, pageIdx);
                }

                if (TryGetPropertyIgnoreCase(root, "lastOpenedTabs", out JsonElement lastTabsEl) &&
                    lastTabsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement tabEl in lastTabsEl.EnumerateArray())
                    {
                        if (tabEl.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (TryGetPropertyIgnoreCase(tabEl, "filePath", out JsonElement tabPathEl) &&
                            tabPathEl.ValueKind == JsonValueKind.String)
                        {
                            string? tabPath = tabPathEl.GetString();
                            if (!string.IsNullOrWhiteSpace(tabPath))
                            {
                                int tabPage = 0;
                                if (TryGetPropertyIgnoreCase(tabEl, "pageIndex", out JsonElement tabPageEl) &&
                                    tabPageEl.ValueKind == JsonValueKind.Number &&
                                    tabPageEl.TryGetInt32(out int parsedTabPage))
                                {
                                    tabPage = Math.Max(0, parsedTabPage);
                                }

                                loaded.LastOpenedTabs.Add(new SavedOpenTab
                                {
                                    FilePath = tabPath,
                                    PageIndex = tabPage
                                });
                            }
                        }
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "lastOpenedTabIndex", out JsonElement lastTabIdxEl) &&
                    lastTabIdxEl.ValueKind == JsonValueKind.Number &&
                    lastTabIdxEl.TryGetInt32(out int parsedLastTabIdx))
                {
                    loaded.LastOpenedTabIndex = Math.Max(0, parsedLastTabIdx);
                }

                if (TryGetPropertyIgnoreCase(root, "isSidebarOpen", out JsonElement sidebarOpenEl) &&
                    (sidebarOpenEl.ValueKind == JsonValueKind.True || sidebarOpenEl.ValueKind == JsonValueKind.False))
                {
                    loaded.IsSidebarOpen = sidebarOpenEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "sidebarWidth", out JsonElement widthEl) &&
                    widthEl.ValueKind == JsonValueKind.Number && widthEl.TryGetDouble(out double sidebarW) &&
                    double.IsFinite(sidebarW))
                {
                    loaded.SidebarWidth = Math.Clamp(sidebarW, 220.0, 480.0);
                }

                if (TryGetPropertyIgnoreCase(root, "appLanguage", out JsonElement langEl) && langEl.ValueKind == JsonValueKind.String)
                {
                    loaded.AppLanguage = langEl.GetString() ?? string.Empty;
                }

                if (TryGetPropertyIgnoreCase(root, "enableAiBetaTranslations", out JsonElement aiBetaEl) &&
                    (aiBetaEl.ValueKind == JsonValueKind.True || aiBetaEl.ValueKind == JsonValueKind.False))
                {
                    loaded.EnableAiBetaTranslations = aiBetaEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "rememberDocumentPage", out JsonElement remPageEl) &&
                    (remPageEl.ValueKind == JsonValueKind.True || remPageEl.ValueKind == JsonValueKind.False))
                {
                    loaded.RememberDocumentPage = remPageEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "saveDocumentViewSettings", out JsonElement saveViewEl) &&
                    (saveViewEl.ValueKind == JsonValueKind.True || saveViewEl.ValueKind == JsonValueKind.False))
                {
                    loaded.SaveDocumentViewSettings = saveViewEl.GetBoolean();
                }
                else if (TryGetPropertyIgnoreCase(root, "keepDocumentZoomLevel", out JsonElement keepZoomEl) &&
                    (keepZoomEl.ValueKind == JsonValueKind.True || keepZoomEl.ValueKind == JsonValueKind.False))
                {
                    loaded.SaveDocumentViewSettings = keepZoomEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "rememberDocumentWindowBounds", out JsonElement remWinEl) &&
                    (remWinEl.ValueKind == JsonValueKind.True || remWinEl.ValueKind == JsonValueKind.False))
                {
                    loaded.RememberDocumentWindowBounds = remWinEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "textSharpenAmount", out JsonElement tsaEl) &&
                    tsaEl.ValueKind == JsonValueKind.Number && tsaEl.TryGetDouble(out double parsedTsa) &&
                    double.IsFinite(parsedTsa))
                {
                    loaded.TextSharpenAmount = Math.Clamp(parsedTsa, 0.0, 2.0);
                }

                if (TryGetPropertyIgnoreCase(root, "documentBookmarks", out JsonElement bookmarksEl) &&
                    bookmarksEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty docProp in bookmarksEl.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(docProp.Name) || docProp.Value.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        List<SavedBookmarkItem> list = new();
                        foreach (JsonElement itemEl in docProp.Value.EnumerateArray())
                        {
                            if (itemEl.ValueKind == JsonValueKind.Object &&
                                TryGetPropertyIgnoreCase(itemEl, "pageIndex", out JsonElement pIdxEl) &&
                                pIdxEl.ValueKind == JsonValueKind.Number &&
                                pIdxEl.TryGetInt32(out int pIdx) && pIdx >= 0)
                            {
                                string? customTitle = null;
                                if (TryGetPropertyIgnoreCase(itemEl, "customTitle", out JsonElement titleEl) &&
                                    titleEl.ValueKind == JsonValueKind.String)
                                {
                                    customTitle = titleEl.GetString();
                                }

                                list.Add(new SavedBookmarkItem
                                {
                                    PageIndex = pIdx,
                                    CustomTitle = string.IsNullOrWhiteSpace(customTitle) ? null : customTitle.Trim()
                                });
                            }
                        }

                        if (list.Count > 0)
                        {
                            loaded.DocumentBookmarks[docProp.Name] = list;
                        }
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "documentStates", out JsonElement statesEl) &&
                    statesEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty docProp in statesEl.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(docProp.Name) || docProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        int pIdx = 0;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "pageIndex", out JsonElement pEl) &&
                            pEl.ValueKind == JsonValueKind.Number && pEl.TryGetInt32(out int parsedP))
                        {
                            pIdx = Math.Max(0, parsedP);
                        }

                        double? zoomFactor = null;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "zoomFactor", out JsonElement zEl) &&
                            zEl.ValueKind == JsonValueKind.Number && zEl.TryGetDouble(out double parsedZ) &&
                            double.IsFinite(parsedZ))
                        {
                            zoomFactor = parsedZ;
                        }

                        DateTime lastOpened = DateTime.UtcNow;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "lastOpenedUtc", out JsonElement dtEl) &&
                            dtEl.ValueKind == JsonValueKind.String &&
                            DateTime.TryParse(dtEl.GetString(), out DateTime parsedDt))
                        {
                            lastOpened = parsedDt;
                        }

                        ViewMode? viewMode = null;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "viewMode", out JsonElement vmEl) &&
                            vmEl.ValueKind == JsonValueKind.String &&
                            Enum.TryParse(vmEl.GetString(), ignoreCase: true, out ViewMode parsedVm))
                        {
                            viewMode = parsedVm;
                        }

                        bool hasCustomView = false;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "hasCustomViewSettings", out JsonElement hcvEl) &&
                            (hcvEl.ValueKind == JsonValueKind.True || hcvEl.ValueKind == JsonValueKind.False))
                        {
                            hasCustomView = hcvEl.GetBoolean();
                        }

                        double? winWidth = null;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "windowWidthDip", out JsonElement wwEl) &&
                            wwEl.ValueKind == JsonValueKind.Number && wwEl.TryGetDouble(out double parsedWw) &&
                            double.IsFinite(parsedWw) && parsedWw >= 300.0)
                        {
                            winWidth = parsedWw;
                        }

                        double? winHeight = null;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "windowHeightDip", out JsonElement whEl) &&
                            whEl.ValueKind == JsonValueKind.Number && whEl.TryGetDouble(out double parsedWh) &&
                            double.IsFinite(parsedWh) && parsedWh >= 200.0)
                        {
                            winHeight = parsedWh;
                        }

                        bool? isWinMax = null;
                        if (TryGetPropertyIgnoreCase(docProp.Value, "isWindowMaximized", out JsonElement wmEl) &&
                            (wmEl.ValueKind == JsonValueKind.True || wmEl.ValueKind == JsonValueKind.False))
                        {
                            isWinMax = wmEl.GetBoolean();
                        }

                        loaded.DocumentStates[docProp.Name] = new SavedDocumentState
                        {
                            PageIndex = pIdx,
                            ZoomFactor = hasCustomView ? zoomFactor : null,
                            ViewMode = hasCustomView ? viewMode : null,
                            HasCustomViewSettings = hasCustomView,
                            LastOpenedUtc = lastOpened,
                            WindowWidthDip = winWidth,
                            WindowHeightDip = winHeight,
                            IsWindowMaximized = isWinMax
                        };
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "pinnedFiles", out JsonElement pinnedEl) &&
                    pinnedEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement pinnedPathEl in pinnedEl.EnumerateArray())
                    {
                        if (pinnedPathEl.ValueKind == JsonValueKind.String)
                        {
                            string? path = pinnedPathEl.GetString();
                            if (!string.IsNullOrWhiteSpace(path) &&
                                !loaded.PinnedFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
                            {
                                loaded.PinnedFiles.Add(path);
                                if (loaded.PinnedFiles.Count >= MaxPinnedFiles)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "showRecentFiles", out JsonElement showRecentEl) &&
                    (showRecentEl.ValueKind == JsonValueKind.True || showRecentEl.ValueKind == JsonValueKind.False))
                {
                    loaded.ShowRecentFiles = showRecentEl.GetBoolean();
                }

                if (TryGetPropertyIgnoreCase(root, "recentFiles", out JsonElement recentEl) &&
                    recentEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement recentPathEl in recentEl.EnumerateArray())
                    {
                        if (recentPathEl.ValueKind == JsonValueKind.String)
                        {
                            string? path = recentPathEl.GetString();
                            if (!string.IsNullOrWhiteSpace(path) &&
                                !loaded.RecentFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
                            {
                                loaded.RecentFiles.Add(path);
                                if (loaded.RecentFiles.Count >= MaxRecentFiles)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }

                if (loaded.RecentFiles.Count == 0)
                {
                    if (!string.IsNullOrWhiteSpace(loaded.LastOpenedFilePath) && File.Exists(loaded.LastOpenedFilePath))
                    {
                        loaded.RecentFiles.Add(loaded.LastOpenedFilePath);
                    }

                    foreach (KeyValuePair<string, SavedDocumentState> kvp in loaded.DocumentStates
                        .Where(k => !string.IsNullOrWhiteSpace(k.Key) && File.Exists(k.Key))
                        .OrderByDescending(k => k.Value.LastOpenedUtc))
                    {
                        if (!loaded.RecentFiles.Contains(kvp.Key, StringComparer.OrdinalIgnoreCase))
                        {
                            loaded.RecentFiles.Add(kvp.Key);
                            if (loaded.RecentFiles.Count >= MaxRecentFiles)
                            {
                                break;
                            }
                        }
                    }
                }

                Settings = loaded;
                if (hasLegacyKey)
                {
                    SaveInternal();
                }
            }
            catch (Exception ex)
            {
                DiagnosticLogService.Instance.LogWarning("SettingsService", "Failed to load settings.json; resetting to defaults", ex);
                Settings = new AppSettings();
            }
        }
    }

    /// <inheritdoc/>
    public void Save()
    {
        lock (_syncLock)
        {
            SaveInternal();
        }
    }

    /// <inheritdoc/>
    public void Update(Action<AppSettings> updateAction)
    {
        ArgumentNullException.ThrowIfNull(updateAction);
        lock (_syncLock)
        {
            updateAction(Settings);
            SaveInternal();
        }
    }

    private void SaveInternal()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using MemoryStream ms = new();
            using (Utf8JsonWriter writer = new(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("theme", Settings.Theme.ToString());
                writer.WriteString("defaultViewMode", Settings.DefaultViewMode.ToString());
                writer.WriteNumber("defaultZoomIndex", Math.Clamp(Settings.DefaultZoomIndex, 0, 2));
                if (Settings.DefaultTouchDrawing.HasValue)
                {
                    writer.WriteBoolean("defaultTouchDrawingOverride", Settings.DefaultTouchDrawing.Value);
                }
                writer.WriteBoolean("penButtonAlwaysEraser", Settings.PenButtonAlwaysEraser);
                writer.WriteString("defaultOpenBehavior", Settings.DefaultOpenBehavior.ToString());
                writer.WriteBoolean("reopenLastDocument", Settings.ReopenLastDocument);
                if (!string.IsNullOrWhiteSpace(Settings.LastOpenedFilePath))
                {
                    writer.WriteString("lastOpenedFilePath", Settings.LastOpenedFilePath);
                }
                else
                {
                    writer.WriteNull("lastOpenedFilePath");
                }

                writer.WriteNumber("lastOpenedPageIndex", Math.Max(0, Settings.LastOpenedPageIndex));
                WriteLastOpenedTabsJson(writer, Settings.LastOpenedTabs);
                writer.WriteNumber("lastOpenedTabIndex", Math.Max(0, Settings.LastOpenedTabIndex));
                writer.WriteBoolean("isSidebarOpen", Settings.IsSidebarOpen);
                writer.WriteNumber("sidebarWidth", Math.Round(Math.Clamp(Settings.SidebarWidth, 220.0, 480.0), 1));
                writer.WriteString("appLanguage", Settings.AppLanguage ?? string.Empty);
                writer.WriteBoolean("enableAiBetaTranslations", Settings.EnableAiBetaTranslations);
                writer.WriteBoolean("rememberDocumentPage", Settings.RememberDocumentPage);
                writer.WriteBoolean("saveDocumentViewSettings", Settings.SaveDocumentViewSettings);
                writer.WriteBoolean("rememberDocumentWindowBounds", Settings.RememberDocumentWindowBounds);
                writer.WriteNumber("textSharpenAmount", Math.Round(Math.Clamp(Settings.TextSharpenAmount, 0.0, 2.0), 3));
                writer.WriteBoolean("showRecentFiles", Settings.ShowRecentFiles);
                WritePinnedFilesJson(writer, Settings.PinnedFiles);
                WriteDocumentBookmarksJson(writer, Settings.DocumentBookmarks);
                WriteDocumentStatesJson(writer, Settings.DocumentStates);
                WriteRecentFilesJson(writer, Settings.RecentFiles);
                writer.WriteEndObject();
            }

            byte[] payload = ms.ToArray();
            string tempPath = SettingsFilePath + ".tmp";
            File.WriteAllBytes(tempPath, payload);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            try
            {
                using MemoryStream ms = new();
                using (Utf8JsonWriter writer = new(ms, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("theme", Settings.Theme.ToString());
                    writer.WriteString("defaultViewMode", Settings.DefaultViewMode.ToString());
                    writer.WriteNumber("defaultZoomIndex", Math.Clamp(Settings.DefaultZoomIndex, 0, 2));
                    if (Settings.DefaultTouchDrawing.HasValue)
                    {
                        writer.WriteBoolean("defaultTouchDrawingOverride", Settings.DefaultTouchDrawing.Value);
                    }
                    writer.WriteBoolean("penButtonAlwaysEraser", Settings.PenButtonAlwaysEraser);
                    writer.WriteString("defaultOpenBehavior", Settings.DefaultOpenBehavior.ToString());
                    writer.WriteBoolean("reopenLastDocument", Settings.ReopenLastDocument);
                    if (!string.IsNullOrWhiteSpace(Settings.LastOpenedFilePath))
                    {
                        writer.WriteString("lastOpenedFilePath", Settings.LastOpenedFilePath);
                    }
                    else
                    {
                        writer.WriteNull("lastOpenedFilePath");
                    }

                    writer.WriteNumber("lastOpenedPageIndex", Math.Max(0, Settings.LastOpenedPageIndex));
                    WriteLastOpenedTabsJson(writer, Settings.LastOpenedTabs);
                    writer.WriteNumber("lastOpenedTabIndex", Math.Max(0, Settings.LastOpenedTabIndex));
                    writer.WriteBoolean("isSidebarOpen", Settings.IsSidebarOpen);
                    writer.WriteNumber("sidebarWidth", Math.Round(Math.Clamp(Settings.SidebarWidth, 220.0, 480.0), 1));
                    writer.WriteString("appLanguage", Settings.AppLanguage ?? string.Empty);
                    writer.WriteBoolean("enableAiBetaTranslations", Settings.EnableAiBetaTranslations);
                    writer.WriteBoolean("rememberDocumentPage", Settings.RememberDocumentPage);
                    writer.WriteBoolean("saveDocumentViewSettings", Settings.SaveDocumentViewSettings);
                    writer.WriteBoolean("rememberDocumentWindowBounds", Settings.RememberDocumentWindowBounds);
                    writer.WriteNumber("textSharpenAmount", Math.Round(Math.Clamp(Settings.TextSharpenAmount, 0.0, 2.0), 3));
                    writer.WriteBoolean("showRecentFiles", Settings.ShowRecentFiles);
                    WritePinnedFilesJson(writer, Settings.PinnedFiles);
                    WriteDocumentBookmarksJson(writer, Settings.DocumentBookmarks);
                    WriteDocumentStatesJson(writer, Settings.DocumentStates);
                    WriteRecentFilesJson(writer, Settings.RecentFiles);
                    writer.WriteEndObject();
                }

                File.WriteAllBytes(SettingsFilePath, ms.ToArray());
            }
            catch
            {
                DiagnosticLogService.Instance.LogWarning("SettingsService", "Failed to save settings.json", ex);
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetDocumentState(string filePath, out SavedDocumentState? state)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            state = null;
            return false;
        }

        lock (_syncLock)
        {
            return Settings.DocumentStates.TryGetValue(filePath, out state);
        }
    }

    /// <inheritdoc/>
    public void UpdateDocumentState(
        string filePath,
        int? pageIndex,
        double? zoomFactor,
        ViewMode? viewMode = null,
        bool? hasCustomViewSettings = null,
        double? windowWidthDip = null,
        double? windowHeightDip = null,
        bool? isWindowMaximized = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (_syncLock)
        {
            if (!Settings.DocumentStates.TryGetValue(filePath, out SavedDocumentState? state) || state is null)
            {
                state = new SavedDocumentState();
                Settings.DocumentStates[filePath] = state;
            }

            if (pageIndex.HasValue)
            {
                state.PageIndex = Math.Max(0, pageIndex.Value);
            }

            if (hasCustomViewSettings.HasValue)
            {
                state.HasCustomViewSettings = hasCustomViewSettings.Value;
            }

            if (zoomFactor.HasValue && double.IsFinite(zoomFactor.Value))
            {
                state.ZoomFactor = zoomFactor.Value;
            }

            if (viewMode.HasValue)
            {
                state.ViewMode = viewMode.Value;
            }

            if (windowWidthDip.HasValue && double.IsFinite(windowWidthDip.Value) && windowWidthDip.Value >= 300.0)
            {
                state.WindowWidthDip = Math.Round(windowWidthDip.Value, 1);
            }

            if (windowHeightDip.HasValue && double.IsFinite(windowHeightDip.Value) && windowHeightDip.Value >= 200.0)
            {
                state.WindowHeightDip = Math.Round(windowHeightDip.Value, 1);
            }

            if (isWindowMaximized.HasValue)
            {
                state.IsWindowMaximized = isWindowMaximized.Value;
            }

            state.LastOpenedUtc = DateTime.UtcNow;
            PruneDocumentStates(Settings.DocumentStates);
            SaveInternal();
        }
    }

    /// <summary>
    /// Trims the in-memory per-document state dictionary to the most recently opened entries
    /// so memory usage and <c>settings.json</c> stay bounded even after opening thousands of PDFs.
    /// </summary>
    /// <param name="documentStates">Document states dictionary to prune in place.</param>
    /// <param name="maxEntries">Maximum entries to retain.</param>
    internal static void PruneDocumentStates(Dictionary<string, SavedDocumentState> documentStates, int maxEntries = 200)
    {
        if (documentStates.Count <= maxEntries)
        {
            return;
        }

        List<string> keysToRemove = documentStates
            .OrderByDescending(kvp => kvp.Value.LastOpenedUtc)
            .Skip(maxEntries)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (string key in keysToRemove)
        {
            documentStates.Remove(key);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetRecentFiles()
    {
        lock (_syncLock)
        {
            return [.. Settings.RecentFiles];
        }
    }

    /// <inheritdoc/>
    public void AddRecentFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string normalized = Path.GetFullPath(filePath);
        lock (_syncLock)
        {
            Settings.RecentFiles.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
            Settings.RecentFiles.Insert(0, normalized);
            if (Settings.RecentFiles.Count > MaxRecentFiles)
            {
                Settings.RecentFiles.RemoveRange(MaxRecentFiles, Settings.RecentFiles.Count - MaxRecentFiles);
            }

            SaveInternal();
        }
    }

    /// <inheritdoc/>
    public void RemoveRecentFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (_syncLock)
        {
            int removed = Settings.RecentFiles.RemoveAll(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveInternal();
            }
        }
    }

    /// <inheritdoc/>
    public void ClearRecentFiles()
    {
        lock (_syncLock)
        {
            if (Settings.RecentFiles.Count > 0)
            {
                Settings.RecentFiles.Clear();
                SaveInternal();
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetPinnedFiles()
    {
        lock (_syncLock)
        {
            return [.. Settings.PinnedFiles];
        }
    }

    /// <inheritdoc/>
    public bool TryPinFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        string normalized = Path.GetFullPath(filePath);
        lock (_syncLock)
        {
            if (Settings.PinnedFiles.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (Settings.PinnedFiles.Count >= MaxPinnedFiles)
            {
                return false;
            }

            Settings.PinnedFiles.Add(normalized);
            SaveInternal();
            return true;
        }
    }

    /// <inheritdoc/>
    public void UnpinFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (_syncLock)
        {
            int removed = Settings.PinnedFiles.RemoveAll(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveInternal();
            }
        }
    }

    /// <inheritdoc/>
    public void ReorderPinnedFile(string filePath, int newIndex)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (_syncLock)
        {
            int oldIndex = Settings.PinnedFiles.FindIndex(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
            if (oldIndex < 0)
            {
                return;
            }

            int clamped = Math.Clamp(newIndex, 0, Settings.PinnedFiles.Count - 1);
            if (oldIndex == clamped)
            {
                return;
            }

            string item = Settings.PinnedFiles[oldIndex];
            Settings.PinnedFiles.RemoveAt(oldIndex);
            Settings.PinnedFiles.Insert(clamped, item);
            SaveInternal();
        }
    }

    private static void WritePinnedFilesJson(Utf8JsonWriter writer, List<string>? pinnedFiles)
    {
        writer.WritePropertyName("pinnedFiles");
        writer.WriteStartArray();
        if (pinnedFiles is not null)
        {
            foreach (string path in pinnedFiles.Where(p => !string.IsNullOrWhiteSpace(p)).Take(MaxPinnedFiles))
            {
                writer.WriteStringValue(path);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteLastOpenedTabsJson(Utf8JsonWriter writer, List<SavedOpenTab>? tabs)
    {
        writer.WritePropertyName("lastOpenedTabs");
        writer.WriteStartArray();
        if (tabs is not null)
        {
            foreach (SavedOpenTab tab in tabs.Where(t => !string.IsNullOrWhiteSpace(t.FilePath)))
            {
                writer.WriteStartObject();
                writer.WriteString("filePath", tab.FilePath);
                writer.WriteNumber("pageIndex", Math.Max(0, tab.PageIndex));
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteRecentFilesJson(Utf8JsonWriter writer, List<string>? recentFiles)
    {
        writer.WritePropertyName("recentFiles");
        writer.WriteStartArray();
        if (recentFiles is not null)
        {
            foreach (string path in recentFiles.Where(p => !string.IsNullOrWhiteSpace(p)).Take(MaxRecentFiles))
            {
                writer.WriteStringValue(path);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteDocumentBookmarksJson(Utf8JsonWriter writer, Dictionary<string, List<SavedBookmarkItem>>? documentBookmarks)
    {
        writer.WritePropertyName("documentBookmarks");
        writer.WriteStartObject();
        if (documentBookmarks is not null)
        {
            foreach (KeyValuePair<string, List<SavedBookmarkItem>> kvp in documentBookmarks)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value is not { Count: > 0 })
                {
                    continue;
                }

                writer.WritePropertyName(kvp.Key);
                writer.WriteStartArray();
                for (int i = 0; i < kvp.Value.Count; i++)
                {
                    SavedBookmarkItem item = kvp.Value[i];
                    writer.WriteStartObject();
                    writer.WriteNumber("pageIndex", Math.Max(0, item.PageIndex));
                    if (!string.IsNullOrWhiteSpace(item.CustomTitle))
                    {
                        writer.WriteString("customTitle", item.CustomTitle.Trim());
                    }
                    else
                    {
                        writer.WriteNull("customTitle");
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteDocumentStatesJson(Utf8JsonWriter writer, Dictionary<string, SavedDocumentState>? documentStates)
    {
        writer.WritePropertyName("documentStates");
        writer.WriteStartObject();
        if (documentStates is not null)
        {
            var ordered = documentStates
                .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key))
                .OrderByDescending(kvp => kvp.Value.LastOpenedUtc)
                .Take(200);

            foreach (KeyValuePair<string, SavedDocumentState> kvp in ordered)
            {
                writer.WritePropertyName(kvp.Key);
                writer.WriteStartObject();
                writer.WriteNumber("pageIndex", Math.Max(0, kvp.Value.PageIndex));
                writer.WriteBoolean("hasCustomViewSettings", kvp.Value.HasCustomViewSettings);
                if (kvp.Value.HasCustomViewSettings && kvp.Value.ZoomFactor is { } z && double.IsFinite(z))
                {
                    writer.WriteNumber("zoomFactor", Math.Round(z, 4));
                }
                else
                {
                    writer.WriteNull("zoomFactor");
                }

                if (kvp.Value.HasCustomViewSettings && kvp.Value.ViewMode is { } vm)
                {
                    writer.WriteString("viewMode", vm.ToString());
                }
                else
                {
                    writer.WriteNull("viewMode");
                }

                if (kvp.Value.WindowWidthDip is { } ww && double.IsFinite(ww))
                {
                    writer.WriteNumber("windowWidthDip", Math.Round(ww, 1));
                }

                if (kvp.Value.WindowHeightDip is { } wh && double.IsFinite(wh))
                {
                    writer.WriteNumber("windowHeightDip", Math.Round(wh, 1));
                }

                if (kvp.Value.IsWindowMaximized is { } wm)
                {
                    writer.WriteBoolean("isWindowMaximized", wm);
                }

                writer.WriteString("lastOpenedUtc", kvp.Value.LastOpenedUtc.ToString("o"));
                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject();
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
