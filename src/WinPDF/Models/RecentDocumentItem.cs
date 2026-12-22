using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using WinPDF.Helpers;

namespace WinPDF.Models;

/// <summary>
/// Identifies the storage origin of a recent document for displaying a contextual icon.
/// </summary>
public enum DocumentLocationKind
{
    /// <summary>Local disk folder.</summary>
    Local,

    /// <summary>Microsoft OneDrive synced folder.</summary>
    OneDrive,

    /// <summary>Google Drive synced folder.</summary>
    GoogleDrive,

    /// <summary>Dropbox synced folder.</summary>
    Dropbox,

    /// <summary>Apple iCloud Drive synced folder.</summary>
    ICloud,

    /// <summary>UNC or mapped network drive.</summary>
    Network
}

/// <summary>
/// View model representing a single recent PDF card on the Home screen.
/// </summary>
public sealed partial class RecentDocumentItem : ObservableObject
{
    /// <summary>
    /// Gets or sets the absolute path to the PDF file.
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the display title (file name without extension).
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the immediate containing folder name shown on the card.
    /// </summary>
    public string LocationLabel { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the full directory path shown in the location tooltip.
    /// </summary>
    public string DirectoryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the detected storage origin kind.
    /// </summary>
    public DocumentLocationKind LocationKind { get; set; }

    /// <summary>
    /// Gets the localized tooltip describing the storage provider or origin shown when hovering the icon.
    /// </summary>
    public string LocationProviderTooltip => LocationKind switch
    {
        DocumentLocationKind.OneDrive => "OneDrive",
        DocumentLocationKind.GoogleDrive => "Google Drive",
        DocumentLocationKind.Dropbox => "Dropbox",
        DocumentLocationKind.ICloud => "iCloud Drive",
        DocumentLocationKind.Network => ResourceStrings.Get(ResourceKeys.HomeLocationNetwork),
        _ => ResourceStrings.Get(ResourceKeys.HomeLocationLocal)
    };

    /// <summary>Gets a value indicating whether the file is in OneDrive.</summary>
    public bool IsOneDrive => LocationKind == DocumentLocationKind.OneDrive;

    /// <summary>Gets a value indicating whether the file is in Google Drive.</summary>
    public bool IsGoogleDrive => LocationKind == DocumentLocationKind.GoogleDrive;

    /// <summary>Gets a value indicating whether the file is in Dropbox.</summary>
    public bool IsDropbox => LocationKind == DocumentLocationKind.Dropbox;

    /// <summary>Gets a value indicating whether the file is in iCloud Drive.</summary>
    public bool IsICloud => LocationKind == DocumentLocationKind.ICloud;

    /// <summary>Gets a value indicating whether the file is on a network share or mapped drive.</summary>
    public bool IsNetwork => LocationKind == DocumentLocationKind.Network;

    /// <summary>Gets a value indicating whether the file is in a local folder.</summary>
    public bool IsLocal => LocationKind == DocumentLocationKind.Local;

    /// <summary>
    /// Gets a value indicating whether the document resides in cloud or network storage.
    /// </summary>
    public bool IsCloudOrRemote => LocationKind != DocumentLocationKind.Local;

    /// <summary>
    /// Gets or sets a value indicating whether this document is pinned to Favorites.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinGlyph))]
    [NotifyPropertyChangedFor(nameof(PinTooltip))]
    public partial bool IsPinned { get; set; }

    /// <summary>
    /// Gets the Segoe Fluent Icons glyph for the pin/unpin button.
    /// </summary>
    public string PinGlyph => IsPinned ? "\uE77A" : "\uE718";

    /// <summary>
    /// Gets the localized tooltip for the pin/unpin button.
    /// </summary>
    public string PinTooltip => ResourceStrings.Get(IsPinned ? ResourceKeys.HomeUnpinTooltip : ResourceKeys.HomePinTooltip);

    /// <summary>
    /// Gets the localized tooltip for the remove-from-recent button.
    /// </summary>
    public string RemoveTooltip => ResourceStrings.Get(IsPinned ? ResourceKeys.HomeUnpinTooltip : ResourceKeys.HomeRemoveRecentTooltip);

    /// <summary>
    /// Gets or sets the zero-based last opened page index used for preview rendering.
    /// </summary>
    public int LastPageIndex { get; set; }

    /// <summary>
    /// Gets or sets the decoded thumbnail image source while the Home screen is visible.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    public partial ImageSource? ThumbnailImage { get; set; }

    /// <summary>
    /// Gets a value indicating whether a thumbnail image is currently loaded.
    /// </summary>
    public bool HasThumbnail => ThumbnailImage is not null;

    /// <summary>
    /// Builds a <see cref="RecentDocumentItem"/> from a file path and optional last viewed page index.
    /// </summary>
    /// <param name="filePath">Full path to the PDF file.</param>
    /// <param name="lastPageIndex">Zero-based last viewed page index.</param>
    /// <returns>The populated <see cref="RecentDocumentItem"/>.</returns>
    public static RecentDocumentItem FromPath(string filePath, int lastPageIndex)
    {
        string title = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = Path.GetFileName(filePath);
        }

        string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        DocumentLocationKind kind = DetectLocationKind(filePath, out string label);
        if (string.IsNullOrWhiteSpace(label))
        {
            label = dir;
        }

        return new RecentDocumentItem
        {
            FilePath = filePath,
            Title = title,
            LocationLabel = label,
            DirectoryPath = dir,
            LocationKind = kind,
            LastPageIndex = Math.Max(0, lastPageIndex)
        };
    }

    /// <summary>
    /// Detects whether <paramref name="filePath"/> lives in a cloud-synced or network location
    /// and returns only the immediate containing folder name for UI display.
    /// </summary>
    /// <param name="filePath">Full file path to inspect.</param>
    /// <param name="displayLabel">Immediate containing folder name for UI display.</param>
    /// <returns>The detected <see cref="DocumentLocationKind"/>.</returns>
    public static DocumentLocationKind DetectLocationKind(string filePath, out string displayLabel)
    {
        string dir = Path.GetDirectoryName(filePath) ?? filePath;
        displayLabel = GetImmediateFolderName(dir);

        if (dir.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return DocumentLocationKind.Network;
        }

        string[] envOneDrives =
        [
            Environment.GetEnvironmentVariable("OneDriveCommercial") ?? string.Empty,
            Environment.GetEnvironmentVariable("OneDriveConsumer") ?? string.Empty,
            Environment.GetEnvironmentVariable("OneDrive") ?? string.Empty
        ];

        foreach (string root in envOneDrives)
        {
            if (!string.IsNullOrWhiteSpace(root) &&
                dir.StartsWith(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return DocumentLocationKind.OneDrive;
            }
        }

        string[] segments = dir.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Contains("OneDrive", StringComparison.OrdinalIgnoreCase))
            {
                return DocumentLocationKind.OneDrive;
            }

            if (seg.Equals("Google Drive", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("My Drive", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("Meu Drive", StringComparison.OrdinalIgnoreCase))
            {
                return DocumentLocationKind.GoogleDrive;
            }

            if (seg.Contains("Dropbox", StringComparison.OrdinalIgnoreCase))
            {
                return DocumentLocationKind.Dropbox;
            }

            if (seg.Equals("iCloudDrive", StringComparison.OrdinalIgnoreCase) ||
                seg.Contains("iCloud Drive", StringComparison.OrdinalIgnoreCase))
            {
                return DocumentLocationKind.ICloud;
            }
        }

        try
        {
            string? rootPath = Path.GetPathRoot(dir);
            if (!string.IsNullOrWhiteSpace(rootPath))
            {
                DriveInfo drive = new(rootPath);
                if (drive.DriveType == DriveType.Network)
                {
                    return DocumentLocationKind.Network;
                }
            }
        }
        catch
        {
        }

        return DocumentLocationKind.Local;
    }

    private static string GetImmediateFolderName(string dir)
    {
        string trimmed = dir.TrimEnd('\\', '/');
        string folderName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(folderName) ? trimmed : folderName;
    }
}
