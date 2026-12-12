using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Packages;

/// <summary>A package's <c>manifest.json</c>, as gizlet/gizlet's docs/gizlet-toml.md specifies it.</summary>
public sealed partial record PackageManifest
{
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
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    static readonly string[] SupportedCapabilities = ["CAP_NET_ADMIN", "CAP_NET_BIND_SERVICE", "CAP_NET_RAW"];

    public bool HasRunner => Schema == 3 && Kind == "app" && Runner is { Length: > 0 };

    public string? NonEmptyEntry => string.IsNullOrWhiteSpace(Entry) ? null : Entry;

    public IReadOnlyList<string> RuntimeDependencies => CollectRuntimeDeps(Runner, Runtimes);

    [GeneratedRegex(@"^[a-z0-9_-]+(\.[a-z0-9_-]+)+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+-]{0,63}$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[a-z0-9_]+(-[a-z0-9_.]+){2,3}$")]
    private static partial Regex TargetPattern();

    [GeneratedRegex(@"^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguagePattern();

    public static bool IsValidId(string id) => id.Length <= 200 && IdPattern().IsMatch(id);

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
            document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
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
                default:
                    throw Bad($"schema {schema} with kind {kind ?? "(none)"} is not supported");
            }
            var entry = OptionalString(root, "entry");
            var runner = OptionalString(root, "runner");
            var rootfs = OptionalString(root, "rootfs");
            var payload = OptionalString(root, "payload");
            var platform = OptionalString(root, "platform");
            var capabilities = StringList(root, "capabilities");
            var runtimes = StringList(root, "runtimes");
            var args = StringList(root, "args");
            var mountNames = StringList(root, "mount_names");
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
                Capabilities = capabilities,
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
            return manifest;
        }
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
