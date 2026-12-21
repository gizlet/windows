using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using Gizlet.Core.Packages;
using Gizlet.Core.Library;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Starts installed apps as gizlet/os's launcher does: the app's folder as the working directory,
/// and <see cref="AppLaunch"/> supplies the app's shared content folder, the current profile's
/// saves, language and controls.
/// </summary>
sealed class AppRunner
{
    readonly Launcher launcher;
    readonly ConcurrentDictionary<string, AppJob> running = new(StringComparer.Ordinal);
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly DispatcherQueueTimer timer;

    public AppRunner(Launcher launcher)
    {
        this.launcher = launcher;
        // Apps may hand over to child processes and exit: their state is polled, not only awaited.
        timer = dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = true;
        timer.Tick += (_, _) => Sweep();
        timer.Start();
    }

    public bool IsProcessRunning(string id) => running.TryGetValue(id, out var job) && job.Running;

    public bool IsRunning(string id) => launcher.LocalAssets.IsLaunching(id) || IsProcessRunning(id);

    public bool AnyRunning => launcher.LocalAssets.AnyLaunching || running.Values.Any(j => j.Running);

    public async Task StartAsync(InstalledApp app, CancellationToken cancellationToken = default)
    {
        if (running.TryGetValue(app.Id, out var job) && job.Running)
        {
            if (job.Main is { } main) Native.Focus(main);
            return;
        }
        // Snapshot UI-thread profile/language state before running asset preparation off the UI thread.
        var profileId = launcher.Profile.Id;
        var language = S.Language;
        var inputConfigPath = launcher.Profiles.InputConfigPath(profileId);
        var gizletMappings = Gamepads.GizletControllerMappings();
        var started = await launcher.LocalAssets.PrepareAndStartAsync(
            app,
            IsProcessRunning,
            boundAssets =>
            {
                var start = AppLaunch.StartInfo(app, profileId, launcher.Layout, language, inputConfigPath, boundAssets);
                if (gizletMappings.Count > 0)
                {
                    var extra = string.Join('\n', gizletMappings);
                    start.Environment["SDL_GAMECONTROLLERCONFIG"] =
                        start.Environment.TryGetValue("SDL_GAMECONTROLLERCONFIG", out var existing) && !string.IsNullOrEmpty(existing)
                            ? $"{existing}\n{extra}"
                            : extra;
                }
                if (running.TryRemove(app.Id, out var old)) old.Dispose();
                var sessions = new HostedSessions(launcher.Layout);
                running[app.Id] = AppJob.Start(start, start.ArgumentList.Count == 0 ? null :
                    process => sessions.Remember(process.Id, process.StartTime.ToUniversalTime().Ticks, app.Id));
            },
            onLaunchingChanged: () => dispatcher.TryEnqueue(launcher.RaiseAppsChanged),
            cancellationToken);
        if (!started)
        {
            if (running.TryGetValue(app.Id, out var active) && active.Running && active.Main is { } main) Native.Focus(main);
            return;
        }
        launcher.ChangeSettings(s => s with { Recent = [app.Id, .. s.Recent.Where(r => r != app.Id).Take(49)] }, rebuild: false);
    }

    /// <summary>Forgets apps whose every process has exited, and tells the pages.</summary>
    void Sweep()
    {
        var changed = false;
        foreach (var (id, job) in running)
        {
            if (job.Running || !running.TryRemove(new KeyValuePair<string, AppJob>(id, job))) continue;
            job.Dispose();
            changed = true;
        }
        if (changed) launcher.RaiseAppsChanged();
    }

    /// <summary>
    /// Finds apps still running from an earlier Launcher (closed, or updated): this user's processes
    /// whose program is in <c>device/apps/&lt;id&gt;/</c>, every one of them, so profiles are not
    /// switched under them and no second copy shares their saves.
    /// </summary>
    public void Rediscover()
    {
        var apps = Path.TrimEndingDirectorySeparator(launcher.Layout.Apps) + Path.DirectorySeparatorChar;
        var found = new Dictionary<string, AppJob>(StringComparer.Ordinal);
        var sessions = new HostedSessions(launcher.Layout);
        var gameHost = Path.Combine(AppContext.BaseDirectory, "gizlet-game-host.exe");
        sessions.ForgetExited();
        foreach (var process in Process.GetProcesses())
        {
            string? path = null;
            string? hostedId = null;
            try
            {
                path = process.MainModule?.FileName;
                if (string.Equals(path, gameHost, StringComparison.OrdinalIgnoreCase))
                    hostedId = sessions.Find(process.Id, process.StartTime.ToUniversalTime().Ticks);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
            {
            }
            var id = path is not null && path.StartsWith(apps, StringComparison.OrdinalIgnoreCase)
                ? path[apps.Length..].Split(Path.DirectorySeparatorChar)[0]
                : hostedId;
            if (id is null || !PackageManifest.IsValidId(id))
            {
                process.Dispose();
                continue;
            }
            if (!found.TryGetValue(id, out var job)) found[id] = job = AppJob.Found();
            job.Add(process);
        }
        // An app started from this Launcher meanwhile keeps its job, and takes the found ones in.
        foreach (var (id, job) in found)
        {
            running.AddOrUpdate(id, job, (_, existing) =>
            {
                existing.Merge(job);
                return existing;
            });
        }
        dispatcher.TryEnqueue(launcher.RaiseAppsChanged);
    }
}
