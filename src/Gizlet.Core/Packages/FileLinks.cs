using System.Runtime.InteropServices;

namespace Gizlet.Core.Packages;

/// <summary>
/// Creates zero-copy hard links on Windows NTFS (<c>CreateHardLinkW</c>) when reusing verified
/// asset files, falling back to a regular file copy across volumes, on FAT32/exFAT, or on non-Windows
/// hosts running unit tests.
/// </summary>
internal static partial class FileLinks
{
    /// <summary>Optional hook for unit tests to observe or simulate link failures.</summary>
    internal static Func<string, string, bool>? TryLinkOverride { get; set; }

    public static void LinkOrCopy(string existingSource, string newDestination)
    {
        if (TryLinkOverride is { } hook)
        {
            if (hook(existingSource, newDestination)) return;
            File.Copy(existingSource, newDestination, overwrite: false);
            return;
        }
        if (OperatingSystem.IsWindows() && CreateHardLink(newDestination, existingSource, 0))
        {
            return;
        }
        File.Copy(existingSource, newDestination, overwrite: false);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);
}
