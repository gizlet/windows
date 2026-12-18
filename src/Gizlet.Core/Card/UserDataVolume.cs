using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gizlet.Core.Card;

/// <summary>
/// Snapshot of a mounted 4-partition <c>storage-v2</c> <c>GIZLETDATA</c> (exFAT) volume read
/// directly without elevation before the elevated helper locks the card's volumes.
/// </summary>
public sealed record UserDataSnapshot(
    long FreeBytes,
    long TotalBytes,
    IReadOnlyList<CardPackage> Apps,
    bool HasAppsDirectory,
    bool HasSharedDirectory,
    Store.AssetRulesCatalog? AssetRules = null);

/// <summary>
/// Reads free space and single-level installed apps (<c>apps/&lt;dir&gt;/manifest.json</c> and
/// dropped-in <c>apps/*.gzl</c>) from a mounted <c>GIZLETDATA</c> (<c>/media/tf1</c>) exFAT volume.
/// </summary>
public static class UserDataVolume
{
    const long MaxManifestBytes = 64L << 10;
    const long MaxRulesBytes = 16L << 20;
    const int MaxAppEntries = 2048;
    const int MaxWalkFiles = 4096;

    /// <summary>
    /// Reads <paramref name="rootPath"/> (e.g. <c>E:\</c>), returning <see langword="null"/> if the
    /// drive cannot be inspected.
    /// </summary>
    public static UserDataSnapshot? TryRead(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;
        try
        {
            if (!Directory.Exists(rootPath)) return null;
            long free = 0, total = 0;
            try
            {
                var drive = new DriveInfo(rootPath);
                if (drive.IsReady)
                {
                    free = drive.AvailableFreeSpace;
                    total = drive.TotalSize;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
            return Read(rootPath, free, total);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Scans <paramref name="rootPath"/> with caller-provided <paramref name="freeBytes"/> and <paramref name="totalBytes"/>.</summary>
    public static UserDataSnapshot Read(string rootPath, long freeBytes, long totalBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var appsDir = Path.Combine(rootPath, "apps");
        var sharedDir = Path.Combine(rootPath, "shared");
        var hasApps = Directory.Exists(appsDir);
        var hasShared = Directory.Exists(sharedDir);
        var apps = new List<CardPackage>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        if (hasApps)
        {
            var count = 0;
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(appsDir))
            {
                if (++count > MaxAppEntries) break;
                var name = Path.GetFileName(entryPath);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;

                CardPackage? pkg = null;
                try
                {
                    var attrs = File.GetAttributes(entryPath);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (attrs.HasFlag(FileAttributes.Directory))
                        pkg = ReadExpandedApp(entryPath);
                    else if (name.EndsWith(".gzl", StringComparison.OrdinalIgnoreCase))
                        pkg = ReadDroppedGzl(entryPath);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                }

                if (pkg is not null && seenIds.Add(pkg.Id))
                    apps.Add(pkg);
            }
        }

        apps.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        var (rulesFound, diskRules) = TryReadAssetRules(rootPath);
        var installedEntries = apps.SelectMany(a => Assets.AssetRulesStore.EntriesForCardPackage(a)).ToList();
        var assetRules = rulesFound || installedEntries.Count > 0
            ? Assets.AssetRulesStore.ReconcileInMemory(diskRules, installedEntries)
            : null;
        return new UserDataSnapshot(Math.Max(0, freeBytes), Math.Max(0, totalBytes), apps, hasApps, hasShared, assetRules);
    }

    static (bool Found, Store.AssetRulesCatalog? Catalog) TryReadAssetRules(string rootPath)
    {
        try
        {
            var deviceDir = Path.Combine(rootPath, "device");
            if (!Directory.Exists(deviceDir) || File.GetAttributes(deviceDir).HasFlag(FileAttributes.ReparsePoint))
                return (false, null);
            var storeDir = Path.Combine(deviceDir, "store");
            if (!Directory.Exists(storeDir) || File.GetAttributes(storeDir).HasFlag(FileAttributes.ReparsePoint))
                return (false, null);
            var rulesPath = Path.Combine(storeDir, "asset-rules.json");
            var info = new FileInfo(rulesPath);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return (false, null);
            if (info.Length is <= 0 or > MaxRulesBytes)
                return (true, null);
            using var stream = new FileStream(rulesPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var buffer = new MemoryStream((int)info.Length);
            stream.CopyTo(buffer);
            return Assets.AssetRulesStore.TryParse(buffer.ToArray(), out var catalog)
                ? (true, catalog)
                : (true, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (false, null);
        }
    }

    static CardPackage? ReadExpandedApp(string dir)
    {
        var manifestPath = Path.Combine(dir, "manifest.json");
        var info = new FileInfo(manifestPath);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length is <= 0 or > MaxManifestBytes)
            return null;
        if (JsonNode.Parse(File.ReadAllBytes(manifestPath)) is not JsonObject manifest)
            return null;
        var installedAssets = ReadInstalledAssets(dir, manifest);
        var bytes = DirectoryBytes(dir);
        return CardInfo.ParseManifest(manifest, fallbackId: null, fallbackKind: "app", bytes: bytes, installedAssets: installedAssets);
    }

    static CardPackage? ReadDroppedGzl(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length <= 0) return null;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var entry = zip.GetEntry("manifest.json");
        if (entry is null || entry.Length is <= 0 or > MaxManifestBytes) return null;
        using var entryStream = entry.Open();
        using var buffer = new MemoryStream((int)entry.Length);
        entryStream.CopyTo(buffer);
        if (JsonNode.Parse(buffer.ToArray()) is not JsonObject manifest) return null;
        return CardInfo.ParseManifest(manifest, fallbackId: null, fallbackKind: "app", bytes: info.Length);
    }

    static List<string>? ReadInstalledAssets(string appDir, JsonObject manifest)
    {
        var assetsDir = Path.Combine(appDir, ".gizlet", "assets");
        List<string>? names = null;
        if (Directory.Exists(assetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(assetsDir, "*.CHECKSUMS"))
            {
                var fileName = Path.GetFileName(file);
                if (fileName.StartsWith('.') || fileName.Length <= ".CHECKSUMS".Length) continue;
                var stem = fileName[..^".CHECKSUMS".Length];
                if (!Packages.PackageManifest.IsValidAssetName(stem)) continue;
                names ??= [];
                names.Add(stem);
            }
        }
        if (names is not null)
        {
            names.Sort(StringComparer.Ordinal);
            return names;
        }
        return manifest["assets"] is JsonArray { Count: > 0 } ? [] : null;
    }

    static long DirectoryBytes(string root)
    {
        long total = 0;
        var seen = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0 && seen < MaxWalkFiles)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var path in entries)
            {
                if (++seen > MaxWalkFiles) break;
                try
                {
                    var attrs = File.GetAttributes(path);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (attrs.HasFlag(FileAttributes.Directory)) stack.Push(path);
                    else total += new FileInfo(path).Length;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return total;
    }
}
