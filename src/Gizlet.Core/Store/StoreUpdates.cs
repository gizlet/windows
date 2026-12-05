using Gizlet.Core.Library;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Store;

/// <summary>Which installs to ask the Store about, and which of its answers to offer.</summary>
public static class StoreUpdates
{
    /// <summary>Every Store install, with the target it was installed for and the channel it follows.</summary>
    public static List<(StoreInstalled App, string Target)> Questions(IEnumerable<InstalledApp> apps) =>
        apps.Where(a => a.Origin is not null)
            .Select(a => (new StoreInstalled(a.Origin!.Repo, a.Origin.RepositoryId, a.Id, a.Manifest.Version, a.Origin.UpdateChannel), a.Manifest.Target))
            .ToList();

    /// <summary>
    /// Whether an answer is an update to offer for <paramref name="app"/> as it is installed now: a
    /// package this PC runs, from the repository it was installed from, on the channel it follows
    /// now (an answer for the channel it followed before is stale). Downgrades are offered too.
    /// </summary>
    public static bool Applies(StoreUpdate answer, InstalledApp? app, WindowsTarget target) =>
        answer.HasUpdate
        && answer.Package is { } package && target.Runs(package.Target)
        && app?.Origin is { } origin && app.Id == answer.Id
        && (answer.Channel is null || ReleaseChannels.Parse(answer.Channel) == origin.UpdateChannel);

    /// <summary>Whether the answer was for a channel the install no longer follows.</summary>
    public static bool IsStale(StoreUpdate answer, InstalledApp? app) =>
        answer.Channel is not null && app?.Origin is { } origin && ReleaseChannels.Parse(answer.Channel) != origin.UpdateChannel;
}
