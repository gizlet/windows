using System.IO.Compression;
using System.Text;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Assets;

/// <summary>
/// Safely imports user-provided <c>.gzla</c>, <c>.zip</c>, or single-file ROM assets into
/// <c>device/user-assets/&lt;id&gt;/&lt;name&gt;/</c> (outside <c>&lt;pkg_dir&gt;</c>), marking unpacked
/// files read-only and producing an <see cref="AssetBindingMode.Unpacked"/> binding.
/// </summary>
public static class AssetImport
{
    public static AssetBinding ImportArchive(
        DataLayout layout,
        string appId,
        ManifestAsset slot,
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        if (!PackageManifest.IsValidAssetName(slot.Name))
            throw new GizletException(GizletError.PackageBadAsset, $"Invalid asset slot name '{slot.Name}'.");
        if (!File.Exists(sourcePath))
            throw new GizletException(GizletError.AssetSlotOffline, sourcePath);
        if (PathSafety.IsReparsePointOrSymlink(sourcePath))
            throw new GizletException(GizletError.PackageLink, sourcePath);

        var targetRoot = layout.UserAsset(appId, slot.Name);
        var appUserDir = Path.GetDirectoryName(targetRoot)
            ?? throw new GizletException(GizletError.PackageBadPath, targetRoot);
        Directory.CreateDirectory(appUserDir);

        var staging = Path.Combine(appUserDir, $".importing-{slot.Name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);

        try
        {
            string? singleFileName = null;
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (slot.IsFile)
            {
                if (ext is ".zip" or ".gzla")
                {
                    singleFileName = UnpackSingleFileArchive(sourcePath, staging, slot, isGzla: ext == ".gzla", cancellationToken);
                }
                else
                {
                    var info = new FileInfo(sourcePath);
                    if (info.Length <= 0) throw new GizletException(GizletError.PackageBadAsset, "Selected file is empty.");
                    if (info.Length > PackageManifest.MaxSplitUnpackedBytes)
                        throw new GizletException(GizletError.PackageTooLarge, $"{info.Length} bytes");
                    var safeName = SanitizeFlatFileName(Path.GetFileName(sourcePath));
                    var dest = Path.Combine(staging, safeName);
                    File.Copy(sourcePath, dest, overwrite: false);
                    TrySetReadOnly(dest);
                    singleFileName = safeName;
                }
            }
            else
            {
                if (ext is not (".zip" or ".gzla"))
                    throw new GizletException(GizletError.PackageBadAsset, "Directory slots can only import .zip or .gzla archives.");
                UnpackDirectoryArchive(sourcePath, staging, isGzla: ext == ".gzla", cancellationToken);
            }

            SwapDirectory(staging, targetRoot);

            var boundPath = slot.IsFile
                ? Path.Combine(targetRoot, singleFileName!)
                : targetRoot;
            return new AssetBinding
            {
                Mode = AssetBindingMode.Unpacked,
                Kind = slot.Kind,
                Path = boundPath,
            };
        }
        catch
        {
            DeleteOwnedUnpackedTree(staging);
            throw;
        }
    }

    /// <summary>Deletes ONLY the launcher-owned unpacked copy inside <c>device/user-assets/&lt;id&gt;/&lt;name&gt;</c>.</summary>
    public static void DeleteUnpackedAsset(DataLayout layout, string appId, string slotName)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!PackageManifest.IsValidAssetName(slotName)) return;
        var target = layout.UserAsset(appId, slotName);
        var userAssetsPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(layout.UserAssets)) + Path.DirectorySeparatorChar;
        var fullTarget = Path.GetFullPath(target);
        if (!fullTarget.StartsWith(userAssetsPrefix, StringComparison.OrdinalIgnoreCase)) return;
        DeleteOwnedUnpackedTree(fullTarget);
    }

    static string UnpackSingleFileArchive(
        string archivePath,
        string stagingDir,
        ManifestAsset slot,
        bool isGzla,
        CancellationToken cancellationToken)
    {
        var allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in slot.Detect)
        {
            if (rule.Extensions is null) continue;
            foreach (var e in rule.Extensions) allowedExts.Add(e.ToLowerInvariant());
        }

        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
            var candidates = new List<ZipArchiveEntry>();
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/')) continue;
                var mode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000) throw new GizletException(GizletError.PackageLink, entry.FullName);
                if (entry.IsEncrypted) throw new GizletException(GizletError.PackageEncrypted, entry.FullName);
                if (isGzla && entry.FullName is "asset.json" or "CHECKSUMS") continue;
                var entryExt = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (entryExt == ".zip") throw new GizletException(GizletError.PackageBadAsset, "Nested .zip archives are not supported.");
                if (allowedExts.Count == 0 || allowedExts.Contains(entryExt)) candidates.Add(entry);
            }

            if (candidates.Count != 1)
                throw new GizletException(GizletError.PackageBadAsset, $"Archive must contain exactly 1 matching file (found {candidates.Count}).");

            var chosen = candidates[0];
            if (chosen.Length <= 0) throw new GizletException(GizletError.PackageBadAsset, $"Entry '{chosen.FullName}' is empty.");
            if (chosen.Length > PackageManifest.MaxSplitUnpackedBytes)
                throw new GizletException(GizletError.PackageTooLarge, $"Entry '{chosen.FullName}' exceeds size limit.");

            var safeName = SanitizeFlatFileName(Path.GetFileName(chosen.Name));
            var dest = Path.Combine(stagingDir, safeName);
            ExtractEntryBounded(chosen, dest, chosen.Length, PackageManifest.MaxSplitUnpackedBytes, cancellationToken);
            TrySetReadOnly(dest);
            return safeName;
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
    }

    static void UnpackDirectoryArchive(
        string archivePath,
        string stagingDir,
        bool isGzla,
        CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var fileCount = 0;
            long totalUnpacked = 0;

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rawName = entry.FullName;
                if (rawName.EndsWith('/')) continue;

                var mode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000) throw new GizletException(GizletError.PackageLink, rawName);
                if (entry.IsEncrypted) throw new GizletException(GizletError.PackageEncrypted, rawName);

                if (isGzla && rawName is "asset.json" or "CHECKSUMS") continue;

                if (!PackagePath.IsValid(rawName)) throw new GizletException(GizletError.PackageBadPath, rawName);
                var key = PackagePath.CollisionKey(rawName);
                if (!seenKeys.Add(key)) throw new GizletException(GizletError.PackageDuplicatePath, rawName);

                fileCount++;
                if (fileCount > PackageManifest.MaxSplitEntries)
                    throw new GizletException(GizletError.PackageTooLarge, $"Archive exceeds {PackageManifest.MaxSplitEntries} entries.");

                var remaining = PackageManifest.MaxSplitUnpackedBytes - totalUnpacked;
                if (entry.Length < 0 || entry.Length > remaining)
                    throw new GizletException(GizletError.PackageTooLarge, $"Archive exceeds {PackageManifest.MaxSplitUnpackedBytes} unpacked bytes.");

                var dest = PackagePath.Resolve(stagingDir, rawName);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                totalUnpacked += ExtractEntryBounded(entry, dest, entry.Length, remaining, cancellationToken);
                TrySetReadOnly(dest);
            }

            if (fileCount == 0)
                throw new GizletException(GizletError.PackageBadAsset, "Archive contains no payload files.");
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
    }

    static long ExtractEntryBounded(
        ZipArchiveEntry entry,
        string destPath,
        long declaredLength,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var input = entry.Open();
        using var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        var buf = new byte[1 << 16];
        long written = 0;
        int read;
        while ((read = input.Read(buf)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            written += read;
            if (written > declaredLength || written > maxBytes)
                throw new GizletException(GizletError.PackageTooLarge, $"Archive entry '{entry.FullName}' exceeded size limit.");
            output.Write(buf, 0, read);
        }
        if (written != declaredLength)
            throw new GizletException(GizletError.PackageUnreadable, $"Archive entry '{entry.FullName}' truncated.");
        return written;
    }

    static void SwapDirectory(string staging, string target)
    {
        string? backup = null;
        if (Directory.Exists(target))
        {
            backup = target + $".old-{Guid.NewGuid():N}";
            Directory.Move(target, backup);
        }
        try
        {
            Directory.Move(staging, target);
        }
        catch
        {
            if (backup is not null && Directory.Exists(backup) && !Directory.Exists(target))
            {
                try { Directory.Move(backup, target); } catch (IOException) { }
            }
            throw;
        }
        if (backup is not null) DeleteOwnedUnpackedTree(backup);
    }

    static string SanitizeFlatFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !PackagePath.IsValid(name) || name.Contains('/', StringComparison.Ordinal))
        {
            var ext = Path.GetExtension(name);
            var safeExt = ext.Length is > 0 and <= 16 && ext.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                ? ext.ToLowerInvariant()
                : ".bin";
            return "asset" + safeExt;
        }
        return name;
    }

    static void TrySetReadOnly(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void DeleteOwnedUnpackedTree(string directory)
    {
        if (!Directory.Exists(directory)) return;
        if (PathSafety.IsReparsePointOrSymlink(directory))
        {
            try { Directory.Delete(directory, recursive: false); } catch (IOException) { }
            return;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (PathSafety.IsReparsePointOrSymlink(file)) continue;
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        PackageReader.SafeDeleteDirectory(directory);
    }
}
