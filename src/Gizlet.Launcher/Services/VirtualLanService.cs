using System.Net;
using Gizlet.Core.Lan;
using Gizlet.Windows;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Manages the on-demand elevated <c>gizlet-lan</c> helper (<c>Gizlet.FlashHelper.exe --lan</c>),
/// authenticates the daemon's server PID on every <c>\\.\pipe\gizlet-lan</c> connection before
/// syncing the signed-in Gizlet account token + site origin, mints one-time <c>127.0.0.1</c>
/// Router Dashboard launch URLs, and pushes Virtual LAN peer <c>(lan_key -&gt; 10.199.0.x)</c>
/// addresses into <see cref="LanHandhelds"/>.
/// </summary>
sealed class VirtualLanService : IDisposable
{
    readonly Launcher launcher;
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly DispatcherQueueTimer pollTimer;
    OpenLanHelper? helper;
    bool disposed;
    bool polling;
    bool pollQueued;

    public VirtualLanService(Launcher launcher)
    {
        this.launcher = launcher;
        pollTimer = dispatcher.CreateTimer();
        pollTimer.Interval = TimeSpan.FromSeconds(4);
        pollTimer.IsRepeating = true;
        pollTimer.Tick += (_, _) => _ = RefreshAsync();
        launcher.Publishing.Changed += (_, _) => _ = RefreshAsync();
        launcher.SiteChanged += (_, _) => _ = RefreshAsync();
    }

    public event EventHandler? Changed;

    public bool DaemonReachable { get; private set; }
    public bool Starting { get; private set; }
    public VirtualLanStatus Status { get; private set; } = new();
    public string? Error { get; private set; }

    static VirtualLanClient ClientFor(OpenLanHelper active)
    {
        var expectedPid = active.DaemonProcessId;
        return new VirtualLanClient(
            verifyServer: handle => Gizlet.Windows.Native.GetNamedPipeServerProcessId(handle, out var serverPid) && serverPid == expectedPid);
    }

    public async Task EnableDaemonAsync(CancellationToken ct = default)
    {
        if (Starting || disposed) return;
        Starting = true;
        Error = null;
        Raise();
        try
        {
            if (helper is { HasExited: false } existing && await ProbeReachableAsync(existing, ct))
            {
                await RefreshAsync();
                return;
            }
            helper?.Dispose();
            helper = await FlashSession.StartLanHelperAsync(LanTool.DefaultDashboardPort, ct);
            pollTimer.Start();
            // Wait until the verified gizlet-lan PID binds \\.\pipe\gizlet-lan and 127.0.0.1:7780.
            for (var i = 0; i < 15; i++)
            {
                if (helper is null || helper.HasExited) break;
                if (await ProbeReachableAsync(helper, ct)) break;
                await Task.Delay(200, ct);
            }
            await RefreshAsync();
        }
        catch (OperationCanceledException e)
        {
            Error = e.Message;
        }
        catch (Exception e)
        {
            App.Log(e);
            Error = e.Message;
        }
        finally
        {
            Starting = false;
            Raise();
        }
    }

    public void StopDaemon()
    {
        pollTimer.Stop();
        var active = helper;
        helper = null;
        if (active is not null)
        {
            var stopClient = ClientFor(active);
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await stopClient.StopAsync(cts.Token);
                }
                catch
                {
                }
                finally
                {
                    active.Dispose();
                }
            });
        }
        DaemonReachable = false;
        Status = new VirtualLanStatus();
        launcher.Lan.UpdateVirtualLanPeers(new Dictionary<string, IPAddress>(StringComparer.Ordinal));
        Raise();
    }

    public async Task RefreshAsync()
    {
        if (disposed) return;
        if (polling)
        {
            pollQueued = true;
            return;
        }
        polling = true;
        try
        {
            do
            {
                pollQueued = false;
                await RefreshStepAsync();
            } while (pollQueued && !disposed);
        }
        finally
        {
            polling = false;
            Raise();
        }
    }

    async Task RefreshStepAsync()
    {
        // Never talk to \\.\pipe\gizlet-lan unless this Launcher started and verified its PID via
        // the elevated, SHA-256-pinned helper.
        var active = helper;
        if (active is null || active.HasExited)
        {
            if (active is not null)
            {
                active.Dispose();
                if (ReferenceEquals(helper, active)) helper = null;
            }
            pollTimer.Stop();
            DaemonReachable = false;
            Status = new VirtualLanStatus();
            launcher.Lan.UpdateVirtualLanPeers(new Dictionary<string, IPAddress>(StringComparer.Ordinal));
            return;
        }

        try
        {
            var token = launcher.Publishing.SessionToken;
            if (token is not null && launcher.Publishing.Account is null)
            {
                await launcher.Publishing.LoadAccountAsync();
            }
            var apiBase = launcher.Site.OriginText;
            var acct = launcher.Publishing.Account;
            var client = ClientFor(active);
            var next = await Task.Run(async () =>
            {
                if (!string.IsNullOrEmpty(token))
                {
                    return await client.AuthSyncAsync(token, apiBase, acct?.Id, acct?.Handle);
                }
                var st = await client.StatusAsync();
                return st.SignedIn ? await client.AuthClearAsync() : st;
            });
            if (!ReferenceEquals(helper, active)) return;
            DaemonReachable = true;
            Error = null;
            Status = next;
            if (!pollTimer.IsRunning) pollTimer.Start();
            launcher.Lan.UpdateVirtualLanPeers(next.PeerAddressesByLanKey());
        }
        catch (Exception e)
        {
            if (active.HasExited)
            {
                active.Dispose();
                if (ReferenceEquals(helper, active)) helper = null;
                pollTimer.Stop();
            }
            if (e is UnauthorizedAccessException)
            {
                App.Log(e);
                Error = e.Message;
            }
            DaemonReachable = false;
            Status = new VirtualLanStatus();
            launcher.Lan.UpdateVirtualLanPeers(new Dictionary<string, IPAddress>(StringComparer.Ordinal));
        }
    }

    public async Task<Uri?> MintDashboardUriAsync(bool darkTheme, string langCode)
    {
        var active = helper;
        if (active is null || active.HasExited) return null;
        try
        {
            var client = ClientFor(active);
            var launch = await Task.Run(() => client.DashboardTokenAsync());
            var theme = darkTheme ? "dark" : "light";
            var sep = launch.Url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            return new Uri($"{launch.Url}{sep}theme={Uri.EscapeDataString(theme)}&lang={Uri.EscapeDataString(langCode)}");
        }
        catch (Exception e)
        {
            Error = e.Message;
            Raise();
            return null;
        }
    }

    static async Task<bool> ProbeReachableAsync(OpenLanHelper active, CancellationToken ct)
    {
        try
        {
            _ = await ClientFor(active).StatusAsync(ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    void Raise() => dispatcher.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pollTimer.Stop();
        helper?.Dispose();
        helper = null;
    }
}
