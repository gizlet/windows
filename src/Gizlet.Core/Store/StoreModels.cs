using System.Text.Json.Serialization;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Store;

/// <summary>Known Store game platforms, matching gizlet.io's Explore filter bar.</summary>
public static class StoreGamePlatforms
{
    public const string Native = "native";
    public const string Port = "port";
    public const string PortMaster = "portmaster";
    public const string Nes = "nes";
    public const string Snes = "snes";
    public const string Gb = "gb";
    public const string Gba = "gba";
    public const string Pce = "pce";
    public const string WSwan = "wswan";
    public const string Psp = "psp";
    public const string Dc = "dc";
    public const string Naomi = "naomi";
    public const string Atomiswave = "atomiswave";

    public static IReadOnlyList<string> All { get; } =
        [Native, Port, PortMaster, Nes, Snes, Gb, Gba, Pce, WSwan, Psp, Dc, Naomi, Atomiswave];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    public static string? Normalize(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed.ToLowerInvariant() : null;
}

/// <summary>One asset slot attached to a Schema 4 or Schema 5 <see cref="StorePackage"/>.</summary>
public sealed record StoreAsset
{
    public string Name { get; init; } = "";
    public string File { get; init; } = "";
    public string Mount { get; init; } = "";
    public string Kind { get; init; } = AssetKind.Dir;
    public bool Download { get; init; } = true;
    public bool Required { get; init; } = true;
    public string? Title { get; init; }
    public Dictionary<string, string> Titles { get; init; } = [];
    public List<AssetDetectRule> Detect { get; init; } = [];
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public Uri? Url { get; init; }

    [JsonIgnore]
    public bool IsFile => string.Equals(Kind, AssetKind.File, StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsHosted => Download;

    [JsonIgnore]
    public bool IsRequiredHosted => Download && Required;

    [JsonIgnore]
    public bool IsOptionalHosted => Download && !Required;

    public string TitleIn(string language) =>
        Titles.TryGetValue(language, out var localized) && localized.Length > 0 ? localized
        : !string.IsNullOrEmpty(Title) ? Title
        : Name;

    public ManifestAsset ToManifestAsset() => new(Name, Mount, Download ? Size : 0, Download ? Sha256.ToLowerInvariant() : "")
    {
        Kind = AssetKind.IsValid(Kind) ? Kind : AssetKind.Dir,
        Download = Download,
        Required = Required,
        Title = Title,
        Titles = Titles,
        Detect = Detect,
    };
}

public sealed record StorePackage
{
    public string File { get; init; } = "";
    public string Target { get; init; } = "";
    public string Tier { get; init; } = "";
    public string Entry { get; init; } = "";
    public long? Size { get; init; }
    public string? Sha256 { get; init; }
    public Uri? Url { get; init; }
    public string? Rootfs { get; init; }
    public string? Runner { get; init; }
    public List<string> Runtimes { get; init; } = [];
    public List<string> Args { get; init; } = [];
    public string? Payload { get; init; }
    public List<string> MountNames { get; init; } = [];
    public List<StoreAsset> Assets { get; init; } = [];

    [JsonIgnore]
    public bool IsSplit => Assets.Count > 0;

    [JsonIgnore]
    public IReadOnlyList<StoreAsset> HostedAssets => Assets.Where(a => a.Download).ToList();

    [JsonIgnore]
    public IReadOnlyList<StoreAsset> RequiredHostedAssets => Assets.Where(a => a.IsRequiredHosted).ToList();

    [JsonIgnore]
    public IReadOnlyList<StoreAsset> OptionalHostedAssets => Assets.Where(a => a.IsOptionalHosted).ToList();

    [JsonIgnore]
    public IReadOnlyList<StoreAsset> LocalAssets => Assets.Where(a => !a.Download).ToList();

    [JsonIgnore]
    public bool HasRequiredLocalAssets => Assets.Any(a => !a.Download && a.Required);

    [JsonIgnore]
    public long TotalSize => (Size ?? 0) + Assets.Where(a => a.IsRequiredHosted).Sum(a => a.Size);
}

public sealed record StoreControl
{
    public string Button { get; init; } = "";
    public string Action { get; init; } = "";
    public Dictionary<string, string> Actions { get; init; } = [];
}

/// <summary>A gizlet as the Store API describes it.</summary>
public sealed record StoreGizlet
{
    public string Repo { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = [];
    public string? Description { get; init; }
    public Dictionary<string, string> Descriptions { get; init; } = [];
    public string Kind { get; init; } = "app";
    public string? Category { get; init; }
    public string? Platform { get; init; }
    public string? Color { get; init; }
    public Uri? IconUrl { get; init; }
    public Uri? CoverUrl { get; init; }
    public string? Version { get; init; }
    public string? Tag { get; init; }
    public List<string> Targets { get; init; } = [];
    public List<string> Tiers { get; init; } = [];
    public List<Uri> Screenshots { get; init; } = [];
    public Dictionary<string, Uri> AboutUrls { get; init; } = [];
    public List<StoreControl> Controls { get; init; } = [];
    public List<StorePackage> Packages { get; init; } = [];
    public string? License { get; init; }
    public string? Owner { get; init; }
    public Uri? ShareUrl { get; init; }
    public Uri? GithubUrl { get; init; }

    /// <summary>
    /// The newest release on each channel; null from a Store without channels. The other fields
    /// describe the newest stable release, else the newest development release.
    /// </summary>
    public StoreChannels? Channels { get; init; }

    /// <summary>Whether this gizlet is a shared runtime package (hidden from public Store browsing).</summary>
    [JsonIgnore]
    public bool IsRuntime => string.Equals(Kind, "runtime", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether this gizlet is a user-facing game entry.</summary>
    [JsonIgnore]
    public bool IsGame => string.Equals(Kind, "app", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Category, "game", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Effective runtime platform for foreground apps (<c>kind = "app"</c>, both games and apps);
    /// legacy entries with a missing <see cref="Platform"/> default to <c>native</c>.
    /// Services and runtimes return null.
    /// </summary>
    [JsonIgnore]
    public string? EffectiveGamePlatform => string.Equals(Kind, "app", StringComparison.OrdinalIgnoreCase)
        ? StoreGamePlatforms.Normalize(Platform) ?? StoreGamePlatforms.Native
        : null;

    /// <summary>Whether this foreground app runs through a non-native platform (e.g. PortMaster, NES, PSP).</summary>
    [JsonIgnore]
    public bool HasNonNativePlatform => EffectiveGamePlatform is { } p
        && !string.Equals(p, StoreGamePlatforms.Native, StringComparison.Ordinal);

    /// <summary>Distinct shared-runtime dependencies declared across this gizlet's packages.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> RuntimeDependencies
    {
        get
        {
            if (Packages.Count == 0) return [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (var pkg in Packages)
            {
                if (pkg.Runner?.Trim() is { Length: > 0 } runner && seen.Add(runner)) list.Add(runner);
                foreach (var rt in pkg.Runtimes)
                {
                    if (rt?.Trim() is { Length: > 0 } spec && seen.Add(spec)) list.Add(spec);
                }
            }
            return list;
        }
    }

    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name;
    public string? DescriptionIn(string language) => Descriptions.TryGetValue(language, out var text) ? text : Description;
}

/// <summary>A gizlet's <c>channels</c>: <c>dev</c> only while a development release is newer than every stable one.</summary>
public sealed record StoreChannels
{
    public StoreChannelRelease? Stable { get; init; }
    public StoreChannelRelease? Dev { get; init; }
}

public sealed record StoreChannelRelease
{
    public string Version { get; init; } = "";
    public string? Tag { get; init; }
}

public sealed record StoreSection
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public Dictionary<string, string> Titles { get; init; } = [];
    public string Layout { get; init; } = "row";
    public List<StoreGizlet> Gizlets { get; init; } = [];

    public string TitleIn(string language) => Titles.TryGetValue(language, out var title) ? title : Title;
}

public sealed record StoreFeatured
{
    /// <summary>The hero shelf's gizlets, the first shown large.</summary>
    public List<StoreGizlet> Hero { get; init; } = [];
    public List<StoreSection> Sections { get; init; } = [];
}

public sealed record StoreSearch
{
    public List<StoreGizlet> Gizlets { get; init; } = [];
    public string? NextCursor { get; init; }
}

/// <summary>A shared runtime package returned beside an app install or update.</summary>
public sealed record StoreRuntimePackage
{
    public string Repo { get; init; } = "";
    public long? RepositoryId { get; init; }
    public string Id { get; init; } = "";
    public string Version { get; init; } = "";
    public string? Tag { get; init; }
    public Uri? Url { get; init; }
    public string? Sha256 { get; init; }
    public long? Size { get; init; }
    public string? Channel { get; init; }

    public StorePackage AsPackage(string target = "", string tier = "lite") =>
        new() { File = Id, Target = target, Tier = tier, Url = Url, Sha256 = Sha256, Size = Size };
}

/// <summary>The package to install, from <c>/install</c>.</summary>
public sealed record StoreInstall
{
    public string Repo { get; init; } = "";
    public long? RepositoryId { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "app";
    public string Version { get; init; } = "";
    public string Tag { get; init; } = "";
    public StorePackage? Package { get; init; }
    public List<StoreRuntimePackage> Runtimes { get; init; } = [];
}

/// <summary>One release of a gizlet, as <c>GET /v1/gizlets/{repo}/releases/{tag}</c> describes it.</summary>
public sealed record StoreRelease
{
    public string Repo { get; init; } = "";
    public string Tag { get; init; } = "";
    public string Version { get; init; } = "";

    /// <summary><c>pending</c>, <c>mirroring</c>, <c>checking</c>, <c>ready</c> or <c>failed</c>.</summary>
    public string Status { get; init; } = "";
    public List<StorePackage> Packages { get; init; } = [];
    public List<StoreRuntimePackage> Runtimes { get; init; } = [];
}

/// <summary>An installed Store gizlet, asked about on the channel it follows.</summary>
public sealed record StoreInstalled(string Repo, long? RepositoryId, string Id, string Version, ReleaseChannel Channel = ReleaseChannel.Stable);

/// <summary>One installed gizlet's answer from <c>POST /v1/updates</c>.</summary>
public sealed record StoreUpdate
{
    public string Repo { get; init; } = "";
    public long? RepositoryId { get; init; }
    public string Id { get; init; } = "";
    public string? Installed { get; init; }
    public string Status { get; init; } = "";
    public string? Version { get; init; }
    public string? Tag { get; init; }
    public string? Platform { get; init; }
    public StorePackage? Package { get; init; }
    public List<StoreRuntimePackage> Runtimes { get; init; } = [];

    /// <summary>The channel the question named, echoed back; null from a Store without channels.</summary>
    public string? Channel { get; init; }

    /// <summary>The update is a stable release older than the installed development release: switching back to stable.</summary>
    public bool Downgrade { get; init; }

    public bool HasUpdate => Status == "update" && Package?.Url is not null;

    /// <summary>The Store requires a newer Launcher to install this gizlet's split-asset release.</summary>
    public bool IsUpgradeRequired => Status == "launcher_upgrade_required";
}

/// <summary>One aggregated local-asset detection rule entry from <c>GET /api/v1/asset-rules.json</c>.</summary>
public sealed record AssetRuleEntry
{
    public string Repo { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = [];
    public string Asset { get; init; } = "";
    public string Kind { get; init; } = AssetKind.Dir;
    public string Mount { get; init; } = "";
    public bool Required { get; init; } = true;
    public bool Download { get; init; }
    public List<AssetDetectRule> Detect { get; init; } = [];

    public string NameIn(string language) => Names.TryGetValue(language, out var localized) ? localized : Name;
}

/// <summary>Catalog returned by <c>GET /api/v1/asset-rules.json</c>.</summary>
public sealed record AssetRulesCatalog
{
    public int Schema { get; init; } = 1;
    public string? GeneratedAt { get; init; }
    public List<AssetRuleEntry> Entries { get; init; } = [];
}

/// <summary>Conditional fetch result for <c>GET /api/v1/asset-rules.json</c> with HTTP <c>ETag</c> / <c>304 Not Modified</c>.</summary>
public sealed record AssetRulesFetchResult(bool NotModified, AssetRulesCatalog? Catalog, string? ETag);
