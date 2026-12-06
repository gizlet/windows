using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Card;

/// <summary>
/// One change of <c>device/inbox/plan.json</c>: uninstall an app or service, install a package
/// (a new install or an update), or install a system update. A change read from a card keeps the
/// fields this version does not know when the plan is written again.
/// </summary>
public sealed partial record PlanChange
{
    public const string Uninstall = "uninstall";
    public const string Install = "install";
    public const string System = "system";

    public required string Op { get; init; }
    /// <summary>The app or service, for uninstall and install.</summary>
    public string? Id { get; init; }
    /// <summary><c>app</c> or <c>service</c>.</summary>
    public string? Kind { get; init; }
    /// <summary>The package's name in the inbox, for install.</summary>
    public string? File { get; init; }
    public string? Version { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
    /// <summary>With <see cref="RepositoryId"/> and <see cref="Channel"/>: a Store package. All absent: a local file.</summary>
    public string? Repo { get; init; }
    public long? RepositoryId { get; init; }
    public string? Channel { get; init; }
    public bool Favorite { get; init; }
    /// <summary>The release tag and inbox folder, for system.</summary>
    public string? Tag { get; init; }
    public string? Dir { get; init; }
    /// <summary>As read from a card, written back as it was.</summary>
    public JsonObject? Raw { get; init; }

    public bool IsStore => Repo is not null;

    [GeneratedRegex(@"\Asystem-v(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2}\z")]
    private static partial Regex SystemDir();

    /// <summary>The Store's name for a package file: <c>&lt;id&gt;-&lt;version&gt;-&lt;target&gt;-&lt;tier&gt;.gzl</c>.</summary>
    public static string PackageFile(string id, string version, string target, string tier) => $"{id}-{version}-{target}-{tier}.gzl";

    public static string SystemDirectory(string tag) => $"system-{tag}";

    public JsonObject ToJson()
    {
        if (Raw is not null) return (JsonObject)Raw.DeepClone();
        var json = new JsonObject { ["op"] = Op };
        switch (Op)
        {
            case Uninstall:
                json["id"] = Id;
                json["kind"] = Kind ?? "app";
                break;
            case Install:
                json["file"] = File;
                json["id"] = Id;
                json["version"] = Version;
                json["kind"] = Kind ?? "app";
                json["size"] = Size;
                json["sha256"] = Sha256;
                if (Repo is not null)
                {
                    json["repo"] = Repo;
                    json["repository_id"] = RepositoryId;
                    json["channel"] = Channel ?? "stable";
                }
                if (Favorite) json["favorite"] = true;
                break;
            case System:
                json["tag"] = Tag;
                json["dir"] = Dir;
                break;
        }
        return json;
    }

    /// <summary>A change as a card holds it; null when it is not one this version can keep.</summary>
    public static PlanChange? Parse(JsonObject json)
    {
        var op = Nodes.Text(json["op"]);
        var change = new PlanChange
        {
            Op = op ?? "",
            Id = Nodes.Text(json["id"]),
            Kind = op == System ? null : Nodes.Text(json["kind"]) ?? "app",
            File = Nodes.Text(json["file"]),
            Version = Nodes.Text(json["version"]),
            Size = Nodes.Number(json["size"]) ?? 0,
            Sha256 = Nodes.Text(json["sha256"]),
            Repo = Nodes.Text(json["repo"]),
            RepositoryId = Nodes.Number(json["repository_id"]),
            Channel = Nodes.Text(json["channel"]),
            Favorite = json["favorite"] is JsonValue f && f.TryGetValue<bool>(out var favorite) && favorite,
            Tag = Nodes.Text(json["tag"]),
            Dir = Nodes.Text(json["dir"]),
            Raw = (JsonObject)json.DeepClone(),
        };
        return change.Valid ? change : null;
    }

    /// <summary>Whether the change is well formed, as the handheld checks it.</summary>
    public bool Valid => Op switch
    {
        Uninstall => Id is not null && Packages.PackageManifest.IsValidId(Id) && Kind is "app" or "service",
        Install => Id is not null && Packages.PackageManifest.IsValidId(Id) && Kind is "app" or "service"
            && File is { Length: > 0 } file && IsPlainName(file) && file.EndsWith(".gzl", StringComparison.Ordinal)
            && Version is { Length: > 0 } && Size > 0 && Sha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit)
            && (Repo is null) == (RepositoryId is null) && (Repo is null) == (Channel is null),
        System => Tag is not null && Dir == SystemDirectory(Tag) && SystemDir().IsMatch(Dir),
        _ => false,
    };

    /// <summary>A name of one inbox entry, as gizlet-card takes it: one component, nothing hidden, at most 240 bytes.</summary>
    public static bool IsPlainName(string name) => name.Length > 0 && global::System.Text.Encoding.UTF8.GetByteCount(name) <= 240 && name[0] != '.'
        && !name.Contains('/', StringComparison.Ordinal) && !name.Contains('\\', StringComparison.Ordinal) && !name.Any(char.IsControl);

    /// <summary>The same change, ignoring how it was written down.</summary>
    public bool SameAs(PlanChange other) => Op == other.Op && Id == other.Id && Kind == other.Kind && File == other.File
        && Version == other.Version && Size == other.Size && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase)
        && Repo == other.Repo && RepositoryId == other.RepositoryId && Channel == other.Channel && Favorite == other.Favorite
        && Tag == other.Tag && Dir == other.Dir;
}

/// <summary>
/// <c>device/inbox/plan.json</c>: the changes the handheld makes at its next boot, in order: every
/// uninstall, then every install, then at most one system update.
/// </summary>
public sealed record InboxPlan
{
    public const int Schema = 1;

    public required string Id { get; init; }
    public string? From { get; init; }
    public string? Created { get; init; }
    public IReadOnlyList<PlanChange> Changes { get; init; } = [];
    /// <summary>Changes a card held that this version could not read: a plan with any is not rewritten blindly.</summary>
    public int Unreadable { get; init; }

    /// <summary><c>YYYYMMDDTHHMMSSZ-</c> and four random lowercase hex digits.</summary>
    public static string NewId(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));

    public JsonObject ToJson() => new()
    {
        ["schema"] = Schema,
        ["id"] = Id,
        ["from"] = From,
        ["created"] = Created,
        ["changes"] = new JsonArray(Changes.Select(c => (JsonNode)c.ToJson()).ToArray()),
    };

    public static InboxPlan? Parse(JsonObject json)
    {
        if (Nodes.Number(json["schema"]) != Schema || Nodes.Text(json["id"]) is not { } id) return null;
        var changes = new List<PlanChange>();
        var unreadable = 0;
        if (json["changes"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item is JsonObject change && PlanChange.Parse(change) is { } parsed) changes.Add(parsed);
                else unreadable++;
            }
        }
        return new InboxPlan
        {
            Id = id,
            From = Nodes.Text(json["from"]),
            Created = Nodes.Text(json["created"]),
            Changes = changes,
            Unreadable = unreadable,
        };
    }
}
