using System.Text.Json.Serialization;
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

/// <summary>HTTP cache metadata for <c>device/store/asset-rules.json</c>.</summary>
public sealed record AssetRulesMeta
{
    public string? ETag { get; init; }
    public DateTimeOffset? FetchedAt { get; init; }
}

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

/// <summary>Thread-safe persistence for <c>device/store/asset-index.json</c>.</summary>
public sealed class AssetIndexStore(string path)
{
    readonly Lock gate = new();

    public AssetIndexFile Read()
    {
        lock (gate) return JsonFile.Read<AssetIndexFile>(path) ?? new AssetIndexFile();
    }

    public AssetIndexFile Update(Func<AssetIndexFile, AssetIndexFile> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            var current = JsonFile.Read<AssetIndexFile>(path) ?? new AssetIndexFile();
            var next = change(current);
            JsonFile.Write(path, next);
            return next;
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
/// Caches <c>GET /api/v1/asset-rules.json</c> with HTTP <c>ETag</c> / <c>304 Not Modified</c> and
/// offline fallback outside app directories.
/// </summary>
public sealed class AssetRulesStore(string cachePath, string metaPath)
{
    readonly Lock gate = new();

    public AssetRulesCatalog ReadCached()
    {
        lock (gate) return JsonFile.Read<AssetRulesCatalog>(cachePath) ?? new AssetRulesCatalog();
    }

    public AssetRulesMeta ReadMeta()
    {
        lock (gate) return JsonFile.Read<AssetRulesMeta>(metaPath) ?? new AssetRulesMeta();
    }

    public async Task<AssetRulesCatalog> RefreshAsync(StoreClient store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var meta = ReadMeta();
        try
        {
            var fetched = await store.AssetRulesAsync(meta.ETag, cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                if (!fetched.NotModified && fetched.Catalog is not null)
                {
                    JsonFile.Write(cachePath, fetched.Catalog);
                }
                JsonFile.Write(metaPath, new AssetRulesMeta { ETag = fetched.ETag ?? meta.ETag, FetchedAt = DateTimeOffset.UtcNow });
                return fetched.Catalog ?? JsonFile.Read<AssetRulesCatalog>(cachePath) ?? new AssetRulesCatalog();
            }
        }
        catch (Exception e) when (e is GizletException { Error: GizletError.StoreUnavailable or GizletError.StoreNoPackage } or HttpRequestException or TaskCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            return ReadCached();
        }
    }
}
