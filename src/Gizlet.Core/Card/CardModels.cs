using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Library;

namespace Gizlet.Core.Card;

/// <summary>A gizlet-card error: one of the codes below, with its message.</summary>
public sealed class CardToolException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string Exists = "exists";
    public const string NoSpace = "no_space";
    public const string Interrupted = "interrupted";
    public const string FsErrors = "fs_errors";
    public const string Unsupported = "unsupported";
    public const string Checksum = "checksum";
    public const string Verify = "verify";
    public const string Invalid = "invalid";
    public const string Io = "io";
    /// <summary><c>install</c>: the package is not for the card's handheld.</summary>
    public const string Target = "target";
    /// <summary><c>install</c>: the package needs a full-tier device and the card's is lite.</summary>
    public const string Tier = "tier";
    /// <summary><c>install</c> before gizlet-card 0.3.1: the app installed under that ID came from another repository, or from a file. Newer ones replace it.</summary>
    public const string Origin = "origin";
    /// <summary><c>install</c> (gizlet-card 0.5.0+): an asset pack marked <c>reuse: true</c> could not be verified on the card; download the <c>.gzla</c> and retry with <c>src</c>.</summary>
    public const string ReuseInvalid = "reuse_invalid";
    /// <summary><c>asset_remove</c> (gizlet-card 0.6.0+): cannot remove an asset slot declared <c>required: true</c>.</summary>
    public const string AssetRequired = "asset_required";
    /// <summary>The helper's own: the card was taken out, put back or swapped while open.</summary>
    public const string DiskChanged = "disk_changed";
    /// <summary>The helper's own: it stopped, or the connection to it ended.</summary>
    public const string Closed = "closed";
    /// <summary>The helper's own: a card write failed; <see cref="Gizlet"/> says why.</summary>
    public const string Write = "write";
    /// <summary>The helper's own: Windows could not eject the card (a volume in use, or the reader refused).</summary>
    public const string NotEjected = "not_ejected";

    public string Code { get; } = code;
    /// <summary>For <see cref="NoSpace"/>: the bytes needed and free.</summary>
    public long? Needed { get; init; }
    public long? Free { get; init; }
    /// <summary>For <see cref="Verify"/> or <see cref="Write"/> with <see cref="GizletError.DiskVerifyFailed"/>: the byte offset where read-back differed.</summary>
    public long? Offset { get; init; }
    /// <summary>For <see cref="Write"/>: the card writer's error.</summary>
    public GizletError? Gizlet { get; init; }

    internal static CardToolException From(JsonNode? error)
    {
        var code = Nodes.Text(error?["code"]) ?? Io;
        var message = Nodes.Text(error?["message"]) ?? code;
        GizletError? gizlet = Enum.TryParse<GizletError>(Nodes.Text(error?["gizlet"]), out var parsed) ? parsed : null;
        return new CardToolException(code, message)
        {
            Needed = Nodes.Number(error?["needed"]),
            Free = Nodes.Number(error?["free"]),
            Offset = Nodes.Number(error?["offset"]),
            Gizlet = gizlet,
        };
    }

}

/// <summary>Values read from JSON lines as gizlet-card writes them.</summary>
public static class Nodes
{
    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number
        : node is JsonValue i && i.TryGetValue<int>(out var intValue) ? intValue
        : node is JsonValue d && d.TryGetValue<double>(out var real) && real >= 0 && real <= long.MaxValue && real == Math.Floor(real) ? (long)real : null;

    public static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}

/// <summary>A request's progress: bytes or items done of the total, and the file at hand.</summary>
public readonly record struct CardProgress(long Done, long Total, string? Name);

/// <summary><c>open</c>: the data filesystem's state. <c>interrupted</c> and <c>errors</c> are read-only.</summary>
public sealed record CardOpenState(string State, bool Writable, long FreeBytes, string? Uuid)
{
    public const string Clean = "clean";
    public const string Recovered = "recovered";
    public const string Interrupted = "interrupted";
    public const string Errors = "errors";

    internal static CardOpenState Parse(JsonNode? node) => new(
        Nodes.Text(node?["state"]) ?? Errors,
        node?["writable"] is JsonValue w && w.TryGetValue<bool>(out var writable) && writable,
        Nodes.Number(node?["free_bytes"]) ?? 0,
        Nodes.Text(node?["uuid"]));
}

/// <summary><c>check</c> and <c>close</c>: whether the filesystem checked clean.</summary>
public sealed record CardCheck(bool Ok, IReadOnlyList<string> Problems)
{
    internal static CardCheck Parse(JsonNode? node) => new(
        node?["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok,
        node?["problems"] is JsonArray problems ? problems.Select(p => Nodes.Text(p) ?? "").Where(p => p.Length > 0).ToList() : []);
}

/// <summary>An app, service or runtime installed on the card, from its <c>manifest.json</c>.</summary>
public sealed record CardPackage
{
    public required string Kind { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
    public required string Version { get; init; }
    public string? Category { get; init; }
    public string? Color { get; init; }
    public string? Target { get; init; }
    public string? Tier { get; init; }
    /// <summary>What its installed folder takes, from gizlet-card 0.2.0; null before.</summary>
    public long? Bytes { get; init; }
    /// <summary>Inline origin from <c>device/packages/runtimes/&lt;id&gt;/origin.json</c>, returned by gizlet-card 0.4.0+.</summary>
    public AppOrigin? Origin { get; init; }
    /// <summary>App IDs that depend directly or transitively on this runtime, returned by gizlet-card 0.4.0+.</summary>
    public IReadOnlyList<string> Dependents { get; init; } = [];
    public string? Runner { get; init; }
    public IReadOnlyList<string> Runtimes { get; init; } = [];
    /// <summary>Manifest schema version (2, 3, 4, or 5).</summary>
    public int Schema { get; init; } = 2;
    /// <summary>Asset slots declared in this package's Schema 4 or Schema 5 <c>manifest.json</c>; empty for non-split packages.</summary>
    public IReadOnlyList<Packages.ManifestAsset> Assets { get; init; } = [];
    /// <summary>
    /// Sorted hosted asset slot names currently installed on the card (from <c>.gizlet/assets/&lt;name&gt;.CHECKSUMS</c>),
    /// returned by gizlet-card 0.6.0+; null when returned by gizlet-card 0.5.0.
    /// </summary>
    public IReadOnlyList<string>? InstalledAssets { get; init; }

    public bool IsService => Kind == "service";
    public bool IsRuntime => Kind == "runtime";
    public bool IsSplit => Assets.Count > 0;
    public bool IsHostedAssetInstalled(string name) =>
        InstalledAssets is not null
            ? InstalledAssets.Contains(name, StringComparer.Ordinal)
            : Assets.Any(a => a.Download && string.Equals(a.Name, name, StringComparison.Ordinal));
    public IReadOnlyList<string> RuntimeDependencies => Gizlet.Core.Packages.PackageManifest.CollectRuntimeDeps(Runner, Runtimes);
    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name;
}

/// <summary>The handheld's <c>device/info.json</c>, rewritten at every boot.</summary>
public sealed record DeviceInfo
{
    public string? Model { get; init; }
    public IReadOnlyList<string> Targets { get; init; } = [];
    public string? Tier { get; init; }
    /// <summary>The read-only base image's release tag.</summary>
    public string? Base { get; init; }
    public string? Launcher { get; init; }
    public string? Runtime { get; init; }
    public string? SystemChannel { get; init; }
    /// <summary>The highest <c>plan.json</c> schema it applies.</summary>
    public int Inbox { get; init; }
    /// <summary>Apps and services no longer run as root (<c>unprivileged</c>); false on older systems, which do not say.</summary>
    public bool Unprivileged { get; init; }
}

/// <summary>One change's outcome in the handheld's <c>results.json</c>.</summary>
public sealed record CardResult(string Op, string? Id, string? Version, string? Tag, string Status, string? Code, string? Message)
{
    public const string Done = "done";
    public const string Rejected = "rejected";
    public const string Deferred = "deferred";
}

/// <summary>The handheld's <c>results.json</c>: how it applied the latest plan.</summary>
public sealed record CardResults(string? Plan, string? From, DateTimeOffset? Started, DateTimeOffset? Finished, IReadOnlyList<CardResult> Results)
{
    public int DoneCount => Results.Count(r => r.Status == CardResult.Done);
    public int RejectedCount => Results.Count(r => r.Status == CardResult.Rejected);
    public int DeferredCount => Results.Count(r => r.Status == CardResult.Deferred);

    public static CardResults? Parse(JsonNode? node)
    {
        if (node is not JsonObject root) return null;
        var results = new List<CardResult>();
        if (root["results"] is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                if (Nodes.Text(item["op"]) is not { } op || Nodes.Text(item["status"]) is not { } status) continue;
                results.Add(new CardResult(op, Nodes.Text(item["id"]), Nodes.Text(item["version"]), Nodes.Text(item["tag"]),
                    status, Nodes.Text(item["code"]), Nodes.Text(item["message"])));
            }
        }
        return new CardResults(Nodes.Text(root["plan"]), Nodes.Text(root["from"]),
            Time(root["started"]), Time(root["finished"]), results);
    }

    static DateTimeOffset? Time(JsonNode? node) =>
        Nodes.Text(node) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : null;
}

/// <summary>
/// An entry of <c>device/inbox/</c>: its bytes (a folder's files together), and for a package, what its
/// files take unpacked (the sum of its zip entries' sizes), when gizlet-card could read them.
/// </summary>
public sealed record InboxEntry(string Name, long Bytes, long? UnpackedBytes = null);

/// <summary>A profile on the card: <c>profiles/&lt;id&gt;/</c>, named in its <c>profile.ini</c>.</summary>
public sealed record CardProfile(string Id, string Name)
{
    /// <summary>The card path of its home folder, or of <paramref name="parts"/> below it.</summary>
    public string Home(params IEnumerable<string> parts) => CardPaths.Home(Id, parts);
}

/// <summary><c>info</c>: what is on the card, read from its data partition.</summary>
public sealed record CardInfo
{
    public long FreeBytes { get; init; }
    /// <summary>Free bytes on the 4-partition <c>GIZLETDATA</c> (<c>/media/tf1</c>) exFAT user volume when mounted and read before locking, or <see langword="null"/> on legacy 3-partition cards.</summary>
    public long? UserDataFreeBytes { get; init; }
    /// <summary>Total bytes on the 4-partition <c>GIZLETDATA</c> (<c>/media/tf1</c>) exFAT user volume when known.</summary>
    public long? UserDataTotalBytes { get; init; }
    public IReadOnlyList<CardPackage> Packages { get; init; } = [];
    public IReadOnlyDictionary<string, AppOrigin> Origins { get; init; } = new Dictionary<string, AppOrigin>();
    public DeviceInfo? Device { get; init; }
    /// <summary>The pending <c>plan.json</c>, as read.</summary>
    public InboxPlan? Plan { get; init; }
    /// <summary>
    /// A <c>plan.json</c> this version cannot read whole: another schema, or changes it does not know.
    /// Writing would drop them, so the card's apps are not changed until the handheld has made them.
    /// </summary>
    public bool PlanUnreadable { get; init; }
    public CardResults? Results { get; init; }
    /// <summary>Every entry of <c>device/inbox/</c>, <c>plan.json</c> and <c>results.json</c> included.</summary>
    public IReadOnlyList<InboxEntry> Inbox { get; init; } = [];
    public IReadOnlyList<CardProfile> Profiles { get; init; } = [];
    /// <summary>
    /// The profile the handheld starts next (<c>device/boot-profile</c>, else the oldest), which a favorite
    /// installed from this PC is starred in; null with no profile yet. From gizlet-card 0.2.0.
    /// </summary>
    public string? BootProfile { get; init; }

    /// <summary>
    /// Local <c>schema: 2</c> <c>device/store/asset-rules.json</c> reconciled in memory against the card's
    /// installed packages when read from a mounted 4-partition volume (never written back to a read-only card).
    /// </summary>
    public Store.AssetRulesCatalog? AssetRules { get; init; }

    /// <summary>
    /// Reconciles <see cref="AssetRules"/> (preserving <c>external</c> entries when valid <c>schema: 2</c>)
    /// against <see cref="Packages"/> and <see cref="Origins"/> in memory without writing to the card.
    /// </summary>
    public Store.AssetRulesCatalog ReconciledAssetRules(DateTimeOffset? now = null) =>
        Assets.AssetRulesStore.ReconcileInMemory(
            AssetRules,
            Packages.SelectMany(p => Assets.AssetRulesStore.EntriesForCardPackage(p, OriginFor(p.Id)?.Repo)),
            now);

    /// <summary>User-facing packages installed on the card (apps and services), hiding shared runtimes.</summary>
    public IReadOnlyList<CardPackage> UserPackages => Packages.Where(p => !p.IsRuntime).ToList();

    /// <summary>Shared runtimes installed on the card.</summary>
    public IReadOnlyList<CardPackage> RuntimePackages => Packages.Where(p => p.IsRuntime).ToList();

    /// <summary>The Store origin for <paramref name="id"/>, from <see cref="Origins"/> or inline on a runtime package.</summary>
    public AppOrigin? OriginFor(string id) =>
        Origins.TryGetValue(id, out var origin) ? origin : Packages.FirstOrDefault(p => p.Id == id)?.Origin;

    /// <summary>
    /// Whether the card currently holds an installed copy of <paramref name="id"/> declaring the exact same
    /// content (<see cref="Packages.ManifestAsset.SameContent"/>) as <paramref name="asset"/>, eligible for
    /// zero-copy <c>reuse: true</c> on update (matched by ID alone, supporting cross-repo replacement).
    /// </summary>
    public bool CanReuseAsset(string id, Packages.ManifestAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!asset.Download) return false;
        if (Packages.FirstOrDefault(p => p.Id == id) is not { } installed) return false;
        if (installed.InstalledAssets is not null && !installed.InstalledAssets.Contains(asset.Name, StringComparer.Ordinal))
            return false;
        if (installed.Assets.Any(a => a.SameContent(asset))) return true;
        return OriginFor(id)?.Assets?.Any(a => a.SameContent(asset)) == true;
    }

    /// <summary>Whether the handheld OS on this card supports Inbox Schema 2 (<c>device/info.json</c> <c>inbox &gt;= 2</c>).</summary>
    public bool SupportsSplitInbox => (Device?.Inbox ?? 0) >= InboxPlan.SplitSchema;

    /// <summary>Whether the handheld OS on this card supports Inbox Schema 3 (<c>asset_add</c> / <c>asset_remove</c>).</summary>
    public bool SupportsInboxV3 => (Device?.Inbox ?? 0) >= InboxPlan.AssetOpsSchema;

    /// <summary>An installed runtime matching dependency spec <paramref name="spec"/> (ID or origin repo) with at least <paramref name="minVersion"/>.</summary>
    public CardPackage? FindRuntime(string spec, string? minVersion = null) =>
        Packages.FirstOrDefault(p => p.IsRuntime
            && (string.Equals(p.Id, spec, StringComparison.OrdinalIgnoreCase)
                || (p.Origin?.Repo is { } repo && string.Equals(repo, spec, StringComparison.OrdinalIgnoreCase)))
            && (minVersion is null || GizletVersion.Compare(p.Version, minVersion) >= 0));

    /// <summary>The installed folder's size of <paramref name="id"/>, 0 when it is not installed or not told.</summary>
    public long InstalledBytes(string id) => Packages.FirstOrDefault(p => p.Id == id)?.Bytes ?? 0;

    /// <summary>The inbox's packages and system folders: everything but the plan and the results.</summary>
    public IEnumerable<InboxEntry> Staged => Inbox.Where(e => e.Name is not ("plan.json" or "plan.json.new" or "results.json"));

    /// <summary>
    /// Returns a copy of this <see cref="CardInfo"/> enriched with free space and installed apps
    /// read from a mounted 4-partition <c>GIZLETDATA</c> exFAT volume.
    /// </summary>
    public CardInfo WithUserData(UserDataSnapshot? snapshot)
    {
        if (snapshot is null) return this;
        var merged = new List<CardPackage>(Packages);
        var seen = merged.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var app in snapshot.Apps)
        {
            if (seen.Add(app.Id)) merged.Add(app);
        }
        var mergedList = merged.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var baseRules = snapshot.AssetRules ?? AssetRules;
        var reconciledRules = baseRules is not null
            ? Assets.AssetRulesStore.ReconcileInMemory(
                baseRules,
                mergedList.SelectMany(p => Assets.AssetRulesStore.EntriesForCardPackage(p, Origins.TryGetValue(p.Id, out var o) ? o.Repo : p.Origin?.Repo)))
            : null;
        return this with
        {
            UserDataFreeBytes = snapshot.FreeBytes,
            UserDataTotalBytes = snapshot.TotalBytes,
            Packages = mergedList,
            AssetRules = reconciledRules,
        };
    }

    public static CardInfo Parse(JsonNode? node)
    {
        var packages = new List<CardPackage>();
        if (node?["packages"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                if (Package(item) is { } package) packages.Add(package);
            }
        }
        var origins = new Dictionary<string, AppOrigin>(StringComparer.Ordinal);
        if (node?["origins"] is JsonObject originsNode)
        {
            foreach (var (id, value) in originsNode)
            {
                if (value is not JsonObject || !Gizlet.Core.Packages.PackageManifest.IsValidId(id)) continue;
                try
                {
                    if (value.Deserialize<AppOrigin>(JsonFile.Options) is { Repo.Length: > 0 } origin) origins[id] = origin;
                }
                catch (JsonException)
                {
                }
            }
        }
        var inbox = new List<InboxEntry>();
        if (node?["inbox"] is JsonArray entries)
        {
            foreach (var entry in entries.OfType<JsonObject>())
            {
                if (Nodes.Text(entry["name"]) is { Length: > 0 } name) inbox.Add(new InboxEntry(name, Nodes.Number(entry["bytes"]) ?? 0, Nodes.Number(entry["unpacked_bytes"])));
            }
        }
        var profiles = new List<CardProfile>();
        if (node?["profiles"] is JsonArray profileList)
        {
            foreach (var profile in profileList.OfType<JsonObject>())
            {
                if (Nodes.Text(profile["id"]) is { Length: > 0 } id && CardPaths.IsProfileId(id))
                    profiles.Add(new CardProfile(id, Nodes.Text(profile["name"]) is { Length: > 0 } name ? name : id));
            }
        }
        return new CardInfo
        {
            FreeBytes = Nodes.Number(node?["free_bytes"]) ?? 0,
            Packages = packages.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            Origins = origins,
            Device = ParseDevice(node?["info"] as JsonObject),
            Plan = node?["plan"] is JsonObject plan ? InboxPlan.Parse(plan) : null,
            PlanUnreadable = node?["plan"] is JsonObject unread && InboxPlan.Parse(unread) is not { Unreadable: 0 },
            Results = CardResults.Parse(node?["results"]),
            Inbox = inbox,
            Profiles = profiles,
            BootProfile = Nodes.Text(node?["boot_profile"]) is { } boot && CardPaths.IsProfileId(boot) ? boot : null,
        };
    }

    static CardPackage? Package(JsonObject item)
    {
        var manifest = item["manifest"] as JsonObject;
        var fallbackId = Nodes.Text(item["id"]);
        var fallbackKind = Nodes.Text(item["kind"]);
        AppOrigin? origin = null;
        if (item["origin"] is JsonObject originNode)
        {
            try
            {
                if (originNode.Deserialize<AppOrigin>(JsonFile.Options) is { Repo.Length: > 0 } parsed) origin = parsed;
            }
            catch (JsonException)
            {
            }
        }
        var dependents = item["dependents"] is JsonArray deps ? deps.Select(Nodes.Text).OfType<string>().ToList() : [];
        IReadOnlyList<string>? installedAssets = item["installed_assets"] is JsonArray instList
            ? instList.Select(Nodes.Text).OfType<string>().Where(Gizlet.Core.Packages.PackageManifest.IsValidAssetName).Order(StringComparer.Ordinal).ToList()
            : null;
        return ParseManifest(manifest, fallbackId, fallbackKind, Nodes.Number(item["bytes"]), installedAssets, origin, dependents);
    }

    internal static CardPackage? ParseManifest(
        JsonObject? manifest,
        string? fallbackId = null,
        string? fallbackKind = null,
        long? bytes = null,
        IReadOnlyList<string>? installedAssets = null,
        AppOrigin? origin = null,
        IReadOnlyList<string>? dependents = null)
    {
        var id = fallbackId ?? Nodes.Text(manifest?["id"]);
        if (id is null || !Gizlet.Core.Packages.PackageManifest.IsValidId(id)) return null;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (manifest?["names"] is JsonObject languages)
        {
            foreach (var (language, value) in languages)
            {
                if (Nodes.Text(value) is { Length: > 0 } text) names[language] = text;
            }
        }
        var kind = fallbackKind ?? Nodes.Text(manifest?["kind"]) ?? "app";
        var runtimes = manifest?["runtimes"] is JsonArray rtList ? rtList.Select(Nodes.Text).OfType<string>().ToList() : [];
        var schema = (int)(Nodes.Number(manifest?["schema"]) ?? 2);
        var assets = ParseAssets(manifest?["assets"], schema);
        return new CardPackage
        {
            Kind = kind is "service" or "runtime" ? kind : "app",
            Id = id,
            Name = Nodes.Text(manifest?["name"]) is { Length: > 0 } name ? name : id,
            Names = names,
            Version = Nodes.Text(manifest?["version"]) ?? "?",
            Category = Nodes.Text(manifest?["category"]),
            Color = Nodes.Text(manifest?["color"]),
            Target = Nodes.Text(manifest?["target"]),
            Tier = Nodes.Text(manifest?["tier"]),
            Bytes = bytes,
            Origin = origin,
            Dependents = dependents ?? [],
            Runner = Nodes.Text(manifest?["runner"]),
            Runtimes = runtimes,
            Schema = schema,
            Assets = assets,
            InstalledAssets = installedAssets,
        };
    }

    static List<Gizlet.Core.Packages.ManifestAsset> ParseAssets(JsonNode? node, int schema)
    {
        if (node is not JsonArray list || list.Count == 0) return [];
        var assets = new List<Gizlet.Core.Packages.ManifestAsset>(list.Count);
        foreach (var item in list.OfType<JsonObject>())
        {
            var name = Nodes.Text(item["name"]);
            var mount = item["mount"] is null ? "" : Nodes.Text(item["mount"]);
            if (name is null || mount is null
                || !Gizlet.Core.Packages.PackageManifest.IsValidAssetName(name)
                || !Gizlet.Core.Packages.PackageManifest.IsValidAssetMount(mount))
            {
                continue;
            }
            var kind = Nodes.Text(item["kind"]) ?? Gizlet.Core.Packages.AssetKind.Dir;
            if (!Gizlet.Core.Packages.AssetKind.IsValid(kind)) continue;
            var download = item["download"] is null || Nodes.Bool(item["download"]);
            var required = item["required"] is null || Nodes.Bool(item["required"]);
            var generic = item["generic"] is not null && Nodes.Bool(item["generic"]);
            var title = Nodes.Text(item["title"]);
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            if (item["titles"] is JsonObject titlesObj)
            {
                foreach (var (lang, val) in titlesObj)
                {
                    if (Nodes.Text(val) is { Length: > 0 } text) titles[lang] = text;
                }
            }
            long size = 0;
            var sha = "";
            if (download)
            {
                size = Nodes.Number(item["size"]) ?? 0;
                var rawSha = Nodes.Text(item["sha256"]);
                if (size <= 0 || rawSha is null || !Gizlet.Core.Packages.PackageManifest.IsSha256Hex(rawSha))
                    continue;
                sha = rawSha.ToLowerInvariant();
            }
            else if (schema < Gizlet.Core.Packages.PackageManifest.Schema5)
            {
                continue;
            }
            List<Gizlet.Core.Packages.AssetDetectRule> detect = [];
            if (schema >= Gizlet.Core.Packages.PackageManifest.Schema5 && item["detect"] is JsonArray detectArray)
            {
                foreach (var rawRule in detectArray)
                {
                    if (detect.Count >= Gizlet.Core.Packages.AssetDetectRule.MaxRulesPerAsset) break;
                    if (rawRule is not JsonObject) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(rawRule.ToJsonString());
                        detect.Add(Gizlet.Core.Packages.AssetDetectRule.Parse(doc.RootElement, kind, generic));
                    }
                    catch (Exception e) when (e is GizletException or JsonException)
                    {
                    }
                }
            }
            assets.Add(new Gizlet.Core.Packages.ManifestAsset(name, mount, size, sha)
            {
                Kind = kind,
                Download = download,
                Required = required,
                Generic = generic,
                Title = title,
                Titles = titles,
                Detect = detect,
            });
        }
        return assets;
    }

    static DeviceInfo? ParseDevice(JsonObject? info)
    {
        if (info is null) return null;
        return new DeviceInfo
        {
            Model = Nodes.Text(info["model"]),
            Targets = info["targets"] is JsonArray targets ? targets.Select(Nodes.Text).OfType<string>().ToList() : [],
            Tier = Nodes.Text(info["tier"]),
            Base = Nodes.Text(info["base"]),
            Launcher = Nodes.Text(info["launcher"]),
            Runtime = Nodes.Text(info["runtime"]),
            SystemChannel = Nodes.Text(info["system_channel"]),
            Inbox = (int)(Nodes.Number(info["inbox"]) ?? 0),
            Unprivileged = Nodes.Bool(info["unprivileged"]),
        };
    }
}

/// <summary>Result of the helper's <c>write</c> (Erase and write) operation.</summary>
public sealed record CardWriteImageResult(long? UserDataFreeBytes = null, long? UserDataTotalBytes = null)
{
    public static CardWriteImageResult Parse(JsonNode? node)
    {
        if (node is not JsonObject obj) return new CardWriteImageResult();
        var free = Nodes.Number(obj["user_data_free_bytes"]);
        var total = Nodes.Number(obj["user_data_total_bytes"]);
        return new CardWriteImageResult(
            free is > 0 ? free : null,
            total is > 0 ? total : null);
    }

    /// <summary>
    /// Builds a fresh empty <see cref="UserDataSnapshot"/> for a newly formatted 4-partition
    /// <c>GIZLETDATA</c> volume, or <see langword="null"/> when no partition 4 was formatted.
    /// </summary>
    public UserDataSnapshot? ToEmptyUserDataSnapshot() =>
        UserDataFreeBytes is { } free
            ? new UserDataSnapshot(free, UserDataTotalBytes ?? free, [], HasAppsDirectory: true, HasSharedDirectory: true)
            : null;
}

/// <summary><c>ls</c>: one entry of a home folder.</summary>
public sealed record CardEntry(string Name, bool IsDirectory, long Bytes, DateTimeOffset Modified);

/// <summary><c>get</c> and <c>put</c>: what was copied, and what was left out.</summary>
public sealed record CardCopy(long Files, long Bytes, IReadOnlyList<CardSkip> Skipped);

/// <summary>A file a copy left out: a <c>link</c>, a <c>special</c> file, a name <c>too_long</c>, or a <c>system</c> file.</summary>
public sealed record CardSkip(string Path, string Reason);

/// <summary>Paths on the card that the file commands accept: a profile's home folder and below.</summary>
public static class CardPaths
{
    public static bool IsProfileId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary><c>profiles/&lt;id&gt;/home[/part...]</c>.</summary>
    public static string Home(string profileId, IEnumerable<string> parts)
    {
        if (!IsProfileId(profileId)) throw new ArgumentException($"Not a profile id: {profileId}", nameof(profileId));
        var path = $"profiles/{profileId}/home";
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.Contains('/', StringComparison.Ordinal) || part.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException($"Not a name: {part}", nameof(parts));
            path += "/" + part;
        }
        return path;
    }
}
