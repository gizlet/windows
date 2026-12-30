namespace Gizlet.Core.Flash;

/// <summary>
/// Validates that a raw disk image path points to an existing regular file on a local drive
/// (not a relative path, UNC / <c>\\wsl$</c> path, mapped network drive, directory, or symlink /
/// reparse point). Shared by <see cref="OsImages.LocalAsync"/> (fail-fast before hashing and UAC)
/// and the elevated flash helper (trust-boundary enforcement).
/// </summary>
public static class LocalImagePath
{
    /// <summary>Validates <paramref name="path"/> and throws <see cref="GizletError.ImageNotLocal"/> or <see cref="GizletError.ImageNotRegularFile"/> if unsupported.</summary>
    public static void Validate(string path) => Validate(path, isNetworkDrive: null);

    internal static void Validate(string path, Func<string, bool>? isNetworkDrive)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(path))
        {
            throw new GizletException(GizletError.ImageNotLocal, "image path must be a local file");
        }

        if (isNetworkDrive is not null ? isNetworkDrive(path) : IsWindowsNetworkDrive(path))
        {
            throw new GizletException(GizletError.ImageNotLocal, "image path is on a network drive");
        }

        var info = new FileInfo(path);
        if (!info.Exists
            || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || info.Attributes.HasFlag(FileAttributes.Directory)
            || info.LinkTarget is not null)
        {
            throw new GizletException(GizletError.ImageNotRegularFile, "image is not a regular file");
        }
    }

    static bool IsWindowsNetworkDrive(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var root = Path.GetPathRoot(path);
        if (root is not { Length: >= 2 } || !char.IsAsciiLetter(root[0]) || root[1] != ':') return false;
        try
        {
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            return false;
        }
    }
}
