using System.Net;
using Gizlet.Core.Lan;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Manages the on-demand elevated <c>gizlet-lan</c> helper (<c>Gizlet.FlashHelper.exe --lan</c>),
/// syncs the signed-in Gizlet account token + site origin over <c>\\.\pipe\gizlet-lan</c>,
/// mints one-time <c>127.0.0.1</c> Router Dashboard launch URLs, and pushes Virtual LAN peer
/// <c>(lan_key -&gt; 10.199.0.x)</c> addresses into <see cref="LanHandhelds"/>.
/// </summary>
sealed class VirtualLanService : IDisposable
{
    readonly Launcher launcher;
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly DispatcherQueueTimer pollTimer;
    readonly VirtualLanClient client = new();
    OpenLanHelper? helper;
    bool disposed;
    bool polling;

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

    public async Task EnableDaemonAsync(CancellationToken ct = default)
    {
        if (Starting || disposed) return;
        Starting = true;
        Error = null;
        Raise();
        try
        {
            if (await ProbeReachableAsync(ct))
            {
                await RefreshAsync();
                return;
            }
            helper?.Dispose();
            helper = await FlashSession.StartLanHelperAsync(LanTool.DefaultDashboardPort, ct);
            pollTimer.Start();
            // Give gizlet-lan a brief moment to bind \\.\pipe\gizlet-lan and 127.0.0.1:7780.
            for (var i = 0; i < 15; i++)
            {
                if (await ProbeReachableAsync(ct)) break;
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
        _ = Task.Run(async () =>
        {
            try { await client.StopAsync(); } catch { }
            active?.Dispose();
        });
        DaemonReachable = false;
        Status = new VirtualLanStatus();
        launcher.Lan.UpdateVirtualLanPeers(new Dictionary<string, IPAddress>(StringComparer.Ordinal));
        Raise();
    }

    public async Task RefreshAsync()
    {
        if (disposed || polling) return;
        polling = true;
        try
        {
            var token = launcher.Publishing.SessionToken;
            if (token is not null && launcher.Publishing.Account is null)
            {
                await launcher.Publishing.LoadAccountAsync();
            }
            var apiBase = launcher.Site.OriginText;
            var acct = launcher.Publishing.Account;
            var next = await Task.Run(async () =>
            {
                if (!string.IsNullOrEmpty(token))
                {
                    return await client.AuthSyncAsync(token, apiBase, acct?.Id, acct?.Handle);
                }
                var st = await client.StatusAsync();
                return st.SignedIn ? await client.AuthClearAsync() : st;
            });
            DaemonReachable = true;
            Error = null;
            Status = next;
            if (!pollTimer.IsRunning) pollTimer.Start();
            launcher.Lan.UpdateVirtualLanPeers(next.PeerAddressesByLanKey());
        }
        catch
        {
            if (helper is { HasExited: true })
            {
                helper.Dispose();
                helper = null;
            }
            DaemonReachable = false;
            Status = new VirtualLanStatus();
            launcher.Lan.UpdateVirtualLanPeers(new Dictionary<string, IPAddress>(StringComparer.Ordinal));
        }
        finally
        {
            polling = false;
            Raise();
        }
    }

    public async Task<Uri?> MintDashboardUriAsync(bool darkTheme, string langCode)
    {
        try
        {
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

    async Task<bool> ProbeReachableAsync(CancellationToken ct)
    {
        try
        {
            _ = await client.StatusAsync(ct);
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
