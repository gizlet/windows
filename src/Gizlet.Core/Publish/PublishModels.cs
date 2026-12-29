using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary><c>POST /api/v1/auth/device/code</c>: the code to show and where to confirm it.</summary>
public sealed record DeviceAuthorization
{
    public string DeviceCode { get; init; } = "";
    public string UserCode { get; init; } = "";
    public Uri? VerificationUri { get; init; }
    public Uri? VerificationUriComplete { get; init; }
    public int ExpiresIn { get; init; }
    public int Interval { get; init; }
}

/// <summary>The signed-in Gizlet account, <c>GET /api/v1/me</c>'s <c>user</c>.</summary>
public sealed record GizletAccount
{
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string Handle { get; init; } = "";
    public Uri? Image { get; init; }
    public int? LinkMinLength { get; init; }

    /// <summary>Minimum Gizlet ID short-link length allowed for this account (default 6).</summary>
    [JsonIgnore]
    public int EffectiveLinkMinLength => Math.Max(1, LinkMinLength ?? 6);

    /// <summary>The account's name, else its handle.</summary>
    [JsonIgnore]
    public string Shown => string.IsNullOrWhiteSpace(Name) ? Handle : Name!;
}

/// <summary>What <c>POST /api/v1/hosted/inspect</c> read from a <c>gizlet.toml</c>.</summary>
public sealed record TomlInspection
{
    readonly List<string> tags = [];
    readonly List<string> subcategories = [];
    readonly List<string> permissions = [];

    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Version { get; init; }
    public string? Kind { get; init; }
    public string? Category { get; init; }
    public string? Platform { get; init; }
    public List<string> Tags { get => tags; init => tags = value ?? []; }
    public List<string> Subcategories { get => subcategories; init => subcategories = value ?? []; }
    public List<string> Permissions { get => permissions; init => permissions = value ?? []; }
    public string? Hosted { get; init; }

    /// <summary>Every repository path the file names (icon, cover, screenshots, about pages), to upload or reuse with a build.</summary>
    public List<string> Files { get; init; } = [];
    /// <summary>Shared <c>[[assets]]</c> packs declared in <c>gizlet.toml</c>.</summary>
    public List<TomlAsset> Assets { get; init; } = [];
    public List<TomlPackage> Packages { get; init; } = [];

    [JsonIgnore]
    public string? EffectiveGamePlatform => !string.Equals(Kind, "runtime", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Kind, "service", StringComparison.OrdinalIgnoreCase)
        ? StoreGamePlatforms.Normalize(Platform) ?? StoreGamePlatforms.Native
        : null;

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveSubcategories => string.Equals(Kind, "runtime", StringComparison.OrdinalIgnoreCase)
        ? []
        : StoreSubcategories.Collect(Subcategories, Tags);

    [JsonIgnore]
    public IReadOnlyList<string> EffectivePermissions => !string.Equals(Kind, "runtime", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Kind, "service", StringComparison.OrdinalIgnoreCase)
        ? StorePermissions.Collect(Permissions)
        : [];
}

/// <summary>One <c>[[assets]]</c> entry returned by <c>POST /api/v1/hosted/inspect</c>.</summary>
public sealed record TomlAsset
{
    public string Name { get; init; } = "";
    public string Mount { get; init; } = "";
    public string File { get; init; } = "";
    public string Kind { get; init; } = Packages.AssetKind.Dir;
    public bool Download { get; init; } = true;
    public bool Required { get; init; } = true;
    public bool Generic { get; init; }
    public string? Title { get; init; }
    public Dictionary<string, string>? Titles { get; init; }
    public List<Packages.AssetDetectRule>? Detect { get; init; }

    public Packages.ManifestAsset ToManifestAsset(long size = 0, string sha256 = "") => new(Name, Mount, Download ? size : 0, Download ? sha256.ToLowerInvariant() : "")
    {
        Kind = Packages.AssetKind.IsValid(Kind) ? Kind : Packages.AssetKind.Dir,
        Download = Download,
        Required = Required,
        Generic = Generic,
        Title = Title,
        Titles = Titles is { Count: > 0 } ? new Dictionary<string, string>(Titles, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
        Detect = Detect is { Count: > 0 } ? Detect : [],
    };
}

/// <summary>One <c>[[packages]]</c> entry and the platform slot it fills.</summary>
public sealed record TomlPackage
{
    public string Target { get; init; } = "";
    public string Tier { get; init; } = "";
    public string? Entry { get; init; }

    /// <summary><c>gizlet-os</c>, <c>windows</c>, <c>macos</c> or <c>web</c>.</summary>
    public string Platform { get; init; } = "";
    public string? Runner { get; init; }
    public List<string> Runtimes { get; init; } = [];
    public List<string> Args { get; init; } = [];
    public string? Payload { get; init; }
    public string? Rootfs { get; init; }
    public List<string> MountNames { get; init; } = [];
    /// <summary>Names of <c>[[assets]]</c> mounted by this package target.</summary>
    public List<string> Assets { get; init; } = [];
}

/// <summary>The four platform slots of a build, in the order the publish console lists them.</summary>
public static class HostedPlatforms
{
    public const string GizletOs = "gizlet-os";
    public const string Windows = "windows";
    public const string MacOs = "macos";
    public const string Web = "web";

    public static IReadOnlyList<string> All { get; } = [GizletOs, Windows, MacOs, Web];
}

public sealed record GizletLinkRef
{
    public string? Id { get; init; }
}

/// <summary>A manageable gizlet (<c>gizlet.io/*</c> or <c>github.com/*</c>) as <c>GET /api/v1/me/gizlets</c> or <c>GET /api/v1/hosted</c> lists them.</summary>
public sealed record HostedSummary
{
    readonly List<string> tags = [];
    readonly List<string> subcategories = [];

    public string Repo { get; init; } = "";
    public string Owner { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Kind { get; init; }
    public string? Category { get; init; }
    public string? Platform { get; init; }
    public List<string> Tags { get => tags; init => tags = value ?? []; }
    public List<string> Subcategories { get => subcategories; init => subcategories = value ?? []; }
    public Uri? IconUrl { get; init; }
    public Uri? DeviceIconUrl { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? Version { get; init; }
    public int NextBuild { get; init; }
    public string? Stable { get; init; }
    public string? Dev { get; init; }
    public HostedGithub? Github { get; init; }
    public HostedGithub? BoundGithub { get; init; }
    public string? GizletId { get; init; }
    public GizletLinkRef? Link { get; init; }
    public Uri? ShareUrl { get; init; }
    public bool? Hosted { get; init; }
    public bool CanManage { get; init; } = true;

    [JsonIgnore]
    public bool IsHosted => Hosted ?? Repo.StartsWith("gizlet.io/", StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsRuntime => string.Equals(Kind, "runtime", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsService => string.Equals(Kind, "service", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string? EffectiveGamePlatform => !IsRuntime && !IsService
        ? StoreGamePlatforms.Normalize(Platform) ?? StoreGamePlatforms.Native
        : null;

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveSubcategories => IsRuntime ? [] : StoreSubcategories.Collect(Subcategories, Tags);

    [JsonIgnore]
    public HostedGithub? EffectiveGithub => Github ?? BoundGithub;

    [JsonIgnore]
    public string? EffectiveGizletId => !string.IsNullOrWhiteSpace(GizletId) ? GizletId : !string.IsNullOrWhiteSpace(Link?.Id) ? Link.Id : null;

    [JsonIgnore]
    public Uri? EffectiveIconUrl => IconUrl ?? DeviceIconUrl;
}

/// <summary>A store art entry carried by the latest ready release, eligible for <c>{path, reuse: true}</c>.</summary>
public sealed record LatestArtItem
{
    public string Path { get; init; } = "";
    public Uri? Url { get; init; }
    public string? Sha256 { get; init; }
    public long? Size { get; init; }
}

/// <summary>A shared <c>.gzla</c> asset pack carried by the latest ready release, eligible for <c>{name, reuse: true}</c>.</summary>
public sealed record ReusableAssetItem
{
    public string Name { get; init; } = "";
    public string Mount { get; init; } = "";
    public string File { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
}

/// <summary>The whole state the publish consoles show, from <c>GET …/manage</c>; also the answer of creating a hosted gizlet.</summary>
public sealed record HostedState
{
    readonly List<string> tags = [];
    readonly List<string> subcategories = [];
    readonly List<string> permissions = [];

    /// <summary><c>hosted</c> or <c>github</c>.</summary>
    public string Kind { get; init; } = "hosted";
    public bool CanManage { get; init; } = true;
    public string Repo { get; init; } = "";
    public string Owner { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? GizletKind { get; init; }
    public string? Category { get; init; }
    public string? Platform { get; init; }
    public List<string> Tags { get => tags; init => tags = value ?? []; }
    public List<string> Subcategories { get => subcategories; init => subcategories = value ?? []; }
    public List<string> Permissions { get => permissions; init => permissions = value ?? []; }
    public string? Runner { get; init; }
    public List<string> Runtimes { get; init; } = [];
    public List<string> Args { get; init; } = [];
    public string? Payload { get; init; }
    public string? Rootfs { get; init; }
    public List<string> MountNames { get; init; } = [];
    public long RepositoryId { get; init; }

    /// <summary>Latest base version, <c>X.Y.Z</c>.</summary>
    public string Version { get; init; } = "";
    public int NextBuild { get; init; }
    public string? Stable { get; init; }
    public string? StableTag { get; init; }
    public string? PreviousStableTag { get; init; }
    public string? Dev { get; init; }
    public HostedGithub? Github { get; init; }
    public string? ShortLink { get; init; }
    public string? GizletId { get; init; }
    public Uri? ShortUrl { get; init; }
    public Uri? ShareUrl { get; init; }
    public string? Visibility { get; init; }
    public string? VisibilityReason { get; init; }
    public List<LatestArtItem> LatestArt { get; init; } = [];
    public List<ReusableAssetItem> LatestReusableAssets { get; init; } = [];

    /// <summary>Newest first.</summary>
    public List<HostedBuild> Builds { get; init; } = [];

    [JsonIgnore]
    public bool IsHosted => !string.Equals(Kind, "github", StringComparison.Ordinal) && Repo.StartsWith("gizlet.io/", StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsRuntime => string.Equals(GizletKind, "runtime", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsService => string.Equals(GizletKind, "service", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string? EffectiveGamePlatform => !IsRuntime && !IsService
        ? StoreGamePlatforms.Normalize(Platform) ?? StoreGamePlatforms.Native
        : null;

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveSubcategories => IsRuntime ? [] : StoreSubcategories.Collect(Subcategories, Tags);

    [JsonIgnore]
    public IReadOnlyList<string> EffectivePermissions => !IsRuntime && !IsService ? StorePermissions.Collect(Permissions) : [];

    [JsonIgnore]
    public string? EffectiveGizletId => !string.IsNullOrWhiteSpace(GizletId) ? GizletId : !string.IsNullOrWhiteSpace(ShortLink) ? ShortLink : null;

    [JsonIgnore]
    public bool HasTypeDetails => IsRuntime || IsService || EffectiveGamePlatform is not null
        || EffectivePermissions.Count > 0
        || !string.IsNullOrWhiteSpace(Runner) || Runtimes.Count > 0 || Args.Count > 0
        || !string.IsNullOrWhiteSpace(Payload) || !string.IsNullOrWhiteSpace(Rootfs) || MountNames.Count > 0;

    [JsonIgnore]
    public string? EffectiveStableTag => StableTag ?? Stable;

    /// <summary>The actual most recent record. GitHub releases can have a date but no build number.</summary>
    [JsonIgnore]
    public HostedBuild? RecentBuild => Builds.OrderByDescending(b => b.CreatedAt).FirstOrDefault();

    /// <summary>Stable and dev can share a build number. The server's pointers name full tags.</summary>
    public HostedBuild WithPointers(HostedBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        return build with
        {
            IsStableFlag = EffectiveStableTag is { Length: > 0 } stable ? build.Tag == stable : build.IsStablePointer,
            IsPreviousStableFlag = PreviousStableTag is { Length: > 0 } previous ? build.Tag == previous : build.IsPreviousStable,
        };
    }

    [JsonIgnore]
    public HashSet<string> ReusableArtPaths => LatestArt.Select(a => a.Path).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a release can be installed: a stable or a dev one is ready.</summary>
    [JsonIgnore]
    public bool HasRelease => EffectiveStableTag is not null || Dev is not null || Builds.Any(b => b.Status == HostedBuild.Ready);
}

/// <summary>
/// A hosted gizlet's bound GitHub repository. The list of gizlets names only the repository; the
/// state has the whole object.
/// </summary>
[JsonConverter(typeof(HostedGithubConverter))]
public sealed record HostedGithub
{
    /// <summary><c>github.com/owner/repo</c>.</summary>
    public string Repo { get; init; } = "";
    public long? RepositoryId { get; init; }
    public bool Private { get; init; }
    public string? BoundBy { get; init; }
    public DateTimeOffset? BoundAt { get; init; }

    /// <summary><c>owner/repo</c>.</summary>
    public string Name => Repo.StartsWith("github.com/", StringComparison.Ordinal) ? Repo["github.com/".Length..] : Repo;
}

/// <summary>One build or release of a gizlet.</summary>
public sealed record HostedBuild
{
    public const string Uploading = "uploading";
    public const string Checking = "checking";
    public const string Ready = "ready";
    public const string Failed = "failed";

    public int? Build { get; init; }
    public string Tag { get; init; } = "";
    public string Version { get; init; } = "";

    /// <summary><c>dev</c> or <c>stable</c>.</summary>
    public string Channel { get; init; } = "dev";

    /// <summary><c>uploading</c>, <c>checking</c>, <c>ready</c> or <c>failed</c>.</summary>
    public string Status { get; init; } = "";

    /// <summary><c>pending</c>, <c>latest</c>, <c>spare</c>, <c>stable</c>, <c>previous_stable</c> or <c>failed</c>.</summary>
    public string Role { get; init; } = "";

    [JsonPropertyName("is_stable")]
    public bool? IsStableFlag { get; init; }

    [JsonPropertyName("is_previous_stable")]
    public bool? IsPreviousStableFlag { get; init; }

    public bool? Promotable { get; init; }
    public bool HasAssets { get; init; }
    public BuildSource? Source { get; init; }
    public List<string> Platforms { get; init; } = [];
    public JsonElement? Error { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore]
    public bool IsStablePointer => IsStableFlag ?? string.Equals(Role, "stable", StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsPreviousStable => IsPreviousStableFlag ?? string.Equals(Role, "previous_stable", StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsStable => IsStablePointer;

    [JsonIgnore]
    public bool CanSetStable => Status == Ready && Tag.Length > 0 && !IsStablePointer && Promotable != false;

    [JsonIgnore]
    public bool IsSettled => Status is Ready or Failed;

    /// <summary>The version without its <c>-dev.N</c> part.</summary>
    [JsonIgnore]
    public string BaseVersion => Version.Split('-', 2)[0];

    /// <summary>Why the build failed its checks, as the Store says it.</summary>
    [JsonIgnore]
    public string? ErrorText => Error switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Object } error => error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString()
            : error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null,
        _ => null,
    };
}

public sealed record BuildSource
{
    /// <summary><c>web</c>, <c>macos</c>, <c>windows</c>, <c>script</c>, <c>api-key</c>, <c>github-actions</c> or <c>github</c>.</summary>
    public string Kind { get; init; } = "";
    public string? Commit { get; init; }
}

/// <summary>Step 1 (<c>POST …/builds</c>): <c>gizlet.toml</c>, store art entries, and optional shared <c>.gzla</c> asset entries.</summary>
public sealed record OpenBuildRequest
{
    public string GizletToml { get; init; } = "";
    public List<BuildArt> Art { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<BuildAsset>? Assets { get; init; }
}

public sealed record BuildAsset
{
    public required string Name { get; init; }
    public long? Size { get; init; }
    public string? Sha256 { get; init; }
    public bool? Reuse { get; init; }

    public static BuildAsset File(string name, long size, string sha256) => new() { Name = name, Size = size, Sha256 = sha256 };
    public static BuildAsset Reused(string name) => new() { Name = name, Reuse = true };
}

public sealed record ResolvedBuildAsset
{
    public string Name { get; init; } = "";
    public string Mount { get; init; } = "";
    public string File { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public bool Reused { get; init; }
    public string? Kind { get; init; }
    public bool? Download { get; init; }
    public bool? Required { get; init; }
    public bool? Generic { get; init; }
    public string? Title { get; init; }
    public Dictionary<string, string>? Titles { get; init; }
    public List<Packages.AssetDetectRule>? Detect { get; init; }

    public Packages.ManifestAsset ToManifestAsset(TomlAsset? fallback = null)
    {
        var download = Download ?? fallback?.Download ?? true;
        var kind = Kind ?? fallback?.Kind ?? Packages.AssetKind.Dir;
        var required = Required ?? fallback?.Required ?? true;
        var generic = Generic ?? fallback?.Generic ?? false;
        var title = Title ?? fallback?.Title;
        var titles = Titles is { Count: > 0 } ? Titles : fallback?.Titles;
        var detect = Detect is { Count: > 0 } ? Detect : fallback?.Detect;
        return new Packages.ManifestAsset(Name, Mount, download ? Size : 0, download ? Sha256.ToLowerInvariant() : "")
        {
            Kind = Packages.AssetKind.IsValid(kind) ? kind : Packages.AssetKind.Dir,
            Download = download,
            Required = required,
            Generic = generic,
            Title = title,
            Titles = titles is { Count: > 0 } ? new Dictionary<string, string>(titles, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
            Detect = detect is { Count: > 0 } ? detect : [],
        };
    }
}

public sealed record BuildArt
{
    public required string Path { get; init; }
    public long? Size { get; init; }
    public string? Sha256 { get; init; }
    public bool? Reuse { get; init; }

    public static BuildArt File(string path, long size, string sha256) => new() { Path = path, Size = size, Sha256 = sha256 };
    public static BuildArt Reused(string path) => new() { Path = path, Reuse = true };
}

/// <summary>Step 2 (<c>PUT …/builds/{build}/packages</c>): final zero-copy patched package hashes.</summary>
public sealed record RegisterPackagesRequest
{
    public List<BuildPackage> Packages { get; init; } = [];
}

public sealed record BuildPackage(string Target, string Tier, long Size, string Sha256);

/// <summary>What Step 1 (<c>POST …/builds</c>) answers: build number, assigned version/tag, and per-build <c>upload_token</c>.</summary>
public sealed record OpenedBuild
{
    public int Build { get; init; }
    public string Version { get; init; } = "";
    public string Tag { get; init; } = "";
    public string Status { get; init; } = "";
    public long PartSize { get; init; }
    public string UploadToken { get; init; } = "";
    public List<ResolvedBuildAsset> ResolvedAssets { get; init; } = [];
    public List<MissingBlob> MissingArt { get; init; } = [];
    public List<MissingBlob> MissingAssets { get; init; } = [];
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>What Step 2 (<c>PUT …/builds/{build}/packages</c>) answers: combined missing art &amp; package blobs.</summary>
public sealed record RegisteredPackages
{
    public int Build { get; init; }
    public string Status { get; init; } = "";
    public long PartSize { get; init; }
    public List<MissingBlob> Missing { get; init; } = [];
}

public sealed record MissingBlob
{
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public int Parts { get; init; }
}

public sealed record SubmittedBuild
{
    public int Build { get; init; }
    public string Tag { get; init; } = "";
    public string? Version { get; init; }
    public string Status { get; init; } = "";
    public Uri? StatusUrl { get; init; }
    public Uri? ShareUrl { get; init; }
}

/// <summary>What <c>POST …/stable</c> answers synchronously (<c>200 OK</c>).</summary>
public sealed record StableRelease
{
    public string Stable { get; init; } = "";
    public string? PreviousStable { get; init; }
    public string? Version { get; init; }
    public string Status { get; init; } = "ready";
    public string? Tag { get; init; }

    [JsonIgnore]
    public string ResolvedTag => !string.IsNullOrEmpty(Stable) ? Stable : Tag ?? "";
}

/// <summary><c>GET /api/v1/me/github/repos</c>: the linked GitHub login's repositories.</summary>
public sealed record GithubRepos
{
    public bool Linked { get; init; }
    public string? Login { get; init; }
    public List<GithubRepo> Repos { get; init; } = [];
}

public sealed record GithubRepo
{
    public const string ReasonPermission = "permission";
    public const string ReasonAppNotInstalled = "app_not_installed";
    public const string ReasonTaken = "taken";
    public const string ReasonStoreGizlet = "store_gizlet";

    /// <summary><c>owner/repo</c>.</summary>
    public string Repo { get; init; } = "";
    public string? Permission { get; init; }
    public bool Private { get; init; }
    public bool Bindable { get; init; }

    /// <summary><c>permission</c>, <c>app_not_installed</c>, <c>taken</c> or <c>store_gizlet</c> when it cannot be bound.</summary>
    public string? Reason { get; init; }

    /// <summary>The hosted gizlet it is bound to, when <see cref="Reason"/> is <c>taken</c>.</summary>
    public string? BoundTo { get; init; }
}

/// <summary>Response of <c>GET /api/v1/links/{id}</c> or <c>PUT /api/v1/me/gizlets/{repo}/link</c>.</summary>
public sealed record GizletLinkInfo
{
    public string Id { get; init; } = "";
    public Uri? Url { get; init; }
    public string? Repo { get; init; }
    public Uri? ShareUrl { get; init; }
    public bool? Current { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public enum GizletLinkStatus
{
    Available,
    OwnedByCurrent,
    Taken,
    Reserved,
    TooShort,
    Invalid,
}

public sealed record GizletLinkAvailability(GizletLinkStatus Status, string? Repo = null, Uri? Url = null, string? Message = null);

/// <summary>Client-side format validation for custom Gizlet IDs, matching gizlet.io's link rules.</summary>
public static partial class GizletLinkValidation
{
    public const int MaxLength = 32;
    public const int DefaultMinLength = 6;

    [GeneratedRegex("^[a-z](?:[a-z0-9]|-(?=[a-z0-9]))*$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static string Normalize(string? raw) => (raw ?? "").Trim().ToLowerInvariant();

    /// <summary>
    /// Returns a problem code (<c>empty</c>, <c>too_long</c>, <c>too_short</c>, or <c>bad_link</c>) when
    /// <paramref name="raw"/> is not a valid Gizlet ID for <paramref name="minLength"/>, or null when valid.
    /// </summary>
    public static string? Validate(string? raw, int minLength = DefaultMinLength)
    {
        var id = Normalize(raw);
        if (id.Length == 0) return "empty";
        if (id.Length > MaxLength) return "too_long";
        if (id.Length < Math.Max(1, minLength)) return PublishErrors.TooShort;
        if (!Pattern().IsMatch(id)) return PublishErrors.BadLink;
        return null;
    }
}

/// <summary>Reads <c>github</c> as a repository string (the list) or an object (the state).</summary>
sealed class HostedGithubConverter : JsonConverter<HostedGithub>
{
    public override HostedGithub? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return new HostedGithub { Repo = reader.GetString() ?? "" };
            case JsonTokenType.StartObject:
                using (var document = JsonDocument.ParseValue(ref reader))
                {
                    var root = document.RootElement;
                    return new HostedGithub
                    {
                        Repo = Text(root, "repo") ?? "",
                        RepositoryId = root.TryGetProperty("repository_id", out var id) && id.TryGetInt64(out var number) ? number : null,
                        Private = root.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True,
                        BoundBy = Text(root, "bound_by"),
                        BoundAt = root.TryGetProperty("bound_at", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var time) ? time : null,
                    };
                }
            default:
                throw new JsonException($"github is a {reader.TokenType}");
        }
    }

    public override void Write(Utf8JsonWriter writer, HostedGithub value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("repo", value.Repo);
        if (value.RepositoryId is { } id) writer.WriteNumber("repository_id", id);
        writer.WriteBoolean("private", value.Private);
        if (value.BoundBy is { } by) writer.WriteString("bound_by", by);
        if (value.BoundAt is { } at) writer.WriteString("bound_at", at);
        writer.WriteEndObject();
    }

    static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
