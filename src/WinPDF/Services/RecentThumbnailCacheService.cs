using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WinPDF.Services;

/// <summary>
/// Disk-backed JPEG thumbnail cache for the Home screen recent documents grid.
/// Keeps idle RAM at 0 MB while avoiding repeated PDFium rasterization and cloud placeholder downloads.
/// </summary>
public sealed class RecentThumbnailCacheService
{
    private const int MaxCachedFiles = 32;
    private const uint FileAttributeRecallOnDataAccess = 0x00400000;
    private const uint FileAttributeRecallOnOpen = 0x00040000;

    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="RecentThumbnailCacheService"/> class.
    /// </summary>
    public RecentThumbnailCacheService()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _cacheDirectory = Path.Combine(localAppData, "WinPDF", "thumbcache");
    }

    /// <summary>
    /// Checks whether a file is an un-hydrated cloud placeholder (e.g., OneDrive Files On-Demand)
    /// so we avoid triggering a download purely to render a preview thumbnail.
    /// </summary>
    /// <param name="filePath">Full file path to inspect.</param>
    /// <returns><see langword="true"/> if reading the file would recall it from cloud storage.</returns>
    public static bool IsCloudPlaceholderOnly(string filePath)
    {
        try
        {
            uint attrs = (uint)File.GetAttributes(filePath);
            return (attrs & (uint)System.IO.FileAttributes.Offline) != 0 ||
                   (attrs & FileAttributeRecallOnDataAccess) != 0 ||
                   (attrs & FileAttributeRecallOnOpen) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the absolute path to a cached JPEG thumbnail for the specified PDF and page,
    /// rendering and caching it on first access if the file is locally available.
    /// </summary>
    /// <param name="filePath">Full path to the PDF file.</param>
    /// <param name="pageIndex">Zero-based page index to preview.</param>
    /// <param name="maxWidthPx">Maximum thumbnail width in pixels.</param>
    /// <param name="maxHeightPx">Maximum thumbnail height in pixels.</param>
    /// <param name="pdfService">PDF engine service used when generating a missing thumbnail.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>Path to the cached JPEG file, or <see langword="null"/> if unavailable.</returns>
    public async Task<string?> GetOrRenderThumbnailPathAsync(
        string filePath,
        int pageIndex,
        int maxWidthPx,
        int maxHeightPx,
        IPdfService pdfService,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || IsCloudPlaceholderOnly(filePath))
        {
            return null;
        }

        long lastWriteTicks;
        try
        {
            lastWriteTicks = File.GetLastWriteTimeUtc(filePath).Ticks;
        }
        catch
        {
            return null;
        }

        string cachePath = ComputeCacheFilePath(filePath, lastWriteTicks, pageIndex, maxWidthPx);
        if (File.Exists(cachePath))
        {
            try
            {
                File.SetLastAccessTimeUtc(cachePath, DateTime.UtcNow);
            }
            catch
            {
            }

            return cachePath;
        }

        PdfRenderedThumbnail? rendered = await pdfService.RenderFileThumbnailAsync(
            filePath,
            pageIndex,
            maxWidthPx,
            maxHeightPx,
            cancellationToken).ConfigureAwait(false);

        if (rendered is null || rendered.Width <= 0 || rendered.Height <= 0 || rendered.BgraPixels.Length == 0)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            string tempPath = cachePath + ".tmp";

            using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, fs.AsRandomAccessStream());
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    (uint)rendered.Width,
                    (uint)rendered.Height,
                    96.0,
                    96.0,
                    rendered.BgraPixels);
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
                await encoder.FlushAsync();
            }

            File.Move(tempPath, cachePath, overwrite: true);
            PruneCacheDirectory();
            return cachePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private string ComputeCacheFilePath(string filePath, long lastWriteTicks, int pageIndex, int maxWidthPx)
    {
        string normalized = Path.GetFullPath(filePath).ToUpperInvariant();
        string rawKey = $"{normalized}|{lastWriteTicks}|{pageIndex}|{maxWidthPx}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        string hex = Convert.ToHexString(hash).ToLowerInvariant()[..24];
        return Path.Combine(_cacheDirectory, $"{hex}.jpg");
    }

    private void PruneCacheDirectory()
    {
        try
        {
            DirectoryInfo dir = new(_cacheDirectory);
            if (!dir.Exists)
            {
                return;
            }

            List<FileInfo> files = dir.EnumerateFiles("*.jpg")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            for (int i = MaxCachedFiles; i < files.Count; i++)
            {
                try
                {
                    files[i].Delete();
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}
