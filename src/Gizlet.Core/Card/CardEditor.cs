namespace Gizlet.Core.Card;

/// <summary>A package to install on a card: in the inbox already (<see cref="Path"/> null), cached, or a local file.</summary>
public sealed record InstallSource(PlanChange Change, string? Path, long UnpackedBytes, string Name)
{
    public string Id => Change.Id!;
    public bool InInbox => Path is null;
    /// <summary>A service goes through the card's inbox, for the handheld to install; an app is installed on the card by this PC.</summary>
    public bool IsService => Change.Kind == "service";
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
/// (from the package in the inbox) and dropped from the plan.
/// </summary>
public sealed class CardEditor
{
    /// <summary>Left free for the filesystem's own metadata and the handheld's bookkeeping.</summary>
    public const long Margin = 16L << 20;

    readonly List<PlanChange> uninstalls = [];
    readonly List<InstallSource> installs = [];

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
                    installs.Add(new InstallSource(change, null, Math.Max(file?.UnpackedBytes ?? 0, change.Size), name));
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
    /// After a write that stopped at an app: the card as it is now (its inbox written, the apps before
    /// that one made), with <paramref name="left"/>, the app changes not made, pending again, so writing
    /// again makes them.
    /// </summary>
    public static CardEditor Resume(CardInfo card, IEnumerable<AppChange> left)
    {
        var editor = new CardEditor(card);
        foreach (var change in left)
        {
            if (change.Install is { } install) editor.Install(install);
            else if (editor.IsInstalled(change.Id)) editor.Uninstall(change.Id);
        }
        return editor;
    }

    public CardInfo Card { get; }
    public InboxPlan? Existing { get; }
    public IReadOnlyList<PlanChange> Uninstalls => uninstalls;
    public IReadOnlyList<InstallSource> Installs => installs;
    public SystemSource? System { get; private set; }

    /// <summary>
    /// The system update the card's plan holds, its release files in the inbox: pending until undone, and
    /// put back as it is (kept, nothing copied) whether or not this PC has that release.
    /// </summary>
    public SystemSource? CardSystem { get; }

    /// <summary>The card's plan cannot be read whole (<see cref="CardInfo.PlanUnreadable"/>): nothing may be written over it.</summary>
    public bool Blocked => Card.PlanUnreadable;

    public bool IsInstalled(string id) => Card.Packages.Any(p => p.Id == id);

    public Pending PendingFor(string id) =>
        uninstalls.Any(c => c.Id == id) ? Pending.Uninstall
        : installs.Any(i => i.Id == id) ? (IsInstalled(id) ? Pending.Update : Pending.Install)
        : Pending.None;

    public InstallSource? InstallOf(string id) => installs.FirstOrDefault(i => i.Id == id);

    static bool IsService(PlanChange change) => change.Kind == "service";

    /// <summary>The change pending for <paramref name="id"/> is the one the card's plan holds, not one made on this PC.</summary>
    bool FromCard(string id) => installs.FirstOrDefault(i => i.Id == id) is { } install
        ? install.InInbox
        : uninstalls.Any(c => c.Id == id) && (Existing?.Changes.Any(c => c.Op == PlanChange.Uninstall && c.Id == id) ?? false);

    bool ServiceChange(string id) => installs.FirstOrDefault(i => i.Id == id) is { } install
        ? install.IsService
        : uninstalls.FirstOrDefault(c => c.Id == id) is { } uninstall && IsService(uninstall);

    /// <summary>
    /// Whether the change pending for <paramref name="id"/> is a service change the card's plan already holds:
    /// written to the card, waiting for the handheld's next start, not made on this PC. A change replaced here
    /// is not, nor is an app change, which this PC makes itself (<see cref="Waiting"/>).
    /// </summary>
    public bool OnCard(string id) => FromCard(id) && ServiceChange(id);

    /// <summary>
    /// Whether the change pending for <paramref name="id"/> is an app change the card's plan holds from an
    /// earlier write: the next write makes it on the card, from the package in the inbox.
    /// </summary>
    public bool Waiting(string id) => FromCard(id) && !ServiceChange(id);

    /// <summary>The system update pending is the one the card's plan holds, its files kept in the inbox.</summary>
    public bool SystemOnCard => System is { Directory: null };

    IEnumerable<string> PendingIds => uninstalls.Select(c => c.Id!).Concat(installs.Select(i => i.Id));

    /// <summary>What writing the changes does, telling the changes made here from those already on the card.</summary>
    public ChangeSummary Summary
    {
        get
        {
            var onCard = PendingIds.Count(OnCard) + (SystemOnCard ? 1 : 0);
            var waiting = PendingIds.Count(Waiting);
            var takenOff = (Existing?.Changes ?? []).Count(c => c.Op == PlanChange.System ? System is null : PendingFor(c.Id!) == Pending.None);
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
    public void Install(InstallSource source)
    {
        if (source.Change is not { Op: PlanChange.Install, Valid: true }) throw new ArgumentException("Not an install change", nameof(source));
        Undo(source.Id);
        installs.Add(source);
    }

    /// <summary>Drops whatever is pending for <paramref name="id"/>.</summary>
    public void Undo(string id)
    {
        uninstalls.RemoveAll(c => c.Id == id);
        installs.RemoveAll(i => i.Id == id);
    }

    public void SetSystem(SystemSource? system) => System = system;

    /// <summary>Uninstalls, installs and updates, and whether the system is updated.</summary>
    public (int Uninstall, int Install, int Update, bool System) Counts =>
        (uninstalls.Count, installs.Count(i => !IsInstalled(i.Id)), installs.Count(i => IsInstalled(i.Id)), System is not null);

    public bool Any => uninstalls.Count > 0 || installs.Count > 0 || System is not null;

    /// <summary>
    /// The app changes this PC makes on the card, one at a time, in the order the handheld would: every
    /// uninstall, then every install and update.
    /// </summary>
    public IReadOnlyList<AppChange> Apps =>
    [
        .. uninstalls.Where(c => !IsService(c)).Select(c => new AppChange(Pending.Uninstall, c.Id!, Card.Packages.FirstOrDefault(p => p.Id == c.Id)?.Name ?? c.Id!, null)),
        .. installs.Where(i => !i.IsService).Select(i => new AppChange(IsInstalled(i.Id) ? Pending.Update : Pending.Install, i.Id, i.Name, i)),
    ];

    /// <summary>The changes the inbox's plan holds, in the order the handheld makes them: services, then the system.</summary>
    public IReadOnlyList<PlanChange> InboxChanges =>
        [.. uninstalls.Where(IsService), .. installs.Where(i => i.IsService).Select(i => i.Change), .. System is { } system ? [system.Change] : Array.Empty<PlanChange>()];

    /// <summary>Whether the card's inbox must be written: its plan changes, or a file goes into it.</summary>
    public bool InboxChanged
    {
        get
        {
            var existing = Existing?.Changes ?? [];
            var now = InboxChanges;
            if (existing.Count != now.Count) return true;
            if (installs.Any(i => i.IsService && !i.InInbox) || System is { Directory: not null }) return true;
            return !existing.Zip(now).All(pair => pair.First.SameAs(pair.Second));
        }
    }

    /// <summary>Whether writing would change what the card holds now: any app change is made by writing.</summary>
    public bool Changed => Apps.Count > 0 || InboxChanged;

    /// <summary>The plan to write, with the service and system changes only, or null when none is pending, which removes the card's.</summary>
    public InboxPlan? Plan(string from, DateTimeOffset now) => InboxChanges is { Count: > 0 } changes
        ? new InboxPlan
        {
            Id = InboxPlan.NewId(now),
            From = from,
            Created = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", global::System.Globalization.CultureInfo.InvariantCulture),
            Changes = changes,
        }
        : null;

    /// <summary>
    /// What <c>stage</c> writes: every service package and the system folder the plan names, copied from
    /// this PC, or kept (no source) when they are in the inbox already as a change read from the card. An
    /// app the card's plan held is dropped from the plan but its package kept, for <c>install</c> to take it
    /// from the inbox right after.
    /// </summary>
    public StageRequest Stage(InboxPlan? plan) => new(
        plan,
        [
            .. installs.Where(i => i.IsService).Select(i => new StageFile(i.Change.File!, i.Path, i.Change.Size, i.Change.Sha256!)),
            .. installs.Where(i => !i.IsService && i.InInbox).Select(i => new StageFile(i.Change.File!, null, i.Change.Size, i.Change.Sha256!)),
        ],
        System is { } system ? [new StageDirectory(system.Change.Dir!, system.Directory, system.Bytes)] : []);

    /// <summary>The bytes the new service packages and system update add to the inbox.</summary>
    public long InboxAdding => installs.Where(i => i.IsService && !i.InInbox).Sum(i => i.Change.Size) + (System is { Directory: not null } s ? s.Bytes : 0);

    /// <summary>The bytes writing adds: the inbox's new files and every app installed, unpacked.</summary>
    public long Adding => InboxAdding + installs.Where(i => !i.IsService).Sum(i => i.UnpackedBytes);

    /// <summary>
    /// Whether the changes fit on the card, counted as they are made. First the inbox: its new files are
    /// copied while everything there now is still there (<c>stage</c> deletes what it no longer names only
    /// after). Then this PC's app changes: each uninstall frees its installed folder; each install needs its
    /// unpacked size beside the version it replaces, which is freed after. Then the handheld's, at its next
    /// start: service uninstalls and installs the same way, each package freed once installed, and the system
    /// update, which needs its files again.
    /// </summary>
    public SpaceCheck Space()
    {
        var named = Stage(null).Files.Select(f => f.Name).Concat(System is { } s ? [s.Change.Dir!] : []).ToHashSet(StringComparer.Ordinal);
        var freed = Card.Staged.Where(e => !named.Contains(e.Name)).Sum(e => e.Bytes);
        var staging = Card.FreeBytes - InboxAdding;
        var free = staging + freed;
        var lowest = Math.Min(staging, free);
        foreach (var uninstall in uninstalls.Where(c => !IsService(c))) free += Card.InstalledBytes(uninstall.Id!);
        foreach (var install in installs.Where(i => !i.IsService))
        {
            lowest = Math.Min(lowest, free - install.UnpackedBytes);
            free += Card.InstalledBytes(install.Id) - install.UnpackedBytes;
        }
        foreach (var uninstall in uninstalls.Where(IsService)) free += Card.InstalledBytes(uninstall.Id!);
        foreach (var install in installs.Where(i => i.IsService))
        {
            lowest = Math.Min(lowest, free - install.UnpackedBytes);
            free += install.Change.Size + Card.InstalledBytes(install.Id) - install.UnpackedBytes;
        }
        if (System is { } system)
        {
            lowest = Math.Min(lowest, free - system.Bytes);
        }
        return new SpaceCheck(Adding, Card.FreeBytes, Math.Max(0, Margin - lowest));
    }
}
