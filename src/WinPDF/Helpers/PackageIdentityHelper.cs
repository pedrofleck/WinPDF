using System.Runtime.InteropServices;

namespace WinPDF.Helpers;

/// <summary>
/// Detects whether the current process is running with an MSIX package identity
/// (Microsoft Store or sideloaded MSIX) versus unpackaged desktop execution.
/// </summary>
public static partial class PackageIdentityHelper
{
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Lazy<bool> s_isPackaged = new(DetectPackageIdentity);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentPackageFullName", SetLastError = false)]
    private static partial int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

    /// <summary>
    /// Gets a value indicating whether the current process has an active MSIX package identity.
    /// </summary>
    public static bool IsPackaged => s_isPackaged.Value;

    private static bool DetectPackageIdentity()
    {
        try
        {
            uint length = 0;
            int result = GetCurrentPackageFullName(ref length, IntPtr.Zero);
            return result == 0 || result == ErrorInsufficientBuffer;
        }
        catch
        {
            return false;
        }
    }
}
