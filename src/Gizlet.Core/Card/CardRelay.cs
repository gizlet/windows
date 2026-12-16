using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gizlet.Core.Flash;

namespace Gizlet.Core.Card;

/// <summary>
/// What the Launcher asks the elevated helper to open in card mode, passed on its command line
/// after <c>--card</c>. As with <see cref="FlashRequest"/>, the helper trusts none of it.
/// </summary>
public sealed record CardHelperRequest
{
    public int Schema { get; init; } = 1;
    public DiskIdentity Disk { get; init; } = new();
    /// <summary>The named pipe the Launcher listens on.</summary>
    public string Pipe { get; init; } = "";
    public string Language { get; init; } = "en";

    public const string Argument = "--card";
    public const string PipePrefix = "gizlet-card-";

    public string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this, CardJson.Default.CardHelperRequest))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static CardHelperRequest Decode(string text)
    {
        if (text.Length > 16_000) throw new FormatException("Request too long");
        var base64 = text.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        var request = JsonSerializer.Deserialize(Convert.FromBase64String(base64), CardJson.Default.CardHelperRequest)
            ?? throw new FormatException("Empty request");
        if (request.Schema != 1) throw new FormatException($"Request schema {request.Schema}");
        if (!request.Pipe.StartsWith(PipePrefix, StringComparison.Ordinal) || request.Pipe.Length > 64 || !request.Pipe.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new FormatException("Bad pipe name");
        }
        return request;
    }
}

/// <summary>
/// The helper's side of card mode: every line the Launcher sends is checked here before anything
/// acts on it. Requests for gizlet-card are rebuilt from the fields each operation takes, so nothing
/// else reaches it; paths on this PC must be full local paths, and the helper reads and writes them
/// as the signed-in user, never as administrator. The helper's own operations write card images.
/// </summary>
public static class CardRelay
{
    public const int MaxLine = 1 << 20;

    /// <summary>gizlet-card's operations the Launcher may ask for (never <c>grow</c>, which writes the partition table).</summary>
    public static IReadOnlySet<string> ToolOps { get; } = new HashSet<string>(StringComparer.Ordinal) { "open", "info", "check", "stage", "install", "uninstall", "asset_add", "asset_remove", "ls", "get", "put", "rm", "close" };

    /// <summary>The helper's own: <c>system</c> and <c>write</c> write an image, <c>eject</c> ejects the card, <c>abort</c> stops what runs.</summary>
    public static IReadOnlySet<string> HelperOps { get; } = new HashSet<string>(StringComparer.Ordinal) { "system", "write", "eject", "abort" };

    /// <summary>One request, checked: its id, operation and only the fields that operation takes.</summary>
    public sealed record Request(long Id, string Op, JsonObject Body)
    {
        public bool ForTool => ToolOps.Contains(Op);
        public string? Text(string field) => Nodes.Text(Body[field]);
        public long? Number(string field) => Nodes.Number(Body[field]);
    }

    /// <summary>Parses and checks a line from the Launcher; <see cref="FormatException"/> when it is not a request the helper takes.</summary>
    public static Request Parse(string line) => Parse(line, windowsPaths: true);

    /// <param name="windowsPaths">False only for <see cref="MemoryCard"/> on other systems, whose paths are not Windows paths.</param>
    public static Request Parse(string line, bool windowsPaths)
    {
        if (line.Length > MaxLine) throw new FormatException("line too long");
        JsonObject input;
        try
        {
            input = JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject ?? throw new FormatException("not an object");
        }
        catch (JsonException e)
        {
            throw new FormatException(e.Message, e);
        }
        var op = Nodes.Text(input["op"]) ?? throw new FormatException("no op");
        if (!ToolOps.Contains(op) && !HelperOps.Contains(op)) throw new FormatException($"op {op} is not allowed");
        long id = 0;
        if (op != "abort")
        {
            if (input["id"] is not JsonValue idValue || !idValue.TryGetValue<long>(out id) || id <= 0 || id > (1L << 53)) throw new FormatException("bad id");
        }
        var body = new JsonObject { ["id"] = id, ["op"] = op };
        switch (op)
        {
            case "ls" or "rm":
                body["path"] = CardPath(input["path"]);
                break;
            case "get":
                body["path"] = CardPath(input["path"]);
                body["dest"] = Host(input["dest"]);
                body["names"] = "windows";
                break;
            case "put":
                body["src"] = Host(input["src"]);
                body["path"] = CardPath(input["path"]);
                break;
            case "stage":
                body["plan"] = input["plan"] switch
                {
                    null => null,
                    JsonObject plan => plan.DeepClone(),
                    _ => throw new FormatException("plan must be an object or null"),
                };
                var files = new JsonArray();
                foreach (var file in Array(input["files"]))
                {
                    var sha = Nodes.Text(file["sha256"]);
                    if (sha is not { Length: 64 } || !sha.All(Uri.IsHexDigit)) throw new FormatException("bad sha256");
                    if (Nodes.Number(file["size"]) is not { } size || size < 0) throw new FormatException("bad size");
                    // Without src: keep the inbox's file of that name, size and SHA-256.
                    var entry = new JsonObject { ["name"] = InboxName(file["name"]) };
                    if (file["src"] is not null) entry["src"] = Host(file["src"]);
                    entry["size"] = size;
                    entry["sha256"] = sha.ToLowerInvariant();
                    files.Add((JsonNode)entry);
                }
                var dirs = new JsonArray();
                foreach (var dir in Array(input["dirs"]))
                {
                    dirs.Add(dir["src"] is null ? (JsonNode)new JsonObject { ["name"] = InboxName(dir["name"]) } : new JsonObject { ["name"] = InboxName(dir["name"]), ["src"] = Host(dir["src"]) });
                }
                body["files"] = files;
                body["dirs"] = dirs;
                break;
            case "install":
                body[InstallRequest.AppKey] = AppId(input[InstallRequest.AppKey]);
                // A package of this PC, or one already in the card's inbox: one or the other.
                if (input["src"] is not null == input["inbox"] is not null) throw new FormatException("src or inbox, one of them");
                if (input["src"] is not null) body["src"] = Host(input["src"]);
                else body["inbox"] = InboxName(input["inbox"]);
                body["size"] = Nodes.Number(input["size"]) is { } packageSize && packageSize > 0 ? packageSize : throw new FormatException("bad size");
                var packageSha = Nodes.Text(input["sha256"]);
                body["sha256"] = packageSha is { Length: 64 } && packageSha.All(Uri.IsHexDigit) ? packageSha.ToLowerInvariant() : throw new FormatException("bad sha256");
                body["origin"] = input["origin"] switch
                {
                    null => null,
                    JsonObject origin => new JsonObject
                    {
                        ["repo"] = Nodes.Text(origin["repo"]) is { Length: > 0 and <= 512 } repo && !repo.Any(char.IsControl) ? repo : throw new FormatException("bad repo"),
                        ["repository_id"] = origin["repository_id"] is null ? null
                            : Nodes.Number(origin["repository_id"]) is { } repositoryId && repositoryId > 0 ? repositoryId : throw new FormatException("bad repository_id"),
                        ["channel"] = Nodes.Text(origin["channel"]) is "stable" or "dev" ? Nodes.Text(origin["channel"]) : throw new FormatException("bad channel"),
                    },
                    _ => throw new FormatException("origin must be an object or null"),
                };
                body["favorite"] = input["favorite"] switch
                {
                    null => false,
                    JsonValue flag when flag.TryGetValue<bool>(out var favorite) => favorite,
                    _ => throw new FormatException("favorite must be true or false"),
                };
                if (input["assets"] is not null)
                {
                    if (input["assets"] is not JsonArray assetList || assetList.Count > Packages.PackageManifest.MaxAssets)
                        throw new FormatException("bad assets");
                    var assets = new JsonArray();
                    var seenAssetNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var rawAsset in assetList)
                    {
                        if (rawAsset is not JsonObject item) throw new FormatException("asset must be an object");
                        var assetName = Nodes.Text(item["name"]);
                        if (assetName is null || !Packages.PackageManifest.IsValidAssetName(assetName))
                            throw new FormatException("bad asset name");
                        if (!seenAssetNames.Add(assetName))
                            throw new FormatException("duplicate asset name");
                        var mount = item["mount"] is null ? "" : Nodes.Text(item["mount"]) ?? throw new FormatException("bad asset mount");
                        if (!Packages.PackageManifest.IsValidAssetMount(mount))
                            throw new FormatException("bad asset mount");
                        var assetSize = Nodes.Number(item["size"]) is { } sz && sz is > 0 and <= Packages.PackageManifest.MaxAssetPackBytes
                            ? sz : throw new FormatException("bad asset size");
                        var assetSha = Nodes.Text(item["sha256"]);
                        if (assetSha is null || !Packages.PackageManifest.IsSha256Hex(assetSha))
                            throw new FormatException("bad asset sha256");
                        string? assetSrc = item["src"] is null ? null : Host(item["src"]);
                        string? assetInbox = null;
                        if (item["inbox"] is not null)
                        {
                            assetInbox = InboxName(item["inbox"]);
                            if (!assetInbox.EndsWith(".gzla", StringComparison.Ordinal))
                                throw new FormatException("bad asset inbox name");
                        }
                        var assetReuse = item["reuse"] switch
                        {
                            null => false,
                            JsonValue rf when rf.TryGetValue<bool>(out var b) => b,
                            _ => throw new FormatException("asset reuse must be true or false"),
                        };
                        if (assetSrc is not null && assetInbox is not null)
                            throw new FormatException("asset cannot specify both src and inbox");
                        if (assetSrc is null && assetInbox is null && !assetReuse)
                            throw new FormatException("asset must specify src, inbox, or reuse");
                        var entry = new JsonObject
                        {
                            ["name"] = assetName,
                            ["mount"] = mount,
                            ["size"] = assetSize,
                            ["sha256"] = assetSha.ToLowerInvariant(),
                        };
                        if (assetSrc is not null) entry["src"] = assetSrc;
                        if (assetInbox is not null) entry["inbox"] = assetInbox;
                        if (assetReuse) entry["reuse"] = true;
                        assets.Add((JsonNode)entry);
                    }
                    if (assets.Count > 0) body["assets"] = assets;
                }
                break;
            case "uninstall":
                body[InstallRequest.AppKey] = AppId(input[InstallRequest.AppKey]);
                if (input["kind"] is { } kindNode)
                {
                    body["kind"] = Nodes.Text(kindNode) is "app" or "service" or "runtime" ? Nodes.Text(kindNode) : throw new FormatException("bad kind");
                }
                break;
            case "asset_add":
                body[InstallRequest.AppKey] = AppId(input[InstallRequest.AppKey]);
                if (input["asset"] is not JsonObject addAsset) throw new FormatException("asset must be an object");
                var addName = Nodes.Text(addAsset["name"]);
                if (addName is null || !Packages.PackageManifest.IsValidAssetName(addName))
                    throw new FormatException("bad asset name");
                var addMount = addAsset["mount"] is null ? "" : Nodes.Text(addAsset["mount"]) ?? throw new FormatException("bad asset mount");
                if (!Packages.PackageManifest.IsValidAssetMount(addMount))
                    throw new FormatException("bad asset mount");
                var addSize = Nodes.Number(addAsset["size"]) is { } aSz && aSz is > 0 and <= Packages.PackageManifest.MaxAssetPackBytes
                    ? aSz : throw new FormatException("bad asset size");
                var addSha = Nodes.Text(addAsset["sha256"]);
                if (addSha is null || !Packages.PackageManifest.IsSha256Hex(addSha))
                    throw new FormatException("bad asset sha256");
                if (addAsset["src"] is not null == addAsset["inbox"] is not null)
                    throw new FormatException("asset_add requires exactly one of src or inbox");
                var cleanAsset = new JsonObject
                {
                    ["name"] = addName,
                    ["mount"] = addMount,
                    ["size"] = addSize,
                    ["sha256"] = addSha.ToLowerInvariant(),
                };
                if (addAsset["src"] is not null)
                {
                    cleanAsset["src"] = Host(addAsset["src"]);
                }
                else
                {
                    var addInbox = InboxName(addAsset["inbox"]);
                    if (!addInbox.EndsWith(".gzla", StringComparison.Ordinal))
                        throw new FormatException("bad asset inbox name");
                    cleanAsset["inbox"] = addInbox;
                }
                body["asset"] = cleanAsset;
                break;
            case "asset_remove":
                body[InstallRequest.AppKey] = AppId(input[InstallRequest.AppKey]);
                var removeName = Nodes.Text(input["name"]);
                if (removeName is null || !Packages.PackageManifest.IsValidAssetName(removeName))
                    throw new FormatException("bad asset name");
                body["name"] = removeName;
                break;
            case "system" or "write":
                body["image_path"] = Host(input["image_path"]);
                body["image_size"] = Nodes.Number(input["image_size"]) is { } bytes && bytes > 0 ? bytes : throw new FormatException("bad image size");
                var image = Nodes.Text(input["image_sha256"]);
                body["image_sha256"] = image is { Length: 64 } && image.All(Uri.IsHexDigit) ? image.ToLowerInvariant() : throw new FormatException("bad image hash");
                if (input["board_selection"] is not null)
                {
                    var sel = Nodes.Text(input["board_selection"]);
                    if (sel is null || !BoardSelection.TryParse(sel, out var normalized)) throw new FormatException("bad board selection");
                    body["board_selection"] = normalized;
                }
                break;
        }
        return new Request(id, op, body);

        string Host(JsonNode? node) => windowsPaths ? HostPath(node)
            : Nodes.Text(node) is { } path && Path.IsPathFullyQualified(path) && !path.Contains("..", StringComparison.Ordinal) ? path : throw new FormatException("bad path");
    }

    static IEnumerable<JsonObject> Array(JsonNode? node) => node switch
    {
        null => [],
        JsonArray list when list.Count <= 10_000 => list.Select(item => item as JsonObject ?? throw new FormatException("not an object")),
        _ => throw new FormatException("not a list"),
    };

    /// <summary>A path on the card: gizlet-card itself refuses anything outside a home folder.</summary>
    static string CardPath(JsonNode? node) =>
        Nodes.Text(node) is { Length: > 0 and <= 4096 } path && !path.Contains('\0', StringComparison.Ordinal) && path.StartsWith("profiles/", StringComparison.Ordinal)
            ? path
            : throw new FormatException("bad card path");

    static string InboxName(JsonNode? node) =>
        Nodes.Text(node) is { } name && PlanChange.IsPlainName(name) ? name : throw new FormatException("bad inbox name");

    /// <summary>An app's ID as the handheld takes it, so it names one folder of <c>device/packages/apps/</c> and nothing else.</summary>
    static string AppId(JsonNode? node) =>
        Nodes.Text(node) is { } id && Packages.PackageManifest.IsValidId(id) ? id : throw new FormatException("bad id");

    /// <summary>A full path on a local drive: never a share, a device or a relative path.</summary>
    public static string HostPath(JsonNode? node)
    {
        var path = Nodes.Text(node);
        if (!IsHostPath(path)) throw new FormatException("bad path");
        return path!;
    }

    /// <summary>
    /// A full path on a local drive, <c>X:\</c> and then plain Windows file names
    /// (<see cref="InboxNames.IsWindowsName"/>): no share, device, stream, relative part, empty part or
    /// trailing separator.
    /// </summary>
    public static bool IsHostPath(string? path) =>
        path is { Length: > 3 and <= 32_000 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && path[3..].Split('\\').All(InboxNames.IsWindowsName);

    /// <summary>
    /// Stages every host <c>src</c> path in an <c>install</c> request body (both the main <c>.gzl</c> and
    /// any host-backed <c>assets[]</c> <c>.gzla</c> entries) via <paramref name="stageHostFile"/>, rewriting
    /// each <c>src</c> to its staged path while leaving <c>inbox</c> and <c>reuse: true</c> entries untouched
    /// without reading any host file.
    /// </summary>
    public static void StageInstallBody(JsonObject body, Func<string, string, long, string, string> stageHostFile)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(stageHostFile);
        if (Nodes.Text(body["inbox"]) is { } inbox)
        {
            if (!InboxNames.IsValid(inbox)) throw new CardToolException(CardToolException.Invalid, "not an inbox name");
        }
        else
        {
            var src = Nodes.Text(body["src"]) ?? throw new CardToolException(CardToolException.Invalid, "missing src");
            var size = Nodes.Number(body["size"]) ?? throw new CardToolException(CardToolException.Invalid, "missing size");
            var sha = Nodes.Text(body["sha256"]) ?? throw new CardToolException(CardToolException.Invalid, "missing sha256");
            body["src"] = stageHostFile("package.gzl", src, size, sha);
        }
        if (body["assets"] is not JsonArray assets) return;
        for (var i = 0; i < assets.Count; i++)
        {
            if (assets[i] is not JsonObject asset)
                throw new CardToolException(CardToolException.Invalid, "asset must be an object");
            if (Nodes.Text(asset["src"]) is { } assetSrc)
            {
                var assetSize = Nodes.Number(asset["size"]) ?? throw new CardToolException(CardToolException.Invalid, "missing asset size");
                var assetSha = Nodes.Text(asset["sha256"]) ?? throw new CardToolException(CardToolException.Invalid, "missing asset sha256");
                asset["src"] = stageHostFile($"asset-{i}.gzla", assetSrc, assetSize, assetSha);
            }
            else if (Nodes.Text(asset["inbox"]) is { } assetInbox)
            {
                if (!InboxNames.IsValid(assetInbox) || !assetInbox.EndsWith(".gzla", StringComparison.Ordinal))
                    throw new CardToolException(CardToolException.Invalid, "not an inbox asset name");
            }
            else if (!Nodes.Bool(asset["reuse"]))
            {
                throw new CardToolException(CardToolException.Invalid, "asset must specify src, inbox, or reuse");
            }
        }
    }

    /// <summary>
    /// Stages a host <c>asset.src</c> file in an <c>asset_add</c> request body via <paramref name="stageHostFile"/>,
    /// leaving <c>asset.inbox</c> entries untouched.
    /// </summary>
    public static void StageAssetAddBody(JsonObject body, Func<string, string, long, string, string> stageHostFile)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(stageHostFile);
        if (body["asset"] is not JsonObject asset)
            throw new CardToolException(CardToolException.Invalid, "asset must be an object");
        if (Nodes.Text(asset["src"]) is { } assetSrc)
        {
            var size = Nodes.Number(asset["size"]) ?? throw new CardToolException(CardToolException.Invalid, "missing asset size");
            var sha = Nodes.Text(asset["sha256"]) ?? throw new CardToolException(CardToolException.Invalid, "missing asset sha256");
            asset["src"] = stageHostFile("asset.gzla", assetSrc, size, sha);
        }
        else if (Nodes.Text(asset["inbox"]) is { } assetInbox)
        {
            if (!InboxNames.IsValid(assetInbox) || !assetInbox.EndsWith(".gzla", StringComparison.Ordinal))
                throw new CardToolException(CardToolException.Invalid, "not an inbox asset name");
        }
        else
        {
            throw new CardToolException(CardToolException.Invalid, "asset_add requires src or inbox");
        }
    }

    /// <summary>An answer line: <c>{"id":…,"ok":true,"result":…}</c>.</summary>
    public static string Ok(long id, JsonNode? result) => new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result }.ToJsonString();

    /// <summary>An error line, as gizlet-card writes them.</summary>
    public static string Error(long id, string code, string message, GizletError? gizlet = null, long? offset = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (gizlet is { } g) error["gizlet"] = g.ToString();
        if (offset is { } o) error["offset"] = o;
        return new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = error }.ToJsonString();
    }

    public static string Progress(long id, long done, long total, string name) =>
        new JsonObject { ["id"] = id, ["progress"] = new JsonObject { ["done"] = done, ["total"] = total, ["name"] = name } }.ToJsonString();

    /// <summary>An event line, without an id.</summary>
    public static string Event(string name, string? detail = null, GizletError? error = null)
    {
        var line = new JsonObject { ["event"] = name };
        if (detail is not null) line["detail"] = detail;
        if (error is { } e) line["error"] = e.ToString();
        return line.ToJsonString();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CardHelperRequest))]
internal sealed partial class CardJson : JsonSerializerContext;
