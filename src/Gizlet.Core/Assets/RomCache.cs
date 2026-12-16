using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Assets;

/// <summary>
/// Read-only on-demand extraction cache for single-file ROMs stored inside <c>.zip</c> archives.
/// Extracts the matched <c>zip_entry</c> into <c>device/cache/apps/&lt;id&gt;/rom-cache/&lt;sha256&gt;&lt;ext&gt;</c>
/// without ever modifying the source archive, enforcing the 64 MiB uncompressed limit and keeping at
/// most one cached file per asset slot.
/// </summary>
public static class RomCache
{
    public const long MaxCachedRomBytes = AssetDetectRule.MaxSha256TargetBytes; // 64 MiB

    /// <summary>
    /// Ensures <paramref name="zipEntry"/> from <paramref name="zipPath"/> is extracted into the app's
    /// read-only ROM cache and returns the cached file path.
    /// </summary>
    public static string PrepareZipEntry(
        DataLayout layout,
        string appId,
        string slotName,
        string zipPath,
        string zipEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipEntry);

        if (!PackageManifest.IsValidAssetName(slotName))
            throw new GizletException(GizletError.PackageBadAsset, $"Invalid asset slot name '{slotName}'.");

        if (!File.Exists(zipPath))
            throw new GizletException(GizletError.AssetSlotOffline, zipPath);
        if (PathSafety.IsReparsePointOrSymlink(zipPath))
            throw new GizletException(GizletError.PackageLink, zipPath);

        var info = new FileInfo(zipPath);
        var fullZip = Path.GetFullPath(zipPath);
        var ext = SanitizeExtension(Path.GetExtension(zipEntry));
        if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
            throw new GizletException(GizletError.PackageBadAsset, "Nested .zip archives are not supported.");

        var keyInput = $"{fullZip}\0{zipEntry}\0{info.Length}\0{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput)));
        var fileName = hash + ext;

        var cacheDir = layout.RomCache(appId);
        Directory.CreateDirectory(cacheDir);
        var targetPath = Path.Combine(cacheDir, fileName);
        var slotMarker = Path.Combine(cacheDir, slotName + ".current");

        if (File.Exists(targetPath) && !PathSafety.IsReparsePointOrSymlink(targetPath))
        {
            UpdateSlotMarkerAndPruneOld(cacheDir, slotMarker, fileName);
            return targetPath;
        }

        var tempPath = Path.Combine(cacheDir, $".tmp-{Guid.NewGuid():N}{ext}");
        try
        {
            using (var zipStream = new FileStream(fullZip, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8))
            {
                var entry = FindEntry(archive, zipEntry)
                    ?? throw new GizletException(GizletError.AssetSlotOffline, $"{zipPath}!{zipEntry}");
                if (entry.FullName.EndsWith('/'))
                    throw new GizletException(GizletError.PackageBadAsset, $"Zip entry '{zipEntry}' is a directory.");
                if (entry.IsEncrypted)
                    throw new GizletException(GizletError.PackageEncrypted, zipEntry);
                var mode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000)
                    throw new GizletException(GizletError.PackageLink, zipEntry);
                if (entry.Length <= 0)
                    throw new GizletException(GizletError.PackageBadAsset, $"Zip entry '{zipEntry}' is empty.");
                if (entry.Length > MaxCachedRomBytes)
                    throw new GizletException(GizletError.PackageTooLarge, $"Zip entry '{zipEntry}' exceeds 64 MiB ({entry.Length} bytes).");

                using var input = entry.Open();
                using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                var buf = new byte[1 << 16];
                long written = 0;
                int read;
                while ((read = input.Read(buf)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    written += read;
                    if (written > entry.Length || written > MaxCachedRomBytes)
                        throw new GizletException(GizletError.PackageTooLarge, $"Zip entry '{zipEntry}' exceeded declared/maximum size.");
                    output.Write(buf, 0, read);
                }
                if (written != entry.Length)
                    throw new GizletException(GizletError.PackageUnreadable, $"Zip entry '{zipEntry}' truncated ({written} of {entry.Length} bytes).");
            }

            if (File.Exists(targetPath)) ClearReadOnlyAndDelete(targetPath);
            File.Move(tempPath, targetPath);
            TrySetReadOnly(targetPath);
            UpdateSlotMarkerAndPruneOld(cacheDir, slotMarker, fileName);
            return targetPath;
        }
        catch (InvalidDataException e)
        {
            TryDeleteFile(tempPath);
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>Removes the cached ROM file (if any) tracked for <paramref name="slotName"/>.</summary>
    public static void ClearSlot(DataLayout layout, string appId, string slotName)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!PackageManifest.IsValidAssetName(slotName)) return;
        var cacheDir = layout.RomCache(appId);
        var slotMarker = Path.Combine(cacheDir, slotName + ".current");
        if (!File.Exists(slotMarker)) return;
        try
        {
            var prevName = File.ReadAllText(slotMarker).Trim();
            if (IsSimpleFileName(prevName))
            {
                var prevPath = Path.Combine(cacheDir, prevName);
                if (File.Exists(prevPath)) ClearReadOnlyAndDelete(prevPath);
            }
            ClearReadOnlyAndDelete(slotMarker);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Safely clears the entire <c>rom-cache</c> directory for <paramref name="appId"/>, stripping read-only attributes on cached files.</summary>
    public static void ClearApp(DataLayout layout, string appId)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!PackageManifest.IsValidId(appId)) return;
        var cacheDir = layout.RomCache(appId);
        if (!Directory.Exists(cacheDir)) return;
        try
        {
            PackageReader.SafeDeleteDirectory(cacheDir);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static ZipArchiveEntry? FindEntry(ZipArchive archive, string zipEntry)
    {
        ZipArchiveEntry? caseInsensitive = null;
        foreach (var entry in archive.Entries)
        {
            if (string.Equals(entry.FullName, zipEntry, StringComparison.Ordinal)) return entry;
            if (caseInsensitive is null && string.Equals(entry.FullName, zipEntry, StringComparison.OrdinalIgnoreCase))
                caseInsensitive = entry;
        }
        return caseInsensitive;
    }

    static void UpdateSlotMarkerAndPruneOld(string cacheDir, string slotMarker, string currentFileName)
    {
        string? previous = null;
        try
        {
            if (File.Exists(slotMarker)) previous = File.ReadAllText(slotMarker).Trim();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var markerTmp = slotMarker + ".tmp";
        File.WriteAllText(markerTmp, currentFileName, Encoding.UTF8);
        File.Move(markerTmp, slotMarker, overwrite: true);

        if (!string.IsNullOrEmpty(previous)
            && !string.Equals(previous, currentFileName, StringComparison.OrdinalIgnoreCase)
            && IsSimpleFileName(previous))
        {
            var prevPath = Path.Combine(cacheDir, previous);
            if (File.Exists(prevPath) && !PathSafety.IsReparsePointOrSymlink(prevPath))
            {
                ClearReadOnlyAndDelete(prevPath);
            }
        }
    }

    static string SanitizeExtension(string rawExt)
    {
        if (string.IsNullOrEmpty(rawExt) || rawExt[0] != '.' || rawExt.Length > 16) return "";
        for (var i = 1; i < rawExt.Length; i++)
        {
            var c = rawExt[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-') return "";
        }
        return rawExt.ToLowerInvariant();
    }

    static bool IsSimpleFileName(string name) =>
        name.Length > 0
        && name is not ("." or "..")
        && !name.Contains('/', StringComparison.Ordinal)
        && !name.Contains('\\', StringComparison.Ordinal)
        && !name.Contains(':', StringComparison.Ordinal);

    static void TrySetReadOnly(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void ClearReadOnlyAndDelete(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) ClearReadOnlyAndDelete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
