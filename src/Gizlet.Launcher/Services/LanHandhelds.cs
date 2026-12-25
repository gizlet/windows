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
sealed class ReleaseMovedException(string tag) : Exception($"{tag} is no longer in the Store")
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
    Dictionary<string, IPAddress> virtualLanPeers = new(StringComparer.Ordinal);
    readonly bool demo = DemoHandhelds.Enabled;
    readonly HashSet<string> demoRemoved = new(StringComparer.Ordinal);
    readonly HashSet<string> removedIds = new(StringComparer.Ordinal);
    readonly string usbSharePrefPath;
    UsbHandheldMonitor? usbMonitor;
    CancellationTokenSource? finding;
    bool signedIn;
    bool everFound;
    int activeTransfers;

    /// <summary>Whether a Store package download or installation to a handheld is currently active.</summary>
    public bool Busy => Volatile.Read(ref activeTransfers) > 0;

    /// <summary>
    /// Which sign-in what is read and opened belongs to: it moves on whenever the account signs in or out,
    /// and nothing asked before keeps a list or a session after.
    /// </summary>
    long generation;

    public LanHandhelds(Launcher launcher)
    {
        this.launcher = launcher;
        signedIn = launcher.Publishing.SignedIn;
        usbSharePrefPath = Path.Combine(launcher.Layout.Device, "usb-share-internet.txt");
        ShareInternetOverUsb = ReadUsbSharePref(usbSharePrefPath);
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
            demoRemoved.Clear();
            removedIds.Clear();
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

    /// <summary>Handhelds currently connected over USB Device mode (CDC-NCM relay).</summary>
    public IReadOnlyList<UsbHandheld> UsbHandhelds { get; private set; } = [];

    /// <summary>Whether this PC shares its internet connection with USB-connected handhelds.</summary>
    public bool ShareInternetOverUsb { get; private set; } = true;

    /// <summary>The live USB relay connection matching one of the account's handhelds, if plugged in.</summary>
    public UsbHandheld? UsbFor(AccountDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.ValidLan is not { } lan) return null;
        foreach (var usb in UsbHandhelds)
        {
            if (usb.KeyPrefix is { Length: > 0 } prefix && LanKey.HasPrefix(lan.Key, prefix)) return usb;
        }
        if (lan.Host.Length > 0)
        {
            foreach (var usb in UsbHandhelds)
            {
                if (string.Equals(usb.Hostname, lan.Host, StringComparison.OrdinalIgnoreCase)) return usb;
            }
        }
        return null;
    }

    /// <summary>USB-connected handhelds not matched to any device on the signed-in account.</summary>
    public IReadOnlyList<UsbHandheld> UnmatchedUsbHandhelds
    {
        get
        {
            if (UsbHandhelds.Count == 0) return [];
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in Devices ?? [])
            {
                if (UsbFor(device) is { } usb) matched.Add(usb.Id);
            }
            return UsbHandhelds.Where(u => !matched.Contains(u.Id)).ToList();
        }
    }

    public void SetShareInternetOverUsb(bool enabled)
    {
        if (ShareInternetOverUsb == enabled) return;
        ShareInternetOverUsb = enabled;
        WriteUsbSharePref(usbSharePrefPath, enabled);
        UsbHandhelds = UsbHandhelds.Select(u => u with { SharingInternet = enabled }).ToList();
        usbMonitor?.SetShareInternet(enabled);
        Raise();
    }

    public void SetGamepadModeOverUsb(string id, bool enabled)
    {
        var current = UsbHandhelds.FirstOrDefault(u => string.Equals(u.Id, id, StringComparison.Ordinal));
        if (current is not null && current.GamepadActive == enabled) return;
        UsbHandhelds = UsbHandhelds
            .Select(u => string.Equals(u.Id, id, StringComparison.Ordinal) ? u with { GamepadActive = enabled } : u)
            .ToList();
        usbMonitor?.SetGamepadMode(id, enabled);
        Raise();
    }

    /// <summary>Starts looking once the Launcher is ready, and every two minutes after.</summary>
    public async Task StartAsync()
    {
        await launcher.Ready;
        StartUsbMonitoring();
        timer.Start();
        await RefreshAsync();
    }

    void StartUsbMonitoring()
    {
        if (demo || usbMonitor is not null) return;
        usbMonitor = new UsbHandheldMonitor(ComputerName.Current(), ShareInternetOverUsb, list => dispatcher.TryEnqueue(() => OnUsbChanged(list)));
        usbMonitor.Start();
    }

    void OnUsbChanged(IReadOnlyList<UsbHandheld> next)
    {
        var previous = UsbHandhelds.ToDictionary(u => u.Id, StringComparer.Ordinal);
        UsbHandhelds = next;
        Raise();
        if (!SignedIn) return;

        var knownKeys = (Devices ?? []).Select(d => d.ValidLan?.Key).OfType<string>().ToList();
        var newlySignedIn = next.Any(usb =>
            usb.SignedIn && usb.KeyPrefix is { Length: > 0 } kp
            && !knownKeys.Any(k => LanKey.HasPrefix(k, kp))
            && (!previous.TryGetValue(usb.Id, out var prev) || !prev.SignedIn || !string.Equals(prev.KeyPrefix, kp, StringComparison.Ordinal)));

        var addressChanged = next.Any(usb =>
            !previous.TryGetValue(usb.Id, out var prev) || !Equals(prev.Ipv4, usb.Ipv4));

        if (newlySignedIn || addressChanged)
        {
            _ = RefreshAsync(force: true);
        }
    }

    static bool ReadUsbSharePref(string path)
    {
        try
        {
            if (File.Exists(path)) return !string.Equals(File.ReadAllText(path).Trim(), "0", StringComparison.Ordinal);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return true;
    }

    static void WriteUsbSharePref(string path, bool enabled)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, enabled ? "1" : "0");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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

    /// <summary>
    /// The account's handhelds on the LANs this PC hosts (LAN key → <c>10.199.n.x</c>), merged by <see cref="VirtualLanService"/>
    /// from every running host's status page; looked at after this network's own addresses.
    /// </summary>
    public void UpdateVirtualLanPeers(IReadOnlyDictionary<string, IPAddress> peers)
    {
        var same = peers.Count == virtualLanPeers.Count
            && peers.All(kv => virtualLanPeers.TryGetValue(kv.Key, out var cur) && cur.Equals(kv.Value));
        if (same) return;
        virtualLanPeers = new Dictionary<string, IPAddress>(peers, StringComparer.Ordinal);
        if (SignedIn) _ = RefreshAsync();
    }

    Dictionary<string, IReadOnlyList<IPAddress>> VirtualLanFallbackAddresses(IReadOnlyList<AccountDevice> devices)
    {
        var map = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.Ordinal);
        if (virtualLanPeers.Count == 0) return map;
        foreach (var device in devices)
        {
            if (device.ValidLan is { } lan && virtualLanPeers.TryGetValue(lan.Key, out var ip))
            {
                map[device.Id] = [ip];
            }
        }
        return map;
    }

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
            demoRemoved.Clear();
            removedIds.Clear();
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
            var preferred = UsbPreferredAddresses(Devices);
            var fallback = VirtualLanFallbackAddresses(Devices);
            var found = demo ? DemoHandhelds.Found : await finder.FindAsync(Devices, typed, preferred, fallback, cancel.Token);
            // Something else answers in a handheld's place: its key may have changed since gizlet.io was asked.
            if (!demo && found.Presence.Values.Any(p => p.Kind == PresenceKind.Mismatch))
            {
                var again = HandheldStates.Handhelds(await ReadDevicesAsync(cancel.Token));
                if (Stale()) return;
                Devices = again;
                found = await finder.FindAsync(Devices, typed, UsbPreferredAddresses(Devices), VirtualLanFallbackAddresses(Devices), cancel.Token);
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
        ? DemoHandhelds.Devices(DateTimeOffset.Now).Where(d => !demoRemoved.Contains(d.Id)).ToList()
        : await launcher.Publishing.AccountClient().DevicesAsync(cancellationToken);

    /// <summary>
    /// Signs out one of the account's handhelds on gizlet.io (<c>DELETE /api/v1/me/devices/{id}</c>),
    /// closes any open session to it, removes it from the local list, and refreshes from the server.
    /// Returns <see langword="false"/> if the account signed out or changed before completion.
    /// </summary>
    public async Task<bool> RemoveDeviceAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var account = generation;
        var session = launcher.Publishing.Session;
        if (!SignedIn) return false;
        if (demo)
        {
            demoRemoved.Add(id);
        }
        else
        {
            try
            {
                await launcher.Publishing.AccountClient().RemoveDeviceAsync(id, cancellationToken);
            }
            catch (PublishException e) when (e.Status == 404 || e.Code == PublishErrors.NotFound)
            {
                // Already signed out or removed on gizlet.io: clear it locally too.
            }
            catch (PublishException e)
            {
                if (account == generation) launcher.Publishing.TokenRefused(e, session);
                throw;
            }
        }
        if (account != generation || !SignedIn) return false;
        finding?.Cancel();
        finding = null;
        Searching = false;
        removedIds.Add(id);
        Close(id);
        if (Devices is { } current) Devices = current.Where(d => d.Id != id).ToList();
        if (Found.Presence.ContainsKey(id))
        {
            var presence = new Dictionary<string, HandheldPresence>(Found.Presence, StringComparer.Ordinal);
            presence.Remove(id);
            Found = new FoundHandhelds(presence, Found.Others);
        }
        App.Log($"Removed handheld {id} from account.");
        Raise();
        _ = RefreshAsync(force: true);
        return true;
    }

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
            if (account != generation || !SignedIn || removedIds.Contains(device.Id)) throw new HandheldException(0, "signed_out", S.HandheldGone);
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
        // Signed out, switched accounts, or removed this handheld while it was opening: drop the session.
        if (account != generation || !SignedIn || removedIds.Contains(id))
        {
            await client.CloseAsync();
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

    /// <summary>Ends this PC's session on a handheld: what runs on it stops at once, then the session is revoked.</summary>
    public async Task DisconnectAsync(string id)
    {
        if (!connections.Remove(id, out var client)) return;
        Raise();
        await client.CloseAsync();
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
    /// Downloads a gizlet's newest handheld package on <paramref name="channel"/> from the Store, or the
    /// release <paramref name="tag"/> when one was chosen, checks it as the handheld will, and installs it on
    /// the handheld, recorded as a Store install on <paramref name="channel"/>.
    /// </summary>
    /// <param name="tag">The release to install, such as a spare development build: one the Store no longer keeps throws <see cref="ReleaseMovedException"/>.</param>
    public async Task<HandheldInstalled> InstallFromStoreAsync(HandheldClient client, string repo, ReleaseChannel channel, IProgress<double>? progress = null,
        string? tag = null, Func<StorePackage, Task<IReadOnlySet<string>?>>? selectOptionalAssets = null,
        IProgress<HandheldInstallStage>? stage = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        Interlocked.Increment(ref activeTransfers);
        try
        {
            var store = launcher.Store;
            StoreInstall install;
            try
            {
                install = tag is null ? await store.HandheldInstallAsync(repo, channel, cancellationToken)
                    : await store.HandheldReleaseAsync(repo, tag, channel, cancellationToken);
            }
            catch (GizletException e) when (tag is not null && e.Error == GizletError.StoreNoPackage)
            {
                throw new ReleaseMovedException(tag);
            }
            var pkgOffer = install.Package!;
            IReadOnlySet<string>? chosenOptional = null;
            if (pkgOffer.OptionalHostedAssets.Count > 0 && selectOptionalAssets is not null)
            {
                chosenOptional = await selectOptionalAssets(pkgOffer);
                if (chosenOptional is null) throw new OperationCanceledException(cancellationToken);
            }
            // Only transfer hosted required packs + user-selected optional hosted DLCs; NEVER copy local disk assets across devices.
            var hostedToTransfer = pkgOffer.Assets
                .Where(a => a.Download && (a.Required || (chosenOptional?.Contains(a.Name) == true)))
                .ToList();

            var stagingDir = Path.Combine(launcher.Layout.Downloads, $"{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDir);
            try
            {
                var totalDownload = Math.Max((pkgOffer.Size ?? 0) + hostedToTransfer.Sum(a => a.Size), 1L);
                long downloadedBytes = 0;
                Action<long>? onDownloadBytes = progress is null ? null : delta =>
                {
                    var now = Interlocked.Add(ref downloadedBytes, delta);
                    progress.Report(Math.Clamp((double)now / totalDownload, 0, 1) * 0.5);
                };
                var file = await store.DownloadPackageBytesAsync(pkgOffer, stagingDir, onDownloadBytes, cancellationToken);
                var companionFiles = new List<HandheldClient.CompanionUpload>();
                var assetInputs = new List<Core.Packages.AssetInput>();
                foreach (var asset in hostedToTransfer)
                {
                    var assetFile = await store.DownloadAssetBytesAsync(asset, stagingDir, onDownloadBytes, cancellationToken);
                    var canonicalName = Core.Packages.PackageManifest.AssetFileName(install.Id, asset.Name);
                    var canonicalPath = Path.Combine(stagingDir, canonicalName);
                    if (!string.Equals(assetFile, canonicalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(assetFile, canonicalPath, overwrite: true);
                    }
                    companionFiles.Add(new HandheldClient.CompanionUpload(canonicalPath, canonicalName));
                    assetInputs.Add(new Core.Packages.AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: canonicalPath));
                }

                var package = await Task.Run(() => pkgOffer.IsSplit
                    ? HandheldPackage.ReadWithAssets(file, assetInputs, HandheldTarget.R36, cancellationToken: cancellationToken)
                    : HandheldPackage.Read(file, HandheldTarget.R36, cancellationToken), cancellationToken);
                if (package.Id != install.Id) throw new GizletException(GizletError.HandheldBadId, package.Id);
                var named = Path.Combine(stagingDir, package.File);
                File.Move(file, named, overwrite: true);
                file = named;
                var info = await client.InfoAsync(cancellationToken);
                var size = new FileInfo(file).Length + companionFiles.Sum(f => new FileInfo(f.LocalPath).Length);
                long sent = 0;
                var originAssets = hostedToTransfer.Count > 0 ? hostedToTransfer.Select(a => a.ToManifestAsset().ToOriginAsset()).ToList() : null;
                // Kept as a Store install, so it is offered updates on its channel.
                IProgress<long>? uploadProgress = progress is null ? null : new DirectProgress<long>(n =>
                {
                    var now = Interlocked.Add(ref sent, n);
                    progress.Report(0.5 + 0.5 * Math.Clamp((double)now / Math.Max(size, 1), 0, 1));
                });
                var installed = await client.InstallStoreFileAsync(file, info.Uploads, DevicePlace(info), package.Id,
                    new HandheldOrigin(install.Repo, install.RepositoryId, package.Version, install.Tag, package.Sha256, channel, package.Category, originAssets),
                    companionFiles.Count > 0 ? companionFiles : null,
                    uploadProgress, stage, cancellationToken);
                App.Log($"Installed {installed.Id} {installed.Version} on a handheld from the Store ({channel.Name()}){(installed.OriginRecorded ? "" : ", its Store origin not recorded")}.");
                return installed;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref activeTransfers);
        }
    }

    /// <summary>The handheld's <c>device</c> place, where its Store keeps <c>origins.json</c>.</summary>
    public static string DevicePlace(HandheldInfo info) => info?.Places.FirstOrDefault(p => p.Id == "device")?.Path ?? "/data/device";

    sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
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

    Dictionary<string, IReadOnlyList<IPAddress>>? UsbPreferredAddresses(IReadOnlyList<AccountDevice>? devices)
    {
        if (devices is null || UsbHandhelds.Count == 0) return null;
        Dictionary<string, IReadOnlyList<IPAddress>>? map = null;
        foreach (var device in devices)
        {
            if (UsbFor(device)?.Ipv4 is { } ip)
            {
                map ??= new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.Ordinal);
                map[device.Id] = [ip];
            }
        }
        return map;
    }

    void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        timer.Stop();
        networkTimer.Stop();
        finding?.Cancel();
        if (usbMonitor is { } monitor)
        {
            usbMonitor = null;
            _ = monitor.DisposeAsync().AsTask();
        }
        Forget();
    }
}
