using Gizlet.Core.Library;
using Gizlet.Core.Store;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Which Store installs have another release on the channel they follow, asked of the Store for each
/// install's target: newer ones, and on stable an older stable release over a development one.
/// </summary>
sealed class AppUpdates(Launcher launcher)
{
    readonly Dictionary<string, StoreUpdate> updates = new(StringComparer.Ordinal);
    readonly Dictionary<string, StoreChannels> channels = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset? CheckedAt { get; private set; }

    public StoreUpdate? For(string id) => updates.TryGetValue(id, out var update) && update.HasUpdate ? update : null;

    public int Count => updates.Values.Count(u => u.HasUpdate);

    public void Forget(string id) => updates.Remove(id);

    public void Reset()
    {
        updates.Clear();
        channels.Clear();
        CheckedAt = null;
    }

    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        var source = launcher.Store;
        var installed = StoreUpdates.Questions(launcher.Library.List());
        var answers = installed.Count == 0 ? [] : await source.UpdatesAsync(installed, cancellationToken);
        if (source != launcher.Store) return;
        var found = new Dictionary<string, StoreUpdate>(StringComparer.Ordinal);
        foreach (var answer in answers)
        {
            // The app as it is now: its channel may have changed while the Store answered.
            var app = launcher.Library.Find(answer.Id);
            if (StoreUpdates.IsStale(answer, app))
            {
                if (updates.TryGetValue(answer.Id, out var kept)) found[answer.Id] = kept;
            }
            // Only a package this PC runs, of the same app, replaces what is installed.
            else if (StoreUpdates.Applies(answer, app, launcher.Target)) found[answer.Id] = answer;
        }
        updates.Clear();
        foreach (var (id, update) in found) updates[id] = update;
        CheckedAt = DateTimeOffset.Now;
        launcher.RaiseAppsChanged();
    }

    /// <summary>Asks again about one install, as after its channel changed. Returns what it can be updated to.</summary>
    public async Task<StoreUpdate?> CheckAsync(string id, CancellationToken cancellationToken = default)
    {
        var source = launcher.Store;
        if (launcher.Library.Find(id) is not { Origin: not null } app) return null;
        var answers = await source.UpdatesAsync(StoreUpdates.Questions([app]), cancellationToken);
        if (source != launcher.Store) return null;
        var now = launcher.Library.Find(id);
        foreach (var answer in answers.Where(a => a.Id == id))
        {
            if (StoreUpdates.IsStale(answer, now)) return For(id);
            updates.Remove(id);
            if (StoreUpdates.Applies(answer, now, launcher.Target)) updates[id] = answer;
        }
        launcher.RaiseAppsChanged();
        return For(id);
    }

    /// <summary>The newest release on each channel, as last read for this repository; null until read.</summary>
    public StoreChannels? Channels(string repo) => channels.GetValueOrDefault(repo);

    /// <summary>Reads the gizlet's channels from the Store again.</summary>
    public async Task<StoreChannels?> LoadChannelsAsync(string repo, CancellationToken cancellationToken = default)
    {
        var source = launcher.Store;
        var gizlet = await source.GizletAsync(repo, cancellationToken);
        if (source != launcher.Store || gizlet.Channels is not { } found) return Channels(repo);
        channels[repo] = found;
        return found;
    }

    /// <summary>Keeps the channels a Store page has read.</summary>
    public void Remember(StoreGizlet gizlet)
    {
        if (gizlet.Channels is { } found) channels[gizlet.Repo] = found;
    }
}
