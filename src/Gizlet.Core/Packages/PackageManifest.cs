using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Packages;

/// <summary>
/// One asset slot declared by a Schema 4 or Schema 5 <c>manifest.json</c> (or persisted in <c>origins.json</c>).
/// Schema 4 slots are always hosted required directory packs (<c>kind="dir"</c>, <c>download=true</c>, <c>required=true</c>);
/// Schema 5 adds optional hosted DLCs (<c>required=false</c>), unhosted local slots (<c>download=false</c>),
/// single-file ROM slots (<c>kind="file"</c>), localized titles, and declarative <c>detect</c> rules.
/// </summary>
public sealed record ManifestAsset(string Name, string Mount, long Size = 0, string Sha256 = "")
{
    static readonly IReadOnlyDictionary<string, string> EmptyTitles = new Dictionary<string, string>(StringComparer.Ordinal);

    public string Kind { get; init; } = AssetKind.Dir;
    public bool Download { get; init; } = true;
    public bool Required { get; init; } = true;
    public bool Generic { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string> Titles { get; init; } = EmptyTitles;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AssetDetectRule> Detect { get; init; } = [];

    [JsonIgnore]
    public bool IsFile => string.Equals(Kind, AssetKind.File, StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsHosted => Download;

    [JsonIgnore]
    public bool IsRequiredHosted => Download && Required;

    [JsonIgnore]
    public bool IsOptionalHosted => Download && !Required;

    [JsonIgnore]
    public bool IsLocalMountable => !Download || Detect.Count > 0;

    /// <summary>Whether any Schema 5 field diverges from Schema 4's fixed defaults.</summary>
    [JsonIgnore]
    public bool NeedsSchema5 =>
        !string.Equals(Kind, AssetKind.Dir, StringComparison.Ordinal)
        || !Download
        || !Required
        || Generic
        || Title is not null
        || Titles.Count > 0
        || Detect.Count > 0;

    /// <summary>Localized display title for <paramref name="language"/>, falling back to <see cref="Title"/> then <see cref="Name"/>.</summary>
    public string TitleIn(string language) =>
        Titles.TryGetValue(language, out var localized) && localized.Length > 0 ? localized
        : !string.IsNullOrEmpty(Title) ? Title
        : Name;

    public bool SameContent(ManifestAsset other) =>
        Download && other.Download
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(Mount, other.Mount, StringComparison.Ordinal)
        && Size == other.Size
        && Size > 0
        && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase);

    public bool Equals(ManifestAsset? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(Mount, other.Mount, StringComparison.Ordinal)
            && Size == other.Size
            && string.Equals(Sha256, other.Sha256, StringComparison.Ordinal)
            && string.Equals(Kind, other.Kind, StringComparison.Ordinal)
            && Download == other.Download
            && Required == other.Required
            && Generic == other.Generic
            && string.Equals(Title, other.Title, StringComparison.Ordinal)
            && TitlesEqual(Titles, other.Titles)
            && DetectEqual(Detect, other.Detect);
    }

    public override int GetHashCode() => HashCode.Combine(Name, Mount, Size, Sha256, Kind, Download, Required, Generic);

    static bool TitlesEqual(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    static bool DetectEqual(IReadOnlyList<AssetDetectRule> a, IReadOnlyList<AssetDetectRule> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!JsonNode.DeepEquals(a[i].ToJsonObject(), b[i].ToJsonObject())) return false;
        }
        return true;
    }

    /// <summary>Strips Schema 5 metadata for compact <c>origins.json</c> persistence of installed hosted packs.</summary>
    public ManifestAsset ToOriginAsset() => new(Name, Mount, Size, Sha256.ToLowerInvariant());

    public JsonObject ToJsonObject(bool schema5)
    {
        var obj = new JsonObject
        {
            ["name"] = Name,
            ["mount"] = Mount,
        };
        if (schema5)
        {
            obj["kind"] = Kind;
            obj["download"] = Download;
            obj["required"] = Required;
            if (Generic) obj["generic"] = true;
            if (Title is not null) obj["title"] = Title;
            if (Titles.Count > 0)
            {
                var map = new JsonObject();
                foreach (var (lang, text) in Titles.OrderBy(kv => kv.Key, StringComparer.Ordinal)) map[lang] = text;
                obj["titles"] = map;
            }
            if (Download)
            {
                obj["size"] = Size;
                obj["sha256"] = Sha256.ToLowerInvariant();
            }
            if (Detect.Count > 0)
            {
                obj["detect"] = new JsonArray(Detect.Select(d => (JsonNode)d.ToJsonObject()).ToArray());
            }
        }
        else
        {
            obj["sha256"] = Sha256.ToLowerInvariant();
            obj["size"] = Size;
        }
        return obj;
    }
}

/// <summary>Validated root <c>asset.json</c> (Schema 1) inside a <c>.gzla</c> shared asset archive.</summary>
public sealed record AssetPackMeta(int Schema, string Id, string Name, string Mount)
{
    static readonly string[] ForbiddenFields = ["version", "target", "tier"];

    public static AssetPackMeta Parse(ReadOnlySpan<byte> json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException e)
        {
            throw new GizletException(GizletError.PackageBadAsset, $"asset.json is not JSON: {e.Message}", e);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new GizletException(GizletError.PackageBadAsset, "asset.json must be a JSON object");

            foreach (var prop in root.EnumerateObject())
            {
                if (ForbiddenFields.Contains(prop.Name, StringComparer.Ordinal))
                    throw new GizletException(GizletError.PackageBadAsset, $"asset.json must not contain `{prop.Name}`");
                if (prop.Name is not ("schema" or "id" or "name" or "mount"))
                    throw new GizletException(GizletError.PackageBadAsset, $"asset.json has unexpected field `{prop.Name}`");
            }

            if (!root.TryGetProperty("schema", out var schemaEl) || schemaEl.ValueKind != JsonValueKind.Number
                || !schemaEl.TryGetInt32(out var schema) || schema != 1)
            {
                throw new GizletException(GizletError.PackageBadAsset, "asset.json must have schema 1");
            }
            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String
                || idEl.GetString() is not { } id || !PackageManifest.IsValidId(id))
            {
                throw new GizletException(GizletError.PackageBadAsset, "asset.json has missing or invalid id");
            }
            if (!root.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String
                || nameEl.GetString() is not { } name || !PackageManifest.IsValidAssetName(name))
            {
                throw new GizletException(GizletError.PackageBadAsset, "asset.json has missing or invalid name");
            }
            var mount = "";
            if (root.TryGetProperty("mount", out var mountEl) && mountEl.ValueKind != JsonValueKind.Null)
            {
                if (mountEl.ValueKind != JsonValueKind.String || mountEl.GetString() is not { } m || !PackageManifest.IsValidAssetMount(m))
                    throw new GizletException(GizletError.PackageBadAsset, "asset.json has invalid mount");
                mount = m;
            }
            return new AssetPackMeta(schema, id, name, mount);
        }
    }
}

/// <summary>A package's <c>manifest.json</c>, as gizlet/gizlet's docs/gizlet-toml.md specifies it.</summary>
public sealed partial record PackageManifest
{
    public const int Schema4 = 4;
    public const int Schema5 = 5;
    public const int MaxAssets = 8;
    public const long MaxAssetPackBytes = 1L << 30;
    public const long MaxSplitUnpackedBytes = 4L << 30;
    public const int MaxSplitEntries = 20_000;

    public required int Schema { get; init; }
    public required string Kind { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
    public required string Version { get; init; }
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    public string? Color { get; init; }
    public int Runtime { get; init; } = 1;
    public required string Target { get; init; }
    public required string Tier { get; init; }
    public string? Entry { get; init; }
    public string? Icon { get; init; }
    public string? Rootfs { get; init; }
    public string? Runner { get; init; }
    public IReadOnlyList<string> Runtimes { get; init; } = [];
    public IReadOnlyList<string> Args { get; init; } = [];
    public string? Payload { get; init; }
    public IReadOnlyList<string> MountNames { get; init; } = [];
    public string? Platform { get; init; }
    public IReadOnlyList<string> Permissions { get; init; } = [];
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    public IReadOnlyList<ManifestAsset> Assets { get; init; } = [];

    static readonly string[] SupportedCapabilities = ["CAP_NET_ADMIN", "CAP_NET_BIND_SERVICE", "CAP_NET_RAW"];

    public bool HasRunner => Schema >= 3 && Kind == "app" && Runner is { Length: > 0 };

    public bool IsSplit => Schema is 4 or 5 && Assets.Count > 0;

    public IReadOnlyList<ManifestAsset> HostedAssets => Assets.Where(a => a.Download).ToList();
    public IReadOnlyList<ManifestAsset> RequiredHostedAssets => Assets.Where(a => a.IsRequiredHosted).ToList();
    public IReadOnlyList<ManifestAsset> OptionalHostedAssets => Assets.Where(a => a.IsOptionalHosted).ToList();
    public IReadOnlyList<ManifestAsset> LocalAssets => Assets.Where(a => !a.Download).ToList();

    /// <summary>
    /// Whether <paramref name="entryPath"/> is covered by a <c>download = false</c> local asset slot
    /// for a Schema 5 runner app without a <c>payload</c>.
    /// </summary>
    public bool EntryCoveredByLocalSlot(string entryPath)
    {
        if (Schema != 5 || !HasRunner || Payload is not null) return false;
        return IsEntryCoveredByLocalSlot(Assets, entryPath);
    }

    internal static bool IsEntryCoveredByLocalSlot(IReadOnlyList<ManifestAsset> assets, string entryPath)
    {
        foreach (var slot in assets)
        {
            if (slot.Download) continue;
            if (slot.IsFile)
            {
                if (string.Equals(slot.Mount, entryPath, StringComparison.Ordinal)) return true;
            }
            else if (slot.Mount.Length == 0
                || entryPath.StartsWith(slot.Mount + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether two normalized mounts are equal or one is an ancestor of the other (case-insensitive).</summary>
    public static bool MountsOverlap(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return true;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        return a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase)
            || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);
    }

    public string? NonEmptyEntry => string.IsNullOrWhiteSpace(Entry) ? null : Entry;

    public IReadOnlyList<string> RuntimeDependencies => CollectRuntimeDeps(Runner, Runtimes);

    [GeneratedRegex(@"^[a-z0-9_-]+(\.[a-z0-9_-]+)+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,31}$")]
    private static partial Regex AssetNamePattern();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+-]{0,63}$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[a-z0-9_]+(-[a-z0-9_.]+){2,3}$")]
    private static partial Regex TargetPattern();

    [GeneratedRegex(@"^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguagePattern();

    public static bool IsValidId(string id) => id.Length <= 200 && IdPattern().IsMatch(id);

    /// <summary>Whether <paramref name="name"/> is a valid <c>[[assets]].name</c>.</summary>
    public static bool IsValidAssetName(string? name) =>
        name is { Length: > 0 and <= 32 }
        && !name.Contains("..", StringComparison.Ordinal)
        && AssetNamePattern().IsMatch(name);

    /// <summary>Whether <paramref name="mount"/> is empty (app root) or a canonical relative POSIX path outside <c>.gizlet/</c>.</summary>
    public static bool IsValidAssetMount(string? mount)
    {
        if (mount is null) return false;
        if (mount.Length == 0) return true;
        if (mount.Length > 200) return false;
        if (!PackagePath.IsCanonicalRelative(mount)) return false;
        if (mount.Any(char.IsControl)) return false;
        return !IsGizletPath(mount);
    }

    /// <summary>Whether <paramref name="path"/> targets the reserved <c>.gizlet/</c> metadata tree.</summary>
    public static bool IsGizletPath(string path)
    {
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        var first = slash >= 0 ? path[..slash] : path;
        return first.Equals(".gizlet", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="path"/>'s basename is <c>manifest.json</c> (case-insensitive).</summary>
    public static bool HasManifestBasename(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Canonical filename for a shared asset pack: <c>&lt;id&gt;-assets-&lt;name&gt;.gzla</c>.</summary>
    public static string AssetFileName(string id, string name) => $"{id}-assets-{name}.gzla";

    /// <summary>Joins an asset <paramref name="mount"/> (empty or relative POSIX path) with an archive entry <paramref name="relative"/>.</summary>
    public static string JoinMount(string mount, string relative) => mount.Length == 0 ? relative : $"{mount}/{relative}";

    /// <summary>Whether <paramref name="value"/> is 64 hexadecimal characters.</summary>
    public static bool IsSha256Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>Whether <paramref name="value"/> is a valid <c>runner</c> or <c>runtimes</c> reference.</summary>
    public static bool IsValidDep(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0', StringComparison.Ordinal)) return false;
        if (IsValidId(value)) return true;
        if (value[0] == '/' || value.IndexOfAny(['\\', '?', '#']) >= 0) return false;
        return value.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));
    }

    public static bool IsSupportedCapability(string capability) => SupportedCapabilities.Contains(capability, StringComparer.Ordinal);

    /// <summary>Normalizes and deduplicates <paramref name="runner"/> (first) and <paramref name="runtimes"/>.</summary>
    public static IReadOnlyList<string> CollectRuntimeDeps(string? runner, IEnumerable<string>? runtimes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value)
        {
            if (value?.Trim() is { Length: > 0 } trimmed && seen.Add(trimmed)) result.Add(trimmed);
        }
        Add(runner);
        if (runtimes is not null)
        {
            foreach (var dep in runtimes) Add(dep);
        }
        return result;
    }

    /// <summary>The name in <paramref name="language"/> (such as <c>zh-CN</c>), else the default.</summary>
    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name;

    public string? DescriptionIn(string language) => Descriptions.TryGetValue(language, out var text) ? text : Description;

    public static PackageManifest Parse(ReadOnlySpan<byte> json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException e)
        {
            throw Bad($"not JSON: {e.Message}");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Bad("not a JSON object");
            // TryGetInt32 throws on anything but a number, so the kind is checked first.
            var schema = root.TryGetProperty("schema", out var s) ? (s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var n) ? n : throw Bad("schema is not a number")) : 1;
            string? kind = OptionalString(root, "kind");
            switch (schema)
            {
                case 1 when kind is null or "app":
                    kind = "app";
                    break;
                case 2 when kind is "app" or "service":
                    break;
                case 3 when kind is "app" or "service" or "runtime":
                    break;
                case 4 or 5 when kind is "app" or "service":
                    break;
                default:
                    throw Bad($"schema {schema} with kind {kind ?? "(none)"} is not supported");
            }
            var entry = OptionalString(root, "entry");
            var runner = OptionalString(root, "runner");
            var rootfs = OptionalString(root, "rootfs");
            var payload = OptionalString(root, "payload");
            var platform = OptionalString(root, "platform");
            var permissions = StringList(root, "permissions");
            var capabilities = StringList(root, "capabilities");
            var runtimes = StringList(root, "runtimes");
            var args = StringList(root, "args");
            var mountNames = StringList(root, "mount_names");
            var assets = ParseAssets(root, schema);
            var manifest = new PackageManifest
            {
                Schema = schema,
                Kind = kind,
                Id = RequiredString(root, "id"),
                Name = RequiredString(root, "name"),
                Names = Languages(root, "names"),
                Version = RequiredString(root, "version"),
                Description = OptionalString(root, "description"),
                Descriptions = Languages(root, "descriptions"),
                Color = OptionalString(root, "color"),
                Runtime = root.TryGetProperty("runtime", out var r) && r.ValueKind != JsonValueKind.Null ? (r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var rt) ? rt : throw Bad("runtime is not a number")) : 1,
                Target = RequiredString(root, "target"),
                Tier = RequiredString(root, "tier"),
                Entry = string.IsNullOrEmpty(entry) ? null : entry,
                Icon = OptionalString(root, "icon"),
                Rootfs = rootfs,
                Runner = runner,
                Runtimes = runtimes,
                Args = args,
                Payload = payload,
                MountNames = mountNames,
                Platform = platform,
                Permissions = permissions,
                Capabilities = capabilities,
                Assets = assets,
            };
            if (!IsValidId(manifest.Id)) throw Bad($"id {manifest.Id} is not reverse-DNS");
            if (manifest.Name.Length is 0 or > 80) throw Bad("name must have 1 to 80 characters");
            if (!VersionPattern().IsMatch(manifest.Version)) throw Bad($"version {manifest.Version} is invalid");
            if (!TargetPattern().IsMatch(manifest.Target)) throw Bad($"target {manifest.Target} is invalid");
            if (manifest.Tier is not ("lite" or "full")) throw Bad($"tier {manifest.Tier} is invalid");
            if (manifest.Color is not null && !ColorPattern().IsMatch(manifest.Color)) throw Bad($"color {manifest.Color} is invalid");
            if (manifest.Runner is not null && !IsValidDep(manifest.Runner)) throw Bad($"runner {manifest.Runner} is not a valid runtime reference");
            foreach (var dep in manifest.Runtimes)
            {
                if (!IsValidDep(dep)) throw Bad($"runtime dependency {dep} is not a valid runtime reference");
            }
            var hasRunner = manifest.HasRunner;
            if (manifest.Kind == "runtime")
            {
                if (string.IsNullOrWhiteSpace(manifest.Rootfs)) throw Bad($"{manifest.Id} is a runtime and must declare rootfs");
                if (entry is { Length: > 0 } && string.IsNullOrWhiteSpace(entry)) throw Bad("entry is missing");
            }
            else if (hasRunner)
            {
                if (entry is { Length: > 0 } && string.IsNullOrWhiteSpace(entry)) throw Bad("entry is missing");
            }
            else if (string.IsNullOrWhiteSpace(entry))
            {
                throw Bad("entry is missing");
            }
            if (manifest.Entry is not null && !PackagePath.IsValid(manifest.Entry)) throw Bad($"entry {manifest.Entry} is not a canonical relative path");
            if (manifest.Icon is not null && !PackagePath.IsValid(manifest.Icon)) throw Bad($"icon {manifest.Icon} is not a canonical relative path");
            if (manifest.Rootfs is not null)
            {
                if (manifest.Kind == "service") throw Bad($"{manifest.Id} is a service, which cannot have rootfs");
                if (!PackagePath.IsCanonicalRelative(manifest.Rootfs)) throw Bad($"rootfs {manifest.Rootfs} is not a canonical relative path");
            }
            if (manifest.Payload is not null)
            {
                if (manifest.Kind != "app") throw Bad($"{manifest.Id} cannot declare payload");
                if (!PackagePath.IsCanonicalRelative(manifest.Payload) || manifest.Payload.Contains('/', StringComparison.Ordinal))
                    throw Bad($"payload {manifest.Payload} must be a single filename");
            }
            foreach (var mountName in manifest.MountNames)
            {
                if (!PackagePath.IsCanonicalRelative(mountName) || mountName.Contains('/', StringComparison.Ordinal))
                    throw Bad($"mount_names entry {mountName} must be a single filename");
            }
            if (manifest.Capabilities.Count > 0)
            {
                if (manifest.Kind != "service") throw Bad($"{manifest.Id} is not a service; only services may declare capabilities");
                var seenCaps = new HashSet<string>(StringComparer.Ordinal);
                foreach (var cap in manifest.Capabilities)
                {
                    if (!IsSupportedCapability(cap)) throw Bad($"unsupported capability `{cap}`");
                    if (!seenCaps.Add(cap)) throw Bad($"duplicate capability `{cap}`");
                }
            }
            if (manifest.Runtime < 1) throw Bad("runtime must be at least 1");
            var genericAssets = manifest.Assets.Where(a => a.Generic).ToList();
            if (genericAssets.Count > 1) throw Bad("at most one asset slot may set generic=true");
            if (genericAssets.Count == 1)
            {
                var g = genericAssets[0];
                if (manifest.Kind != "app")
                    throw Bad($"asset `{g.Name}` generic=true is only allowed for apps");
                if (string.IsNullOrWhiteSpace(manifest.Platform) || string.Equals(manifest.Platform.Trim(), "native", StringComparison.OrdinalIgnoreCase))
                    throw Bad($"asset `{g.Name}` generic=true requires a non-native platform");
                if (!g.IsFile || g.Download || !g.Required || g.Detect.Count == 0)
                    throw Bad($"asset `{g.Name}` generic=true requires kind=\"file\", download=false, required=true, and detect rules");
                if (!manifest.HasRunner)
                    throw Bad($"asset `{g.Name}` generic=true requires runner");
                if (!string.Equals(manifest.Entry, g.Mount, StringComparison.Ordinal))
                    throw Bad($"asset `{g.Name}` entry must match generic mount `{g.Mount}`");
                if (manifest.Rootfs is not null || manifest.Payload is not null)
                    throw Bad($"asset `{g.Name}` generic=true must not declare rootfs or payload");
            }
            return manifest;
        }
    }

    internal static List<ManifestAsset> ParseAssets(JsonElement root, int schema)
    {
        var result = new List<ManifestAsset>();
        if (root.TryGetProperty("assets", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.Array) throw Bad("assets is not an array");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw Bad("each asset entry must be an object");
                var name = RequiredString(item, "name");
                if (!IsValidAssetName(name)) throw Bad($"asset name `{name}` is invalid");
                if (!seen.Add(name)) throw Bad($"duplicate asset `{name}`");
                var mount = OptionalString(item, "mount") ?? "";
                if (!IsValidAssetMount(mount)) throw Bad($"asset `{name}` mount `{mount}` is invalid");

                var kind = AssetKind.Dir;
                var download = true;
                var required = true;
                var generic = false;
                string? title = null;
                IReadOnlyDictionary<string, string> titles = new Dictionary<string, string>(StringComparer.Ordinal);
                List<AssetDetectRule> detect = [];

                if (schema >= 5)
                {
                    kind = OptionalString(item, "kind") ?? AssetKind.Dir;
                    if (!AssetKind.IsValid(kind)) throw Bad($"asset `{name}` kind `{kind}` is invalid");
                    download = OptionalBool(item, "download", defaultValue: true);
                    if (kind == AssetKind.File)
                    {
                        if (download)
                            throw Bad($"asset `{name}` with kind=\"file\" requires download=false");
                        if (mount.Length == 0)
                            throw Bad($"asset `{name}` with kind=\"file\" requires a non-empty mount");
                    }
                    required = OptionalBool(item, "required", defaultValue: true);
                    generic = OptionalBool(item, "generic", defaultValue: false);
                    title = OptionalString(item, "title");
                    if (title is { Length: > 80 }) throw Bad($"asset `{name}` title exceeds 80 characters");
                    var parsedTitles = Languages(item, "titles");
                    foreach (var (lang, text) in parsedTitles)
                    {
                        if (text.Length > 80) throw Bad($"asset `{name}` titles.{lang} exceeds 80 characters");
                    }
                    titles = parsedTitles;
                    if (item.TryGetProperty("detect", out var detectEl) && detectEl.ValueKind != JsonValueKind.Null)
                    {
                        if (detectEl.ValueKind != JsonValueKind.Array) throw Bad($"asset `{name}` detect must be an array");
                        foreach (var ruleEl in detectEl.EnumerateArray())
                        {
                            detect.Add(AssetDetectRule.Parse(ruleEl, kind, generic));
                        }
                        if (detect.Count > AssetDetectRule.MaxRulesPerAsset)
                            throw Bad($"asset `{name}` allows at most {AssetDetectRule.MaxRulesPerAsset} detect rules");
                    }
                }

                long size = 0;
                var sha = "";
                if (download)
                {
                    if (!item.TryGetProperty("size", out var sizeEl) || sizeEl.ValueKind != JsonValueKind.Number
                        || !sizeEl.TryGetInt64(out size) || size is < 1 or > MaxAssetPackBytes)
                    {
                        throw Bad($"asset `{name}` has an invalid size");
                    }
                    sha = RequiredString(item, "sha256");
                    if (!IsSha256Hex(sha)) throw Bad($"asset `{name}` has an invalid sha256");
                    sha = sha.ToLowerInvariant();
                }
                else
                {
                    if (item.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind != JsonValueKind.Null)
                        throw Bad($"asset `{name}` with download=false must not declare size");
                    if (item.TryGetProperty("sha256", out var shaEl) && shaEl.ValueKind != JsonValueKind.Null)
                        throw Bad($"asset `{name}` with download=false must not declare sha256");
                }

                result.Add(new ManifestAsset(name, mount, size, sha)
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
        }
        if (schema < 4 && result.Count > 0) throw Bad("manifest assets require schema 4 or 5");
        if (schema is 4 or 5)
        {
            if (result.Count == 0) throw Bad($"manifest schema {schema} requires non-empty assets");
            if (result.Count > MaxAssets) throw Bad($"manifest schema {schema} allows at most {MaxAssets} assets");
        }
        if (schema == 5)
        {
            // Enforce pairwise non-overlapping mounts across all locally mountable slots.
            var mountables = result.Where(a => a.IsLocalMountable).ToList();
            for (var i = 0; i < mountables.Count; i++)
            {
                for (var j = i + 1; j < mountables.Count; j++)
                {
                    if (MountsOverlap(mountables[i].Mount, mountables[j].Mount))
                    {
                        throw Bad($"locally mountable assets `{mountables[i].Name}` and `{mountables[j].Name}` have overlapping mounts");
                    }
                }
            }
        }
        return result;
    }

    static bool OptionalBool(JsonElement root, string name, bool defaultValue)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return defaultValue;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Bad($"{name} is not a boolean"),
        };
    }

    static GizletException Bad(string detail) => new(GizletError.PackageBadManifest, detail);

    static string RequiredString(JsonElement root, string name) =>
        OptionalString(root, name) ?? throw Bad($"{name} is missing");

    static string? OptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Bad($"{name} is not a string");
    }

    static List<string> StringList(JsonElement root, string name)
    {
        var result = new List<string>();
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return result;
        if (value.ValueKind != JsonValueKind.Array) throw Bad($"{name} is not an array");
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw Bad($"{name} entry is not a string");
            result.Add(item.GetString()!);
        }
        return result;
    }

    static Dictionary<string, string> Languages(JsonElement root, string name)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return result;
        if (value.ValueKind != JsonValueKind.Object) throw Bad($"{name} is not an object");
        foreach (var item in value.EnumerateObject())
        {
            if (!LanguagePattern().IsMatch(item.Name) || item.Value.ValueKind != JsonValueKind.String) throw Bad($"{name}.{item.Name} is invalid");
            result[item.Name] = item.Value.GetString()!;
        }
        return result;
    }
}
