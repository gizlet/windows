using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gizlet.Core.Card;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Assets;

/// <summary>One matched local candidate stored inside <c>asset-index.json</c> for an <c>(appId, slot)</c>.</summary>
public sealed record AssetIndexMatch
{
    public string Path { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Root { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ZipEntry { get; init; }

    public int RuleIndex { get; init; }
}

/// <summary>Per-volume cached scan results inside <c>device/store/asset-index.json</c>.</summary>
public sealed record AssetVolumeIndex
{
    public string Label { get; init; } = "";
    public string Root { get; init; } = "";
    public long ScannedAt { get; init; }
    public Dictionary<string, Dictionary<string, List<AssetIndexMatch>>> Matches { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Volume-keyed local asset index persisted at <c>device/store/asset-index.json</c>.</summary>
public sealed record AssetIndexFile
{
    public int Schema { get; init; } = 1;
    public Dictionary<string, AssetVolumeIndex> Volumes { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Binding mode persisted in <c>device/store/asset-bindings.json</c>.</summary>
public static class AssetBindingMode
{
    public const string Manual = "manual";
    public const string Unpacked = "unpacked";
    public const string Auto = "auto";
    public const string Hosted = "hosted";
    public const string Unbound = "unbound";

    public static bool IsUserPinned(string? mode) =>
        string.Equals(mode, Manual, StringComparison.Ordinal)
        || string.Equals(mode, Unpacked, StringComparison.Ordinal);

    public static bool IsUnbound(string? mode) =>
        string.Equals(mode, Unbound, StringComparison.Ordinal);

    /// <summary>
    /// Whether a persisted binding represents an explicit user choice (<c>manual</c>, <c>unpacked</c>,
    /// or <c>unbound</c>) that cached <c>asset-index.json</c> auto-matching must not overwrite.
    /// </summary>
    public static bool SuppressesAuto(string? mode) =>
        IsUserPinned(mode) || IsUnbound(mode);
}

/// <summary>One active slot binding persisted in <c>device/store/asset-bindings.json</c>.</summary>
public sealed record AssetBinding
{
    public string Mode { get; init; } = AssetBindingMode.Auto;
    public string Kind { get; init; } = AssetKind.Dir;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Volume { get; init; }

    public string Path { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ZipEntry { get; init; }
}

/// <summary>Persistent per-app asset bindings stored outside <c>&lt;pkg_dir&gt;</c> in <c>device/store/asset-bindings.json</c>.</summary>
public sealed record AssetBindingsFile
{
    public int Schema { get; init; } = 1;
    public Dictionary<string, Dictionary<string, AssetBinding>> Apps { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>User-configured custom scan roots persisted in <c>device/settings/asset-scan.json</c>.</summary>
public sealed record AssetScanSettings
{
    public List<string> CustomRoots { get; init; } = [];
}

/// <summary>An uninstalled app whose cached local assets matched a rule in <c>asset-rules.json</c> with a non-empty <c>repo</c>.</summary>
public sealed record MatchedUninstalledAsset(
    string Id,
    string Repo,
    string Name,
    IReadOnlyDictionary<string, string> Names,
    int MatchedSlotCount)
{
    public string NameIn(string language) =>
        Names.TryGetValue(language, out var localized) && localized.Length > 0 ? localized
        : Name.Length > 0 ? Name
        : Id;
}

/// <summary>Outcome of reconciling <c>device/store/asset-rules.json</c> (schema 2) against installed packages.</summary>
public sealed record AssetRulesSyncResult(
    AssetRulesCatalog Catalog,
    bool Written,
    bool MigratedFromLegacySchema,
    bool RemovedLegacyMetadata,
    bool WasValidV2Before);

/// <summary>Runtime/UI status of one Schema 5 asset slot.</summary>
public enum AssetSlotStatus
{
    Hosted,
    Manual,
    Unpacked,
    Auto,
    Offline,
    Missing,
}

/// <summary>Resolved view of one slot for an installed app (0 disk traversal; uses cache + direct target stat).</summary>
public sealed record ResolvedAssetSlot(
    ManifestAsset Slot,
    AssetSlotStatus Status,
    AssetBinding? Binding,
    string? EffectivePath)
{
    public bool IsReady => Status is AssetSlotStatus.Hosted or AssetSlotStatus.Manual or AssetSlotStatus.Unpacked or AssetSlotStatus.Auto;
}

/// <summary>One active slot exported into <c>GIZLET_ASSETS_JSON</c> and <c>GIZLET_ASSET_&lt;UPPER_SNAKE&gt;_PATH</c>.</summary>
public sealed record BoundAssetEnv(
    string Name,
    string Kind,
    string Mount,
    string Path,
    string Mode);

/// <summary>Identifies a disk volume key (<c>uuid:&lt;id&gt;</c> or <c>path:&lt;root&gt;</c>) and human label.</summary>
public interface IVolumeResolver
{
    (string VolumeKey, string Label) Resolve(string path);
}

/// <summary>Cross-platform fallback volume resolver keyed by normalized root path.</summary>
public sealed class PathVolumeResolver : IVolumeResolver
{
    public static PathVolumeResolver Instance { get; } = new();

    public (string VolumeKey, string Label) Resolve(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(full) ?? full;
        var label = Path.GetFileName(full);
        if (string.IsNullOrEmpty(label)) label = root;
        return ($"path:{full}", label);
    }
}

internal static class StoreFileLock
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Acquires an exclusive cross-process lock file adjacent to a store JSON file (e.g.
    /// <c>asset-rules.lock</c> or <c>asset-index.lock</c>). Callers MUST NEVER hold two store locks
    /// simultaneously (in particular, never nest <c>asset-rules.lock</c> and <c>asset-index.lock</c>).
    /// </summary>
    public static FileStream Acquire(string lockPath)
    {
        var dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(10);
            }
        }
    }
}

/// <summary>Thread- and process-safe persistence for <c>device/store/asset-index.json</c>.</summary>
public sealed class AssetIndexStore(string path)
{
    public const string LockFileName = "asset-index.lock";

    readonly string fullPath = Path.GetFullPath(path);
    readonly string lockPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, LockFileName);
    readonly Lock gate = new();

    public AssetIndexFile Read()
    {
        lock (gate) return JsonFile.Read<AssetIndexFile>(fullPath) ?? new AssetIndexFile();
    }

    public AssetIndexFile Update(Func<AssetIndexFile, AssetIndexFile> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            using var fileLock = StoreFileLock.Acquire(lockPath);
            var current = JsonFile.Read<AssetIndexFile>(fullPath) ?? new AssetIndexFile();
            var next = change(current);
            JsonFile.Write(fullPath, next);
            return next;
        }
    }

    /// <summary>
    /// Removes cached match entries for every <c>app_id</c> that is neither in
    /// <paramref name="installedAppIds"/> nor in <paramref name="ruleAppIds"/>.
    /// Returns the number of per-volume app entries removed; does not touch disk when the file is
    /// missing or already clean. Never invoke while holding <see cref="AssetRulesStore.LockFileName"/>.
    /// </summary>
    public int PruneStaleApps(IReadOnlySet<string> installedAppIds, IReadOnlySet<string> ruleAppIds)
    {
        ArgumentNullException.ThrowIfNull(installedAppIds);
        ArgumentNullException.ThrowIfNull(ruleAppIds);
        lock (gate)
        {
            if (!File.Exists(fullPath)) return 0;
            using var fileLock = StoreFileLock.Acquire(lockPath);
            var current = JsonFile.Read<AssetIndexFile>(fullPath);
            if (current is null || current.Volumes.Count == 0) return 0;

            var removed = 0;
            var nextVolumes = new Dictionary<string, AssetVolumeIndex>(current.Volumes.Count, StringComparer.Ordinal);
            foreach (var (volKey, vol) in current.Volumes)
            {
                if (vol.Matches.Count == 0)
                {
                    nextVolumes[volKey] = vol;
                    continue;
                }
                var volRemoved = 0;
                foreach (var appId in vol.Matches.Keys)
                {
                    if (!installedAppIds.Contains(appId) && !ruleAppIds.Contains(appId))
                        volRemoved++;
                }
                if (volRemoved == 0)
                {
                    nextVolumes[volKey] = vol;
                    continue;
                }
                var kept = new Dictionary<string, Dictionary<string, List<AssetIndexMatch>>>(vol.Matches.Count - volRemoved, StringComparer.Ordinal);
                foreach (var (appId, slots) in vol.Matches)
                {
                    if (installedAppIds.Contains(appId) || ruleAppIds.Contains(appId))
                        kept[appId] = slots;
                }
                nextVolumes[volKey] = vol with { Matches = kept };
                removed += volRemoved;
            }
            if (removed > 0)
            {
                JsonFile.Write(fullPath, current with { Volumes = nextVolumes });
            }
            return removed;
        }
    }
}

/// <summary>Thread-safe persistence for <c>device/store/asset-bindings.json</c>.</summary>
public sealed class AssetBindingsStore(string path)
{
    readonly Lock gate = new();

    public AssetBindingsFile Read()
    {
        lock (gate) return JsonFile.Read<AssetBindingsFile>(path) ?? new AssetBindingsFile();
    }

    public Dictionary<string, AssetBinding> ForApp(string appId)
    {
        lock (gate)
        {
            var file = JsonFile.Read<AssetBindingsFile>(path);
            return file is not null && file.Apps.TryGetValue(appId, out var slots)
                ? new Dictionary<string, AssetBinding>(slots, StringComparer.Ordinal)
                : new Dictionary<string, AssetBinding>(StringComparer.Ordinal);
        }
    }

    public AssetBindingsFile Update(Func<AssetBindingsFile, AssetBindingsFile> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            var current = JsonFile.Read<AssetBindingsFile>(path) ?? new AssetBindingsFile();
            var next = change(current);
            JsonFile.Write(path, next);
            return next;
        }
    }

    public void SetBinding(string appId, string slotName, AssetBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        Update(file =>
        {
            var apps = new Dictionary<string, Dictionary<string, AssetBinding>>(file.Apps, StringComparer.Ordinal);
            var slots = apps.TryGetValue(appId, out var existing)
                ? new Dictionary<string, AssetBinding>(existing, StringComparer.Ordinal)
                : new Dictionary<string, AssetBinding>(StringComparer.Ordinal);
            slots[slotName] = binding;
            apps[appId] = slots;
            return file with { Apps = apps };
        });
    }

    public bool RemoveBinding(string appId, string slotName)
    {
        var removed = false;
        Update(file =>
        {
            if (!file.Apps.TryGetValue(appId, out var existing) || !existing.ContainsKey(slotName))
                return file;
            var apps = new Dictionary<string, Dictionary<string, AssetBinding>>(file.Apps, StringComparer.Ordinal);
            var slots = new Dictionary<string, AssetBinding>(existing, StringComparer.Ordinal);
            removed = slots.Remove(slotName);
            if (slots.Count == 0) apps.Remove(appId);
            else apps[appId] = slots;
            return file with { Apps = apps };
        });
        return removed;
    }
}

/// <summary>Thread-safe persistence for <c>device/settings/asset-scan.json</c>.</summary>
public sealed class AssetScanSettingsStore(string path)
{
    readonly Lock gate = new();

    public AssetScanSettings Read()
    {
        lock (gate) return JsonFile.Read<AssetScanSettings>(path) ?? new AssetScanSettings();
    }

    public AssetScanSettings Update(Func<AssetScanSettings, AssetScanSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            var current = JsonFile.Read<AssetScanSettings>(path) ?? new AssetScanSettings();
            var next = change(current);
            JsonFile.Write(path, next);
            return next;
        }
    }
}

/// <summary>
/// Offline persistence and reconciliation for local <c>device/store/asset-rules.json</c> (schema 2),
/// shared with Gizlet OS and macOS. Maintains <c>source = "installed"</c> entries derived from
/// installed Schema 5 apps/services with non-empty <c>detect</c> rules while preserving all
/// <c>source = "external"</c> entries. Writes atomically under <c>asset-rules.lock</c> (never nested
/// with <c>asset-index.lock</c>) only when content changes or the file is not valid <c>schema: 2</c>,
/// and deletes legacy <c>asset-rules.meta.json</c> / <c>asset-rules.etag</c> files on write/reconcile.
/// </summary>
public sealed class AssetRulesStore
{
    public const string LockFileName = "asset-rules.lock";
    public const string LegacyMetaFileName = "asset-rules.meta.json";
    public const string LegacyEtagFileName = "asset-rules.etag";

    static readonly string[] LegacySidecarNames = [LegacyMetaFileName, LegacyEtagFileName];

    readonly string fullPath;
    readonly string lockPath;
    readonly string legacyMetaPath;
    readonly string legacyEtagPath;
    readonly Lock gate = new();

    public AssetRulesStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath)!;
        lockPath = Path.Combine(dir, LockFileName);
        legacyMetaPath = Path.Combine(dir, LegacyMetaFileName);
        legacyEtagPath = Path.Combine(dir, LegacyEtagFileName);
    }

    public string FilePath => fullPath;

    readonly record struct DiskState(bool FileExists, bool ValidV2, AssetRulesCatalog Catalog);

    /// <summary>
    /// Parses a UTF-8 JSON <c>asset-rules.json</c> payload strictly as <c>schema: 2</c>.
    /// Returns <see langword="false"/> for corrupt JSON, missing <c>schema</c> (decodes to <c>0</c>),
    /// any <c>schema != 2</c>, invalid <c>source</c>, or non-object/null entry shapes.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8Json, out AssetRulesCatalog catalog)
    {
        catalog = AssetRulesCatalog.Empty();
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
            utf8Json = utf8Json[3..];
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("schema", out var schemaEl)
                || schemaEl.ValueKind != JsonValueKind.Number
                || !schemaEl.TryGetInt32(out var schema)
                || schema != AssetRulesCatalog.CurrentSchema)
            {
                return false;
            }
            if (root.TryGetProperty("updated_at", out var updatedEl) && updatedEl.ValueKind != JsonValueKind.String)
                return false;
            if (root.TryGetProperty("entries", out var entriesEl))
            {
                if (entriesEl.ValueKind != JsonValueKind.Array) return false;
                foreach (var item in entriesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) return false;
                }
            }
            var parsed = root.Deserialize<AssetRulesCatalog>(JsonFile.Options);
            if (parsed is not { IsCurrentSchema: true }
                || parsed.Entries.Any(e => e is null || e.Detect.Any(d => d is null)))
            {
                return false;
            }
            catalog = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads <c>asset-rules.json</c> without creating directories, acquiring locks, or mutating disk.
    /// Returns an empty <c>schema: 2</c> catalog when missing, corrupt, or <c>schema != 2</c>.
    /// </summary>
    public AssetRulesCatalog Read()
    {
        lock (gate) return InspectDisk().Catalog;
    }

    /// <summary>Builds <c>source = "installed"</c> entries for one Schema 5 app or service manifest.</summary>
    public static List<AssetRuleEntry> EntriesForApp(PackageManifest manifest, string? repo = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return BuildEntries(manifest.Schema, manifest.Kind, manifest.Id, manifest.Name, manifest.Names, manifest.Assets, repo);
    }

    /// <summary>Builds <c>source = "installed"</c> entries for one installed desktop app.</summary>
    public static List<AssetRuleEntry> EntriesForApp(InstalledApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return EntriesForApp(app.Manifest, app.Origin?.Repo);
    }

    /// <summary>Builds <c>source = "installed"</c> entries for one Schema 5 app or service installed on a TF card.</summary>
    public static List<AssetRuleEntry> EntriesForCardPackage(CardPackage package, string? repo = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        return BuildEntries(package.Schema, package.Kind, package.Id, package.Name, package.Names, package.Assets, repo ?? package.Origin?.Repo);
    }

    /// <summary>Collects the distinct non-empty <c>id</c> values referenced by <paramref name="catalog"/>.</summary>
    public static HashSet<string> AppIdsOf(AssetRulesCatalog? catalog)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (catalog is not { IsCurrentSchema: true }) return ids;
        foreach (var entry in catalog.Entries)
        {
            if (!string.IsNullOrEmpty(entry.Id)) ids.Add(entry.Id);
        }
        return ids;
    }

    /// <summary>
    /// Pure in-memory reconciliation for read-only volumes (e.g. a mounted 4-partition card): keeps all
    /// <c>source = "external"</c> entries when <paramref name="existing"/> is a valid <c>schema: 2</c>
    /// catalog, replaces all <c>source = "installed"</c> entries with <paramref name="installedEntries"/>,
    /// and sorts deterministically by <c>(id, asset, source)</c>. Never touches disk.
    /// </summary>
    public static AssetRulesCatalog ReconcileInMemory(
        AssetRulesCatalog? existing,
        IEnumerable<AssetRuleEntry> installedEntries,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(installedEntries);
        var validV2 = existing is { IsCurrentSchema: true };
        var external = validV2
            ? existing!.Entries.Where(e => e is not null && !AssetRuleSource.IsInstalled(e.Source))
            : [];
        var installed = DeduplicateInstalled(installedEntries);
        var nextEntries = SortEntries(external.Concat(installed));
        if (validV2 && EntriesEqual(existing!.Entries, nextEntries))
        {
            return existing;
        }
        return new AssetRulesCatalog
        {
            Schema = AssetRulesCatalog.CurrentSchema,
            UpdatedAt = FormatTimestamp(now),
            Entries = nextEntries,
        };
    }

    /// <summary>
    /// Reconciles all <c>source = "installed"</c> entries against <paramref name="installedApps"/>,
    /// preserving all <c>source = "external"</c> entries when the file is already valid <c>schema: 2</c>
    /// and discarding legacy/corrupt entries otherwise.
    /// </summary>
    public AssetRulesSyncResult SyncLocalRules(IEnumerable<InstalledApp> installedApps, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(installedApps);
        var installedEntries = DeduplicateInstalled(installedApps.SelectMany(EntriesForApp));
        return Mutate(
            canSkipWhenMissing: () => installedEntries.Count == 0,
            computeNext: state =>
            {
                var external = state.ValidV2
                    ? state.Catalog.Entries.Where(e => !AssetRuleSource.IsInstalled(e.Source))
                    : [];
                return SortEntries(external.Concat(installedEntries));
            },
            now);
    }

    /// <summary>
    /// Inserts or replaces <c>source = "installed"</c> entries for <paramref name="app"/> while
    /// preserving all other installed entries and all <c>source = "external"</c> entries (including
    /// external entries for <paramref name="app"/>). If the existing file is missing, corrupt, or
    /// <c>schema != 2</c> and <paramref name="listAllOnRebuild"/> is provided, rebuilds all installed
    /// entries in a single write.
    /// </summary>
    public AssetRulesSyncResult UpsertInstalledRules(
        InstalledApp app,
        Func<IEnumerable<InstalledApp>>? listAllOnRebuild = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        return UpsertInstalledRules(app.Manifest, app.Origin?.Repo, listAllOnRebuild, now);
    }

    /// <summary>Manifest overload of <see cref="UpsertInstalledRules(InstalledApp, Func{IEnumerable{InstalledApp}}?, DateTimeOffset?)"/>.</summary>
    public AssetRulesSyncResult UpsertInstalledRules(
        PackageManifest manifest,
        string? repo = null,
        Func<IEnumerable<InstalledApp>>? listAllOnRebuild = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var appEntries = EntriesForApp(manifest, repo);
        List<AssetRuleEntry>? rebuiltCache = null;
        List<AssetRuleEntry> GetRebuilt()
        {
            if (rebuiltCache is not null) return rebuiltCache;
            var combined = new List<AssetRuleEntry>(appEntries);
            if (listAllOnRebuild is not null)
            {
                foreach (var other in listAllOnRebuild())
                {
                    if (string.Equals(other.Id, manifest.Id, StringComparison.Ordinal)) continue;
                    combined.AddRange(EntriesForApp(other));
                }
            }
            return rebuiltCache = DeduplicateInstalled(combined);
        }

        return Mutate(
            canSkipWhenMissing: () => appEntries.Count == 0 && (listAllOnRebuild is null || GetRebuilt().Count == 0),
            computeNext: state =>
            {
                if (!state.ValidV2)
                {
                    return SortEntries(GetRebuilt());
                }
                var kept = state.Catalog.Entries.Where(e =>
                    !AssetRuleSource.IsInstalled(e.Source)
                    || !string.Equals(e.Id, manifest.Id, StringComparison.Ordinal));
                return SortEntries(kept.Concat(appEntries));
            },
            now);
    }

    /// <summary>
    /// Removes <c>source = "installed"</c> entries for <paramref name="appId"/> while preserving all
    /// <c>source = "external"</c> entries (including external entries for <paramref name="appId"/>).
    /// </summary>
    public AssetRulesSyncResult RemoveInstalledRules(
        string appId,
        Func<IEnumerable<InstalledApp>>? listAllOnRebuild = null,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        List<AssetRuleEntry>? rebuiltCache = null;
        List<AssetRuleEntry> GetRebuilt()
        {
            if (rebuiltCache is not null) return rebuiltCache;
            if (listAllOnRebuild is null) return rebuiltCache = [];
            return rebuiltCache = DeduplicateInstalled(
                listAllOnRebuild()
                    .Where(a => !string.Equals(a.Id, appId, StringComparison.Ordinal))
                    .SelectMany(EntriesForApp));
        }

        return Mutate(
            canSkipWhenMissing: () => listAllOnRebuild is null || GetRebuilt().Count == 0,
            computeNext: state =>
            {
                if (!state.ValidV2)
                {
                    return SortEntries(GetRebuilt());
                }
                var kept = state.Catalog.Entries.Where(e =>
                    !AssetRuleSource.IsInstalled(e.Source)
                    || !string.Equals(e.Id, appId, StringComparison.Ordinal));
                return SortEntries(kept);
            },
            now);
    }

    AssetRulesSyncResult Mutate(Func<bool> canSkipWhenMissing, Func<DiskState, List<AssetRuleEntry>> computeNext, DateTimeOffset? now)
    {
        lock (gate)
        {
            if (!File.Exists(fullPath) && !HasLegacySidecars() && canSkipWhenMissing())
            {
                return new AssetRulesSyncResult(
                    AssetRulesCatalog.Empty(),
                    Written: false,
                    MigratedFromLegacySchema: false,
                    RemovedLegacyMetadata: false,
                    WasValidV2Before: false);
            }

            using var fileLock = StoreFileLock.Acquire(lockPath);
            var state = InspectDisk();
            var migrated = state.FileExists && !state.ValidV2;
            var nextEntries = computeNext(state);
            var needsWrite = state.ValidV2
                ? !EntriesEqual(state.Catalog.Entries, nextEntries)
                : state.FileExists || nextEntries.Count > 0;

            AssetRulesCatalog resultCatalog;
            if (needsWrite)
            {
                resultCatalog = new AssetRulesCatalog
                {
                    Schema = AssetRulesCatalog.CurrentSchema,
                    UpdatedAt = FormatTimestamp(now),
                    Entries = nextEntries,
                };
                JsonFile.Write(fullPath, resultCatalog);
            }
            else
            {
                resultCatalog = state.ValidV2 ? state.Catalog : AssetRulesCatalog.Empty();
            }

            var removedLegacy = DeleteLegacySidecars();
            return new AssetRulesSyncResult(
                resultCatalog,
                Written: needsWrite,
                MigratedFromLegacySchema: migrated,
                RemovedLegacyMetadata: removedLegacy,
                WasValidV2Before: state.ValidV2);
        }
    }

    DiskState InspectDisk()
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            bytes = ms.ToArray();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DiskState(FileExists: false, ValidV2: false, AssetRulesCatalog.Empty());
        }
        return TryParse(bytes, out var catalog)
            ? new DiskState(FileExists: true, ValidV2: true, catalog)
            : new DiskState(FileExists: true, ValidV2: false, AssetRulesCatalog.Empty());
    }

    bool HasLegacySidecars() => File.Exists(legacyMetaPath) || File.Exists(legacyEtagPath);

    bool DeleteLegacySidecars()
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir)) return false;
        var removed = false;
        foreach (var name in LegacySidecarNames)
        {
            var sidecar = Path.Combine(dir, name);
            if (!File.Exists(sidecar)) continue;
            try
            {
                File.Delete(sidecar);
                removed = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        return removed;
    }

    static string FormatTimestamp(DateTimeOffset? now) =>
        (now ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    static List<AssetRuleEntry> BuildEntries(
        int schema,
        string kind,
        string id,
        string name,
        IReadOnlyDictionary<string, string> names,
        IReadOnlyList<ManifestAsset> assets,
        string? repo)
    {
        if (schema < PackageManifest.Schema5 || kind is not ("app" or "service") || string.IsNullOrEmpty(id))
            return [];
        var list = new List<AssetRuleEntry>();
        var seenSlots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in assets)
        {
            if (string.IsNullOrEmpty(slot.Name) || slot.Detect.Count == 0) continue;
            if (!seenSlots.Add(slot.Name)) continue;
            var sortedNames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (lang, text) in names.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                sortedNames[lang] = text;
            }
            list.Add(new AssetRuleEntry
            {
                Source = AssetRuleSource.Installed,
                Repo = repo ?? "",
                Id = id,
                Name = name,
                Names = sortedNames,
                Asset = slot.Name,
                Kind = AssetKind.IsValid(slot.Kind) ? slot.Kind : AssetKind.Dir,
                Mount = slot.Mount,
                Required = slot.Required,
                Download = slot.Download,
                Detect = slot.Detect.ToList(),
            });
        }
        return list;
    }

    static List<AssetRuleEntry> DeduplicateInstalled(IEnumerable<AssetRuleEntry> entries)
    {
        var seen = new HashSet<(string Id, string Asset)>();
        var list = new List<AssetRuleEntry>();
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.Id) || string.IsNullOrEmpty(entry.Asset) || entry.Detect.Count == 0)
                continue;
            if (seen.Add((entry.Id, entry.Asset)))
            {
                list.Add(AssetRuleSource.IsInstalled(entry.Source) ? entry : entry with { Source = AssetRuleSource.Installed });
            }
        }
        return list;
    }

    static List<AssetRuleEntry> SortEntries(IEnumerable<AssetRuleEntry> entries) =>
        entries
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ThenBy(e => e.Asset, StringComparer.Ordinal)
            .ThenBy(e => e.Source, StringComparer.Ordinal)
            .ToList();

    static bool EntriesEqual(List<AssetRuleEntry> a, List<AssetRuleEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!a[i].ContentEquals(b[i])) return false;
        }
        return true;
    }
}
