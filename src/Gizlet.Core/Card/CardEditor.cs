namespace Gizlet.Core.Card;

/// <summary>A package to install on a card: in the inbox already (<see cref="Path"/> null), cached, or a local file.</summary>
public sealed record InstallSource(PlanChange Change, string? Path, long UnpackedBytes, string Name)
{
    /// <summary>Companion <c>.gzla</c> asset packs for Schema 4 installs; empty for non-split packages.</summary>
    public IReadOnlyList<InstallAsset> Assets { get; init; } = [];

    /// <summary>Original Store <c>.gzla</c> metadata kept so <c>reuse_invalid</c> can download a missing pack on demand.</summary>
    public IReadOnlyList<Store.StoreAsset> StoreAssets { get; init; } = [];

    /// <summary>Original local <c>.gzla</c> paths kept when <see cref="WithCardReuse"/> switches assets to <c>reuse: true</c>.</summary>
    public IReadOnlyList<InstallAsset> LocalAssetFallbacks { get; init; } = [];

    /// <summary>Unpacked bytes of assets reused in place on the card (0 when nothing is reused).</summary>
    public long ReusedBytes { get; init; }

    /// <summary>Unpacked bytes newly written during install, excluding in-place reused assets.</summary>
    public long NewUnpackedBytes => Math.Max(UnpackedBytes - ReusedBytes, Change.Size);

    public string Id => Change.Id!;
    public bool InInbox => Path is null;
    /// <summary>A service goes through the card's inbox, for the handheld to install; an app or runtime is installed on the card by this PC.</summary>
    public bool IsService => Change.Kind == "service";
    public bool IsRuntime => Change.Kind == "runtime";
    public bool IsSplit => Change.Assets.Count > 0 || Assets.Count > 0;

    /// <summary>Bytes added to <c>device/inbox/</c> when this change is staged from the host (0 when already in inbox).</summary>
    public long AddedInboxBytes => InInbox
        ? 0
        : Change.Size + Assets.Where(a => !a.Reuse && a.Source is not null).Sum(a => a.Size);

    /// <summary>Bytes in <c>device/inbox/</c> that the handheld frees after applying this install (code + staged <c>.gzla</c>s).</summary>
    public long InboxPackageBytes => Change.Size + Change.Assets.Where(a => a.File is not null).Sum(a => a.Size);

    /// <summary>
    /// Marks any asset pack whose exact content is already installed on <paramref name="card"/> as
    /// <c>reuse: true</c> (without sending a host <c>src</c>), keeping original local paths in
    /// <see cref="LocalAssetFallbacks"/> for instant fallback if <c>gizlet-card</c> returns <c>reuse_invalid</c>.
    /// </summary>
    public InstallSource WithCardReuse(CardInfo card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (Assets.Count == 0 || InInbox) return this;
        var anyReused = false;
        long reusedUnpacked = 0;
        var nextAssets = new List<InstallAsset>(Assets.Count);
        var nextInboxAssets = new List<InboxAsset>(Assets.Count);
        for (var i = 0; i < Assets.Count; i++)
        {
            var asset = Assets[i];
            var assetBytes = asset.UnpackedBytes > 0 ? asset.UnpackedBytes : asset.Size;
            if (asset.Reuse)
            {
                reusedUnpacked += assetBytes;
                nextAssets.Add(asset);
                nextInboxAssets.Add(new InboxAsset(asset.Name, asset.Mount, asset.Size, asset.Sha256, File: null, Reuse: true));
            }
            else if (card.CanReuseAsset(Id, asset.ToManifestAsset()))
            {
                anyReused = true;
                reusedUnpacked += assetBytes;
                nextAssets.Add(asset with { Source = null, Inbox = null, Reuse = true });
                nextInboxAssets.Add(new InboxAsset(asset.Name, asset.Mount, asset.Size, asset.Sha256, File: null, Reuse: true));
            }
            else
            {
                nextAssets.Add(asset);
                var existingInbox = i < Change.Assets.Count ? Change.Assets[i] : null;
                var file = existingInbox?.File ?? Packages.PackageManifest.AssetFileName(Id, asset.Name);
                nextInboxAssets.Add(new InboxAsset(asset.Name, asset.Mount, asset.Size, asset.Sha256, File: file, Reuse: false));
            }
        }
        if (!anyReused) return this;
        return this with
        {
            Change = Change with { Assets = nextInboxAssets, Raw = null },
            Assets = nextAssets,
            LocalAssetFallbacks = LocalAssetFallbacks.Count > 0 ? LocalAssetFallbacks : Assets,
            ReusedBytes = reusedUnpacked,
        };
    }

    /// <summary>Whether this install is a runtime matching <paramref name="spec"/> (ID or repo) with at least <paramref name="minVersion"/>.</summary>
    public bool MatchesRuntime(string spec, string? minVersion = null) =>
        IsRuntime
        && (string.Equals(Id, spec, StringComparison.OrdinalIgnoreCase)
            || (Change.Repo is { } repo && string.Equals(repo, spec, StringComparison.OrdinalIgnoreCase)))
        && (minVersion is null || GizletVersion.Compare(Change.Version ?? "", minVersion) >= 0);
}

/// <summary>A system update for a card: its signed release files in a local folder, or in the inbox already.</summary>
public sealed record SystemSource(string Tag, string? Directory, long Bytes)
{
    public PlanChange Change => new() { Op = PlanChange.System, Tag = Tag, Dir = PlanChange.SystemDirectory(Tag) };
}

/// <summary>What a pending change does to one app or service.</summary>
public enum Pending { None, Install, Update, Uninstall }

/// <summary>
/// What writing the changes does: the changes made on this PC (<see cref="Uninstall"/>, <see cref="Install"/>,
/// <see cref="Update"/>, <see cref="System"/>); the service and system changes already written to the card
/// and kept for the handheld (<see cref="OnCard"/>); the changes of the card's plan taken off it
/// (<see cref="TakenOff"/>); and the app changes the card's plan holds from an earlier write, which this
/// PC now makes itself when it writes (<see cref="Waiting"/>).
/// </summary>
public sealed record ChangeSummary(int Uninstall, int Install, int Update, bool System, int OnCard, int TakenOff, int Waiting)
{
    public bool AnyNew => Uninstall + Install + Update > 0 || System;

    /// <summary>Nothing changed here: writing only makes the app changes waiting on the card.</summary>
    public bool OnlyWaiting => !AnyNew && TakenOff == 0 && Waiting > 0;
}

/// <summary>Whether the changes fit: <see cref="Missing"/> is how many more bytes they need, 0 when they fit.</summary>
public sealed record SpaceCheck(long Adding, long Free, long Missing)
{
    public bool Fits => Missing <= 0;
}

/// <summary>
/// The changes the TF card page builds for one card. Apps are installed, updated and uninstalled on the
/// card by this PC (gizlet-card's <c>install</c> and <c>uninstall</c>), so the card is ready when it goes
/// back in the handheld; services and system updates go through its inbox (<c>plan.json</c>), which the
/// handheld applies at its next start. The changes pending on the card's plan come first: its service and
/// system changes are kept, and its app changes, written by an older desktop, are made by the next write
/// (from the package in the inbox). Those stay in the plan while the write makes them
/// (<see cref="WritingPlan"/>) and leave it only once made (<see cref="Plan"/>, <see cref="PlanKeeping"/>),
/// so a write that stops part-way leaves the rest for the handheld or the next write.
/// </summary>
public sealed class CardEditor
{
    /// <summary>Left free for the filesystem's own metadata and the handheld's bookkeeping.</summary>
    public const long Margin = 16L << 20;

    readonly List<PlanChange> uninstalls = [];
    readonly List<InstallSource> installs = [];
    readonly List<PlanChange> assetOps = [];
    readonly Dictionary<string, HashSet<string>> autoStagedRuntimes = new(StringComparer.Ordinal);
    readonly HashSet<string> manualInstalls = new(StringComparer.Ordinal);

    public CardEditor(CardInfo card)
    {
        Card = card;
        Existing = card.Plan;
        foreach (var change in card.Plan?.Changes ?? [])
        {
            switch (change.Op)
            {
                case PlanChange.Uninstall:
                    uninstalls.Add(change);
                    break;
                case PlanChange.Install:
                    var name = card.Packages.FirstOrDefault(p => p.Id == change.Id)?.Name ?? change.Id!;
                    // Its unpacked size as gizlet-card reads it from the package in the inbox; else its own size stands in.
                    var file = card.Inbox.FirstOrDefault(e => e.Name == change.File);
                    var unpacked = Math.Max(file?.UnpackedBytes ?? 0, change.Size);
                    var inboxAssets = new List<InstallAsset>(change.Assets.Count);
                    foreach (var asset in change.Assets)
                    {
                        long assetUnpacked = 0;
                        if (!asset.Reuse && asset.File is not null)
                        {
                            var assetEntry = card.Inbox.FirstOrDefault(e => e.Name == asset.File);
                            assetUnpacked = Math.Max(assetEntry?.UnpackedBytes ?? 0, asset.Size);
                            unpacked += assetUnpacked;
                        }
                        inboxAssets.Add(new InstallAsset(asset.Name, asset.Mount, asset.Size, asset.Sha256, Source: null, Inbox: asset.File, Reuse: asset.Reuse, UnpackedBytes: assetUnpacked));
                    }
                    installs.Add(new InstallSource(change, null, unpacked, name) { Assets = inboxAssets });
                    break;
                case PlanChange.AssetAdd or PlanChange.AssetRemove:
                    assetOps.Add(change);
                    break;
                case PlanChange.System when System is null:
                    var staged = card.Inbox.FirstOrDefault(e => e.Name == change.Dir);
                    System = new SystemSource(change.Tag!, null, staged?.Bytes ?? 0);
                    if (staged is not null) CardSystem = System;
                    break;
            }
        }
    }

    /// <summary>
    /// The editor for <paramref name="card"/>, whose boot partition has <paramref name="features"/> (or, for a
    /// card just written, its image's). On legacy 3-partition cards, apps are installed directly on p3 by
    /// <c>gizlet-card</c> unless the card has no profile yet and lacks <see cref="BootInfo.CardInstall"/>;
    /// because <c>gizlet-card</c> restricts file operations to <c>profiles/&lt;id&gt;/home/</c>, Gizlet OS
    /// reconciles <c>device/store/asset-rules.json</c> (schema 2) on the card's next boot or scan. On
    /// <c>storage-v2</c> cards (<see cref="BootInfo.StorageV2"/>), apps live on p4 (<c>GIZLETDATA</c> at
    /// <c>/media/tf1/apps/</c> with <c>payload.sqfs</c> for native binaries), so app changes go through the
    /// inbox (<see cref="AppsThroughInbox"/>) for the handheld to install onto <c>/media/tf1/apps/</c> and
    /// update <c>device/store/asset-rules.json</c> at its next start; <see cref="UserDataVolume"/> reconciles
    /// any mounted card <c>asset-rules.json</c> in memory without writing to the volume.
    /// </summary>
    public static CardEditor For(CardInfo card, IReadOnlySet<string> features)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(features);
        var storageV2 = features.Contains(BootInfo.StorageV2);
        return new CardEditor(card)
        {
            StorageV2 = storageV2,
            AppsThroughInbox = storageV2 || (card.BootProfile is null && !features.Contains(BootInfo.CardInstall)),
        };
    }

    /// <summary>
    /// After a write that stopped at an app: the card as it is now (its inbox written, the apps before
    /// that one made), with <paramref name="left"/>, the app changes not made, pending again, so writing
    /// again makes them. Routed as <see cref="For"/> routes them.
    /// </summary>
    public static CardEditor Resume(CardInfo card, IReadOnlySet<string> features, IEnumerable<AppChange> left)
    {
        ArgumentNullException.ThrowIfNull(left);
        var editor = For(card, features);
        foreach (var change in left)
        {
            if (change.Install is { } install) editor.Install(install);
            else if (editor.IsInstalled(change.Id)) editor.Uninstall(change.Id);
        }
        return editor;
    }

    /// <summary>
    /// After a write of <paramref name="written"/> that failed or was stopped at any step: the editor for
    /// <paramref name="card"/>, read again, with every change the write did not make still pending, so nothing
    /// chosen disappears and writing again goes on. Before its first <c>stage</c> finished nothing was made, and
    /// that <c>stage</c> may have changed the inbox part-way, so every change is put back as it was chosen
    /// (<see cref="Rebase"/>). After it, the inbox holds the write's services, system and plan, which the card
    /// now shows, and the app changes not made are pending again (<see cref="Resume"/>); those made are not.
    /// </summary>
    public static CardEditor AfterFailedWrite(CardEditor written, CardInfo card, IReadOnlySet<string> features, CardWriteState state)
    {
        ArgumentNullException.ThrowIfNull(written);
        ArgumentNullException.ThrowIfNull(state);
        if (!state.InboxWritten) return Rebase(written, card, features);
        var made = state.Made.Select(d => d.Change.Id).ToHashSet(StringComparer.Ordinal);
        return Resume(card, features, written.Apps.Where(change => !made.Contains(change.Id)));
    }

    /// <summary>
    /// The changes of <paramref name="old"/> not written yet, on <paramref name="card"/> read again: what the
    /// card's plan has pending comes first, new installs included, so what was undone stays undone; then the
    /// changes made here. Routed as <see cref="For"/> routes them.
    /// </summary>
    public static CardEditor Rebase(CardEditor old, CardInfo card, IReadOnlySet<string> features)
    {
        ArgumentNullException.ThrowIfNull(old);
        var rebased = For(card, features);
        foreach (var id in card.Packages.Select(p => p.Id).Concat(old.Installs.Select(i => i.Id)).Concat(rebased.Installs.Select(i => i.Id)).Distinct().ToList()) rebased.Undo(id);
        foreach (var uninstall in old.Uninstalls.Where(u => card.Packages.Any(p => p.Id == u.Id))) rebased.Uninstall(uninstall.Id!);
        foreach (var install in old.Installs) rebased.Install(install);
        rebased.SetSystem(old.System);
        return rebased;
    }

    public CardInfo Card { get; }
    public InboxPlan? Existing { get; }
    public IReadOnlyList<PlanChange> Uninstalls => uninstalls;
    public IReadOnlyList<InstallSource> Installs => installs;
    /// <summary>Pending Inbox Schema 3 <c>asset_add</c> / <c>asset_remove</c> operations read from the card's plan that are not superseded by an uninstall or replacement.</summary>
    public IReadOnlyList<PlanChange> AssetOps => ActiveAssetOps.ToList();
    public SystemSource? System { get; private set; }

    /// <summary>
    /// The system update the card's plan holds, its release files in the inbox: pending until undone, and
    /// put back as it is (kept, nothing copied) whether or not this PC has that release.
    /// </summary>
    public SystemSource? CardSystem { get; }

    /// <summary>The card's plan cannot be read whole (<see cref="CardInfo.PlanUnreadable"/>): nothing may be written over it.</summary>
    public bool Blocked => Card.PlanUnreadable;

    bool CardSupportsSplitInbox => Card.SupportsSplitInbox || (StorageV2 && Card.Device is null);
    bool CardSupportsInboxV3 => Card.SupportsInboxV3 || (StorageV2 && Card.Device is null);

    /// <summary>
    /// Whether any change going through <c>device/inbox/plan.json</c> requires an Inbox schema newer
    /// than what the card's Gizlet OS supports (<c>inbox &lt; 2</c> for split installs or <c>inbox &lt; 3</c>
    /// for <c>asset_add</c>/<c>asset_remove</c>).
    /// </summary>
    public bool NeedsInboxUpgrade =>
        (!CardSupportsSplitInbox && WritingChanges.Any(c => c.Op == PlanChange.Install && c.Assets.Count > 0))
        || (!CardSupportsInboxV3 && WritingChanges.Any(c => c.Op is PlanChange.AssetAdd or PlanChange.AssetRemove));

    public bool IsInstalled(string id) => Card.Packages.Any(p => p.Id == id);

    public Pending PendingFor(string id) =>
        uninstalls.Any(c => c.Id == id) ? Pending.Uninstall
        : installs.Any(i => i.Id == id) ? (IsInstalled(id) ? Pending.Update : Pending.Install)
        : Pending.None;

    public InstallSource? InstallOf(string id) => installs.FirstOrDefault(i => i.Id == id);

    static bool IsService(PlanChange change) => change.Kind == "service";

    /// <summary>Whether the card's system declares <see cref="BootInfo.StorageV2"/> (TF1 4-partition storage layout).</summary>
    public bool StorageV2 { get; init; }

    /// <summary>
    /// App changes go through the inbox, as services do, for the handheld to make at its next start, instead
    /// of being made on the card by this PC: for <c>storage-v2</c> cards (where apps live on p4
    /// <c>GIZLETDATA</c>) or for a card without a profile whose system predates <see cref="BootInfo.CardInstall"/>.
    /// </summary>
    public bool AppsThroughInbox { get; init; }

    bool ThroughInbox(PlanChange change) => AppsThroughInbox || IsService(change);

    bool ThroughInbox(InstallSource install) => AppsThroughInbox || install.IsService;

    /// <summary>The change pending for <paramref name="id"/> is the one the card's plan holds, not one made on this PC.</summary>
    bool FromCard(string id) => installs.FirstOrDefault(i => i.Id == id) is { } install
        ? install.InInbox
        : uninstalls.Any(c => c.Id == id) && (Existing?.Changes.Any(c => c.Op == PlanChange.Uninstall && c.Id == id) ?? false);

    /// <summary>The change pending for <paramref name="id"/> goes through the inbox: a service's, or any with <see cref="AppsThroughInbox"/>.</summary>
    bool InboxChange(string id) => installs.FirstOrDefault(i => i.Id == id) is { } install
        ? ThroughInbox(install)
        : uninstalls.FirstOrDefault(c => c.Id == id) is { } uninstall && ThroughInbox(uninstall);

    /// <summary>
    /// Whether the change pending for <paramref name="id"/> is one the card's plan already holds for the
    /// handheld (a service's, or any app's with <see cref="AppsThroughInbox"/>): written to the card, waiting
    /// for its next start, not made on this PC. A change replaced here is not, nor is an app change this PC
    /// makes itself (<see cref="Waiting"/>).
    /// </summary>
    public bool OnCard(string id) => FromCard(id) && InboxChange(id);

    /// <summary>
    /// Whether the change pending for <paramref name="id"/> is an app change the card's plan holds from an
    /// earlier write that this PC makes itself: the next write makes it on the card, from the package in the inbox.
    /// </summary>
    public bool Waiting(string id) => FromCard(id) && !InboxChange(id);

    /// <summary>The system update pending is the one the card's plan holds, its files kept in the inbox.</summary>
    public bool SystemOnCard => System is { Directory: null };

    IEnumerable<string> PendingIds => uninstalls.Select(c => c.Id!).Concat(installs.Select(i => i.Id));

    bool IsAssetOpSuperseded(PlanChange op) =>
        op.Id is { } id
        && (uninstalls.Any(c => c.Id == id)
            || installs.Any(i => i.Id == id && !i.InInbox));

    IEnumerable<PlanChange> ActiveAssetOps => assetOps.Where(op => !IsAssetOpSuperseded(op));

    /// <summary>What writing the changes does, telling the changes made here from those already on the card.</summary>
    public ChangeSummary Summary
    {
        get
        {
            var activeAssets = ActiveAssetOps.ToList();
            var onCard = PendingIds.Count(OnCard) + activeAssets.Count + (SystemOnCard ? 1 : 0);
            var waiting = PendingIds.Count(Waiting);
            var takenOff = (Existing?.Changes ?? []).Count(c =>
                c.Op == PlanChange.System ? System is null
                : c.Op is PlanChange.AssetAdd or PlanChange.AssetRemove ? !activeAssets.Any(a => a.SameAs(c))
                : PendingFor(c.Id!) == Pending.None);
            return new ChangeSummary(
                uninstalls.Count(c => !FromCard(c.Id!)),
                installs.Count(i => !i.InInbox && !IsInstalled(i.Id)),
                installs.Count(i => !i.InInbox && IsInstalled(i.Id)),
                System is { Directory: not null },
                onCard,
                takenOff,
                waiting);
        }
    }

    /// <summary>Uninstalls an installed app or service, instead of anything else pending for it.</summary>
    public void Uninstall(string id)
    {
        Undo(id);
        var package = Card.Packages.FirstOrDefault(p => p.Id == id) ?? throw new GizletException(GizletError.AppNotInstalled, id);
        uninstalls.Add(new PlanChange { Op = PlanChange.Uninstall, Id = id, Kind = package.Kind });
    }

    /// <summary>Installs or updates a package, instead of anything else pending for its ID.</summary>
    public void Install(InstallSource source) => Install(source, []);

    /// <summary>
    /// Installs or updates <paramref name="source"/> together with any required <paramref name="runtimes"/>
    /// that are not already staged at the same or newer version; runtimes auto-staged for consumers are
    /// removed when every consumer is undone.
    /// </summary>
    public void Install(InstallSource source, IEnumerable<InstallSource> runtimes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(runtimes);
        if (source.Change is not { Op: PlanChange.Install, Valid: true }) throw new ArgumentException("Not an install change", nameof(source));
        var runtimeList = runtimes.ToList();
        foreach (var runtime in runtimeList)
        {
            if (runtime.Change is not { Op: PlanChange.Install, Valid: true }) throw new ArgumentException("Not an install change", nameof(runtimes));
        }
        Undo(source.Id);
        foreach (var runtime in runtimeList)
        {
            if (string.Equals(runtime.Id, source.Id, StringComparison.Ordinal)) continue;
            var isManual = manualInstalls.Contains(runtime.Id);
            var existing = InstallOf(runtime.Id);
            if (existing is not null && GizletVersion.Compare(existing.Change.Version ?? "", runtime.Change.Version ?? "") >= 0)
            {
                if (!isManual) RecordAutoStaged(runtime.Id, source.Id);
                continue;
            }
            if (!isManual) RecordAutoStaged(runtime.Id, source.Id);
            uninstalls.RemoveAll(c => c.Id == runtime.Id);
            installs.RemoveAll(i => i.Id == runtime.Id);
            installs.Add(runtime);
        }
        manualInstalls.Add(source.Id);
        installs.Add(source);
    }

    void RecordAutoStaged(string runtimeId, string consumerId)
    {
        if (!autoStagedRuntimes.TryGetValue(runtimeId, out var consumers))
        {
            consumers = new HashSet<string>(StringComparer.Ordinal);
            autoStagedRuntimes[runtimeId] = consumers;
        }
        consumers.Add(consumerId);
    }

    /// <summary>Updates the pending change metadata of an already-staged install without dropping its tracked runtime dependencies.</summary>
    public void UpdateChange(string id, PlanChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var index = installs.FindIndex(i => i.Id == id);
        if (index < 0) return;
        installs[index] = installs[index] with { Change = change };
    }

    /// <summary>Drops whatever is pending for <paramref name="id"/>, and any auto-staged runtimes left without a consumer.</summary>
    public void Undo(string id)
    {
        var queue = new Queue<string>();
        queue.Enqueue(id);
        manualInstalls.Remove(id);
        autoStagedRuntimes.Remove(id);
        while (queue.TryDequeue(out var dropping))
        {
            uninstalls.RemoveAll(c => c.Id == dropping);
            installs.RemoveAll(i => i.Id == dropping);
            foreach (var (runtimeId, consumers) in autoStagedRuntimes.ToList())
            {
                if (consumers.Remove(dropping) && consumers.Count == 0)
                {
                    autoStagedRuntimes.Remove(runtimeId);
                    queue.Enqueue(runtimeId);
                }
            }
        }
    }

    public void SetSystem(SystemSource? system) => System = system;

    /// <summary>Uninstalls, installs and updates, and whether the system is updated.</summary>
    public (int Uninstall, int Install, int Update, bool System) Counts =>
        (uninstalls.Count, installs.Count(i => !IsInstalled(i.Id)), installs.Count(i => IsInstalled(i.Id)), System is not null);

    public bool Any => uninstalls.Count > 0 || installs.Count > 0 || ActiveAssetOps.Any() || System is not null;

    static bool IsRuntime(PlanChange change) => change.Kind == "runtime";
    static bool IsRuntime(InstallSource install) => install.IsRuntime;

    /// <summary>
    /// The app and runtime changes this PC makes on the card, one at a time, in order:
    /// non-runtime uninstalls, runtime uninstalls, runtime installs/updates, then other installs/updates.
    /// </summary>
    public IReadOnlyList<AppChange> Apps =>
    [
        .. uninstalls.Where(c => !ThroughInbox(c) && !IsRuntime(c)).Select(ToUninstall),
        .. uninstalls.Where(c => !ThroughInbox(c) && IsRuntime(c)).Select(ToUninstall),
        .. installs.Where(i => !ThroughInbox(i) && IsRuntime(i)).Select(ToInstall),
        .. installs.Where(i => !ThroughInbox(i) && !IsRuntime(i)).Select(ToInstall),
    ];

    AppChange ToUninstall(PlanChange c) =>
        new(Pending.Uninstall, c.Id!, Card.Packages.FirstOrDefault(p => p.Id == c.Id)?.Name ?? c.Id!, null, c.Kind ?? "app");

    AppChange ToInstall(InstallSource i) =>
        new(IsInstalled(i.Id) ? Pending.Update : Pending.Install, i.Id, i.Name, i, i.Change.Kind ?? "app");

    /// <summary>
    /// The plan's changes, in the order the handheld makes them (non-runtime uninstalls, runtime uninstalls,
    /// runtime installs, other installs, the system): the services' and the system's, and the app changes
    /// waiting from an older desktop that <paramref name="keep"/> names.
    /// </summary>
    IReadOnlyList<PlanChange> PlanChanges(Func<string, bool> keep) =>
    [
        .. uninstalls.Where(c => !IsRuntime(c) && (ThroughInbox(c) || (Waiting(c.Id!) && keep(c.Id!)))),
        .. uninstalls.Where(c => IsRuntime(c) && (ThroughInbox(c) || (Waiting(c.Id!) && keep(c.Id!)))),
        .. installs.Where(i => IsRuntime(i) && (ThroughInbox(i) || (Waiting(i.Id) && keep(i.Id)))).Select(i => i.Change),
        .. installs.Where(i => !IsRuntime(i) && (ThroughInbox(i) || (Waiting(i.Id) && keep(i.Id)))).Select(i => i.Change),
        .. ActiveAssetOps,
        .. System is { } system ? [system.Change] : Array.Empty<PlanChange>(),
    ];

    /// <summary>The changes the inbox's plan holds once the write is done, in the order the handheld makes them: services, then the system.</summary>
    public IReadOnlyList<PlanChange> InboxChanges => PlanChanges(_ => false);

    /// <summary>The plan's changes while the write runs: <see cref="InboxChanges"/> and the app changes waiting from an older desktop, until they are made.</summary>
    public IReadOnlyList<PlanChange> WritingChanges => PlanChanges(_ => true);

    /// <summary>
    /// Whether the write begins with <c>stage</c>: the plan it keeps while it runs (<see cref="WritingChanges"/>)
    /// differs from the card's, or a file goes into the inbox.
    /// </summary>
    public bool InboxChanged
    {
        get
        {
            var existing = Existing?.Changes ?? [];
            var now = WritingChanges;
            if (existing.Count != now.Count) return true;
            if (installs.Any(i => ThroughInbox(i) && !i.InInbox) || System is { Directory: not null }) return true;
            return !existing.Zip(now).All(pair => pair.First.SameAs(pair.Second));
        }
    }

    /// <summary>Whether the write ends with <c>stage</c>: app changes waiting from an older desktop leave the plan once made.</summary>
    public bool DropsWaiting => PendingIds.Any(Waiting);

    /// <summary>Whether writing would change what the card holds now: any app change is made by writing.</summary>
    public bool Changed => Apps.Count > 0 || InboxChanged;

    /// <summary>The plan to leave on the card once the write is done, with the service and system changes only, or null when none is pending, which removes the card's.</summary>
    public InboxPlan? Plan(string from, DateTimeOffset now) => PlanOf(InboxChanges, from, now);

    /// <summary>The plan the write's first <c>stage</c> writes: it keeps the app changes waiting from an older desktop until they are made.</summary>
    public InboxPlan? WritingPlan(string from, DateTimeOffset now) => PlanOf(WritingChanges, from, now);

    /// <summary>After a write stopped part-way: the plan with the app changes waiting from an older desktop that <paramref name="notMade"/> names, and no others.</summary>
    public InboxPlan? PlanKeeping(IEnumerable<string> notMade, string from, DateTimeOffset now)
    {
        var left = notMade.ToHashSet(StringComparer.Ordinal);
        return PlanOf(PlanChanges(left.Contains), from, now);
    }

    static InboxPlan? PlanOf(IReadOnlyList<PlanChange> changes, string from, DateTimeOffset now) => changes.Count > 0
        ? new InboxPlan
        {
            Id = InboxPlan.NewId(now),
            From = from,
            Created = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", global::System.Globalization.CultureInfo.InvariantCulture),
            Changes = changes,
        }
        : null;

    /// <summary>
    /// What <c>stage</c> writes with <paramref name="plan"/>: every package and the system folder it names,
    /// copied from this PC, or kept (no source) when they are in the inbox already as a change read from the
    /// card. Whatever it does not name is deleted, so a waiting app's package stays while a plan names it.
    /// </summary>
    public StageRequest Stage(InboxPlan? plan)
    {
        if (plan is not null && plan.EffectiveSchema >= InboxPlan.AssetOpsSchema && !CardSupportsInboxV3)
            throw new GizletException(GizletError.CardInboxUpgradeRequired, Card.Device?.Launcher ?? "");
        if (plan is not null && plan.EffectiveSchema >= InboxPlan.SplitSchema && !CardSupportsSplitInbox)
            throw new GizletException(GizletError.CardInboxUpgradeRequired, Card.Device?.Launcher ?? "");
        var changes = plan?.Changes ?? [];
        var files = new List<StageFile>();
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change.Op == PlanChange.Install)
            {
                var install = InstallOf(change.Id!) ?? throw new ArgumentException($"The plan installs {change.Id}, which is not pending", nameof(plan));
                if (seenFiles.Add(install.Change.File!))
                    files.Add(new StageFile(install.Change.File!, install.Path, install.Change.Size, install.Change.Sha256!));
                foreach (var asset in install.Change.Assets)
                {
                    if (asset.File is null || !seenFiles.Add(asset.File)) continue;
                    var sourceAsset = install.Assets.FirstOrDefault(a => string.Equals(a.Name, asset.Name, StringComparison.Ordinal));
                    var hostSource = install.InInbox ? null : sourceAsset?.Source;
                    files.Add(new StageFile(asset.File, hostSource, asset.Size, asset.Sha256));
                }
            }
            else if (change.Op == PlanChange.AssetAdd && change.File is not null && seenFiles.Add(change.File))
            {
                files.Add(new StageFile(change.File, Source: null, change.Size, change.Sha256!.ToLowerInvariant()));
            }
        }
        var dirs = System is { } system && changes.Any(c => c.Op == PlanChange.System)
            ? new List<StageDirectory> { new(system.Change.Dir!, system.Directory, system.Bytes) }
            : [];
        return new StageRequest(plan, files, dirs);
    }

    /// <summary>
    /// What a <c>stage</c> after the write's first one writes with <paramref name="plan"/>: the same entries,
    /// every one kept from the inbox, where the first <c>stage</c> put it or where it already was, so no file of
    /// this PC is read again (one moved meanwhile cannot fail it).
    /// </summary>
    public StageRequest StageKept(InboxPlan? plan)
    {
        var stage = Stage(plan);
        return stage with
        {
            Files = stage.Files.Select(f => f with { Source = null }).ToList(),
            Directories = stage.Directories.Select(d => d with { Source = null }).ToList(),
        };
    }

    /// <summary>The inbox entries a plan of <paramref name="changes"/> names: what <c>stage</c> with it keeps.</summary>
    static HashSet<string> Named(IEnumerable<PlanChange> changes)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in changes)
        {
            if (c.Op == PlanChange.Install)
            {
                if (c.File is not null) set.Add(c.File);
                foreach (var asset in c.Assets)
                {
                    if (asset.File is not null) set.Add(asset.File);
                }
            }
            else if (c.Op == PlanChange.AssetAdd && c.File is not null)
            {
                set.Add(c.File);
            }
            else if (c.Op == PlanChange.System && c.Dir is not null)
            {
                set.Add(c.Dir);
            }
        }
        return set;
    }

    /// <summary>The bytes the new service packages (including staged <c>.gzla</c> packs) and system update add to the inbox.</summary>
    public long InboxAdding => installs.Where(i => ThroughInbox(i) && !i.InInbox).Sum(i => i.AddedInboxBytes) + (System is { Directory: not null } s ? s.Bytes : 0);

    /// <summary>The bytes writing adds: the inbox's new files and every app's newly written unpacked bytes.</summary>
    public long Adding => InboxAdding + installs.Where(i => !ThroughInbox(i)).Sum(i => i.NewUnpackedBytes);

    /// <summary>
    /// Whether the changes fit on the card, counted as they are made. First the inbox, when the write begins
    /// with <c>stage</c>: its new files are copied while everything there now is still there, and only then
    /// is what the plan no longer names deleted. Then this PC's app changes: each uninstall frees its
    /// installed folder; each install needs its unpacked size beside the version it replaces, which is freed
    /// after. Then, when the write ends with <c>stage</c>, the packages of the older desktop's app changes
    /// it made, and anything else the plan does not name, are deleted. Then the handheld's, at its next start:
    /// service uninstalls and installs the same way, each package freed once installed, and the system
    /// update, which needs its files again. Leftovers in the inbox count as freed only when this write runs
    /// <c>stage</c>; otherwise the handheld deletes them at its next start, after the apps were made.
    /// </summary>
    public SpaceCheck Space()
    {
        var staged = Card.Staged.ToList();
        var first = InboxChanged ? staged.Where(e => !Named(WritingChanges).Contains(e.Name)).Sum(e => e.Bytes) : 0;
        var staging = Card.FreeBytes - InboxAdding;
        var free = staging + first;
        var lowest = Math.Min(staging, free);
        foreach (var uninstall in uninstalls.Where(c => !ThroughInbox(c) && !IsRuntime(c))) free += Card.InstalledBytes(uninstall.Id!);
        foreach (var uninstall in uninstalls.Where(c => !ThroughInbox(c) && IsRuntime(c))) free += Card.InstalledBytes(uninstall.Id!);
        long FreedBytes(InstallSource install) =>
            install.Assets.Any(a => a.Reuse && a.UnpackedBytes <= 0)
                ? 0
                : Math.Max(0, Card.InstalledBytes(install.Id) - install.ReusedBytes);
        foreach (var install in installs.Where(i => !ThroughInbox(i) && IsRuntime(i)))
        {
            var tempNeeded = install.NewUnpackedBytes;
            lowest = Math.Min(lowest, free - tempNeeded);
            free += FreedBytes(install) - tempNeeded;
        }
        foreach (var install in installs.Where(i => !ThroughInbox(i) && !IsRuntime(i)))
        {
            var tempNeeded = install.NewUnpackedBytes;
            lowest = Math.Min(lowest, free - tempNeeded);
            free += FreedBytes(install) - tempNeeded;
        }
        if (DropsWaiting) free += staged.Where(e => !Named(InboxChanges).Contains(e.Name)).Sum(e => e.Bytes) - first;
        var splitUserData = StorageV2 && Card.UserDataFreeBytes is not null;
        var userFree = Card.UserDataFreeBytes ?? 0;
        var lowestUser = userFree;
        foreach (var uninstall in uninstalls.Where(c => ThroughInbox(c) && !IsRuntime(c)))
        {
            if (splitUserData && !IsService(uninstall)) userFree += Card.InstalledBytes(uninstall.Id!);
            else free += Card.InstalledBytes(uninstall.Id!);
        }
        foreach (var uninstall in uninstalls.Where(c => ThroughInbox(c) && IsRuntime(c))) free += Card.InstalledBytes(uninstall.Id!);
        foreach (var install in installs.Where(i => ThroughInbox(i) && IsRuntime(i)))
        {
            var tempNeeded = install.NewUnpackedBytes;
            lowest = Math.Min(lowest, free - tempNeeded);
            free += install.InboxPackageBytes + FreedBytes(install) - tempNeeded;
        }
        foreach (var install in installs.Where(i => ThroughInbox(i) && !IsRuntime(i)))
        {
            var tempNeeded = install.NewUnpackedBytes;
            if (splitUserData && !install.IsService)
            {
                // On 4-partition storage-v2 cards, the .gzl stays in p3 inbox while the app unpacks onto p4 GIZLETDATA.
                lowestUser = Math.Min(lowestUser, userFree - tempNeeded);
                userFree += FreedBytes(install) - tempNeeded;
                free += install.InboxPackageBytes;
            }
            else
            {
                lowest = Math.Min(lowest, free - tempNeeded);
                free += install.InboxPackageBytes + FreedBytes(install) - tempNeeded;
            }
        }
        foreach (var op in ActiveAssetOps)
        {
            if (op.Op != PlanChange.AssetAdd || op.File is null) continue;
            var entry = Card.Inbox.FirstOrDefault(e => e.Name == op.File);
            var unpacked = Math.Max(entry?.UnpackedBytes ?? 0, op.Size);
            if (splitUserData)
            {
                lowestUser = Math.Min(lowestUser, userFree - unpacked);
                userFree -= unpacked;
                free += op.Size;
            }
            else
            {
                lowest = Math.Min(lowest, free - unpacked);
                free += op.Size - unpacked;
            }
        }
        if (System is { } system)
        {
            lowest = Math.Min(lowest, free - system.Bytes);
        }
        var missingSystem = Math.Max(0, Margin - lowest);
        var missingUser = splitUserData ? Math.Max(0, Margin - lowestUser) : 0;
        var reportedFree = splitUserData ? Math.Min(Card.FreeBytes, Card.UserDataFreeBytes!.Value) : Card.FreeBytes;
        return new SpaceCheck(Adding, reportedFree, Math.Max(missingSystem, missingUser));
    }
}
