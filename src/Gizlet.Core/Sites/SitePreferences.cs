namespace Gizlet.Core.Sites;

/// <summary>
/// Device-wide region and official mirror preferences in <c>device/settings/site.json</c>,
/// shared by every profile. Unknown fields and legacy mirror files are ignored.
/// </summary>
public sealed record SitePreferences
{
    public string? Region { get; init; }
    public string? Mirror { get; init; }

    public static SitePreferences Load(string path)
    {
        var saved = JsonFile.Read<SitePreferences>(path);
        return saved is null ? new SitePreferences() : Sanitize(saved);
    }

    public void Save(string path) => JsonFile.Write(path, Sanitize(this));

    public string? EffectiveRegion(SiteLocation? location) => Region ?? location?.Region;

    /// <summary>
    /// Official mirror preference if it is in the official table, otherwise the mirror for the
    /// effective region, otherwise <c>gizlet.io</c>.
    /// </summary>
    public string ResolveHost(MirrorTable mirrors, SiteLocation? location)
    {
        ArgumentNullException.ThrowIfNull(mirrors);
        if (Mirror is { } mirror && mirrors.IsOfficial(mirror)) return mirror;
        return mirrors.Host(EffectiveRegion(location));
    }

    static SitePreferences Sanitize(SitePreferences preferences) => new()
    {
        Region = SiteRegions.NormalizeCode(preferences.Region),
        Mirror = MirrorTable.SavedDomain(preferences.Mirror),
    };
}
