using System.Text.Json;
using System.Text.Json.Serialization;
using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary>
/// Per-repository upload folders on this PC in <c>device/settings/publish.json</c>.
/// The last selection from older versions is ignored. Fields this version does
/// not know are kept when it is written again.
/// </summary>
public sealed record PublishSettings
{
    /// <summary>The hosted gizlet the console showed last, by key.</summary>
    public string? Selected { get; init; }

    /// <summary>Each hosted or GitHub project's folder and upload history, by full repository key.</summary>
    public Dictionary<string, PublishProject> Projects { get; init; } = new(StringComparer.Ordinal);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }

    public PublishProject? Project(RepoKey key) => Projects.GetValueOrDefault(key.ToString());
}

public sealed record PublishProject
{
    /// <summary>The folder holding its <c>gizlet.toml</c>.</summary>
    public string Folder { get; init; } = "";

    /// <summary>The last build uploaded from this PC and what it held, so an unchanged folder is not uploaded again.</summary>
    public UploadedBuild? Uploaded { get; init; }

    /// <summary>Failed builds and releases put away with Got it, by tag.</summary>
    public List<string> Dismissed { get; init; } = [];

    /// <summary>Per-asset reuse toggles persisted for this project (<c>true</c> = reuse previous release's <c>.gzla</c>, <c>false</c> = upload local).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, bool>? AssetReuse { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <param name="Build">Its build number.</param>
/// <param name="Fingerprint">The <see cref="ProjectScan.Fingerprint"/> of what it uploaded.</param>
/// <param name="Version">The next stable version it was uploaded under, <c>X.Y.Z</c>.</param>
/// <param name="Tag">The exact tag assigned by the server. Absent in older settings.</param>
public sealed record UploadedBuild(int Build, string Fingerprint, string? Version = null, string? Tag = null)
{
    /// <summary>
    /// Whether uploading <paramref name="fingerprint"/> now would make the same build again.
    /// Since <c>gizlet.toml</c> (including its <c>version</c>) is hashed into <paramref name="fingerprint"/>,
    /// any change to files, packages, or version changes the fingerprint.
    /// </summary>
    public bool Same(string fingerprint) => Fingerprint == fingerprint;

    public bool Same(string fingerprint, string nextVersion) => Fingerprint == fingerprint && Version == nextVersion;
}

/// <summary>Reads and writes <see cref="PublishSettings"/>, whole, one change at a time.</summary>
public sealed class PublishSettingsStore(string path)
{
    readonly Lock gate = new();

    public PublishSettings Read()
    {
        lock (gate) return JsonFile.Read<PublishSettings>(path) is { } read ? Clean(read) : new PublishSettings();
    }

    /// <summary>Changes the settings and writes them; returns what was written.</summary>
    public PublishSettings Update(Func<PublishSettings, PublishSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            var current = JsonFile.Read<PublishSettings>(path) is { } read ? Clean(read) : new PublishSettings();
            var next = change(current);
            JsonFile.Write(path, next);
            return next;
        }
    }

    /// <summary>Changes one hosted gizlet's project, starting from an empty one.</summary>
    public PublishSettings UpdateProject(RepoKey key, Func<PublishProject, PublishProject> change) =>
        Update(settings => settings with
        {
            Projects = new Dictionary<string, PublishProject>(settings.Projects, StringComparer.Ordinal)
            {
                [key.ToString()] = change(settings.Project(key) ?? new PublishProject()),
            },
        });

    /// <summary>Valid gizlet keys (<c>gizlet.io/*</c> and <c>github.com/*</c>), each with a project record.</summary>
    static PublishSettings Clean(PublishSettings settings) => settings with
    {
        Projects = (settings.Projects ?? [])
            .Where(pair => RepoKey.TryParse(pair.Key, out _) && pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value with { Dismissed = pair.Value.Dismissed ?? [] }, StringComparer.Ordinal),
    };
}
