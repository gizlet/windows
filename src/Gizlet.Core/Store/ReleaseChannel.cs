namespace Gizlet.Core.Store;

/// <summary>
/// A gizlet's update channel on this device, shared by every profile: <c>stable</c> takes the
/// newest stable release, <c>dev</c> the highest release by version, development ones included.
/// </summary>
public enum ReleaseChannel
{
    Stable,
    Dev,
}

/// <summary>What the Store would install over an installed version on its channel.</summary>
public enum StoreOffer
{
    /// <summary>Nothing: the installed version is what the channel offers, or the channel has nothing yet.</summary>
    None,
    Update,
    /// <summary>A stable release older than the installed development release: switching back to stable.</summary>
    Downgrade,
}

public static class ReleaseChannels
{
    /// <summary>The name the Store API and <c>origins.json</c> use.</summary>
    public static string Name(this ReleaseChannel channel) => channel == ReleaseChannel.Dev ? "dev" : "stable";

    /// <summary>A stored or answered channel name: anything but <c>dev</c>, missing included, is stable.</summary>
    public static ReleaseChannel Parse(string? name) => name == "dev" ? ReleaseChannel.Dev : ReleaseChannel.Stable;

    /// <summary>The channel a release is on: development releases have a prerelease part.</summary>
    public static ReleaseChannel Of(string version) => GizletVersion.IsPrerelease(version) ? ReleaseChannel.Dev : ReleaseChannel.Stable;

    /// <summary>Whether the gizlet has development releases only (<c>channels.stable</c> is null).</summary>
    public static bool IsDevOnly(this StoreGizlet gizlet) => gizlet.Channels is { Stable: null };

    /// <summary>
    /// The channel a new install takes: the one chosen, except that a gizlet with only development
    /// releases is installed, and kept, on dev.
    /// </summary>
    public static ReleaseChannel ForInstall(StoreGizlet gizlet, ReleaseChannel chosen = ReleaseChannel.Stable) =>
        gizlet.IsDevOnly() ? ReleaseChannel.Dev : chosen;

    /// <summary>
    /// The version <paramref name="channel"/> installs, from the gizlet's <c>channels</c>: on stable
    /// the newest stable release (null while there is none), on dev the newest development release
    /// while it is newer than every stable one, else the stable release. A Store that names no
    /// channels offers its one version on both.
    /// </summary>
    public static string? Offered(StoreGizlet gizlet, ReleaseChannel channel)
    {
        if (gizlet.Channels is not { } channels) return gizlet.Version;
        return channel == ReleaseChannel.Dev
            ? channels.Dev?.Version ?? channels.Stable?.Version
            : channels.Stable?.Version;
    }

    /// <summary>
    /// What the channel offers over <paramref name="installed"/>: a newer version is an update; on
    /// stable, an older stable release over an installed development release is a downgrade.
    /// </summary>
    public static StoreOffer Offer(StoreGizlet gizlet, string installed, ReleaseChannel channel)
    {
        if (Offered(gizlet, channel) is not { Length: > 0 } offered) return StoreOffer.None;
        var order = GizletVersion.Compare(offered, installed);
        if (order > 0) return StoreOffer.Update;
        if (order < 0 && channel == ReleaseChannel.Stable && GizletVersion.IsPrerelease(installed) && !GizletVersion.IsPrerelease(offered))
        {
            return StoreOffer.Downgrade;
        }
        return StoreOffer.None;
    }
}
