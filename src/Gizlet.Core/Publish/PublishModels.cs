using System.Text.Json;
using System.Text.Json.Serialization;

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
    public string? Name { get; init; }
    public string Handle { get; init; } = "";
    public Uri? Image { get; init; }

    /// <summary>The account's name, else its handle.</summary>
    public string Shown => string.IsNullOrWhiteSpace(Name) ? Handle : Name!;
}

/// <summary>What <c>POST /api/v1/hosted/inspect</c> read from a <c>gizlet.toml</c>.</summary>
public sealed record TomlInspection
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Version { get; init; }
    public string? Kind { get; init; }
    public string? Hosted { get; init; }

    /// <summary>Every repository path the file names (icon, cover, screenshots, about pages), to upload with a build.</summary>
    public List<string> Files { get; init; } = [];
    public List<TomlPackage> Packages { get; init; } = [];
}

/// <summary>One <c>[[packages]]</c> entry and the platform slot it fills.</summary>
public sealed record TomlPackage
{
    public string Target { get; init; } = "";
    public string Tier { get; init; } = "";
    public string? Entry { get; init; }

    /// <summary><c>gizlet-os</c>, <c>windows</c>, <c>macos</c> or <c>web</c>.</summary>
    public string Platform { get; init; } = "";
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

/// <summary>A hosted gizlet as <c>GET /api/v1/hosted</c> lists the caller's.</summary>
public sealed record HostedSummary
{
    public string Repo { get; init; } = "";
    public string Owner { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Uri? IconUrl { get; init; }
    public string? Version { get; init; }
    public int NextBuild { get; init; }
    public string? Stable { get; init; }
    public string? Dev { get; init; }
    public HostedGithub? Github { get; init; }
    public Uri? ShareUrl { get; init; }
}

/// <summary>The whole state the publish consoles show, <c>GET …/builds</c>; also the answer of creating one.</summary>
public sealed record HostedState
{
    public string Repo { get; init; } = "";
    public string Owner { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long RepositoryId { get; init; }

    /// <summary>The next stable version, <c>X.Y.Z</c>.</summary>
    public string Version { get; init; } = "";
    public int NextBuild { get; init; }
    public string? Stable { get; init; }
    public string? Dev { get; init; }
    public HostedGithub? Github { get; init; }
    public string? ShortLink { get; init; }
    public Uri? ShareUrl { get; init; }
    public string? Visibility { get; init; }
    public string? VisibilityReason { get; init; }

    /// <summary>Newest first.</summary>
    public List<HostedBuild> Builds { get; init; } = [];

    /// <summary>Whether a release can be installed: a stable or a dev one is ready.</summary>
    public bool HasRelease => Stable is not null || Dev is not null || Builds.Any(b => b.Status == HostedBuild.Ready);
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

/// <summary>One build or release of a hosted gizlet.</summary>
public sealed record HostedBuild
{
    public const string Uploading = "uploading";
    public const string Checking = "checking";
    public const string Ready = "ready";
    public const string Failed = "failed";

    public int Build { get; init; }
    public string Tag { get; init; } = "";
    public string Version { get; init; } = "";

    /// <summary><c>dev</c> or <c>stable</c>.</summary>
    public string Channel { get; init; } = "dev";

    /// <summary><c>uploading</c>, <c>checking</c>, <c>ready</c> or <c>failed</c>.</summary>
    public string Status { get; init; } = "";

    /// <summary><c>pending</c>, <c>latest</c>, <c>spare</c>, <c>stable</c>, <c>previous_stable</c> or <c>failed</c>.</summary>
    public string Role { get; init; } = "";
    public bool Promotable { get; init; }
    public BuildSource? Source { get; init; }
    public List<string> Platforms { get; init; } = [];
    public JsonElement? Error { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    public bool IsStable => Channel == "stable";
    public bool IsSettled => Status is Ready or Failed;

    /// <summary>The version without its <c>-dev.N</c> part: what publishing it as stable makes it.</summary>
    public string BaseVersion => Version.Split('-', 2)[0];

    /// <summary>Why the build failed its checks, as the Store says it.</summary>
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
    /// <summary><c>web</c>, <c>macos</c>, <c>windows</c>, <c>script</c>, <c>api-key</c> or <c>github-actions</c>.</summary>
    public string Kind { get; init; } = "";
    public string? Commit { get; init; }
}

/// <summary><c>POST …/builds</c>: <c>gizlet.toml</c> and what will be uploaded.</summary>
public sealed record OpenBuildRequest
{
    public string GizletToml { get; init; } = "";
    public List<BuildFile> Files { get; init; } = [];
    public List<BuildPackage> Packages { get; init; } = [];
}

public sealed record BuildFile(string Path, long Size, string Sha256);

public sealed record BuildPackage(string Target, string Tier, long Size, string Sha256);

/// <summary>An opened build: its number, and the blobs this gizlet has not stored yet.</summary>
public sealed record OpenedBuild
{
    public int Build { get; init; }
    public string Version { get; init; } = "";
    public string Tag { get; init; } = "";
    public string Status { get; init; } = "";
    public long PartSize { get; init; }
    public List<MissingBlob> Missing { get; init; } = [];
    public DateTimeOffset? ExpiresAt { get; init; }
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
    public string Status { get; init; } = "";
    public Uri? StatusUrl { get; init; }
    public Uri? ShareUrl { get; init; }
}

public sealed record StableRelease
{
    public string Tag { get; init; } = "";
    public string Status { get; init; } = "";
    public string? From { get; init; }
    public string? NextVersion { get; init; }
}

public sealed record VersionChange
{
    public string Version { get; init; } = "";
    public int NextBuild { get; init; }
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
