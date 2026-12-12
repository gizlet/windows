namespace Gizlet.Core.Store;

public sealed record StorePackage
{
    public string File { get; init; } = "";
    public string Target { get; init; } = "";
    public string Tier { get; init; } = "";
    public string Entry { get; init; } = "";
    public long? Size { get; init; }
    public string? Sha256 { get; init; }
    public Uri? Url { get; init; }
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
    public string? License { get; init; }
    public string? Owner { get; init; }
    public Uri? ShareUrl { get; init; }
    public Uri? GithubUrl { get; init; }

    /// <summary>
    /// The newest release on each channel; null from a Store without channels. The other fields
    /// describe the newest stable release, else the newest development release.
    /// </summary>
    public StoreChannels? Channels { get; init; }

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
}
