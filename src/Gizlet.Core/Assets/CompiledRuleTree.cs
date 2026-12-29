using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Assets;

/// <summary>Reference to one compiled <c>[[assets.detect]]</c> rule belonging to an <c>(appId, slot)</c>.</summary>
public sealed record RuleRef(
    string AppId,
    string SlotName,
    string Kind,
    int RuleIndex,
    AssetDetectRule Rule);

/// <summary>Input rule set fed into <see cref="CompiledRuleTree.Compile"/>.</summary>
public sealed record RuleSource(
    string AppId,
    string SlotName,
    string Kind,
    IReadOnlyList<AssetDetectRule> Detect);

/// <summary>One match returned by <see cref="CompiledRuleTree"/> for a file or directory.</summary>
public sealed record RuleMatch(
    RuleRef Rule,
    string MatchedPath,
    string Root,
    string? ZipEntry);

/// <summary>
/// In-memory compiled dispatch tree built once before a manual scan (&lt; 5 ms for thousands of rules),
/// avoiding O(files x rules) linear evaluation:
/// <list type="bullet">
///   <item>File branch: lowercase extension buckets -&gt; O(1) <c>offset_tables</c>, O(1) <c>sha256_by_size</c>,
///   O(1) <c>head_sha256</c>, and single-pass 64 KiB <see cref="AhoCorasickTrie"/>. Transparently inspects
///   single-ROM <c>.zip</c> archives via central directory without mutating them.</item>
///   <item>Dir branch: O(1) <c>steam_map</c>, <c>dir_name_map</c>, and rarest-filename <c>anchor_map</c>.</item>
/// </list>
/// </summary>
public sealed class CompiledRuleTree
{
    public const long MaxZipEntryUncompressedBytes = AssetDetectRule.MaxSha256TargetBytes; // 64 MiB

    readonly struct ByteKey(byte[] bytes) : IEquatable<ByteKey>
    {
        public readonly byte[] Bytes = bytes;

        public bool Equals(ByteKey other) => Bytes.AsSpan().SequenceEqual(other.Bytes);

        public override bool Equals(object? obj) => obj is ByteKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.AddBytes(Bytes);
            return hc.ToHashCode();
        }
    }

    sealed class OffsetTable(long offset, int length)
    {
        public long Offset { get; } = offset;
        public int Length { get; } = length;
        public Dictionary<ByteKey, List<RuleRef>> Map { get; } = [];
    }

    sealed class FileBucket
    {
        public List<OffsetTable> OffsetTables { get; } = [];
        public Dictionary<long, Dictionary<string, List<RuleRef>>> Sha256ByExactSize { get; } = [];
        public Dictionary<string, List<RuleRef>> Sha256AnySize { get; } = [];
        public Dictionary<string, List<RuleRef>> HeadSha256Map { get; } = new(StringComparer.Ordinal);
        public AhoCorasickTrie HeadAc { get; } = new();
        public List<RuleRef> AcTagToRule { get; } = [];
        public List<RuleRef> FallbackRules { get; } = [];

        public bool NeedsFullSha256 => Sha256ByExactSize.Count > 0 || Sha256AnySize.Count > 0;
        public bool NeedsHead64K => HeadSha256Map.Count > 0 || HeadAc.PatternCount > 0;
    }

    public sealed class DirRuleIndex
    {
        public Dictionary<long, List<RuleRef>> SteamMap { get; } = [];
        public Dictionary<string, List<RuleRef>> DirNameMap { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<(RuleRef Rule, int ParentDepth)>> AnchorMap { get; } = new(StringComparer.Ordinal);
    }

    readonly Dictionary<string, FileBucket> fileBuckets;

    CompiledRuleTree(Dictionary<string, FileBucket> fileBuckets, DirRuleIndex dirIndex)
    {
        this.fileBuckets = fileBuckets;
        DirIndex = dirIndex;
    }

    public DirRuleIndex DirIndex { get; }

    public IReadOnlyCollection<string> FileExtensions => fileBuckets.Keys;

    public bool HasFileRules => fileBuckets.Count > 0;
    public bool HasDirRules => DirIndex.SteamMap.Count > 0 || DirIndex.DirNameMap.Count > 0 || DirIndex.AnchorMap.Count > 0;

    /// <summary>
    /// Combines installed app manifests and a valid <c>schema: 2</c> <paramref name="catalog"/> into a
    /// deduplicated rule list. Precedence for the same <c>(appId, slot)</c> is:
    /// <paramref name="installedManifests"/>, then <c>source = "installed"</c> catalog entries, then
    /// <c>source = "external"</c> catalog entries.
    /// </summary>
    public static IReadOnlyList<RuleSource> CollectSources(
        AssetRulesCatalog? catalog,
        IEnumerable<PackageManifest>? installedManifests)
    {
        var seen = new HashSet<(string AppId, string SlotName)>();
        var list = new List<RuleSource>();
        if (installedManifests is not null)
        {
            foreach (var manifest in installedManifests)
            {
                foreach (var slot in manifest.Assets)
                {
                    if (slot.Generic || slot.Detect.Count == 0) continue;
                    if (seen.Add((manifest.Id, slot.Name)))
                    {
                        list.Add(new RuleSource(manifest.Id, slot.Name, slot.Kind, slot.Detect));
                    }
                }
            }
        }
        if (catalog is { IsCurrentSchema: true })
        {
            void AddEntry(AssetRuleEntry entry)
            {
                if (string.IsNullOrEmpty(entry.Id) || string.IsNullOrEmpty(entry.Asset) || entry.Detect.Count == 0) return;
                if (seen.Add((entry.Id, entry.Asset)))
                {
                    var kind = AssetKind.IsValid(entry.Kind) ? entry.Kind : AssetKind.Dir;
                    list.Add(new RuleSource(entry.Id, entry.Asset, kind, entry.Detect));
                }
            }

            foreach (var entry in catalog.Entries)
            {
                if (AssetRuleSource.IsInstalled(entry.Source)) AddEntry(entry);
            }
            foreach (var entry in catalog.Entries)
            {
                if (!AssetRuleSource.IsInstalled(entry.Source)) AddEntry(entry);
            }
        }
        return list;
    }

    public static CompiledRuleTree Compile(IEnumerable<RuleSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var fileBuckets = new Dictionary<string, FileBucket>(StringComparer.Ordinal);
        var dirIndex = new DirRuleIndex();
        var dirRules = new List<RuleRef>();

        foreach (var source in sources)
        {
            var isFile = string.Equals(source.Kind, AssetKind.File, StringComparison.Ordinal);
            for (var i = 0; i < source.Detect.Count; i++)
            {
                var rule = source.Detect[i];
                var ruleRef = new RuleRef(source.AppId, source.SlotName, source.Kind, i, rule);
                if (isFile)
                {
                    if (rule.Extensions is not { Count: > 0 }) continue;
                    foreach (var ext in rule.Extensions)
                    {
                        var extLower = ext.ToLowerInvariant();
                        if (!fileBuckets.TryGetValue(extLower, out var bucket))
                        {
                            bucket = new FileBucket();
                            fileBuckets[extLower] = bucket;
                        }
                        IndexFileRule(bucket, ruleRef);
                    }
                }
                else
                {
                    if (rule.Files is not { Count: > 0 }) continue;
                    dirRules.Add(ruleRef);
                    if (rule.SteamAppId is { } steamId and > 0)
                    {
                        AddToList(dirIndex.SteamMap, steamId, ruleRef);
                    }
                    if (rule.Dirs is { Count: > 0 })
                    {
                        foreach (var dirName in rule.Dirs)
                        {
                            AddToList(dirIndex.DirNameMap, dirName.ToLowerInvariant(), ruleRef);
                        }
                    }
                }
            }
        }

        // Build rarest-filename anchor_map across all directory rules.
        var fileFreq = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var dr in dirRules)
        {
            foreach (var rel in dr.Rule.Files!)
            {
                var baseName = BaseNameLower(rel);
                fileFreq[baseName] = fileFreq.GetValueOrDefault(baseName) + 1;
            }
        }
        foreach (var dr in dirRules)
        {
            string? rarest = null;
            var bestFreq = int.MaxValue;
            var bestDepth = 0;
            foreach (var rel in dr.Rule.Files!)
            {
                var baseName = BaseNameLower(rel);
                var freq = fileFreq[baseName];
                var depth = CountSlashes(rel);
                if (freq < bestFreq || (freq == bestFreq && depth < bestDepth))
                {
                    bestFreq = freq;
                    rarest = baseName;
                    bestDepth = depth;
                }
            }
            if (rarest is not null)
            {
                AddToList(dirIndex.AnchorMap, rarest, (dr, bestDepth));
            }
        }

        foreach (var bucket in fileBuckets.Values)
        {
            bucket.HeadAc.Build();
        }

        return new CompiledRuleTree(fileBuckets, dirIndex);
    }

    static void IndexFileRule(FileBucket bucket, RuleRef ruleRef)
    {
        var rule = ruleRef.Rule;
        // 1. Prefer O(1) fixed offset+equals table if present.
        if (rule.Checks is { Count: > 0 })
        {
            var offsetCheck = rule.Checks.FirstOrDefault(c => c.Offset.HasValue && c.EqualsValues is { Count: > 0 });
            if (offsetCheck is not null)
            {
                var off = offsetCheck.Offset!.Value;
                foreach (var val in offsetCheck.EqualsValues!)
                {
                    var bytes = Encoding.UTF8.GetBytes(val);
                    var table = bucket.OffsetTables.FirstOrDefault(t => t.Offset == off && t.Length == bytes.Length);
                    if (table is null)
                    {
                        table = new OffsetTable(off, bytes.Length);
                        bucket.OffsetTables.Add(table);
                    }
                    AddToList(table.Map, new ByteKey(bytes), ruleRef);
                }
                return;
            }
        }

        // 2. O(1) full SHA-256 lookup (grouped by exact size when constrained).
        if (rule.Sha256 is { Count: > 0 })
        {
            long? exactSize = null;
            if (rule.Checks is { Count: > 0 })
            {
                var sizeCheck = rule.Checks.FirstOrDefault(c => c.MinBytes.HasValue && c.MaxBytes.HasValue && c.MinBytes == c.MaxBytes);
                if (sizeCheck is not null) exactSize = sizeCheck.MinBytes!.Value;
            }
            foreach (var sha in rule.Sha256)
            {
                var lower = sha.ToLowerInvariant();
                if (exactSize is { } sz)
                {
                    if (!bucket.Sha256ByExactSize.TryGetValue(sz, out var map))
                    {
                        map = new Dictionary<string, List<RuleRef>>(StringComparer.Ordinal);
                        bucket.Sha256ByExactSize[sz] = map;
                    }
                    AddToList(map, lower, ruleRef);
                }
                else
                {
                    AddToList(bucket.Sha256AnySize, lower, ruleRef);
                }
            }
            return;
        }

        // 3. O(1) head_sha256 lookup.
        if (rule.Checks is { Count: > 0 })
        {
            var headShaCheck = rule.Checks.FirstOrDefault(c => c.HeadSha256 is { Count: > 0 });
            if (headShaCheck is not null)
            {
                foreach (var sha in headShaCheck.HeadSha256!)
                {
                    AddToList(bucket.HeadSha256Map, sha.ToLowerInvariant(), ruleRef);
                }
                return;
            }

            // 4. Single-pass 64 KiB Aho-Corasick contains check.
            var containsCheck = rule.Checks.FirstOrDefault(c => !string.IsNullOrEmpty(c.Contains));
            if (containsCheck is not null)
            {
                var tag = bucket.AcTagToRule.Count;
                bucket.AcTagToRule.Add(ruleRef);
                bucket.HeadAc.AddPattern(Encoding.UTF8.GetBytes(containsCheck.Contains!), tag);
                return;
            }
        }

        // 5. Fallback (size range or zip_entries only).
        bucket.FallbackRules.Add(ruleRef);
    }

    /// <summary>Matches a single regular file (or transparently inspects a single-ROM <c>.zip</c>) against compiled file rules.</summary>
    public IReadOnlyList<RuleMatch> MatchFile(string filePath, CancellationToken cancellationToken = default)
    {
        if (!HasFileRules) return [];
        if (PathSafety.IsReparsePointOrSymlink(filePath)) return [];
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".zip")
        {
            var results = new List<RuleMatch>();
            if (fileBuckets.TryGetValue(".zip", out var zipBucket))
            {
                try
                {
                    var info = new FileInfo(filePath);
                    if (info.Exists && info.Length > 0)
                    {
                        using var probe = new DiskFileProbe(filePath, info.Length);
                        results.AddRange(MatchBucket(zipBucket, probe, filePath, zipEntry: null, cancellationToken));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            var romMatches = MatchZipRom(filePath, cancellationToken);
            if (romMatches.Count > 0) results.AddRange(romMatches);
            return results;
        }
        if (!fileBuckets.TryGetValue(ext, out var bucket)) return [];
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0) return [];
            using var probe = new DiskFileProbe(filePath, info.Length);
            return MatchBucket(bucket, probe, filePath, zipEntry: null, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    List<RuleMatch> MatchZipRom(string zipPath, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
            ZipArchiveEntry? matchEntry = null;
            FileBucket? matchBucket = null;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/')) continue;
                var mode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000) return []; // Reject archives containing symlinks.
                var entryExt = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (entryExt == ".zip") return []; // Reject nested .zip archives.
                if (!fileBuckets.TryGetValue(entryExt, out var bucket)) continue;
                if (matchEntry is not null) return []; // Must contain strictly 1 matching ROM entry.
                if (entry.IsEncrypted || entry.Length <= 0 || entry.Length > MaxZipEntryUncompressedBytes) return [];
                matchEntry = entry;
                matchBucket = bucket;
            }
            if (matchEntry is null || matchBucket is null) return [];
            using var probe = new ZipEntryFileProbe(matchEntry);
            return MatchBucket(matchBucket, probe, zipPath, matchEntry.FullName, cancellationToken);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static List<RuleMatch> MatchBucket(
        FileBucket bucket,
        IFileProbe probe,
        string path,
        string? zipEntry,
        CancellationToken cancellationToken)
    {
        var candidates = new HashSet<RuleRef>();

        // 1. O(1) offset tables.
        foreach (var table in bucket.OffsetTables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (table.Offset + table.Length > probe.Length) continue;
            var slice = probe.ReadRange(table.Offset, table.Length, cancellationToken);
            if (slice is not null && table.Map.TryGetValue(new ByteKey(slice), out var rules))
            {
                foreach (var r in rules) candidates.Add(r);
            }
        }

        // 2. O(1) SHA-256 (only for targets <= 64 MiB when bucket has sha256 rules).
        if (probe.Length <= AssetDetectRule.MaxSha256TargetBytes)
        {
            var hasExact = bucket.Sha256ByExactSize.TryGetValue(probe.Length, out var exactMap);
            if (hasExact || bucket.Sha256AnySize.Count > 0)
            {
                var sha = probe.GetFullSha256(cancellationToken);
                if (sha is not null)
                {
                    if (hasExact && exactMap!.TryGetValue(sha, out var exactRules))
                    {
                        foreach (var r in exactRules) candidates.Add(r);
                    }
                    if (bucket.Sha256AnySize.TryGetValue(sha, out var anyRules))
                    {
                        foreach (var r in anyRules) candidates.Add(r);
                    }
                }
            }
        }

        // 3. Single 64 KiB read for head_sha256 + Aho-Corasick multi-pattern contains.
        if (bucket.NeedsHead64K)
        {
            var head = probe.GetHead64K(cancellationToken);
            if (head.Length > 0)
            {
                if (bucket.HeadSha256Map.Count > 0)
                {
                    var headSha = probe.GetHeadSha256(cancellationToken);
                    if (headSha is not null && bucket.HeadSha256Map.TryGetValue(headSha, out var shaRules))
                    {
                        foreach (var r in shaRules) candidates.Add(r);
                    }
                }
                if (bucket.HeadAc.PatternCount > 0)
                {
                    var matchedTags = new HashSet<int>();
                    bucket.HeadAc.Match(head, matchedTags);
                    foreach (var tag in matchedTags) candidates.Add(bucket.AcTagToRule[tag]);
                }
            }
        }

        // 4. Fallback rules.
        foreach (var r in bucket.FallbackRules) candidates.Add(r);

        if (candidates.Count == 0) return [];

        var results = new List<RuleMatch>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MatchesFilePathFilters(path, zipEntry, candidate.Rule)) continue;
            if (VerifyFileRule(probe, candidate.Rule, cancellationToken))
            {
                results.Add(new RuleMatch(candidate, path, "", zipEntry));
            }
        }
        return results;
    }

    static bool MatchesFilePathFilters(string path, string? zipEntry, AssetDetectRule rule)
    {
        if (rule.Dirs is { Count: > 0 })
        {
            var dirNorm = (Path.GetDirectoryName(path) ?? "").Replace('\\', '/');
            var segments = dirNorm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var matchedDir = false;
            foreach (var dir in rule.Dirs)
            {
                var pattern = dir.Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(pattern)) continue;
                if (pattern.Contains('/'))
                {
                    if (string.Equals(dirNorm, pattern, StringComparison.OrdinalIgnoreCase)
                        || dirNorm.EndsWith("/" + pattern, StringComparison.OrdinalIgnoreCase)
                        || dirNorm.Contains("/" + pattern + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedDir = true;
                        break;
                    }
                }
                else if (segments.Any(s => string.Equals(s, pattern, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedDir = true;
                    break;
                }
            }
            if (!matchedDir) return false;
        }

        if (rule.Exclude is { Count: > 0 })
        {
            var fileNorm = path.Replace('\\', '/');
            var fileBase = Path.GetFileName(fileNorm);
            var zipNorm = zipEntry?.Replace('\\', '/');
            var zipBase = zipNorm is not null ? Path.GetFileName(zipNorm) : null;
            foreach (var ex in rule.Exclude)
            {
                var pattern = ex.Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(pattern)) continue;
                if (pattern.Contains('/'))
                {
                    var suffix = "/" + pattern;
                    if (string.Equals(fileNorm, pattern, StringComparison.OrdinalIgnoreCase)
                        || fileNorm.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                        || (zipNorm is not null && (string.Equals(zipNorm, pattern, StringComparison.OrdinalIgnoreCase)
                            || zipNorm.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))))
                    {
                        return false;
                    }
                }
                else
                {
                    if (string.Equals(fileBase, pattern, StringComparison.OrdinalIgnoreCase)
                        || (zipBase is not null && string.Equals(zipBase, pattern, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    static bool VerifyFileRule(IFileProbe probe, AssetDetectRule rule, CancellationToken cancellationToken)
    {
        if (rule.Sha256 is { Count: > 0 })
        {
            if (probe.Length > AssetDetectRule.MaxSha256TargetBytes) return false;
            var sha = probe.GetFullSha256(cancellationToken);
            if (sha is null || !rule.Sha256.Contains(sha, StringComparer.OrdinalIgnoreCase)) return false;
        }
        if (rule.Checks is { Count: > 0 })
        {
            foreach (var check in rule.Checks)
            {
                if (!VerifyCheck(probe, check, cancellationToken)) return false;
            }
        }
        return true;
    }

    /// <summary>Verifies a candidate directory against a <c>kind = "dir"</c> detect rule without following symlinks.</summary>
    public static string? VerifyDirectoryRule(string baseDir, AssetDetectRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.Files is not { Count: > 0 }) return null;
        if (!Directory.Exists(baseDir) || PathSafety.IsReparsePointOrSymlink(baseDir) || PathSafety.IsForbiddenPath(baseDir))
            return null;

        if (rule.Exclude is { Count: > 0 })
        {
            foreach (var ex in rule.Exclude)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ResolveRelativeCaseInsensitive(baseDir, ex, expectDirectory: false) is not null
                    || ResolveRelativeCaseInsensitive(baseDir, ex, expectDirectory: true) is not null)
                {
                    return null;
                }
            }
        }

        var resolvedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in rule.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = ResolveRelativeCaseInsensitive(baseDir, rel, expectDirectory: false);
            if (found is null) return null;
            try
            {
                var info = new FileInfo(found);
                if (!info.Exists || info.Length <= 0) return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            resolvedFiles[rel] = found;
        }

        if (rule.Checks is { Count: > 0 })
        {
            foreach (var check in rule.Checks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(check.File) || !resolvedFiles.TryGetValue(check.File, out var checkPath))
                    return null;
                try
                {
                    var info = new FileInfo(checkPath);
                    if (!info.Exists) return null;
                    using var probe = new DiskFileProbe(checkPath, info.Length);
                    if (!VerifyCheck(probe, check, cancellationToken)) return null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
        }

        if (!string.IsNullOrEmpty(rule.Root))
        {
            var subRoot = ResolveRelativeCaseInsensitive(baseDir, rule.Root, expectDirectory: true);
            return subRoot is not null && !PathSafety.IsForbiddenPath(subRoot) ? subRoot : null;
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
    }

    static bool VerifyCheck(IFileProbe probe, AssetCheck check, CancellationToken cancellationToken)
    {
        if (check.MinBytes is { } min && probe.Length < min) return false;
        if (check.MaxBytes is { } max && probe.Length > max) return false;

        if (check.Offset is { } off && check.EqualsValues is { Count: > 0 } values)
        {
            var matched = false;
            foreach (var v in values)
            {
                var expected = Encoding.UTF8.GetBytes(v);
                if (off + expected.Length > probe.Length) continue;
                var actual = probe.ReadRange(off, expected.Length, cancellationToken);
                if (actual is not null && actual.AsSpan().SequenceEqual(expected))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched) return false;
        }

        if (!string.IsNullOrEmpty(check.Contains))
        {
            var needle = Encoding.UTF8.GetBytes(check.Contains);
            var head = probe.GetHead64K(cancellationToken);
            var limit = Math.Min(head.Length, check.EffectiveHeadBytes);
            if (head.AsSpan(0, limit).IndexOf(needle) < 0) return false;
        }

        if (check.HeadSha256 is { Count: > 0 } headHashes)
        {
            var sha = probe.GetHeadSha256(cancellationToken);
            if (sha is null || !headHashes.Contains(sha, StringComparer.OrdinalIgnoreCase)) return false;
        }

        if (check.ZipEntries is { Count: > 0 } requiredEntries)
        {
            var entries = probe.GetZipEntries(cancellationToken);
            if (entries is null) return false;
            foreach (var req in requiredEntries)
            {
                if (!entries.Contains(req)) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves a canonical relative POSIX path under <paramref name="baseDir"/> case-insensitively,
    /// refusing to follow any symlink or reparse point at any path component.
    /// </summary>
    internal static string? ResolveRelativeCaseInsensitive(string baseDir, string relPosix, bool expectDirectory)
    {
        if (string.IsNullOrEmpty(relPosix)) return expectDirectory && Directory.Exists(baseDir) ? baseDir : null;
        var parts = relPosix.Split('/');
        var cur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
        for (var i = 0; i < parts.Length; i++)
        {
            var isLast = i == parts.Length - 1;
            var part = parts[i];
            if (part.Length == 0 || part is "." or "..") return null;

            var direct = Path.Combine(cur, part);
            string? matched = null;
            if ((!isLast || expectDirectory) ? Directory.Exists(direct) : File.Exists(direct))
            {
                matched = direct;
            }
            else
            {
                try
                {
                    var entries = (!isLast || expectDirectory)
                        ? Directory.EnumerateDirectories(cur)
                        : Directory.EnumerateFiles(cur);
                    foreach (var entry in entries)
                    {
                        if (string.Equals(Path.GetFileName(entry), part, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = entry;
                            break;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
            if (matched is null || PathSafety.IsReparsePointOrSymlink(matched)) return null;
            cur = matched;
        }
        return cur;
    }

    static string BaseNameLower(string relPosix)
    {
        var slash = relPosix.LastIndexOf('/');
        return (slash >= 0 ? relPosix[(slash + 1)..] : relPosix).ToLowerInvariant();
    }

    static int CountSlashes(string relPosix)
    {
        var count = 0;
        foreach (var c in relPosix)
        {
            if (c == '/') count++;
        }
        return count;
    }

    static void AddToList<TKey, TVal>(Dictionary<TKey, List<TVal>> dict, TKey key, TVal val) where TKey : notnull
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }
        list.Add(val);
    }

    interface IFileProbe : IDisposable
    {
        long Length { get; }
        byte[] GetHead64K(CancellationToken ct);
        string? GetHeadSha256(CancellationToken ct);
        string? GetFullSha256(CancellationToken ct);
        byte[]? ReadRange(long offset, int length, CancellationToken ct);
        HashSet<string>? GetZipEntries(CancellationToken ct);
    }

    sealed class DiskFileProbe(string path, long length) : IFileProbe
    {
        FileStream? stream;
        byte[]? head64K;
        string? headSha256;
        string? fullSha256;
        HashSet<string>? zipEntries;
        bool zipEntriesChecked;

        public long Length { get; } = length;

        FileStream Stream => stream ??= new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);

        public byte[] GetHead64K(CancellationToken ct)
        {
            if (head64K is not null) return head64K;
            ct.ThrowIfCancellationRequested();
            var toRead = (int)Math.Min(Length, AssetCheck.MaxHeadBytes);
            var buf = new byte[toRead];
            Stream.Position = 0;
            var filled = Stream.ReadAtLeast(buf, toRead, throwOnEndOfStream: false);
            head64K = filled == toRead ? buf : buf.AsSpan(0, filled).ToArray();
            return head64K;
        }

        public string? GetHeadSha256(CancellationToken ct)
        {
            if (headSha256 is not null) return headSha256;
            var head = GetHead64K(ct);
            headSha256 = Convert.ToHexStringLower(SHA256.HashData(head));
            return headSha256;
        }

        public string? GetFullSha256(CancellationToken ct)
        {
            if (fullSha256 is not null) return fullSha256;
            if (Length > AssetDetectRule.MaxSha256TargetBytes) return null;
            if (Length <= AssetCheck.MaxHeadBytes)
            {
                fullSha256 = GetHeadSha256(ct);
                return fullSha256;
            }
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Stream.Position = 0;
            var buf = new byte[1 << 16];
            int read;
            while ((read = Stream.Read(buf)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.AppendData(buf, 0, read);
            }
            fullSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            return fullSha256;
        }

        public byte[]? ReadRange(long offset, int length, CancellationToken ct)
        {
            if (offset < 0 || length < 0 || offset + length > Length) return null;
            if (offset + length <= AssetCheck.MaxHeadBytes)
            {
                var head = GetHead64K(ct);
                if (offset + length > head.Length) return null;
                return head.AsSpan((int)offset, length).ToArray();
            }
            ct.ThrowIfCancellationRequested();
            var buf = new byte[length];
            Stream.Position = offset;
            var filled = Stream.ReadAtLeast(buf, length, throwOnEndOfStream: false);
            return filled == length ? buf : null;
        }

        public HashSet<string>? GetZipEntries(CancellationToken ct)
        {
            if (zipEntriesChecked) return zipEntries;
            zipEntriesChecked = true;
            ct.ThrowIfCancellationRequested();
            try
            {
                Stream.Position = 0;
                using var archive = new ZipArchive(Stream, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in archive.Entries)
                {
                    var name = e.FullName.EndsWith('/') ? e.FullName[..^1] : e.FullName;
                    set.Add(name);
                }
                zipEntries = set;
            }
            catch (InvalidDataException)
            {
                zipEntries = null;
            }
            return zipEntries;
        }

        public void Dispose() => stream?.Dispose();
    }

    sealed class ZipEntryFileProbe(ZipArchiveEntry entry) : IFileProbe
    {
        byte[]? prefix;
        string? headSha256;
        string? fullSha256;
        bool invalid;

        public long Length { get; } = entry.Length;

        bool EnsurePrefix(int neededBytes, CancellationToken ct)
        {
            if (invalid) return false;
            var cap = (int)Math.Min(neededBytes, Math.Min(Length, MaxZipEntryUncompressedBytes));
            if (prefix is not null && prefix.Length >= cap) return true;
            try
            {
                using var input = entry.Open();
                var buf = new byte[cap];
                var total = 0;
                while (total < cap)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = input.Read(buf, total, cap - total);
                    if (read == 0) break;
                    total += read;
                }
                prefix = total == cap ? buf : buf.AsSpan(0, total).ToArray();
                return true;
            }
            catch (InvalidDataException)
            {
                invalid = true;
                return false;
            }
        }

        public byte[] GetHead64K(CancellationToken ct)
        {
            if (!EnsurePrefix(AssetCheck.MaxHeadBytes, ct) || prefix is null) return [];
            var len = Math.Min(prefix.Length, AssetCheck.MaxHeadBytes);
            return len == prefix.Length ? prefix : prefix.AsSpan(0, len).ToArray();
        }

        public string? GetHeadSha256(CancellationToken ct)
        {
            if (headSha256 is not null) return headSha256;
            var head = GetHead64K(ct);
            if (invalid || head.Length == 0) return null;
            headSha256 = Convert.ToHexStringLower(SHA256.HashData(head));
            return headSha256;
        }

        public string? GetFullSha256(CancellationToken ct)
        {
            if (fullSha256 is not null) return fullSha256;
            if (invalid || Length > MaxZipEntryUncompressedBytes) return null;
            if (Length <= AssetCheck.MaxHeadBytes)
            {
                fullSha256 = GetHeadSha256(ct);
                return fullSha256;
            }
            try
            {
                using var input = entry.Open();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[1 << 16];
                long total = 0;
                int read;
                while ((read = input.Read(buf)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    total += read;
                    if (total > Length || total > MaxZipEntryUncompressedBytes)
                    {
                        invalid = true;
                        return null;
                    }
                    hash.AppendData(buf, 0, read);
                }
                if (total != Length)
                {
                    invalid = true;
                    return null;
                }
                fullSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                return fullSha256;
            }
            catch (InvalidDataException)
            {
                invalid = true;
                return null;
            }
        }

        public byte[]? ReadRange(long offset, int length, CancellationToken ct)
        {
            if (invalid || offset < 0 || length < 0 || offset + length > Length || offset + length > AssetCheck.MaxOffsetBytes + AssetCheck.MaxEqualsBytes)
                return null;
            var needed = (int)(offset + length);
            if (!EnsurePrefix(needed, ct) || prefix is null || prefix.Length < needed) return null;
            return prefix.AsSpan((int)offset, length).ToArray();
        }

        // Single-ROM .zip entries do not support nested zip_entries checks.
        public HashSet<string>? GetZipEntries(CancellationToken ct) => null;

        public void Dispose()
        {
        }
    }
}
