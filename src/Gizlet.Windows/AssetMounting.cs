using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Gizlet.Core;
using Gizlet.Core.Assets;
using Microsoft.Win32;

namespace Gizlet.Windows;

/// <summary>
/// Windows local asset mounter for Schema 5 slots:
/// <list type="bullet">
///   <item>Directories: NTFS Directory Junction (<c>FSCTL_SET_REPARSE_POINT</c> / <c>IO_REPARSE_TAG_MOUNT_POINT</c>),
///   which works without administrator privileges on Windows.</item>
///   <item>Single files: tries unprivileged symbolic link first; falls back to read-only copy for
///   ROMs &lt;= 64 MiB (or cross-volume / read-only source), or NTFS hard link for large same-volume
///   non-read-only files, so non-elevated users without Developer Mode never fail to launch.</item>
///   <item>Unmount ONLY removes the junction (<c>Directory.Delete(path, false)</c>) or link/copy and
///   NEVER deletes or modifies source disk files.</item>
/// </list>
/// </summary>
public sealed class WindowsAssetMounter : IAssetMounter
{
    public static WindowsAssetMounter Instance { get; } = new();

    public void MountDirectory(string mountPath, string sourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mountPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);

        var fullMount = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mountPath));
        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        if (!Directory.Exists(fullSource))
            throw new GizletException(GizletError.AssetSlotOffline, fullSource);

        var parent = Path.GetDirectoryName(fullMount);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (Directory.Exists(fullMount))
        {
            if (!PathSafety.IsReparsePointOrSymlink(fullMount))
                throw new GizletException(GizletError.PackageBadAsset, $"Mount path already exists as a real directory: {fullMount}");
            Directory.Delete(fullMount, recursive: false);
        }
        else if (File.Exists(fullMount))
        {
            if (!PathSafety.IsReparsePointOrSymlink(fullMount))
                throw new GizletException(GizletError.PackageBadAsset, $"Mount path already exists as a real file: {fullMount}");
            File.Delete(fullMount);
        }

        CreateDirectoryJunction(fullMount, fullSource);
    }

    public void MountFile(string mountPath, string sourceFile, out bool isCopy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mountPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);

        var fullMount = Path.GetFullPath(mountPath);
        var fullSource = Path.GetFullPath(sourceFile);
        if (!File.Exists(fullSource))
            throw new GizletException(GizletError.AssetSlotOffline, fullSource);

        var parent = Path.GetDirectoryName(fullMount);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (Directory.Exists(fullMount))
            throw new GizletException(GizletError.PackageBadAsset, $"Mount path already exists as a directory: {fullMount}");

        if (File.Exists(fullMount))
        {
            if (PathSafety.IsReparsePointOrSymlink(fullMount))
            {
                File.Delete(fullMount);
            }
            else
            {
                // Only clear ReadOnly if it is not a hard link to a read-only source file, or just delete directly first.
                try
                {
                    File.Delete(fullMount);
                }
                catch (UnauthorizedAccessException)
                {
                    var attrs = File.GetAttributes(fullMount);
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(fullMount, attrs & ~FileAttributes.ReadOnly);
                    File.Delete(fullMount);
                }
            }
        }

        // 1. Prefer unprivileged symbolic link (works without elevation when Developer Mode is enabled; 0 bytes, never mutates source).
        if (Native.CreateSymbolicLink(fullMount, fullSource, Native.SymbolicLinkFlagAllowUnprivilegedCreate))
        {
            isCopy = false;
            return;
        }

        var sourceInfo = new FileInfo(fullSource);
        var sourceIsReadOnly = (sourceInfo.Attributes & FileAttributes.ReadOnly) != 0;

        // 2. For large (> 64 MiB) non-read-only files on the same NTFS volume, try a zero-copy hard link.
        if (sourceInfo.Length > RomCache.MaxCachedRomBytes && !sourceIsReadOnly
            && Native.CreateHardLink(fullMount, fullSource, 0))
        {
            isCopy = false;
            return;
        }

        // 3. Always-safe fallback: read-only copy so non-elevated users never fail and source files stay untouched.
        File.Copy(fullSource, fullMount, overwrite: true);
        try
        {
            File.SetAttributes(fullMount, File.GetAttributes(fullMount) | FileAttributes.ReadOnly);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        isCopy = true;
    }

    public void UnmountDirectory(string mountPath)
    {
        if (string.IsNullOrWhiteSpace(mountPath) || !Directory.Exists(mountPath)) return;
        if (!PathSafety.IsReparsePointOrSymlink(mountPath)) return;
        // CRITICAL: recursive: false unlinks the NTFS junction / symlink without ever touching target files.
        Directory.Delete(mountPath, recursive: false);
    }

    public void UnmountFile(string mountPath, bool wasCopy)
    {
        if (string.IsNullOrWhiteSpace(mountPath) || !File.Exists(mountPath)) return;
        if (PathSafety.IsReparsePointOrSymlink(mountPath))
        {
            File.Delete(mountPath);
            return;
        }
        if (wasCopy)
        {
            var attrs = File.GetAttributes(mountPath);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(mountPath, attrs & ~FileAttributes.ReadOnly);
            File.Delete(mountPath);
            return;
        }
        // Hard link to a non-read-only source file: delete the link entry only (never modify attributes).
        File.Delete(mountPath);
    }

    /// <summary>
    /// Creates an NTFS Directory Junction at <paramref name="junctionPath"/> pointing to
    /// <paramref name="targetDirectory"/> using <c>FSCTL_SET_REPARSE_POINT</c> without admin rights.
    /// </summary>
    public static void CreateDirectoryJunction(string junctionPath, string targetDirectory)
    {
        var fullTarget = Path.GetFullPath(targetDirectory);
        if (fullTarget.Length > 3) fullTarget = Path.TrimEndingDirectorySeparator(fullTarget);
        var buffer = BuildMountPointReparseBuffer(fullTarget);

        Directory.CreateDirectory(junctionPath);
        try
        {
            using var handle = Native.CreateFile(
                junctionPath,
                Native.GenericWrite,
                Native.FileShareRead | Native.FileShareWrite | Native.FileShareDelete,
                0,
                Native.OpenExisting,
                Native.FileFlagBackupSemantics | Native.FileOpenReparsePoint,
                0);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (Native.Ioctl(handle, Native.FsctlSetReparsePoint, buffer, [], out var error) < 0)
                throw new Win32Exception(error);
        }
        catch
        {
            try
            {
                if (Directory.Exists(junctionPath) && !Directory.EnumerateFileSystemEntries(junctionPath).Any())
                    Directory.Delete(junctionPath, recursive: false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Builds the binary <c>REPARSE_DATA_BUFFER</c> payload for <c>IO_REPARSE_TAG_MOUNT_POINT</c>
    /// (<c>0xA0000003</c>). Pure helper so its exact byte framing is unit-testable on any OS.
    /// </summary>
    public static byte[] BuildMountPointReparseBuffer(string fullTargetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullTargetDirectory);
        var printName = fullTargetDirectory.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? fullTargetDirectory[4..]
            : fullTargetDirectory.StartsWith(@"\??\", StringComparison.Ordinal)
                ? fullTargetDirectory[4..]
                : fullTargetDirectory;
        var substituteName = @"\??\" + printName;

        var subBytes = Encoding.Unicode.GetBytes(substituteName);
        var printBytes = Encoding.Unicode.GetBytes(printName);
        if (subBytes.Length > ushort.MaxValue - 2 || printBytes.Length > ushort.MaxValue - 2)
            throw new GizletException(GizletError.PackageBadPath, "Junction target path is too long.");

        // MountPointReparseBuffer: 8-byte fields + SubstituteName + NUL + PrintName + NUL.
        var reparseDataLength = 8 + subBytes.Length + 2 + printBytes.Length + 2;
        var buffer = new byte[8 + reparseDataLength];
        var span = buffer.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], Native.IoReparseTagMountPoint);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], checked((ushort)reparseDataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], 0); // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..10], 0); // SubstituteNameOffset
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..12], checked((ushort)subBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..14], checked((ushort)(subBytes.Length + 2))); // PrintNameOffset
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..16], checked((ushort)printBytes.Length));

        subBytes.CopyTo(span[16..]);
        // Two zero bytes already present at [16 + subBytes.Length .. 16 + subBytes.Length + 2]
        printBytes.CopyTo(span[(16 + subBytes.Length + 2)..]);
        // Two zero bytes already present at tail.
        return buffer;
    }
}

/// <summary>
/// Resolves Windows disk volumes to stable <c>uuid:XXXX-XXXX</c> keys (matching FAT32/exFAT/NTFS
/// volume serial numbers) and human labels, and enumerates mounted removable drive roots (TF card
/// readers) only when explicitly invoked by a manual scan.
/// </summary>
public sealed unsafe class WindowsVolumeResolver : IVolumeResolver
{
    public static WindowsVolumeResolver Instance { get; } = new();

    public (string VolumeKey, string Label) Resolve(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var mountPoint = stackalloc char[260];
            if (Native.GetVolumePathName(full, mountPoint, 260))
            {
                var mount = new string(mountPoint);
                var labelBuf = stackalloc char[260];
                var fsBuf = stackalloc char[64];
                if (Native.GetVolumeInformation(mount, labelBuf, 260, out var serial, out _, out _, fsBuf, 64))
                {
                    var label = new string(labelBuf).Trim();
                    if (label.Length == 0) label = mount.TrimEnd('\\');
                    if (serial != 0)
                    {
                        var hex = $"{serial >> 16:X4}-{serial & 0xFFFF:X4}";
                        return ($"uuid:{hex}", label);
                    }
                }

                var guidBuf = stackalloc char[128];
                if (Native.GetVolumeNameForVolumeMountPoint(mount, guidBuf, 128))
                {
                    var guid = new string(guidBuf).Trim();
                    if (guid.Length > 0) return ($"uuid:{guid}", mount.TrimEnd('\\'));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return PathVolumeResolver.Instance.Resolve(path);
    }

    /// <summary>
    /// Lists ready removable drive roots (e.g. TF2 card in a USB card reader) that are not the
    /// system drive, for inclusion in a user-triggered manual scan.
    /// </summary>
    public static IReadOnlyList<string> EnumerateRemovableDriveRoots()
    {
        var roots = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
                    var root = drive.RootDirectory.FullName;
                    if (!PathSafety.IsForbiddenPath(root, allowNonSystemDriveRoot: true))
                    {
                        roots.Add(root);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return roots;
    }
}

/// <summary>Discovers Steam installation roots from the Windows Registry plus standard defaults.</summary>
public static class WindowsSteamLocator
{
    public static IReadOnlyList<string> DiscoverSteamRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var trimmed = candidate.Trim().Replace('/', Path.DirectorySeparatorChar);
            if (seen.Add(trimmed)) roots.Add(trimmed);
        }

        TryReadRegistry(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath", Add);
        TryReadRegistry(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", Add);
        TryReadRegistry(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath", Add);

        foreach (var fallback in SteamLibraryLocator.DefaultWindowsRoots()) Add(fallback);
        return roots;
    }

    static void TryReadRegistry(RegistryKey root, string subKey, string valueName, Action<string?> onValue)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            if (key?.GetValue(valueName) is string value) onValue(value);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
    }
}
