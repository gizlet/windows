using Gizlet.Core.Assets;
using Gizlet.Core.Packages;

namespace Gizlet.Core;

public enum DataFolderError
{
    None,
    InvalidPath,
    SameAsCurrent,
    OverlapsCurrent,
    OverlapsProgram,
    IsLinkOrFile,
    NotEmpty,
}

public enum DataFolderTargetKind
{
    /// <summary>Empty or not-yet-created directory: existing data is copied here.</summary>
    Empty,
    /// <summary>Already contains Gizlet data (<c>device/</c> and/or <c>profiles/</c>): switch without overwriting.</summary>
    ExistingData,
}

public sealed record DataFolderCheck(
    DataFolderError Error,
    DataFolderTargetKind TargetKind = DataFolderTargetKind.Empty,
    string? NormalizedPath = null)
{
    public bool Ok => Error == DataFolderError.None;
}

/// <summary>
/// Validates, copies, and cleans up Launcher data directories when moving <see cref="DataLayout.Root"/>
/// to another drive or folder. Reparse points and symlinks are never traversed, and existing data at
/// the source is never modified until copying succeeds completely.
/// </summary>
public static class DataFolderMigration
{
    /// <summary>Marker present while a migration copy is in flight so interrupted destinations are never mistaken for complete data.</summary>
    internal const string InProgressMarker = ".gizlet-migrating";

    static readonly HashSet<string> AllowedTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "device",
        "profiles",
    };

    static readonly HashSet<string> IgnoredTopFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini",
        "Thumbs.db",
        ".DS_Store",
    };

    static readonly HashSet<string> EphemeralDeviceDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "downloads",
        "updates",
        "hosted-sessions",
    };

    static readonly string[] ManagedDeviceSubdirs =
    [
        "apps",
        "shared",
        "images",
        "store",
        "cache",
        "user-assets",
        "downloads",
        "updates",
        "settings",
        "hosted-sessions",
    ];

    static readonly string[] ManagedDeviceFiles =
    [
        "settings.json",
        "account.token",
    ];

    /// <summary>
    /// Validates <paramref name="candidatePath"/> as a new data folder relative to <paramref name="currentRoot"/>
    /// and <paramref name="programDirectory"/>, and classifies whether it is empty (migrate) or already holds
    /// Gizlet data (switch).
    /// </summary>
    public static DataFolderCheck ValidateTarget(
        string? candidatePath,
        string currentRoot,
        string? programDirectory = null,
        string? userProfileOverride = null,
        string? windowsDirOverride = null)
    {
        if (!DataLayout.IsUsableCustomRoot(candidatePath, userProfileOverride, windowsDirOverride))
            return new DataFolderCheck(DataFolderError.InvalidPath);

        var target = DataLayout.NormalizeDirectoryPath(candidatePath!);
        var current = DataLayout.NormalizeDirectoryPath(currentRoot);
        var physicalTarget = ResolvePhysicalPath(target);
        var physicalCurrent = ResolvePhysicalPath(current);

        if (!DataLayout.IsUsableCustomRoot(physicalTarget, userProfileOverride, windowsDirOverride))
            return new DataFolderCheck(DataFolderError.InvalidPath, NormalizedPath: target);

        if (string.Equals(target, current, DataLayout.PathComparison)
            || string.Equals(physicalTarget, physicalCurrent, DataLayout.PathComparison))
            return new DataFolderCheck(DataFolderError.SameAsCurrent, NormalizedPath: target);

        if (PathsOverlap(target, current) || PathsOverlap(physicalTarget, physicalCurrent))
            return new DataFolderCheck(DataFolderError.OverlapsCurrent, NormalizedPath: target);

        if (!string.IsNullOrWhiteSpace(programDirectory))
        {
            var program = DataLayout.NormalizeDirectoryPath(programDirectory);
            var physicalProgram = ResolvePhysicalPath(program);
            if (PathsOverlap(target, program) || PathsOverlap(physicalTarget, physicalProgram))
                return new DataFolderCheck(DataFolderError.OverlapsProgram, NormalizedPath: target);
        }

        if (File.Exists(target) || HasReparsePointAncestorOrSelf(target))
            return new DataFolderCheck(DataFolderError.IsLinkOrFile, NormalizedPath: target);

        if (Directory.Exists(target))
        {
            return ClassifyExistingDirectory(target);
        }

        return new DataFolderCheck(DataFolderError.None, DataFolderTargetKind.Empty, target);
    }

    static DataFolderCheck ClassifyExistingDirectory(string target)
    {
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new DataFolderCheck(DataFolderError.InvalidPath, NormalizedPath: target);
        }

        if (entries.Length == 0)
            return new DataFolderCheck(DataFolderError.None, DataFolderTargetKind.Empty, target);

        var foundGizletDir = false;
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (!AllowedTopDirs.Contains(name))
                    return new DataFolderCheck(DataFolderError.NotEmpty, NormalizedPath: target);
                if (PathSafety.IsReparsePointOrSymlink(entry))
                    return new DataFolderCheck(DataFolderError.IsLinkOrFile, NormalizedPath: target);
                foundGizletDir = true;
            }
            else if (!IgnoredTopFiles.Contains(name))
            {
                return new DataFolderCheck(DataFolderError.NotEmpty, NormalizedPath: target);
            }
        }

        return foundGizletDir
            ? new DataFolderCheck(DataFolderError.None, DataFolderTargetKind.ExistingData, target)
            : new DataFolderCheck(DataFolderError.NotEmpty, NormalizedPath: target);
    }

    /// <summary>
    /// Copies <c>device/</c> and <c>profiles/</c> from <paramref name="sourceRoot"/> to an empty or new
    /// <paramref name="targetRoot"/>, skipping ephemeral caches/logs and never traversing reparse points,
    /// then rewrites launcher-owned <c>unpacked</c> local-asset paths in the target's <c>asset-bindings.json</c>.
    /// Rolls back newly created files in <paramref name="targetRoot"/> if any error or cancellation occurs.
    /// </summary>
    public static void CopyData(
        string sourceRoot,
        string targetRoot,
        string? programDirectory = null,
        IProgress<(long Done, long Total)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var check = ValidateTarget(targetRoot, sourceRoot, programDirectory);
        if (!check.Ok || check.TargetKind != DataFolderTargetKind.Empty || check.NormalizedPath is null)
            throw new InvalidOperationException($"Target data folder is not eligible for migration: {check.Error}");

        var source = DataLayout.NormalizeDirectoryPath(sourceRoot);
        var target = check.NormalizedPath;
        var targetExisted = Directory.Exists(target);

        var directories = new List<string>();
        var files = new List<(string SourcePath, string RelativePath, long Length, bool ReadOnly)>();
        long totalBytes = 0;

        foreach (var top in new[] { "device", "profiles" })
        {
            var topSource = Path.Combine(source, top);
            if (!Directory.Exists(topSource) || PathSafety.IsReparsePointOrSymlink(topSource)) continue;
            CollectEntries(topSource, top, isDeviceRoot: top == "device", directories, files, ref totalBytes, cancellationToken);
        }

        Directory.CreateDirectory(target);
        if (HasReparsePointAncestorOrSelf(target))
            throw new IOException($"Target folder or an ancestor is a symbolic link or junction: {target}");

        var markerPath = Path.Combine(target, InProgressMarker);
        var buffer = new byte[1 << 20];
        long copiedBytes = 0;
        progress?.Report((0, totalBytes));

        try
        {
            File.WriteAllText(markerPath, "migrating");
            foreach (var relDir in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.Combine(target, relDir));
            }

            foreach (var (srcFile, relPath, _, isReadOnly) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dstFile = Path.Combine(target, relPath);
                var dstDir = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

                using (var input = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length, FileOptions.SequentialScan))
                using (var output = new FileStream(dstFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        copiedBytes += read;
                        progress?.Report((copiedBytes, totalBytes));
                    }
                }

                try { File.SetLastWriteTimeUtc(dstFile, File.GetLastWriteTimeUtc(srcFile)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }

                if (isReadOnly)
                {
                    try { File.SetAttributes(dstFile, File.GetAttributes(dstFile) | FileAttributes.ReadOnly); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            RewriteMigratedAssetBindings(new DataLayout(source), new DataLayout(target));
            File.Delete(markerPath);
            progress?.Report((totalBytes, totalBytes));
        }
        catch
        {
            RollbackPartialTarget(target, targetExisted);
            throw;
        }
    }

    /// <summary>
    /// Updates stored paths inside <paramref name="target"/> (<c>asset-bindings.json</c>,
    /// <c>asset-index.json</c>, and <c>asset-scan.json</c>) that point into copied subtrees of
    /// <paramref name="source"/> (such as <c>device/user-assets/</c>, <c>device/shared/</c>, or
    /// <c>profiles/</c>), regardless of binding mode. Paths outside the copied subtrees are preserved unchanged.
    /// </summary>
    public static void RewriteMigratedAssetBindings(DataLayout source, DataLayout target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        var oldDevice = DataLayout.NormalizeDirectoryPath(source.Device);
        var newDevice = DataLayout.NormalizeDirectoryPath(target.Device);
        var oldProfiles = DataLayout.NormalizeDirectoryPath(source.Profiles);
        var newProfiles = DataLayout.NormalizeDirectoryPath(target.Profiles);

        string? TryRemap(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath)) return null;
            string normalized;
            try
            {
                normalized = DataLayout.NormalizeDirectoryPath(rawPath);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            if (TryRemapSubtree(normalized, oldDevice, newDevice, out var relDevice, out var remappedDevice))
            {
                if (relDevice.Length == 0) return remappedDevice;
                var firstSep = relDevice.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
                var topSegment = firstSep >= 0 ? relDevice[..firstSep] : relDevice;
                if (EphemeralDeviceDirs.Contains(topSegment)) return null;
                if (firstSep < 0 && topSegment.StartsWith("launcher.log", StringComparison.OrdinalIgnoreCase)) return null;
                return remappedDevice;
            }

            if (TryRemapSubtree(normalized, oldProfiles, newProfiles, out _, out var remappedProfile))
            {
                return remappedProfile;
            }

            return null;
        }

        if (File.Exists(target.AssetBindings))
        {
            var bindingsStore = new AssetBindingsStore(target.AssetBindings);
            bindingsStore.Update(file =>
            {
                var changed = false;
                var nextApps = new Dictionary<string, Dictionary<string, AssetBinding>>(StringComparer.Ordinal);
                foreach (var (appId, slots) in file.Apps)
                {
                    var nextSlots = new Dictionary<string, AssetBinding>(StringComparer.Ordinal);
                    foreach (var (slotName, binding) in slots)
                    {
                        if (TryRemap(binding.Path) is { } remapped && !string.Equals(remapped, binding.Path, DataLayout.PathComparison))
                        {
                            nextSlots[slotName] = binding with { Path = remapped };
                            changed = true;
                            continue;
                        }
                        nextSlots[slotName] = binding;
                    }
                    nextApps[appId] = nextSlots;
                }
                return changed ? file with { Apps = nextApps } : file;
            });
        }

        if (File.Exists(target.AssetIndex))
        {
            var indexStore = new AssetIndexStore(target.AssetIndex);
            indexStore.Update(file =>
            {
                var changed = false;
                var nextVolumes = new Dictionary<string, AssetVolumeIndex>(StringComparer.Ordinal);
                foreach (var (volKey, volume) in file.Volumes)
                {
                    var nextMatches = new Dictionary<string, Dictionary<string, List<AssetIndexMatch>>>(StringComparer.Ordinal);
                    foreach (var (appId, slots) in volume.Matches)
                    {
                        var nextSlots = new Dictionary<string, List<AssetIndexMatch>>(StringComparer.Ordinal);
                        foreach (var (slotName, candidates) in slots)
                        {
                            var nextCandidates = new List<AssetIndexMatch>(candidates.Count);
                            foreach (var match in candidates)
                            {
                                var nextPath = TryRemap(match.Path) ?? match.Path;
                                var nextRoot = TryRemap(match.Root) ?? match.Root;
                                if (!string.Equals(nextPath, match.Path, DataLayout.PathComparison)
                                    || !string.Equals(nextRoot, match.Root, DataLayout.PathComparison))
                                {
                                    changed = true;
                                    nextCandidates.Add(match with { Path = nextPath, Root = nextRoot });
                                }
                                else
                                {
                                    nextCandidates.Add(match);
                                }
                            }
                            nextSlots[slotName] = nextCandidates;
                        }
                        nextMatches[appId] = nextSlots;
                    }
                    nextVolumes[volKey] = volume with { Matches = nextMatches };
                }
                return changed ? file with { Volumes = nextVolumes } : file;
            });
        }

        if (File.Exists(target.AssetScanSettings))
        {
            var scanStore = new AssetScanSettingsStore(target.AssetScanSettings);
            scanStore.Update(settings =>
            {
                var changed = false;
                var nextRoots = new List<string>(settings.CustomRoots.Count);
                foreach (var root in settings.CustomRoots)
                {
                    if (TryRemap(root) is { } remapped && !string.Equals(remapped, root, DataLayout.PathComparison))
                    {
                        changed = true;
                        nextRoots.Add(remapped);
                    }
                    else
                    {
                        nextRoots.Add(root);
                    }
                }
                return changed ? settings with { CustomRoots = nextRoots } : settings;
            });
        }
    }

    static bool TryRemapSubtree(string normalizedPath, string oldRoot, string newRoot, out string relativePath, out string remappedPath)
    {
        if (string.Equals(normalizedPath, oldRoot, DataLayout.PathComparison))
        {
            relativePath = "";
            remappedPath = newRoot;
            return true;
        }
        var oldPrefix = oldRoot + Path.DirectorySeparatorChar;
        if (normalizedPath.StartsWith(oldPrefix, DataLayout.PathComparison))
        {
            relativePath = normalizedPath[oldPrefix.Length..];
            remappedPath = Path.Combine(newRoot, relativePath);
            return true;
        }
        relativePath = "";
        remappedPath = "";
        return false;
    }

    /// <summary>
    /// Best-effort cleanup of migrated Gizlet subdirectories inside <paramref name="sourceRoot"/> after
    /// switching to the new folder. Never traverses reparse points and ignores locked files (such as
    /// an open <c>launcher.log</c>). Returns <c>true</c> if nothing was skipped.
    /// </summary>
    public static bool CleanupOldData(string sourceRoot)
    {
        var source = DataLayout.NormalizeDirectoryPath(sourceRoot);
        if (!Directory.Exists(source) || PathSafety.IsReparsePointOrSymlink(source)) return true;

        var allRemoved = true;
        var profiles = Path.Combine(source, "profiles");
        if (Directory.Exists(profiles) && !PathSafety.IsReparsePointOrSymlink(profiles))
        {
            allRemoved &= TrySafeDeleteDirectory(profiles);
        }

        var device = Path.Combine(source, "device");
        if (Directory.Exists(device) && !PathSafety.IsReparsePointOrSymlink(device))
        {
            foreach (var name in ManagedDeviceSubdirs)
            {
                var sub = Path.Combine(device, name);
                if (Directory.Exists(sub) && !PathSafety.IsReparsePointOrSymlink(sub))
                    allRemoved &= TrySafeDeleteDirectory(sub);
            }
            foreach (var name in ManagedDeviceFiles)
            {
                var file = Path.Combine(device, name);
                if (File.Exists(file) && !PathSafety.IsReparsePointOrSymlink(file))
                    allRemoved &= TryDeleteFile(file);
            }
            TryDeleteEmptyDirectory(device);
        }

        TryDeleteEmptyDirectory(source);
        return allRemoved;
    }

    /// <summary>
    /// Verifies that <paramref name="directory"/> exists (creating it if needed) and can be written to
    /// by the current user, without leaving any probe file behind.
    /// </summary>
    public static void EnsureWritable(string directory)
    {
        var normalized = DataLayout.NormalizeDirectoryPath(directory);
        if (HasReparsePointAncestorOrSelf(normalized))
            throw new IOException($"Target folder or an ancestor is a symbolic link or junction: {normalized}");
        Directory.CreateDirectory(normalized);
        if (HasReparsePointAncestorOrSelf(normalized))
            throw new IOException($"Target folder or an ancestor is a symbolic link or junction: {normalized}");
        var probe = Path.Combine(normalized, $".gizlet-write-check-{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
        }
        finally
        {
            try { if (File.Exists(probe)) File.Delete(probe); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Resolves symlinks and NTFS junctions across all existing path components (including chained links
    /// whose targets traverse further links) and preserves any non-existent trailing segments, so overlap
    /// checks catch aliases pointing into existing trees.
    /// </summary>
    internal static string ResolvePhysicalPath(string path, int depth = 0)
    {
        const int maxDepth = 16;
        var normalized = DataLayout.NormalizeDirectoryPath(path);
        if (depth >= maxDepth) return normalized;
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root)) return normalized;
        var rest = normalized.Length > root.Length
            ? normalized[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : "";
        if (rest.Length == 0) return DataLayout.NormalizeDirectoryPath(root);

        var current = root;
        var parts = rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var next = Path.Combine(current, parts[i]);
            if (Directory.Exists(next))
            {
                var resolved = ResolveExistingLink(new DirectoryInfo(next));
                current = resolved is not null ? ResolvePhysicalPath(resolved, depth + 1) : next;
            }
            else if (File.Exists(next))
            {
                var resolved = ResolveExistingLink(new FileInfo(next));
                current = resolved is not null ? ResolvePhysicalPath(resolved, depth + 1) : next;
            }
            else
            {
                current = next;
                for (var j = i + 1; j < parts.Length; j++) current = Path.Combine(current, parts[j]);
                break;
            }
        }
        return DataLayout.NormalizeDirectoryPath(current);
    }

    static string? ResolveExistingLink(FileSystemInfo info)
    {
        try
        {
            if (info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                return DataLayout.NormalizeDirectoryPath(target.FullName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="path"/> or any existing ancestor component is a symlink or reparse point
    /// (ignoring macOS root system links <c>/var</c> and <c>/tmp</c> on non-Windows hosts).
    /// </summary>
    internal static bool HasReparsePointAncestorOrSelf(string path)
    {
        var normalized = DataLayout.NormalizeDirectoryPath(path);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root)) return false;
        var rest = normalized.Length > root.Length
            ? normalized[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : "";
        if (rest.Length == 0) return false;

        var parts = rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            if (!Directory.Exists(current) && !File.Exists(current)) break;
            if (!OperatingSystem.IsWindows() && i == 0 && current is "/var" or "/tmp") continue;
            if (PathSafety.IsReparsePointOrSymlink(current)) return true;
        }
        return false;
    }

    public static bool PathsOverlap(string first, string second)
    {
        var a = DataLayout.NormalizeDirectoryPath(first);
        var b = DataLayout.NormalizeDirectoryPath(second);
        if (string.Equals(a, b, DataLayout.PathComparison)) return true;
        var aPrefix = a.EndsWith(Path.DirectorySeparatorChar) ? a : a + Path.DirectorySeparatorChar;
        var bPrefix = b.EndsWith(Path.DirectorySeparatorChar) ? b : b + Path.DirectorySeparatorChar;
        return b.StartsWith(aPrefix, DataLayout.PathComparison)
            || a.StartsWith(bPrefix, DataLayout.PathComparison);
    }

    static void CollectEntries(
        string directory,
        string relativeDir,
        bool isDeviceRoot,
        List<string> directories,
        List<(string SourcePath, string RelativePath, long Length, bool ReadOnly)> files,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        directories.Add(relativeDir);

        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathSafety.IsReparsePointOrSymlink(entry)) continue;

            var name = Path.GetFileName(entry);
            var attrs = File.GetAttributes(entry);
            var isDir = (attrs & FileAttributes.Directory) != 0;

            if (isDeviceRoot)
            {
                if (isDir && EphemeralDeviceDirs.Contains(name)) continue;
                if (!isDir && name.StartsWith("launcher.log", StringComparison.OrdinalIgnoreCase)) continue;
            }

            var relPath = Path.Combine(relativeDir, name);
            if (isDir)
            {
                CollectEntries(entry, relPath, isDeviceRoot: false, directories, files, ref totalBytes, cancellationToken);
            }
            else
            {
                var info = new FileInfo(entry);
                files.Add((entry, relPath, info.Length, (attrs & FileAttributes.ReadOnly) != 0));
                totalBytes += info.Length;
            }
        }
    }

    internal static void RollbackPartialTarget(string target, bool targetExisted)
    {
        var allCleaned = true;
        foreach (var top in new[] { "device", "profiles" })
        {
            var dir = Path.Combine(target, top);
            if (Directory.Exists(dir) && !PathSafety.IsReparsePointOrSymlink(dir))
                allCleaned &= TrySafeDeleteDirectory(dir);
        }
        // Only remove the in-progress marker once all partial data was actually removed, so a failed
        // rollback can never leave an incomplete copy looking like a complete ExistingData folder.
        if (allCleaned)
        {
            var marker = Path.Combine(target, InProgressMarker);
            if (File.Exists(marker) && !PathSafety.IsReparsePointOrSymlink(marker))
                TryDeleteFile(marker);
            if (!targetExisted) TryDeleteEmptyDirectory(target);
        }
    }

    static bool TrySafeDeleteDirectory(string path)
    {
        try
        {
            PackageReader.SafeDeleteDirectory(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static bool TryDeleteFile(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !PathSafety.IsReparsePointOrSymlink(path)
                && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
