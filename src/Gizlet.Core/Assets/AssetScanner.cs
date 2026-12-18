using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Assets;

/// <summary>Progress snapshot emitted during a user-triggered manual scan.</summary>
public sealed record AssetScanProgress(int VolumesScanned, int TotalVolumes, int FilesChecked, int MatchesFound, string? CurrentRoot);

/// <summary>Summary returned when a user-triggered manual scan finishes.</summary>
public sealed record AssetScanResult(
    int VolumesScanned,
    int FilesChecked,
    int MatchesFound,
    DateTimeOffset ScannedAt,
    IReadOnlyList<string> SkippedRoots);

/// <summary>
/// Strictly manual-trigger local asset scanner: NEVER invoked on startup, drive insertion, or app
/// install. Builds <see cref="CompiledRuleTree"/> once in memory, checks Steam libraries in O(1) via
/// <see cref="SteamLibraryLocator"/>, walks user-approved scan roots up to depth 5 without following
/// symlinks or entering sensitive directories, updates only the scanned volumes in
/// <c>asset-index.json</c>, and binds new auto matches without overwriting <c>manual</c> or
/// <c>unpacked</c> bindings.
/// </summary>
public static class AssetScanner
{
    public const int MaxScanDepth = 5;

    static readonly string[] PrioritySubdirs = ["ports", "games", "roms"];

    public static AssetScanResult ScanManual(
        IReadOnlyList<string> scanRoots,
        IReadOnlyList<string> steamRoots,
        AssetRulesCatalog? catalog,
        IReadOnlyList<PackageManifest> installedManifests,
        AssetIndexStore indexStore,
        AssetBindingsStore bindingsStore,
        IVolumeResolver? volumeResolver = null,
        IProgress<AssetScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scanRoots);
        ArgumentNullException.ThrowIfNull(steamRoots);
        ArgumentNullException.ThrowIfNull(installedManifests);
        ArgumentNullException.ThrowIfNull(indexStore);
        ArgumentNullException.ThrowIfNull(bindingsStore);

        var resolver = volumeResolver ?? PathVolumeResolver.Instance;
        var sources = CompiledRuleTree.CollectSources(catalog, installedManifests);
        var tree = CompiledRuleTree.Compile(sources);

        var steam = SteamLibraryLocator.Discover(steamRoots);

        // Deduplicate valid scan roots (Steam common folders + user custom roots + mounted TF drives).
        var validRoots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedRoots = new List<string>();

        void ConsiderRoot(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                if (full.Length == 2 && char.IsAsciiLetter(full[0]) && full[1] == ':') full += Path.DirectorySeparatorChar;
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                skippedRoots.Add(raw);
                return;
            }
            if (!seenRoots.Add(full)) return;
            if (PathSafety.IsForbiddenPath(full, allowNonSystemDriveRoot: true)
                || !Directory.Exists(full)
                || PathSafety.IsReparsePointOrSymlink(full))
            {
                skippedRoots.Add(raw);
                return;
            }
            validRoots.Add(full);
        }

        foreach (var common in steam.CommonRoots) ConsiderRoot(common);
        foreach (var root in scanRoots) ConsiderRoot(root);

        var now = DateTimeOffset.UtcNow;
        var nowUnix = now.ToUnixTimeSeconds();
        var updatedVolumes = new Dictionary<string, AssetVolumeIndex>(StringComparer.Ordinal);
        var filesChecked = 0;
        var matchesFound = 0;

        AssetVolumeIndex GetOrCreateVolume(string path, string fallbackRoot)
        {
            var (volKey, label) = resolver.Resolve(path);
            if (!updatedVolumes.TryGetValue(volKey, out var vol))
            {
                vol = new AssetVolumeIndex
                {
                    Label = label,
                    Root = fallbackRoot,
                    ScannedAt = nowUnix,
                };
                updatedVolumes[volKey] = vol;
            }
            return vol;
        }

        void RecordMatch(AssetVolumeIndex vol, RuleMatch match)
        {
            if (!vol.Matches.TryGetValue(match.Rule.AppId, out var slots))
            {
                slots = new Dictionary<string, List<AssetIndexMatch>>(StringComparer.Ordinal);
                vol.Matches[match.Rule.AppId] = slots;
            }
            if (!slots.TryGetValue(match.Rule.SlotName, out var list))
            {
                list = [];
                slots[match.Rule.SlotName] = list;
            }
            var duplicate = list.Any(m =>
                string.Equals(m.Path, match.MatchedPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.ZipEntry, match.ZipEntry, StringComparison.Ordinal)
                && string.Equals(m.Root ?? "", match.Root, StringComparison.OrdinalIgnoreCase));
            if (!duplicate)
            {
                list.Add(new AssetIndexMatch
                {
                    Path = match.MatchedPath,
                    Root = match.Root.Length > 0 ? match.Root : null,
                    ZipEntry = match.ZipEntry,
                    RuleIndex = match.Rule.RuleIndex,
                });
                matchesFound++;
            }
        }

        var verifiedDirRules = new HashSet<(string Dir, string AppId, string SlotName, int RuleIndex)>();

        void TryVerifyDir(string candidateDir, RuleRef ruleRef, AssetVolumeIndex vol)
        {
            var normDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));
            if (!verifiedDirRules.Add((normDir.ToLowerInvariant(), ruleRef.AppId, ruleRef.SlotName, ruleRef.RuleIndex)))
                return;
            var mountedPath = CompiledRuleTree.VerifyDirectoryRule(normDir, ruleRef.Rule, cancellationToken);
            if (mountedPath is not null)
            {
                RecordMatch(vol, new RuleMatch(ruleRef, mountedPath, ruleRef.Rule.Root ?? "", ZipEntry: null));
            }
        }

        // Stage 1: O(1) Steam appmanifest_<id>.acf lookup.
        if (tree.DirIndex.SteamMap.Count > 0 && steam.AppInstallDirs.Count > 0)
        {
            foreach (var (steamAppId, installDir) in steam.AppInstallDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!tree.DirIndex.SteamMap.TryGetValue(steamAppId, out var rules)) continue;
                var vol = GetOrCreateVolume(installDir, Path.GetDirectoryName(installDir) ?? installDir);
                foreach (var rule in rules) TryVerifyDir(installDir, rule, vol);
            }
        }

        // Stage 2: Bounded traversal (max depth 5) of each approved scan root.
        for (var i = 0; i < validRoots.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = validRoots[i];
            var vol = GetOrCreateVolume(root, root);
            progress?.Report(new AssetScanProgress(i, validRoots.Count, filesChecked, matchesFound, root));

            // Priority probe for common top-level directories (ports/, games/, roms/) and direct children.
            if (tree.DirIndex.DirNameMap.Count > 0)
            {
                ProbeDirNames(root, tree.DirIndex.DirNameMap, vol, TryVerifyDir, cancellationToken);
                foreach (var sub in PrioritySubdirs)
                {
                    var subPath = Path.Combine(root, sub);
                    if (Directory.Exists(subPath) && !PathSafety.IsReparsePointOrSymlink(subPath))
                    {
                        ProbeDirNames(subPath, tree.DirIndex.DirNameMap, vol, TryVerifyDir, cancellationToken);
                    }
                }
            }

            // Single breadth-first walk up to MaxScanDepth (never following symlinks, never entering sensitive dirs).
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((root, 0));
            while (queue.TryDequeue(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (dir, depth) = current;

                if (tree.DirIndex.DirNameMap.Count > 0)
                {
                    var dirNameLower = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)).ToLowerInvariant();
                    if (dirNameLower.Length > 0 && tree.DirIndex.DirNameMap.TryGetValue(dirNameLower, out var nameRules))
                    {
                        foreach (var r in nameRules) TryVerifyDir(dir, r, vol);
                    }
                }

                IEnumerable<string> entries;
                try
                {
                    entries = Directory.EnumerateFileSystemEntries(dir);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var parentSegment = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entryName = Path.GetFileName(entry);
                    if (string.IsNullOrEmpty(entryName)) continue;

                    FileAttributes attrs;
                    try
                    {
                        attrs = File.GetAttributes(entry);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;

                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (depth >= MaxScanDepth) continue;
                        if (PathSafety.IsForbiddenSegment(entryName)
                            || PathSafety.IsAppDataRoaming(parentSegment, entryName)
                            || PathSafety.IsForbiddenPath(entry)
                            || PathSafety.IsReparsePointOrSymlink(entry))
                        {
                            continue;
                        }
                        queue.Enqueue((entry, depth + 1));
                    }
                    else
                    {
                        if (PathSafety.IsReparsePointOrSymlink(entry)) continue;
                        filesChecked++;

                        // Directory anchor lookup (rarest filename inverted index).
                        if (tree.DirIndex.AnchorMap.Count > 0)
                        {
                            var fileLower = entryName.ToLowerInvariant();
                            if (tree.DirIndex.AnchorMap.TryGetValue(fileLower, out var anchors))
                            {
                                foreach (var (ruleRef, parentDepth) in anchors)
                                {
                                    var candidateDir = AscendWithinRoot(dir, parentDepth, root);
                                    if (candidateDir is not null) TryVerifyDir(candidateDir, ruleRef, vol);
                                }
                            }
                        }

                        // Single-file ROM & transparent .zip ROM matching.
                        if (tree.HasFileRules)
                        {
                            var matches = tree.MatchFile(entry, cancellationToken);
                            foreach (var match in matches) RecordMatch(vol, match);
                        }
                    }
                }
            }
        }

        // Persist updated volumes only, preserving cached entries for unplugged volumes.
        var savedIndex = indexStore.Update(file =>
        {
            var volumes = new Dictionary<string, AssetVolumeIndex>(file.Volumes, StringComparer.Ordinal);
            foreach (var (key, vol) in updatedVolumes) volumes[key] = vol;
            return file with { Volumes = volumes };
        });

        // Auto-bind newly discovered matches for installed apps, NEVER overwriting manual or unpacked bindings.
        foreach (var manifest in installedManifests)
        {
            ApplyCachedMatches(manifest, savedIndex, bindingsStore);
        }

        progress?.Report(new AssetScanProgress(validRoots.Count, validRoots.Count, filesChecked, matchesFound, null));
        return new AssetScanResult(updatedVolumes.Count, filesChecked, matchesFound, now, skippedRoots);
    }

    /// <summary>
    /// Consults ONLY the already-saved <paramref name="index"/> (0 disk traversal) and creates
    /// <c>mode = "auto"</c> bindings for <paramref name="manifest"/> slots that are not already
    /// pinned as <c>manual</c> or <c>unpacked</c>.
    /// </summary>
    public static void ApplyCachedMatches(
        PackageManifest manifest,
        AssetIndexFile index,
        AssetBindingsStore bindingsStore)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        if (!manifest.IsSplit) return;

        var existing = bindingsStore.ForApp(manifest.Id);
        var updates = new Dictionary<string, AssetBinding>(StringComparer.Ordinal);
        foreach (var slot in manifest.Assets)
        {
            if (existing.TryGetValue(slot.Name, out var current) && AssetBindingMode.SuppressesAuto(current.Mode))
                continue;

            var hit = FindBestCachedMatch(index, manifest.Id, slot);
            if (hit is not { } found) continue;
            updates[slot.Name] = new AssetBinding
            {
                Mode = AssetBindingMode.Auto,
                Kind = slot.Kind,
                Volume = found.VolumeKey,
                Path = found.Match.Path,
                ZipEntry = found.Match.ZipEntry,
            };
        }

        if (updates.Count == 0) return;
        bindingsStore.Update(file =>
        {
            var apps = new Dictionary<string, Dictionary<string, AssetBinding>>(file.Apps, StringComparer.Ordinal);
            var slots = apps.TryGetValue(manifest.Id, out var prev)
                ? new Dictionary<string, AssetBinding>(prev, StringComparer.Ordinal)
                : new Dictionary<string, AssetBinding>(StringComparer.Ordinal);
            foreach (var (name, binding) in updates)
            {
                if (slots.TryGetValue(name, out var cur) && AssetBindingMode.SuppressesAuto(cur.Mode)) continue;
                slots[name] = binding;
            }
            apps[manifest.Id] = slots;
            return file with { Apps = apps };
        });
    }

    /// <summary>
    /// Finds the best cached match in <paramref name="index"/> for <c>(appId, slot)</c>, preferring
    /// a currently-accessible volume/path over an offline cached volume, without walking any directories.
    /// </summary>
    public static (string VolumeKey, AssetIndexMatch Match)? FindBestCachedMatch(
        AssetIndexFile index,
        string appId,
        ManifestAsset slot)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(slot);
        (string VolumeKey, AssetIndexMatch Match)? offlineFallback = null;
        foreach (var (volKey, vol) in index.Volumes)
        {
            if (!vol.Matches.TryGetValue(appId, out var slots)
                || !slots.TryGetValue(slot.Name, out var matches)
                || matches.Count == 0)
            {
                continue;
            }
            foreach (var match in matches)
            {
                if (string.IsNullOrEmpty(match.Path)) continue;
                var online = slot.IsFile ? File.Exists(match.Path) : Directory.Exists(match.Path);
                if (online) return (volKey, match);
                offlineFallback ??= (volKey, match);
            }
        }
        return offlineFallback;
    }

    /// <summary>
    /// Returns uninstalled apps whose cached scan matches in <paramref name="index"/> hit a
    /// <c>schema: 2</c> <paramref name="catalog"/> entry with a non-empty <c>repo</c>, sorted
    /// deterministically by display name then app ID so the UI can prompt installing them from the Store.
    /// </summary>
    public static IReadOnlyList<MatchedUninstalledAsset> FindMatchedUninstalled(
        AssetRulesCatalog? catalog,
        AssetIndexFile index,
        IReadOnlySet<string> installedAppIds)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(installedAppIds);
        if (catalog is not { IsCurrentSchema: true } || catalog.Entries.Count == 0 || index.Volumes.Count == 0)
            return [];

        var matchedSlotsByApp = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var vol in index.Volumes.Values)
        {
            foreach (var (appId, slots) in vol.Matches)
            {
                if (installedAppIds.Contains(appId)) continue;
                foreach (var (slotName, matches) in slots)
                {
                    if (matches.Count == 0) continue;
                    if (!matchedSlotsByApp.TryGetValue(appId, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        matchedSlotsByApp[appId] = set;
                    }
                    set.Add(slotName);
                }
            }
        }
        if (matchedSlotsByApp.Count == 0) return [];

        var grouped = new Dictionary<string, (AssetRuleEntry Best, HashSet<string> Slots)>(StringComparer.Ordinal);
        foreach (var entry in catalog.Entries)
        {
            if (string.IsNullOrEmpty(entry.Id)
                || string.IsNullOrEmpty(entry.Asset)
                || string.IsNullOrWhiteSpace(entry.Repo)
                || installedAppIds.Contains(entry.Id))
            {
                continue;
            }
            if (!matchedSlotsByApp.TryGetValue(entry.Id, out var matchedSlots) || !matchedSlots.Contains(entry.Asset))
                continue;
            if (!grouped.TryGetValue(entry.Id, out var existing))
            {
                grouped[entry.Id] = (entry, new HashSet<string>(StringComparer.Ordinal) { entry.Asset });
            }
            else
            {
                existing.Slots.Add(entry.Asset);
                if (existing.Best.Name.Length == 0 && entry.Name.Length > 0)
                {
                    grouped[entry.Id] = (entry, existing.Slots);
                }
            }
        }

        return grouped.Values
            .Select(g => new MatchedUninstalledAsset(
                g.Best.Id,
                g.Best.Repo.Trim(),
                g.Best.Name,
                new Dictionary<string, string>(g.Best.Names, StringComparer.Ordinal),
                g.Slots.Count))
            .OrderBy(a => a.Name.Length > 0 ? a.Name : a.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();
    }

    static void ProbeDirNames(
        string parentDir,
        Dictionary<string, List<RuleRef>> dirNameMap,
        AssetVolumeIndex vol,
        Action<string, RuleRef, AssetVolumeIndex> verify,
        CancellationToken ct)
    {
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(parentDir))
            {
                ct.ThrowIfCancellationRequested();
                if (PathSafety.IsReparsePointOrSymlink(sub)) continue;
                var nameLower = Path.GetFileName(sub).ToLowerInvariant();
                if (dirNameMap.TryGetValue(nameLower, out var rules))
                {
                    foreach (var r in rules) verify(sub, r, vol);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    static string? AscendWithinRoot(string dir, int levels, string scanRoot)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot));
        var cur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        for (var i = 0; i < levels; i++)
        {
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent)) return null;
            cur = Path.TrimEndingDirectorySeparator(parent);
        }
        if (!string.Equals(cur, fullRoot, StringComparison.OrdinalIgnoreCase)
            && !cur.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return cur;
    }
}
