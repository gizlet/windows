using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Store;

/// <summary>
/// Known Store game platforms. <see cref="All"/> retains legacy <see cref="PortMaster"/> so existing
/// packages continue to decode and launch, while <see cref="Filterable"/> lists the platforms shown in
/// Store UI filter bars and pickers.
/// </summary>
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

    /// <summary>All known platform IDs in the Store schema, including legacy <see cref="PortMaster"/>.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Native, Port, PortMaster, Nes, Snes, Gb, Gba, Pce, WSwan, Psp, Dc, Naomi, Atomiswave];

    /// <summary>Platforms shown in Store UI filter bars and pickers (excludes legacy <see cref="PortMaster"/>).</summary>
    public static IReadOnlyList<string> Filterable { get; } =
        [Native, Port, Nes, Snes, Gb, Gba, Pce, WSwan, Psp, Dc, Naomi, Atomiswave];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    public static string? Normalize(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed.ToLowerInvariant() : null;
}

/// <summary>Known Gizlet OS app permission IDs declared in <c>gizlet.toml</c> and <c>manifest.json</c>.</summary>
public static class StorePermissions
{
    public const string AppsRead = "apps.read";
    public const string AppsLaunch = "apps.launch";
    public const string StatusRead = "status.read";
    public const string SystemOpen = "system.open";
    public const string DeviceControl = "device.control";
    public const string FsExternal = "fs.external";
    public const string SavesManage = "saves.manage";
    public const string PackagesManage = "packages.manage";
    public const string AssetsScan = "assets.scan";
    public const string StoreInstall = "store.install";

    public static IReadOnlyList<string> All { get; } =
    [
        AppsRead,
        AppsLaunch,
        StatusRead,
        SystemOpen,
        DeviceControl,
        FsExternal,
        SavesManage,
        PackagesManage,
        AssetsScan,
        StoreInstall,
    ];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    public static string? Normalize(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed.ToLowerInvariant() : null;

    public static IReadOnlyList<string> Collect(IEnumerable<string?>? permissions)
    {
        if (permissions is null) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var raw in permissions)
        {
            if (Normalize(raw) is { } id && seen.Add(id)) list.Add(id);
        }
        return list;
    }
}

/// <summary>Known Store subcategory IDs (carried in <c>tags</c> / <c>subcategories</c>).</summary>
public static class StoreSubcategories
{
    public const string Action = "action";
    public const string Adventure = "adventure";
    public const string Arcade = "arcade";
    public const string Puzzle = "puzzle";
    public const string Platformer = "platformer";
    public const string Rpg = "rpg";
    public const string Racing = "racing";
    public const string Shooter = "shooter";
    public const string Strategy = "strategy";
    public const string Sports = "sports";
    public const string Simulation = "simulation";
    public const string Casual = "casual";
    public const string Emulator = "emulator";
    public const string Media = "media";
    public const string Reading = "reading";
    public const string Productivity = "productivity";
    public const string Learning = "learning";
    public const string Utility = "utility";
    public const string Developer = "developer";
    public const string Launcher = "launcher";
    public const string Installer = "installer";
    public const string Network = "network";
    public const string Sync = "sync";
    public const string Server = "server";

    public static IReadOnlyList<string> All { get; } =
    [
        Action, Adventure, Arcade, Puzzle, Platformer, Rpg, Racing, Shooter, Strategy, Sports, Simulation, Casual, Emulator,
        Media, Reading, Productivity, Learning, Utility, Developer, Launcher, Installer,
        Network, Sync, Server,
    ];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    public static string? Normalize(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed.ToLowerInvariant() : null;

    public static IReadOnlyList<string> Collect(IEnumerable<string?>? subcategories, IEnumerable<string?>? tags = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        if (subcategories is not null)
        {
            foreach (var raw in subcategories)
            {
                if (Normalize(raw) is { } id && seen.Add(id)) list.Add(id);
            }
        }
        if (tags is not null)
        {
            foreach (var raw in tags)
            {
                if (Normalize(raw) is { } id && seen.Add(id)) list.Add(id);
            }
        }
        return list;
    }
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
    public bool Generic { get; init; }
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
        Generic = Generic,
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
    readonly List<string> tags = [];
    readonly List<string> subcategories = [];
    readonly List<string> permissions = [];

    public string Repo { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = [];
    public string? Description { get; init; }
    public Dictionary<string, string> Descriptions { get; init; } = [];
    public string Kind { get; init; } = "app";
    public string? Category { get; init; }
    public string? Platform { get; init; }
    public List<string> Tags { get => tags; init => tags = value ?? []; }
    public List<string> Subcategories { get => subcategories; init => subcategories = value ?? []; }
    public List<string> Permissions { get => permissions; init => permissions = value ?? []; }
    public string? Color { get; init; }
    public Uri? IconUrl { get; init; }
    public Uri? CoverUrl { get; init; }
    public string? Version { get; init; }
    public string? Tag { get; init; }
    public List<string> Targets { get; init; } = [];
    public List<string> Tiers { get; init; } = [];
    public List<Uri> Screenshots { get; init; } = [];
    public Uri? VideoUrl { get; init; }
    public List<StoreVideo> Videos { get; init; } = [];
    public Dictionary<string, Uri> AboutUrls { get; init; } = [];
    public List<StoreControl> Controls { get; init; } = [];
    public List<StorePackage> Packages { get; init; } = [];
    public string? License { get; init; }
    public string? Owner { get; init; }
    public bool Hero { get; init; }
    [JsonPropertyName("requires_local_assets")]
    public bool RequiresLocalAssets { get; init; }
    public Uri? ShareUrl { get; init; }
    public Uri? GithubUrl { get; init; }

    /// <summary>
    /// The newest release on each channel; null from a Store without channels. The other fields
    /// describe the newest stable release, else the newest development release.
    /// </summary>
    public StoreChannels? Channels { get; init; }

    /// <summary>Valid MP4 preview clips in display order, falling back to <see cref="VideoUrl"/> when <see cref="Videos"/> is empty.</summary>
    [JsonIgnore]
    public IReadOnlyList<StoreVideo> Mp4Videos
    {
        get
        {
            var filtered = Videos.Where(v => v.IsMp4).ToList();
            if (filtered.Count > 0) return filtered;
            if (VideoUrl is not null && VideoUrl.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                return [new StoreVideo { Id = "primary", Url = VideoUrl, ContentType = "video/mp4" }];
            }
            return [];
        }
    }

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

    /// <summary>Whether this foreground app runs through a non-native platform (e.g. Port, NES, PSP, or legacy PortMaster).</summary>
    [JsonIgnore]
    public bool HasNonNativePlatform => EffectiveGamePlatform is { } p
        && !string.Equals(p, StoreGamePlatforms.Native, StringComparison.Ordinal);

    /// <summary>Distinct normalized subcategory IDs from <see cref="Subcategories"/> and <see cref="Tags"/>; runtimes have none.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> EffectiveSubcategories => IsRuntime ? [] : StoreSubcategories.Collect(Subcategories, Tags);

    /// <summary>Whether this foreground app carries the <c>installer</c> subcategory (handheld-only Store shelf).</summary>
    [JsonIgnore]
    public bool IsInstaller => string.Equals(Kind, "app", StringComparison.OrdinalIgnoreCase)
        && EffectiveSubcategories.Contains(StoreSubcategories.Installer, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether this foreground app carries the <c>launcher</c> subcategory.</summary>
    [JsonIgnore]
    public bool IsLauncher => string.Equals(Kind, "app", StringComparison.OrdinalIgnoreCase)
        && EffectiveSubcategories.Contains(StoreSubcategories.Launcher, StringComparer.OrdinalIgnoreCase);

    /// <summary>Distinct normalized Gizlet OS app permissions declared by this gizlet; only apps declare permissions.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> EffectivePermissions => string.Equals(Kind, "app", StringComparison.OrdinalIgnoreCase)
        ? StorePermissions.Collect(Permissions)
        : [];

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
    [JsonPropertyName("requires_local_assets")]
    public bool RequiresLocalAssets { get; init; }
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

/// <summary>Origin of one entry in local <c>device/store/asset-rules.json</c> (schema 2).</summary>
public static class AssetRuleSource
{
    public const string Installed = "installed";
    public const string External = "external";

    public static bool IsInstalled(string? value) => string.Equals(value, Installed, StringComparison.Ordinal);

    public static bool IsValid(string? value) => value is Installed or External;

    /// <summary>Returns <see cref="Installed"/> for <c>"installed"</c>, and <see cref="External"/> otherwise.</summary>
    public static string Normalize(string? value) => IsInstalled(value) ? Installed : External;
}

/// <summary>
/// Strictly reads <c>"installed"</c> or <c>"external"</c> and always serializes the source explicitly.
/// When the <c>source</c> property is omitted in JSON, <see cref="AssetRuleEntry.Source"/> defaults to <c>"external"</c>.
/// </summary>
public sealed class AssetRuleSourceConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"asset-rules entry source must be a string, got {reader.TokenType}");
        var value = reader.GetString();
        return value switch
        {
            AssetRuleSource.Installed => AssetRuleSource.Installed,
            AssetRuleSource.External => AssetRuleSource.External,
            _ => throw new JsonException($"asset-rules entry source `{value}` must be \"installed\" or \"external\""),
        };
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(AssetRuleSource.Normalize(value));
    }
}

/// <summary>One local-asset detection rule entry in <c>device/store/asset-rules.json</c> (schema 2).</summary>
public sealed record AssetRuleEntry
{
    readonly string source = AssetRuleSource.External;
    readonly string repo = "";
    readonly string id = "";
    readonly string name = "";
    readonly Dictionary<string, string> names = new(StringComparer.Ordinal);
    readonly string asset = "";
    readonly string kind = AssetKind.Dir;
    readonly string mount = "";
    readonly List<AssetDetectRule> detect = [];

    [JsonPropertyName("source")]
    [JsonConverter(typeof(AssetRuleSourceConverter))]
    public string Source
    {
        get => source;
        init => source = AssetRuleSource.Normalize(value);
    }

    public string Repo
    {
        get => repo;
        init => repo = value ?? "";
    }

    public string Id
    {
        get => id;
        init => id = value ?? "";
    }

    public string Name
    {
        get => name;
        init => name = value ?? "";
    }

    public Dictionary<string, string> Names
    {
        get => names;
        init => names = value ?? new(StringComparer.Ordinal);
    }

    public string Asset
    {
        get => asset;
        init => asset = value ?? "";
    }

    public string Kind
    {
        get => kind;
        init => kind = string.IsNullOrEmpty(value) ? AssetKind.Dir : value;
    }

    public string Mount
    {
        get => mount;
        init => mount = value ?? "";
    }

    public bool Required { get; init; } = true;
    public bool Download { get; init; }

    public List<AssetDetectRule> Detect
    {
        get => detect;
        init => detect = value ?? [];
    }

    public string NameIn(string language) =>
        Names.TryGetValue(language, out var localized) && localized.Length > 0 ? localized : Name;

    /// <summary>Structural equality across all persisted fields, independent of <see cref="Names"/> insertion order.</summary>
    public bool ContentEquals(AssetRuleEntry? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return string.Equals(Source, other.Source, StringComparison.Ordinal)
            && string.Equals(Repo, other.Repo, StringComparison.Ordinal)
            && string.Equals(Id, other.Id, StringComparison.Ordinal)
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && NamesEqual(Names, other.Names)
            && string.Equals(Asset, other.Asset, StringComparison.Ordinal)
            && string.Equals(Kind, other.Kind, StringComparison.Ordinal)
            && string.Equals(Mount, other.Mount, StringComparison.Ordinal)
            && Required == other.Required
            && Download == other.Download
            && DetectEqual(Detect, other.Detect);
    }

    static bool NamesEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    static bool DetectEqual(List<AssetDetectRule> a, List<AssetDetectRule> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!JsonNode.DeepEquals(a[i].ToJsonObject(), b[i].ToJsonObject())) return false;
        }
        return true;
    }
}

/// <summary>Local <c>device/store/asset-rules.json</c> document (schema 2), shared with Gizlet OS and macOS.</summary>
public sealed record AssetRulesCatalog
{
    public const int CurrentSchema = 2;

    readonly string updatedAt = "";
    readonly List<AssetRuleEntry> entries = [];

    /// <summary>
    /// Schema version. Defaults to <c>0</c> (not <c>2</c>) so JSON omitting <c>schema</c> is rejected as invalid.
    /// </summary>
    public int Schema { get; init; }

    [JsonPropertyName("updated_at")]
    public string UpdatedAt
    {
        get => updatedAt;
        init => updatedAt = value ?? "";
    }

    public List<AssetRuleEntry> Entries
    {
        get => entries;
        init => entries = value ?? [];
    }

    [JsonIgnore]
    public bool IsCurrentSchema => Schema == CurrentSchema;

    public static AssetRulesCatalog Empty(string updatedAt = "") => new()
    {
        Schema = CurrentSchema,
        UpdatedAt = updatedAt,
        Entries = [],
    };
}

/// <summary>A curated MP4 gameplay preview clip returned by the Store detail API.</summary>
public sealed record StoreVideo
{
    public string Id { get; init; } = "";
    public Uri? Url { get; init; }
    public string? Filename { get; init; }
    public string? Sha256 { get; init; }
    public string? ContentType { get; init; }
    public long? Size { get; init; }
    public string? Title { get; init; }
    public string? Tag { get; init; }
    public string? Source { get; init; }
    public int? DurationMs { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int SortOrder { get; init; }

    /// <summary>Official store previews are standardized on MP4 (H.264).</summary>
    [JsonIgnore]
    public bool IsMp4 => Url is not null && (
        !string.IsNullOrWhiteSpace(ContentType)
            ? string.Equals(ContentType, "video/mp4", StringComparison.OrdinalIgnoreCase)
            : Url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
}
