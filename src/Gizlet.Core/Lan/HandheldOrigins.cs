using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Lan;

/// <summary>Where a Store install on a handheld came from, as its <c>device/store/origins.json</c> keeps it.</summary>
/// <param name="Tag">The release's tag, such as <c>v1.2.0</c>.</param>
/// <param name="Sha256">The installed package's SHA-256.</param>
public sealed record HandheldOrigin(string Repo, long? RepositoryId, string Version, string Tag, string Sha256, ReleaseChannel Channel, string? Category = null, IReadOnlyList<ManifestAsset>? Assets = null);

/// <summary>
/// A handheld's <c>device/store/origins.json</c>: for each Store install, its repository, release and the
/// update channel the handheld follows for it. It only says where the installed copy came from, so
/// updates and the channel know which Store entry to ask; every install overwrites it. The handheld's
/// installer writes it when it installs from the Store itself, and records a package sent over Wi-Fi with
/// its origin (<c>POST /api/install</c>'s <c>origin</c>). A handheld from before that installs such a
/// package as a file, so the Launcher records its origin here afterwards. Every record of the handheld's
/// needs its repository, version, tag and SHA-256, or the handheld reads none of them: records are
/// written whole, and every other record and every field this version does not know is kept as it is.
/// </summary>
public static class HandheldOrigins
{
    /// <summary>The file, under the handheld's <c>device</c> place.</summary>
    public const string File = "store/origins.json";

    /// <summary>The file with <paramref name="id"/>'s record set to <paramref name="origin"/>.</summary>
    public static byte[] With(ReadOnlySpan<byte> existing, string id, HandheldOrigin origin)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(origin);
        // A file the handheld cannot read counts as no records there, as the handheld reads it.
        var root = Parse(existing) ?? new JsonObject();
        var record = root[id] as JsonObject ?? new JsonObject();
        foreach (var (name, value) in Record(origin)) record[name] = value?.DeepClone();
        root[id] = record;
        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary><paramref name="origin"/> as the handheld records it, and as <c>POST /api/install</c> takes it.</summary>
    public static JsonObject Record(HandheldOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var record = new JsonObject
        {
            ["repo"] = origin.Repo,
            ["category"] = origin.Category,
            ["repository_id"] = origin.RepositoryId,
            ["version"] = origin.Version,
            ["tag"] = origin.Tag,
            ["sha256"] = origin.Sha256,
            ["channel"] = origin.Channel == ReleaseChannel.Dev ? "dev" : "stable",
        };
        if (origin.Assets is { Count: > 0 } assets)
        {
            record["assets"] = new JsonArray(assets.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name,
                ["mount"] = a.Mount,
                ["size"] = a.Size,
                ["sha256"] = a.Sha256.ToLowerInvariant(),
            }).ToArray());
        }
        return record;
    }

    /// <summary>Whether the file holds <paramref name="id"/>'s record as <paramref name="origin"/> says it.</summary>
    public static bool Has(ReadOnlySpan<byte> file, string id, HandheldOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (Parse(file)?[id] is not JsonObject record) return false;
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        long? github = record["repository_id"] is JsonValue stored && stored.TryGetValue<long>(out var number) ? number : null;
        return Text(record["repo"]) == origin.Repo && Text(record["version"]) == origin.Version && Text(record["tag"]) == origin.Tag
            && Text(record["sha256"]) == origin.Sha256 && Text(record["channel"]) == (origin.Channel == ReleaseChannel.Dev ? "dev" : "stable")
            && github == origin.RepositoryId;
    }

    /// <summary>Whether the handheld follows the dev channel for <paramref name="id"/>: such an app is marked Dev.</summary>
    public static bool FollowsDev(IReadOnlyDictionary<string, ReleaseChannel> channels, string id)
    {
        ArgumentNullException.ThrowIfNull(channels);
        return channels.TryGetValue(id, out var channel) && channel == ReleaseChannel.Dev;
    }

    /// <summary>The channel the handheld follows for each Store install: <c>"channel": "dev"</c>, else stable.</summary>
    public static Dictionary<string, ReleaseChannel> Channels(ReadOnlySpan<byte> file)
    {
        var channels = new Dictionary<string, ReleaseChannel>(StringComparer.Ordinal);
        if (Parse(file) is not { } root) return channels;
        foreach (var (id, value) in root)
        {
            if (value is not JsonObject record) continue;
            var dev = record["channel"] is JsonValue channel && channel.TryGetValue<string>(out var name) && name == "dev";
            channels[id] = dev ? ReleaseChannel.Dev : ReleaseChannel.Stable;
        }
        return channels;
    }

    static JsonObject? Parse(ReadOnlySpan<byte> file)
    {
        if (file.IsEmpty) return null;
        try
        {
            return JsonNode.Parse(file) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
