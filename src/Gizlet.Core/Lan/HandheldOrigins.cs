using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Store;

namespace Gizlet.Core.Lan;

/// <summary>Where a Store install on a handheld came from, as its <c>device/store/origins.json</c> keeps it.</summary>
/// <param name="Tag">The release's tag, such as <c>v1.2.0</c>.</param>
/// <param name="Sha256">The installed package's SHA-256.</param>
public sealed record HandheldOrigin(string Repo, long? RepositoryId, string Version, string Tag, string Sha256, ReleaseChannel Channel, string? Category = null);

/// <summary>
/// A handheld's <c>device/store/origins.json</c>: for each Store install, its repository, release and the
/// update channel the handheld follows for it. The handheld's installer writes it when it installs from
/// the Store itself; a package installed over Wi-Fi goes in as a file, so the Launcher records its origin
/// here afterwards, as it does on a card. Every record of the handheld's needs its repository, version,
/// tag and SHA-256, or the handheld reads none of them: records are written whole, and every other record
/// and every field this version does not know is kept as it is.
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
        record["repo"] = origin.Repo;
        record["category"] = origin.Category;
        record["repository_id"] = origin.RepositoryId;
        record["version"] = origin.Version;
        record["tag"] = origin.Tag;
        record["sha256"] = origin.Sha256;
        record["channel"] = origin.Channel == ReleaseChannel.Dev ? "dev" : "stable";
        root[id] = record;
        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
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

    /// <summary>
    /// Whether <paramref name="id"/> is installed from another Store repository than <paramref name="origin"/>'s:
    /// another repository name, or another GitHub id where both are known. An app with no record (from a file)
    /// or the same repository is not.
    /// </summary>
    public static bool Conflicts(ReadOnlySpan<byte> file, string id, HandheldOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (Parse(file)?[id] is not JsonObject record) return false;
        if (record["repo"] is JsonValue repo && repo.TryGetValue<string>(out var name) && !string.Equals(name, origin.Repo, StringComparison.OrdinalIgnoreCase)) return true;
        return record["repository_id"] is JsonValue github && github.TryGetValue<long>(out var installed)
            && origin.RepositoryId is { } wanted && installed != wanted;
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
