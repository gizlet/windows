using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Packages;

/// <summary>Supported <c>[[assets]].kind</c> values in Schema 5 manifests.</summary>
public static class AssetKind
{
    public const string Dir = "dir";
    public const string File = "file";

    public static bool IsValid(string? kind) => kind is Dir or File;
}

/// <summary>
/// Deserializes a JSON string or array of strings into an <see cref="IReadOnlyList{T}"/> of strings
/// (used by <c>checks[].equals</c>, which may be a single string or a string array).
/// </summary>
public sealed class StringOrStringListConverter : JsonConverter<IReadOnlyList<string>?>
{
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return [reader.GetString()!];
            case JsonTokenType.StartArray:
            {
                var list = new List<string>();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray) return list;
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException("equals entries must be strings");
                    list.Add(reader.GetString()!);
                }
                throw new JsonException("unterminated equals array");
            }
            default:
                throw new JsonException($"equals must be a string or array, got {reader.TokenType}");
        }
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string>? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        if (value.Count == 1)
        {
            writer.WriteStringValue(value[0]);
            return;
        }
        writer.WriteStartArray();
        foreach (var item in value) writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

/// <summary>
/// One constant-cost read-only check inside <c>[[assets.detect]].checks</c>: size bounds, fixed-offset
/// exact byte match, literal substring in the first &lt;= 64 KiB, ZIP central directory entry presence,
/// or 64 KiB prefix SHA-256 whitelist.
/// </summary>
public sealed record AssetCheck
{
    public const int MaxChecksPerRule = 4;
    public const long MaxOffsetBytes = 1L << 20;
    public const int MaxEqualsBytes = 64;
    public const int MaxEqualsValues = 16;
    public const int DefaultHeadBytes = 4096;
    public const int MaxHeadBytes = 65_536;
    public const int MaxZipEntries = 8;
    public const int MaxHeadSha256 = 16;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? File { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MinBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaxBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Offset { get; init; }

    [JsonPropertyName("equals")]
    [JsonConverter(typeof(StringOrStringListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? EqualsValues { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Contains { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HeadBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ZipEntries { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? HeadSha256 { get; init; }

    [JsonIgnore]
    public int EffectiveHeadBytes => Math.Clamp(HeadBytes ?? DefaultHeadBytes, 1, MaxHeadBytes);

    public JsonObject ToJsonObject()
    {
        var obj = new JsonObject();
        if (File is not null) obj["file"] = File;
        if (MinBytes is { } min) obj["min_bytes"] = min;
        if (MaxBytes is { } max) obj["max_bytes"] = max;
        if (Offset is { } off) obj["offset"] = off;
        if (EqualsValues is { Count: > 0 } eq)
        {
            obj["equals"] = eq.Count == 1
                ? (JsonNode)eq[0]
                : new JsonArray(eq.Select(v => (JsonNode)v).ToArray());
        }
        if (Contains is not null) obj["contains"] = Contains;
        if (HeadBytes is { } hb) obj["head_bytes"] = hb;
        if (ZipEntries is { Count: > 0 } ze) obj["zip_entries"] = new JsonArray(ze.Select(v => (JsonNode)v).ToArray());
        if (HeadSha256 is { Count: > 0 } hs) obj["head_sha256"] = new JsonArray(hs.Select(v => (JsonNode)v.ToLowerInvariant()).ToArray());
        return obj;
    }

    public static AssetCheck Parse(JsonElement element, bool isFileKind, IReadOnlyList<string> ruleFiles)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Bad("detect check must be an object");

        string? file = null;
        if (element.TryGetProperty("file", out var fileEl) && fileEl.ValueKind != JsonValueKind.Null)
        {
            if (fileEl.ValueKind != JsonValueKind.String) throw Bad("check.file must be a string");
            file = fileEl.GetString();
        }

        long? minBytes = OptionalNonNegLong(element, "min_bytes");
        long? maxBytes = OptionalNonNegLong(element, "max_bytes");
        long? offset = OptionalNonNegLong(element, "offset");

        List<string>? equalsValues = null;
        if (element.TryGetProperty("equals", out var eqEl) && eqEl.ValueKind != JsonValueKind.Null)
        {
            if (eqEl.ValueKind == JsonValueKind.String)
            {
                equalsValues = [eqEl.GetString()!];
            }
            else if (eqEl.ValueKind == JsonValueKind.Array)
            {
                equalsValues = [];
                foreach (var item in eqEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) throw Bad("check.equals items must be strings");
                    equalsValues.Add(item.GetString()!);
                }
            }
            else
            {
                throw Bad("check.equals must be a string or array");
            }
        }

        string? contains = null;
        if (element.TryGetProperty("contains", out var containsEl) && containsEl.ValueKind != JsonValueKind.Null)
        {
            if (containsEl.ValueKind != JsonValueKind.String) throw Bad("check.contains must be a string");
            contains = containsEl.GetString();
        }

        int? headBytes = null;
        if (element.TryGetProperty("head_bytes", out var hbEl) && hbEl.ValueKind != JsonValueKind.Null)
        {
            if (hbEl.ValueKind != JsonValueKind.Number || !hbEl.TryGetInt32(out var hb))
                throw Bad("check.head_bytes must be an integer");
            headBytes = hb;
        }

        List<string>? zipEntries = OptionalStringArray(element, "zip_entries");
        List<string>? headSha256 = OptionalStringArray(element, "head_sha256")
            ?.Select(h => h.ToLowerInvariant())
            .ToList();

        var check = new AssetCheck
        {
            File = file,
            MinBytes = minBytes,
            MaxBytes = maxBytes,
            Offset = offset,
            EqualsValues = equalsValues,
            Contains = contains,
            HeadBytes = headBytes,
            ZipEntries = zipEntries,
            HeadSha256 = headSha256,
        };
        check.Validate(isFileKind, ruleFiles);
        return check;
    }

    public void Validate(bool isFileKind, IReadOnlyList<string> ruleFiles)
    {
        if (isFileKind)
        {
            if (!string.IsNullOrEmpty(File))
                throw Bad("check.file must be omitted for kind=\"file\"");
        }
        else
        {
            if (string.IsNullOrEmpty(File) || !Card.HandheldPackage.IsCanonical(File))
                throw Bad("check.file is required and must be a canonical relative path for kind=\"dir\"");
            if (!ruleFiles.Any(f => string.Equals(f, File, StringComparison.OrdinalIgnoreCase)))
                throw Bad($"check.file `{File}` must be listed in detect.files");
        }

        if (MinBytes is < 0) throw Bad("check.min_bytes must be non-negative");
        if (MaxBytes is < 0) throw Bad("check.max_bytes must be non-negative");
        if (MinBytes is { } min && MaxBytes is { } max && min > max)
            throw Bad("check.min_bytes cannot exceed check.max_bytes");

        var hasOffsetEquals = Offset.HasValue || EqualsValues is { Count: > 0 };
        if (hasOffsetEquals)
        {
            if (!Offset.HasValue || Offset.Value is < 0 or > MaxOffsetBytes)
                throw Bad($"check.offset must be between 0 and {MaxOffsetBytes}");
            if (EqualsValues is null || EqualsValues.Count is 0 or > MaxEqualsValues)
                throw Bad($"check.equals must have 1..{MaxEqualsValues} items");
            foreach (var v in EqualsValues)
            {
                var byteLen = Encoding.UTF8.GetByteCount(v);
                if (byteLen is 0 or > MaxEqualsBytes)
                    throw Bad($"check.equals value must be 1..{MaxEqualsBytes} UTF-8 bytes");
            }
        }

        if (HeadBytes.HasValue && (HeadBytes.Value is < 1 or > MaxHeadBytes))
            throw Bad($"check.head_bytes must be between 1 and {MaxHeadBytes}");

        if (Contains is not null)
        {
            var len = Encoding.UTF8.GetByteCount(Contains);
            if (len is 0 or > MaxHeadBytes)
                throw Bad($"check.contains must be 1..{MaxHeadBytes} UTF-8 bytes");
        }

        if (ZipEntries is not null)
        {
            if (ZipEntries.Count is 0 or > MaxZipEntries)
                throw Bad($"check.zip_entries must have 1..{MaxZipEntries} items");
            foreach (var ze in ZipEntries)
            {
                if (!Card.HandheldPackage.IsCanonical(ze) || ze.Any(char.IsControl))
                    throw Bad($"check.zip_entries path `{ze}` is invalid");
            }
        }

        if (HeadSha256 is not null)
        {
            if (HeadSha256.Count is 0 or > MaxHeadSha256)
                throw Bad($"check.head_sha256 must have 1..{MaxHeadSha256} hashes");
            foreach (var h in HeadSha256)
            {
                if (!PackageManifest.IsSha256Hex(h))
                    throw Bad($"check.head_sha256 `{h}` is invalid");
            }
        }

        var hasAnyPrimitive = MinBytes.HasValue || MaxBytes.HasValue || hasOffsetEquals
            || Contains is not null || ZipEntries is { Count: > 0 } || HeadSha256 is { Count: > 0 };
        if (!hasAnyPrimitive)
            throw Bad("detect check must declare at least one condition");
    }

    static long? OptionalNonNegLong(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out var val) || val < 0)
            throw Bad($"check.{name} must be a non-negative integer");
        return val;
    }

    static List<string>? OptionalStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Array) throw Bad($"check.{name} must be an array");
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw Bad($"check.{name} items must be strings");
            list.Add(item.GetString()!);
        }
        return list;
    }

    static GizletException Bad(string detail) => new(GizletError.PackageBadManifest, detail);
}

/// <summary>
/// One declarative detection rule inside <c>[[assets.detect]]</c> (at most 4 per slot).
/// </summary>
public sealed record AssetDetectRule
{
    public const int MaxRulesPerAsset = 4;
    public const int MaxDirs = 8;
    public const int MaxFiles = 16;
    public const int MaxExclude = 8;
    public const int MaxExtensions = 8;
    public const int MaxSha256 = 16;
    public const long MaxSha256TargetBytes = 64L << 20;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SteamAppId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Dirs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Files { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Exclude { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Root { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Extensions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Sha256 { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AssetCheck>? Checks { get; init; }

    public JsonObject ToJsonObject()
    {
        var obj = new JsonObject();
        if (SteamAppId is { } appId) obj["steam_app_id"] = appId;
        if (Dirs is { Count: > 0 } dirs) obj["dirs"] = new JsonArray(dirs.Select(v => (JsonNode)v).ToArray());
        if (Files is { Count: > 0 } files) obj["files"] = new JsonArray(files.Select(v => (JsonNode)v).ToArray());
        if (Exclude is { Count: > 0 } ex) obj["exclude"] = new JsonArray(ex.Select(v => (JsonNode)v).ToArray());
        if (!string.IsNullOrEmpty(Root)) obj["root"] = Root;
        if (Extensions is { Count: > 0 } exts) obj["extensions"] = new JsonArray(exts.Select(v => (JsonNode)v).ToArray());
        if (Sha256 is { Count: > 0 } shas) obj["sha256"] = new JsonArray(shas.Select(v => (JsonNode)v.ToLowerInvariant()).ToArray());
        if (Checks is { Count: > 0 } checks) obj["checks"] = new JsonArray(checks.Select(c => (JsonNode)c.ToJsonObject()).ToArray());
        return obj;
    }

    public static AssetDetectRule Parse(JsonElement element, string kind, bool generic = false)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Bad("detect rule must be an object");

        var isFile = string.Equals(kind, AssetKind.File, StringComparison.Ordinal);
        long? steamAppId = null;
        if (element.TryGetProperty("steam_app_id", out var steamEl) && steamEl.ValueKind != JsonValueKind.Null)
        {
            if (steamEl.ValueKind != JsonValueKind.Number || !steamEl.TryGetInt64(out var id) || id <= 0)
                throw Bad("detect.steam_app_id must be a positive integer");
            steamAppId = id;
        }

        var dirs = OptionalStringArray(element, "dirs");
        var files = OptionalStringArray(element, "files");
        var exclude = OptionalStringArray(element, "exclude");

        string? root = null;
        if (element.TryGetProperty("root", out var rootEl) && rootEl.ValueKind != JsonValueKind.Null)
        {
            if (rootEl.ValueKind != JsonValueKind.String) throw Bad("detect.root must be a string");
            root = rootEl.GetString();
        }

        var extensions = OptionalStringArray(element, "extensions");
        var sha256 = OptionalStringArray(element, "sha256")?.Select(h => h.ToLowerInvariant()).ToList();

        List<AssetCheck>? checks = null;
        if (element.TryGetProperty("checks", out var checksEl) && checksEl.ValueKind != JsonValueKind.Null)
        {
            if (checksEl.ValueKind != JsonValueKind.Array) throw Bad("detect.checks must be an array");
            checks = [];
            var filesList = files ?? (IReadOnlyList<string>)[];
            foreach (var item in checksEl.EnumerateArray())
            {
                checks.Add(AssetCheck.Parse(item, isFile, filesList));
            }
        }

        var rule = new AssetDetectRule
        {
            SteamAppId = steamAppId,
            Dirs = dirs,
            Files = files,
            Exclude = exclude,
            Root = root,
            Extensions = extensions,
            Sha256 = sha256,
            Checks = checks,
        };
        rule.Validate(kind, generic);
        return rule;
    }

    public void Validate(string kind, bool generic = false)
    {
        var isFile = string.Equals(kind, AssetKind.File, StringComparison.Ordinal);
        if (Checks is { Count: > AssetCheck.MaxChecksPerRule })
            throw Bad($"detect.checks allows at most {AssetCheck.MaxChecksPerRule} entries");

        if (isFile)
        {
            if (SteamAppId.HasValue || Files is { Count: > 0 } || !string.IsNullOrEmpty(Root))
            {
                throw Bad("dir-only detect fields are forbidden when kind=\"file\"");
            }
            if (generic)
            {
                if (Sha256 is { Count: > 0 })
                    throw Bad("detect.sha256 is forbidden when generic=true");
                if (Dirs is not null)
                {
                    if (Dirs.Count > MaxDirs) throw Bad($"detect.dirs allows at most {MaxDirs} entries");
                    foreach (var d in Dirs)
                    {
                        if (string.IsNullOrEmpty(d) || d.Length > 128 || d is "." or ".."
                            || d.IndexOfAny(['/', '\\', '\0', ':']) >= 0 || d.Any(char.IsControl))
                        {
                            throw Bad($"detect.dirs `{d}` must be a single directory name");
                        }
                    }
                }
                if (Exclude is not null)
                {
                    if (Exclude.Count > MaxExclude) throw Bad($"detect.exclude allows at most {MaxExclude} entries");
                    foreach (var ex in Exclude)
                    {
                        if (!Card.HandheldPackage.IsCanonical(ex) || ex.Any(char.IsControl))
                            throw Bad($"detect.exclude `{ex}` is not a canonical relative path");
                    }
                }
            }
            else
            {
                if (Dirs is { Count: > 0 } || Exclude is { Count: > 0 })
                {
                    throw Bad("dir-only detect fields are forbidden when kind=\"file\"");
                }
                if (Sha256 is not null)
                {
                    if (Sha256.Count > MaxSha256)
                        throw Bad($"detect.sha256 allows at most {MaxSha256} hashes");
                    foreach (var h in Sha256)
                    {
                        if (!PackageManifest.IsSha256Hex(h))
                            throw Bad($"detect.sha256 `{h}` is invalid");
                    }
                }
            }
            if (Extensions is null || Extensions.Count is 0 or > MaxExtensions)
                throw Bad($"detect.extensions must have 1..{MaxExtensions} entries for kind=\"file\"");
            foreach (var ext in Extensions)
            {
                if (!IsValidExtension(ext))
                    throw Bad($"detect.extensions `{ext}` must be a lowercase dot-prefixed extension");
            }
            if (Checks is not null)
            {
                foreach (var check in Checks) check.Validate(isFileKind: true, []);
            }
        }
        else
        {
            if (Extensions is { Count: > 0 } || Sha256 is { Count: > 0 })
                throw Bad("file-only detect fields are forbidden when kind=\"dir\"");
            if (SteamAppId is <= 0)
                throw Bad("detect.steam_app_id must be a positive integer");
            if (Dirs is not null)
            {
                if (Dirs.Count > MaxDirs) throw Bad($"detect.dirs allows at most {MaxDirs} entries");
                foreach (var d in Dirs)
                {
                    if (string.IsNullOrEmpty(d) || d.Length > 128 || d is "." or ".."
                        || d.IndexOfAny(['/', '\\', '\0', ':']) >= 0 || d.Any(char.IsControl))
                    {
                        throw Bad($"detect.dirs `{d}` must be a single directory name");
                    }
                }
            }
            if (Files is null || Files.Count is 0 or > MaxFiles)
                throw Bad($"detect.files must have 1..{MaxFiles} entries for kind=\"dir\"");
            foreach (var f in Files)
            {
                if (!Card.HandheldPackage.IsCanonical(f) || f.Any(char.IsControl))
                    throw Bad($"detect.files `{f}` is not a canonical relative path");
            }
            if (Exclude is not null)
            {
                if (Exclude.Count > MaxExclude) throw Bad($"detect.exclude allows at most {MaxExclude} entries");
                foreach (var ex in Exclude)
                {
                    if (!Card.HandheldPackage.IsCanonical(ex) || ex.Any(char.IsControl))
                        throw Bad($"detect.exclude `{ex}` is not a canonical relative path");
                }
            }
            if (!string.IsNullOrEmpty(Root) && (!Card.HandheldPackage.IsCanonical(Root) || Root.Any(char.IsControl)))
                throw Bad($"detect.root `{Root}` is not a canonical relative path");
            if (Checks is not null)
            {
                foreach (var check in Checks) check.Validate(isFileKind: false, Files);
            }
        }
    }

    public static bool IsValidExtension(string? ext)
    {
        if (ext is not { Length: >= 2 and <= 16 } || ext[0] != '.') return false;
        for (var i = 1; i < ext.Length; i++)
        {
            var c = ext[i];
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))) return false;
        }
        return true;
    }

    static List<string>? OptionalStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Array) throw Bad($"detect.{name} must be an array");
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw Bad($"detect.{name} items must be strings");
            list.Add(item.GetString()!);
        }
        return list;
    }

    static GizletException Bad(string detail) => new(GizletError.PackageBadManifest, detail);
}
