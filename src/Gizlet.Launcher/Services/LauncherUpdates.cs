using System.Diagnostics;
using Gizlet.Core;
using Gizlet.Core.Diagnostics;
using Gizlet.Core.Signing;
using Gizlet.Core.Updates;
using Gizlet.Windows;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

public enum UpdateState { Idle, Checking, Available, Downloading, Verifying, WaitingForFlash, WaitingForGames, Installing, Failed }

/// <summary>
/// Updates of the Launcher itself. It checks the signed manifest at start and every 120 seconds
/// while it runs; a newer version is offered, and installed only when the user agrees, after the
/// manifest's signature and the installer's size and SHA-256 check out, and, when this program is
/// signed, the installer's Authenticode publisher is the same (<see cref="InstallerTrust"/>). While
/// a card is being written the install waits. Any failure leaves this version running.
/// </summary>
sealed class LauncherUpdates
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(120);

    readonly Launcher launcher;
    readonly SshPublicKey trustedKey = SshPublicKey.Parse(UpdateManifest.TrustedKey);
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly SemaphoreSlim checking = new(1, 1);
    readonly RepeatErrorGate siteRefreshErrorGate = new();
    UpdateChecker checker;
    CancellationTokenSource? checkCts;
    int generation;
    bool started;

    public LauncherUpdates(Launcher launcher)
    {
        this.launcher = launcher;
        checker = CreateChecker();
    }

    UpdateChecker CreateChecker() =>
        new(launcher.Http, Launcher.Version, Launcher.Architecture, trustedKey, launcher.Site);

    public UpdateState State { get; private set; }
    public LauncherUpdate? Available { get; private set; }
    public DateTimeOffset? CheckedAt { get; private set; }
    public bool LastCheckFailed { get; private set; }
    public string? Failure { get; private set; }
    public double Progress { get; private set; }

    public event EventHandler? Changed;

    public void Start()
    {
        started = true;
        _ = CheckInBackgroundAsync();
        var timer = dispatcher.CreateTimer();
        timer.Interval = Interval;
        timer.IsRepeating = true;
        timer.Tick += (_, _) => _ = PeriodicCheckAsync();
        timer.Start();
    }

    async Task PeriodicCheckAsync()
    {
        var before = launcher.Site.OriginText;
        try
        {
            await launcher.Sites.RefreshIfStaleAsync();
            siteRefreshErrorGate.RecordSuccess();
        }
        catch (Exception e)
        {
            var summary = LauncherLogStore.FormatError(e);
            if (siteRefreshErrorGate.ShouldLogFailure(summary)) App.Log($"Could not refresh Gizlet site: {summary}");
        }
        if (string.Equals(launcher.Site.OriginText, before, StringComparison.Ordinal))
        {
            await CheckInBackgroundAsync();
        }
    }

    Task CheckInBackgroundAsync() => Task.WhenAll(CheckAsync(), launcher.Flash.CheckReleaseAsync(manual: false));

    public void ResetForSiteChange()
    {
        generation++;
        checker = CreateChecker();
        checkCts?.Cancel();
        if (!installing)
        {
            Available = null;
            CheckedAt = null;
            LastCheckFailed = false;
            Failure = null;
            Set(UpdateState.Idle);
        }
        if (started && !installing) _ = CheckAsync(forceAfterReset: true);
    }

    bool installing;

    public Task CheckAsync() => CheckAsync(forceAfterReset: false);

    async Task CheckAsync(bool forceAfterReset)
    {
        if (installing) return;
        var targetGeneration = generation;
        if (forceAfterReset) await checking.WaitAsync();
        else if (!await checking.WaitAsync(0)) return;
        CancellationTokenSource? cts = null;
        try
        {
            if (installing || targetGeneration != generation) return;
            var activeChecker = checker;
            cts = new CancellationTokenSource();
            checkCts = cts;
            if (State != UpdateState.Available) Set(UpdateState.Checking);
            var update = await Task.Run(() => activeChecker.CheckAsync(cts.Token), cts.Token);
            if (installing || targetGeneration != generation) return;
            LastCheckFailed = false;
            CheckedAt = DateTimeOffset.Now;
            if (update is not null && (Available is null || update.Version >= Available.Version)) Available = update;
            Set(Available is null ? UpdateState.Idle : UpdateState.Available);
        }
        catch (OperationCanceledException) when (targetGeneration != generation)
        {
        }
        catch (Exception e) when (e is GizletException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if (targetGeneration != generation) return;
            LastCheckFailed = true;
            CheckedAt = DateTimeOffset.Now;
            if (!installing) Set(Available is null ? UpdateState.Idle : UpdateState.Available);
        }
        finally
        {
            if (cts is not null)
            {
                if (ReferenceEquals(checkCts, cts)) checkCts = null;
                cts.Dispose();
            }
            checking.Release();
        }
    }

    /// <summary>Downloads, verifies and installs the available update, then restarts into it.</summary>
    public async Task InstallAsync()
    {
        if (installing || Available is not { } update || State is not (UpdateState.Available or UpdateState.Failed)) return;
        installing = true;
        var activeChecker = checker;
        try
        {
            Failure = null;
            Set(UpdateState.Downloading);
            var progress = new Progress<double>(p =>
            {
                Progress = p;
                Changed?.Invoke(this, EventArgs.Empty);
            });
            var installer = await Task.Run(() => activeChecker.DownloadAsync(update, launcher.Layout.Updates, progress));

            Set(UpdateState.Verifying);
            // Hold the verified installer open through process launch.
            using var locked = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
            var publisher = await Task.Run(() => Authenticode.SamePublisherAsSelf(installer));
            switch (InstallerTrust.Judge(publisher, Launcher.Packaged, Launcher.AllowsUnsignedUpdates))
            {
                case InstallerVerdict.DevelopmentBuild: throw new GizletException(GizletError.UpdatePublisher, S.UpdateDevBuild);
                case InstallerVerdict.WrongPublisher: throw new GizletException(GizletError.UpdatePublisher, S.UpdateUnsigned);
            }
            if (!await UpdateChecker.MatchesAsync(locked, update.Installer)) throw new GizletException(GizletError.UpdateDownloadMismatch, installer);

            while (launcher.Flash.Busy || launcher.Runner.AnyRunning)
            {
                var waiting = launcher.Flash.Busy ? UpdateState.WaitingForFlash : UpdateState.WaitingForGames;
                if (State != waiting) Set(waiting);
                await Task.Delay(1000);
            }
            Set(UpdateState.Installing);
            Process.Start(new ProcessStartInfo(installer)
            {
                UseShellExecute = false,
                ArgumentList = { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RELAUNCH=1", $"/LANG={S.InstallerLanguage}" },
            });
            locked.Dispose();
            Microsoft.UI.Xaml.Application.Current.Exit();
        }
        catch (Exception e)
        {
            Failure = e is GizletException { Error: GizletError.UpdatePublisher } g ? g.Detail : S.Error(e);
            installing = false;
            Set(UpdateState.Failed);
        }
    }

    public void Dismiss()
    {
        if (State is UpdateState.Available or UpdateState.Failed) Set(UpdateState.Idle);
    }

    void Set(UpdateState state)
    {
        State = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
