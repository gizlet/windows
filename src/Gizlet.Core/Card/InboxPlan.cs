using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Card;

/// <summary>
/// One shared <c>.gzla</c> asset pack referenced by an Inbox Schema 2 <see cref="PlanChange.Install"/> entry:
/// either staged in <c>device/inbox/</c> (<see cref="File"/>) or reused from the installed copy (<see cref="Reuse"/>).
/// </summary>
public sealed record InboxAsset(string Name, string Mount, long Size, string Sha256, string? File = null, bool Reuse = false)
{
    public bool Valid => Packages.PackageManifest.IsValidAssetName(Name)
        && Packages.PackageManifest.IsValidAssetMount(Mount)
        && Size is > 0 and <= Packages.PackageManifest.MaxAssetPackBytes
        && Packages.PackageManifest.IsSha256Hex(Sha256)
        && (File is not null || Reuse)
        && (File is null || (PlanChange.IsPlainName(File) && File.EndsWith(".gzla", StringComparison.Ordinal)));

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["name"] = Name,
            ["mount"] = Mount,
            ["size"] = Size,
            ["sha256"] = Sha256.ToLowerInvariant(),
        };
        if (File is not null) json["file"] = File;
        if (Reuse) json["reuse"] = true;
        return json;
    }

    public static InboxAsset? Parse(JsonObject json)
    {
        var name = Nodes.Text(json["name"]);
        var mount = json["mount"] is null ? "" : Nodes.Text(json["mount"]);
        var size = Nodes.Number(json["size"]) ?? 0;
        var sha = Nodes.Text(json["sha256"]);
        var file = json["file"] is null ? null : Nodes.Text(json["file"]);
        if (json["file"] is not null && file is null) return null;
        var reuse = false;
        if (json["reuse"] is not null)
        {
            if (json["reuse"] is not JsonValue r || !r.TryGetValue<bool>(out reuse)) return null;
        }
        if (name is null || mount is null || sha is null) return null;
        var asset = new InboxAsset(name, mount, size, sha.ToLowerInvariant(), file, reuse);
        return asset.Valid ? asset : null;
    }

    public bool SameAs(InboxAsset other) =>
        Name == other.Name
        && Mount == other.Mount
        && Size == other.Size
        && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase)
        && File == other.File
        && Reuse == other.Reuse;
}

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
    public const string AssetAdd = "asset_add";
    public const string AssetRemove = "asset_remove";

    public required string Op { get; init; }
    /// <summary>The app or service, for uninstall, install, asset_add, and asset_remove.</summary>
    public string? Id { get; init; }
    /// <summary><c>app</c>, <c>service</c> or <c>runtime</c>.</summary>
    public string? Kind { get; init; }
    /// <summary>The package's name in the inbox, for install or asset_add.</summary>
    public string? File { get; init; }
    public string? Version { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
    /// <summary>With <see cref="RepositoryId"/> and <see cref="Channel"/>: a Store package. All absent: a local file.</summary>
    public string? Repo { get; init; }
    public long? RepositoryId { get; init; }
    public string? Channel { get; init; }
    public bool Favorite { get; init; }
    /// <summary>Companion <c>.gzla</c> asset packs for Schema 4/5 packages (written on Inbox Schema 2+).</summary>
    public IReadOnlyList<InboxAsset> Assets { get; init; } = [];
    /// <summary>Asset slot name for Inbox Schema 3 <see cref="AssetAdd"/> and <see cref="AssetRemove"/>.</summary>
    public string? AssetName { get; init; }
    /// <summary>Asset mount path for Inbox Schema 3 <see cref="AssetAdd"/>.</summary>
    public string? AssetMount { get; init; }
    /// <summary>The release tag and inbox folder, for system.</summary>
    public string? Tag { get; init; }
    public string? Dir { get; init; }
    /// <summary>As read from a card, written back as it was.</summary>
    public JsonObject? Raw { get; init; }

    public bool IsStore => Repo is not null;

    [GeneratedRegex(@"\Asystem-v(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2}(?:-dev\.(0|[1-9][0-9]{0,8}))?\z")]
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
                if (Assets.Count > 0) json["assets"] = new JsonArray(Assets.Select(a => (JsonNode)a.ToJson()).ToArray());
                break;
            case System:
                json["tag"] = Tag;
                json["dir"] = Dir;
                break;
            case AssetAdd:
                json["id"] = Id;
                json["name"] = AssetName;
                json["mount"] = AssetMount ?? "";
                json["file"] = File;
                json["size"] = Size;
                json["sha256"] = Sha256?.ToLowerInvariant();
                break;
            case AssetRemove:
                json["id"] = Id;
                json["name"] = AssetName;
                break;
        }
        return json;
    }

    /// <summary>A change as a card holds it; null when it is not one this version can keep.</summary>
    public static PlanChange? Parse(JsonObject json, int planSchema = InboxPlan.AssetOpsSchema)
    {
        var op = Nodes.Text(json["op"]);
        if (op is AssetAdd or AssetRemove && planSchema < InboxPlan.AssetOpsSchema) return null;
        var assets = new List<InboxAsset>();
        if (json["assets"] is { } assetsNode)
        {
            if (planSchema < InboxPlan.SplitSchema || op != Install || assetsNode is not JsonArray assetList || assetList.Count is 0 or > Packages.PackageManifest.MaxAssets)
                return null;
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in assetList)
            {
                if (item is not JsonObject obj || InboxAsset.Parse(obj) is not { } parsed || !seenNames.Add(parsed.Name))
                    return null;
                assets.Add(parsed);
            }
        }
        // Support both flat fields and nested "asset" object for Inbox v3 asset_add (matching gizlet-card v0.6.0).
        var assetSrc = op == AssetAdd && json["asset"] is JsonObject nestedAsset ? nestedAsset : json;
        var change = new PlanChange
        {
            Op = op ?? "",
            Id = Nodes.Text(json["id"]),
            Kind = op is System or AssetAdd or AssetRemove ? null : Nodes.Text(json["kind"]) ?? "app",
            File = Nodes.Text(assetSrc["file"]),
            Version = Nodes.Text(json["version"]),
            Size = Nodes.Number(assetSrc["size"]) ?? 0,
            Sha256 = Nodes.Text(assetSrc["sha256"]),
            Repo = Nodes.Text(json["repo"]),
            RepositoryId = Nodes.Number(json["repository_id"]),
            Channel = Nodes.Text(json["channel"]),
            Favorite = json["favorite"] is JsonValue f && f.TryGetValue<bool>(out var favorite) && favorite,
            Assets = assets,
            AssetName = op is AssetAdd or AssetRemove ? Nodes.Text(assetSrc["name"]) : null,
            AssetMount = op == AssetAdd ? (assetSrc["mount"] is null ? "" : Nodes.Text(assetSrc["mount"])) : null,
            Tag = Nodes.Text(json["tag"]),
            Dir = Nodes.Text(json["dir"]),
            Raw = (JsonObject)json.DeepClone(),
        };
        return change.Valid ? change : null;
    }

    /// <summary>Whether the change is well formed, as the handheld checks it.</summary>
    public bool Valid => Op switch
    {
        Uninstall => Id is not null && Packages.PackageManifest.IsValidId(Id) && Kind is "app" or "service" or "runtime" && Assets.Count == 0,
        Install => Id is not null && Packages.PackageManifest.IsValidId(Id) && Kind is "app" or "service" or "runtime"
            && File is { Length: > 0 } file && IsPlainName(file) && file.EndsWith(".gzl", StringComparison.Ordinal)
            && Version is { Length: > 0 } && Size > 0 && Sha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit)
            && (Repo is null) == (Channel is null) && (Repo is not null || RepositoryId is null)
            && AssetsValid(),
        System => Tag is not null && Dir == SystemDirectory(Tag) && SystemDir().IsMatch(Dir) && Assets.Count == 0,
        AssetAdd => Id is not null && Packages.PackageManifest.IsValidId(Id)
            && AssetName is not null && Packages.PackageManifest.IsValidAssetName(AssetName)
            && AssetMount is not null && Packages.PackageManifest.IsValidAssetMount(AssetMount)
            && File is { Length: > 0 } aFile && IsPlainName(aFile) && aFile.EndsWith(".gzla", StringComparison.Ordinal)
            && Size is > 0 and <= Packages.PackageManifest.MaxAssetPackBytes
            && Sha256 is not null && Packages.PackageManifest.IsSha256Hex(Sha256)
            && Assets.Count == 0,
        AssetRemove => Id is not null && Packages.PackageManifest.IsValidId(Id)
            && AssetName is not null && Packages.PackageManifest.IsValidAssetName(AssetName)
            && Assets.Count == 0,
        _ => false,
    };

    bool AssetsValid()
    {
        if (Assets.Count == 0) return true;
        if (Kind is not ("app" or "service") || Assets.Count > Packages.PackageManifest.MaxAssets) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in Assets)
        {
            if (!asset.Valid || !seen.Add(asset.Name)) return false;
        }
        return true;
    }

    /// <summary>A name of one inbox entry (<see cref="InboxNames.IsValid"/>).</summary>
    public static bool IsPlainName(string name) => InboxNames.IsValid(name);

    /// <summary>The same change, ignoring how it was written down.</summary>
    public bool SameAs(PlanChange other) => Op == other.Op && Id == other.Id && Kind == other.Kind && File == other.File
        && Version == other.Version && Size == other.Size && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase)
        && Repo == other.Repo && RepositoryId == other.RepositoryId && Channel == other.Channel && Favorite == other.Favorite
        && Assets.Count == other.Assets.Count && Assets.Zip(other.Assets).All(pair => pair.First.SameAs(pair.Second))
        && AssetName == other.AssetName && AssetMount == other.AssetMount
        && Tag == other.Tag && Dir == other.Dir;
}

/// <summary>
/// <c>device/inbox/plan.json</c>: the changes the handheld makes at its next boot, in order: every
/// uninstall, then every install, then at most one system update.
/// </summary>
public sealed record InboxPlan
{
    public const int Schema = 1;
    public const int SplitSchema = 2;
    public const int AssetOpsSchema = 3;

    public required string Id { get; init; }
    public string? From { get; init; }
    public string? Created { get; init; }
    public IReadOnlyList<PlanChange> Changes { get; init; } = [];
    /// <summary>Changes a card held that this version could not read: a plan with any is not rewritten blindly.</summary>
    public int Unreadable { get; init; }

    /// <summary>Emits schema 3 for <c>asset_add</c>/<c>asset_remove</c>, schema 2 for split <c>.gzla</c> installs, else schema 1.</summary>
    public int EffectiveSchema =>
        Changes.Any(c => c.Op is PlanChange.AssetAdd or PlanChange.AssetRemove) ? AssetOpsSchema
        : Changes.Any(c => c.Assets.Count > 0) ? SplitSchema
        : Schema;

    /// <summary><c>YYYYMMDDTHHMMSSZ-</c> and four random lowercase hex digits.</summary>
    public static string NewId(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));

    public JsonObject ToJson() => new()
    {
        ["schema"] = EffectiveSchema,
        ["id"] = Id,
        ["from"] = From,
        ["created"] = Created,
        ["changes"] = new JsonArray(Changes.Select(c => (JsonNode)c.ToJson()).ToArray()),
    };

    public static InboxPlan? Parse(JsonObject json)
    {
        var schema = Nodes.Number(json["schema"]);
        if (schema is not (Schema or SplitSchema or AssetOpsSchema) || Nodes.Text(json["id"]) is not { } id) return null;
        var changes = new List<PlanChange>();
        var unreadable = 0;
        if (json["changes"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item is JsonObject change && PlanChange.Parse(change, (int)schema) is { } parsed) changes.Add(parsed);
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
