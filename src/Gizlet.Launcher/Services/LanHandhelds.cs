using System.Net;
using System.Net.NetworkInformation;
using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

/// <summary>The release a channel gives now is not the one asked for: the page showing it is out of date.</summary>
sealed class ReleaseMovedException(string tag) : Exception($"{tag} is no longer the newest on its channel")
{
    public string Tag { get; } = tag;
}

/// <summary>Where opening a handheld is.</summary>
enum ConnectStep
{
    /// <summary>Looking for it on this network.</summary>
    Finding,

    /// <summary>Asking gizlet.io for a ticket to it.</summary>
    Confirming,

    /// <summary>Trading the ticket for a session over its pinned TLS.</summary>
    Securing,
}

/// <summary>
/// The account's handhelds on this PC's networks: the gizlet.io account's devices
/// (<c>GET /api/v1/me/devices</c>, with the <c>gizlet-desktop</c> sign-in the publish console keeps),
/// found where each said it is and by mDNS (<c>_gizlet._tcp</c>), and opened over HTTPS pinned to the
/// key gizlet.io recorded, with a ticket gizlet.io signs for the handheld's nonce. Looked for again at
/// start, on signing in, when the network changes and every two minutes. Each handheld opened keeps its
/// session in memory only. <c>GIZLET_DEMO_HANDHELDS=1</c> uses <see cref="DemoHandhelds"/> instead of
/// gizlet.io and the network.
/// </summary>
sealed class LanHandhelds : IDisposable
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(2);

    readonly Launcher launcher;
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly DispatcherQueueTimer timer;
    readonly DispatcherQueueTimer networkTimer;
    readonly HandheldFinder finder = new(new TlsProbe(TimeSpan.FromSeconds(3)), ct => Mdns.BrowseAsync(Mdns.GizletService, TimeSpan.FromSeconds(2), ct));
    readonly Dictionary<string, HandheldClient> connections = new(StringComparer.Ordinal);
    readonly List<IPAddress> typed = [];
    readonly bool demo = DemoHandhelds.Enabled;
    CancellationTokenSource? finding;
    bool signedIn;
    bool everFound;

    /// <summary>
    /// Which sign-in what is read and opened belongs to: it moves on whenever the account signs in or out,
    /// and nothing asked before keeps a list or a session after.
    /// </summary>
    long generation;

    public LanHandhelds(Launcher launcher)
    {
        this.launcher = launcher;
        signedIn = launcher.Publishing.SignedIn;
        timer = dispatcher.CreateTimer();
        timer.Interval = Every;
        timer.IsRepeating = true;
        timer.Tick += (_, _) => _ = RefreshAsync();
        networkTimer = dispatcher.CreateTimer();
        networkTimer.Interval = TimeSpan.FromSeconds(3);
        networkTimer.IsRepeating = false;
        networkTimer.Tick += (_, _) => _ = RefreshAsync();
        launcher.Publishing.Changed += (_, _) =>
        {
            if (launcher.Publishing.SignedIn == signedIn) return;
            signedIn = launcher.Publishing.SignedIn;
            // Whatever was being read or opened is the other sign-in's.
            generation++;
            finding?.Cancel();
            finding = null;
            Searching = false;
            Forget();
            Devices = null;
            Found = FoundHandhelds.None;
            Error = null;
            everFound = false;
            _ = RefreshAsync(force: true);
        };
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        launcher.SiteChanged += (_, _) => _ = RefreshAsync();
    }

    /// <summary>Something shown changed: the list, what was found, or a handheld opened or closed.</summary>
    public event EventHandler? Changed;

    public bool SignedIn => launcher.Publishing.SignedIn;

    /// <summary>The account's handhelds, those that can be reached first; null until read.</summary>
    public IReadOnlyList<AccountDevice>? Devices { get; private set; }

    public FoundHandhelds Found { get; private set; } = FoundHandhelds.None;

    /// <summary>Looking for them now.</summary>
    public bool Searching { get; private set; }

    /// <summary>Why the account's handhelds could not be read, the last time.</summary>
    public string? Error { get; private set; }

    /// <summary>Starts looking once the Launcher is ready, and every two minutes after.</summary>
    public async Task StartAsync()
    {
        await launcher.Ready;
        timer.Start();
        await RefreshAsync();
    }

    public AccountDevice? Find(string id) => Devices?.FirstOrDefault(d => d.Id == id);

    public HandheldState StateOf(AccountDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var presence = Found.Presence.TryGetValue(device.Id, out var found) ? found : everFound ? HandheldPresence.Absent : null;
        return HandheldStates.Of(device, presence);
    }

    /// <summary>Where it was found on this network.</summary>
    public IPAddress? AddressOf(AccountDevice device) =>
        Found.Presence.TryGetValue(device.Id, out var found) && found.Kind == PresenceKind.Found ? found.Address : null;

    /// <summary>Its session, while it is open.</summary>
    public HandheldClient? Connected(string id) => connections.GetValueOrDefault(id);

    /// <summary>An address typed in, looked at for every handheld from now on.</summary>
    public async Task AddAddressAsync(IPAddress address)
    {
        if (!typed.Contains(address)) typed.Add(address);
        await RefreshAsync(force: true);
    }

    void OnNetworkChanged(object? sender, EventArgs e) => dispatcher.TryEnqueue(() =>
    {
        networkTimer.Stop();
        networkTimer.Start();
    });

    /// <summary>Reads the account's handhelds and looks for them; a look already going on is left to finish unless forced.</summary>
    public async Task RefreshAsync(bool force = false)
    {
        if (!SignedIn)
        {
            finding?.Cancel();
            finding = null;
            Searching = false;
            Forget();
            Devices = null;
            Found = FoundHandhelds.None;
            Error = null;
            everFound = false;
            Raise();
            return;
        }
        if (finding is not null)
        {
            if (!force) return;
            finding.Cancel();
        }
        var cancel = new CancellationTokenSource();
        finding = cancel;
        var account = generation;
        var session = launcher.Publishing.Session;
        bool Stale() => cancel.IsCancellationRequested || account != generation || !SignedIn;
        Searching = true;
        Raise();
        try
        {
            var devices = await ReadDevicesAsync(cancel.Token);
            if (Stale()) return;
            Devices = HandheldStates.Handhelds(devices);
            Error = null;
            Raise();
            var found = demo ? DemoHandhelds.Found : await finder.FindAsync(Devices, typed, cancel.Token);
            // Something else answers in a handheld's place: its key may have changed since gizlet.io was asked.
            if (!demo && found.Presence.Values.Any(p => p.Kind == PresenceKind.Mismatch))
            {
                var again = HandheldStates.Handhelds(await ReadDevicesAsync(cancel.Token));
                if (Stale()) return;
                Devices = again;
                found = await finder.FindAsync(Devices, typed, cancel.Token);
            }
            if (Stale()) return;
            Found = found;
            everFound = true;
            foreach (var id in connections.Keys.Where(id => Find(id) is null).ToList()) Close(id);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (PublishException e) when (!Stale())
        {
            if (!launcher.Publishing.TokenRefused(e, session)) Error = S.PublishError(e, host: launcher.Site.Host);
        }
        catch (Exception e) when (e is HttpRequestException or IOException && !Stale())
        {
            Error = S.Error(e);
        }
        catch (Exception e) when (e is PublishException or HttpRequestException or IOException)
        {
        }
        finally
        {
            if (finding == cancel)
            {
                finding = null;
                Searching = false;
            }
            cancel.Dispose();
            Raise();
        }
    }

    async Task<IReadOnlyList<AccountDevice>> ReadDevicesAsync(CancellationToken cancellationToken) => demo
        ? DemoHandhelds.Devices(DateTimeOffset.Now)
        : await launcher.Publishing.AccountClient().DevicesAsync(cancellationToken);

    /// <summary>
    /// Opens a handheld: where it was found (looking again when it was not), a ticket from gizlet.io for
    /// its nonce, and the session for that over its pinned TLS. Its key not answering there throws
    /// <see cref="HandheldIdentityException"/> once the account's list, read again, still names that key.
    /// </summary>
    public Task<HandheldClient> ConnectAsync(AccountDevice device, IProgress<ConnectStep>? progress = null, CancellationToken cancellationToken = default) =>
        ConnectAsync(device, progress, generation, again: false, cancellationToken);

    /// <param name="account">The <see cref="generation"/> it was asked in: a session got for another sign-in is dropped.</param>
    async Task<HandheldClient> ConnectAsync(AccountDevice device, IProgress<ConnectStep>? progress, long account, bool again, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        var session = launcher.Publishing.Session;
        void StillSameAccount()
        {
            if (account != generation || !SignedIn) throw new HandheldException(0, "signed_out", S.HandheldGone);
        }
        StillSameAccount();
        if (connections.TryGetValue(device.Id, out var open)) return open;
        progress?.Report(ConnectStep.Finding);
        if (AddressOf(device) is null) await RefreshAsync(force: true);
        StillSameAccount();
        device = Find(device.Id) ?? device;
        if (device.ValidLan is not { Access: true } lan) throw new HandheldException(0, "unavailable", S.HandheldUnavailable);
        if (Found.Presence.GetValueOrDefault(device.Id) is { Kind: PresenceKind.Mismatch, Presented: { } presented })
        {
            throw new HandheldIdentityException(lan.Key, presented);
        }
        if (AddressOf(device) is not { } address) throw new HandheldException(0, HandheldException.Network, S.HandheldNotFound);
        var id = device.Id;
        var name = ComputerName.Current();
        progress?.Report(ConnectStep.Confirming);
        async Task<string> Ticket(string nonce, CancellationToken ct)
        {
            StillSameAccount();
            try
            {
                var ticket = demo ? "demo-ticket" : await launcher.Publishing.AccountClient().LanTicketAsync(id, nonce, name, ct);
                dispatcher.TryEnqueue(() => progress?.Report(ConnectStep.Securing));
                return ticket;
            }
            catch (PublishException e)
            {
                // Only for the sign-in that asked: a late answer never signs out a newer one.
                if (account == generation) launcher.Publishing.TokenRefused(e, session);
                throw new HandheldException(e.Status, e.Code, e.Code == PublishErrors.NotFound ? S.HandheldUnavailable : S.PublishError(e, host: launcher.Site.Host), e);
            }
        }
        var client = demo
            ? new HandheldClient(HandheldClient.OriginOf(address), lan.Key, DemoHandhelds.Server(), Ticket)
            : new HandheldClient(address, lan.Key, Ticket);
        try
        {
            await client.SignInAsync(cancellationToken);
        }
        catch (HandheldIdentityException) when (!again)
        {
            // Another key answered: the handheld may have signed in again since the list was read.
            client.Dispose();
            await RefreshAsync(force: true);
            StillSameAccount();
            return await ConnectAsync(Find(device.Id) ?? device, progress, account, again: true, cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        // Signed out or in as someone else while it was opened: the session is not this account's.
        if (account != generation || !SignedIn)
        {
            await client.SignOutAsync(CancellationToken.None);
            client.Dispose();
            StillSameAccount();
        }
        if (connections.TryGetValue(id, out var other))
        {
            client.Dispose();
            return other;
        }
        connections[id] = client;
        App.Log($"Opened handheld {device.Shown} at {address}.");
        Raise();
        return client;
    }

    /// <summary>Ends this PC's session on a handheld.</summary>
    public async Task DisconnectAsync(string id)
    {
        if (!connections.Remove(id, out var client)) return;
        Raise();
        try
        {
            await client.SignOutAsync();
        }
        finally
        {
            client.Dispose();
        }
    }

    void Close(string id)
    {
        if (connections.Remove(id, out var client)) client.Dispose();
    }

    /// <summary>Drops every session: signed out, or another account.</summary>
    void Forget()
    {
        foreach (var id in connections.Keys.ToList()) Close(id);
    }

    /// <summary>
    /// Downloads a gizlet's newest handheld package on <paramref name="channel"/> from the Store, checks it as
    /// the handheld will, and installs it on the handheld.
    /// </summary>
    /// <param name="tag">The release the package must be, when one was chosen: another throws <see cref="ReleaseMovedException"/>.</param>
    public async Task<HandheldInstalled> InstallFromStoreAsync(HandheldClient client, string repo, ReleaseChannel channel, IProgress<double>? progress = null,
        string? tag = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var store = launcher.Store;
        var install = await store.HandheldInstallAsync(repo, channel, cancellationToken);
        if (tag is not null && install.Tag != tag) throw new ReleaseMovedException(tag);
        var file = await store.DownloadAsync(install.Package!, launcher.Layout.Downloads,
            progress is null ? null : new Progress<double>(p => progress.Report(p * 0.5)), cancellationToken);
        try
        {
            var package = await Task.Run(() => HandheldPackage.Read(file, HandheldTarget.R36, cancellationToken), cancellationToken);
            if (package.Id != install.Id) throw new GizletException(GizletError.HandheldBadId, package.Id);
            var named = Path.Combine(Path.GetDirectoryName(file)!, $"{Guid.NewGuid():N}", package.File);
            Directory.CreateDirectory(Path.GetDirectoryName(named)!);
            File.Move(file, named);
            file = named;
            var info = await client.InfoAsync(cancellationToken);
            var size = new FileInfo(file).Length;
            long sent = 0;
            var installed = await client.InstallFileAsync(file, info.Uploads,
                progress is null ? null : new Progress<long>(n => progress.Report(0.5 + 0.5 * (sent += n) / Math.Max(size, 1))), cancellationToken);
            App.Log($"Installed {installed.Id} {installed.Version} on a handheld from the Store ({channel.Name()}).");
            // Kept as a Store install, so it is offered updates on its channel.
            if (installed.Id == package.Id)
            {
                await RecordOriginAsync(client, info, installed.Id,
                    new HandheldOrigin(install.Repo, install.RepositoryId, package.Version, install.Tag, package.Sha256, channel, package.Category), cancellationToken);
            }
            return installed;
        }
        finally
        {
            try
            {
                File.Delete(file);
                var folder = Path.GetDirectoryName(file)!;
                if (!string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar), launcher.Layout.Downloads.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                    && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Records where a package installed over Wi-Fi came from in the handheld's <c>device/store/origins.json</c>,
    /// read, changed and written back whole (renamed into place by the handheld). A failure leaves the install
    /// as it is, without a Store origin, and is only logged.
    /// </summary>
    public async Task RecordOriginAsync(HandheldClient client, HandheldInfo info, string id, HandheldOrigin origin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(info);
        var device = info.Places.FirstOrDefault(p => p.Id == "device")?.Path ?? "/data/device";
        var path = HandheldPaths.Join(device, HandheldOrigins.File);
        var temporary = Path.Combine(launcher.Layout.Downloads, $"{Guid.NewGuid():N}-origins.json");
        try
        {
            byte[] existing = [];
            try
            {
                using var file = new MemoryStream();
                await client.DownloadAsync(path, file, cancellationToken: cancellationToken);
                existing = file.ToArray();
            }
            catch (HandheldException e) when (e.Status == 404)
            {
            }
            Directory.CreateDirectory(launcher.Layout.Downloads);
            await File.WriteAllBytesAsync(temporary, HandheldOrigins.With(existing, id, origin), cancellationToken);
            await client.UploadAsync(temporary, path, replace: true, cancellationToken: cancellationToken);
        }
        catch (Exception e) when (e is HandheldException or IOException or UnauthorizedAccessException)
        {
            App.Log($"Could not record {id}'s Store origin on the handheld", e);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// The version the Store has for a program installed on a handheld from it, when that is newer, on the
    /// channel the handheld keeps for it; without one, dev for an installed development release, else stable.
    /// </summary>
    public async Task<(string Version, ReleaseChannel Channel)?> StoreUpdateAsync(HandheldProgram program, ReleaseChannel? kept = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Source is not { Length: > 0 } repo || demo) return null;
        var channel = kept ?? (GizletVersion.IsPrerelease(program.Version) ? ReleaseChannel.Dev : ReleaseChannel.Stable);
        try
        {
            var install = await launcher.Store.HandheldInstallAsync(repo, channel, cancellationToken);
            return install.Id == program.Id && GizletVersion.Compare(install.Version, program.Version) > 0 ? (install.Version, channel) : null;
        }
        catch (Exception e) when (e is GizletException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        timer.Stop();
        networkTimer.Stop();
        finding?.Cancel();
        Forget();
    }
}
