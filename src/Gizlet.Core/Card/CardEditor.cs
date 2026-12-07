namespace Gizlet.Core.Card;

/// <summary>A package to install on a card: in the inbox already (<see cref="Path"/> null), cached, or a local file.</summary>
public sealed record InstallSource(PlanChange Change, string? Path, long UnpackedBytes, string Name)
{
    public string Id => Change.Id!;
    public bool InInbox => Path is null;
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
/// <see cref="Update"/>, <see cref="System"/>), the changes already written to the card and kept
/// (<see cref="OnCard"/>), and those of the card's plan taken off it (<see cref="TakenOff"/>).
/// </summary>
public sealed record ChangeSummary(int Uninstall, int Install, int Update, bool System, int OnCard, int TakenOff)
{
    public bool AnyNew => Uninstall + Install + Update > 0 || System;
}

/// <summary>Whether the changes fit: <see cref="Missing"/> is how many more bytes they need, 0 when they fit.</summary>
public sealed record SpaceCheck(long Adding, long Free, long Missing)
{
    public bool Fits => Missing <= 0;
}

/// <summary>
/// The changes the TF card page builds for one card: those pending on the card (its
/// <c>plan.json</c>), changed, undone or added to, then written back whole as a new plan. The
/// handheld uninstalls first, then installs and updates, then updates the system, so the plan is
/// written in that order and the space it needs is counted that way.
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

    /// <summary>
    /// Whether the change pending for <paramref name="id"/> is the one the card's plan already holds: written to
    /// the card, waiting for the handheld's next start, not made on this PC. A change replaced here is not.
    /// </summary>
    public bool OnCard(string id) => installs.FirstOrDefault(i => i.Id == id) is { } install
        ? install.InInbox
        : uninstalls.Any(c => c.Id == id) && (Existing?.Changes.Any(c => c.Op == PlanChange.Uninstall && c.Id == id) ?? false);

    /// <summary>The system update pending is the one the card's plan holds, its files kept in the inbox.</summary>
    public bool SystemOnCard => System is { Directory: null };

    /// <summary>What writing the changes does, telling the changes made here from those already on the card.</summary>
    public ChangeSummary Summary
    {
        get
        {
            var onCard = uninstalls.Count(c => OnCard(c.Id!)) + installs.Count(i => i.InInbox) + (SystemOnCard ? 1 : 0);
            var takenOff = (Existing?.Changes ?? []).Count(c => c.Op == PlanChange.System ? System is null : PendingFor(c.Id!) == Pending.None);
            return new ChangeSummary(
                uninstalls.Count(c => !OnCard(c.Id!)),
                installs.Count(i => !i.InInbox && !IsInstalled(i.Id)),
                installs.Count(i => !i.InInbox && IsInstalled(i.Id)),
                System is { Directory: not null },
                onCard,
                takenOff);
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

    /// <summary>The changes in the order the handheld makes them.</summary>
    public IReadOnlyList<PlanChange> Changes =>
        [.. uninstalls, .. installs.Select(i => i.Change), .. System is { } system ? [system.Change] : Array.Empty<PlanChange>()];

    /// <summary>Whether writing would change what the card holds now.</summary>
    public bool Changed
    {
        get
        {
            var existing = Existing?.Changes ?? [];
            var now = Changes;
            if (existing.Count != now.Count) return true;
            if (installs.Any(i => !i.InInbox) || System is { Directory: not null }) return true;
            return !existing.Zip(now).All(pair => pair.First.SameAs(pair.Second));
        }
    }

    /// <summary>The plan to write, or null when nothing is pending, which removes the card's.</summary>
    public InboxPlan? Plan(string from, DateTimeOffset now) => Any
        ? new InboxPlan
        {
            Id = InboxPlan.NewId(now),
            From = from,
            Created = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", global::System.Globalization.CultureInfo.InvariantCulture),
            Changes = Changes,
        }
        : null;

    /// <summary>
    /// What <c>stage</c> writes: every package and the system folder the plan names, copied from this
    /// PC, or kept (no source) when they are in the inbox already as a change read from the card.
    /// </summary>
    public StageRequest Stage(InboxPlan? plan) => new(
        plan,
        installs.Select(i => new StageFile(i.Change.File!, i.Path, i.Change.Size, i.Change.Sha256!)).ToList(),
        System is { } system ? [new StageDirectory(system.Change.Dir!, system.Directory, system.Bytes)] : []);

    /// <summary>The bytes the new packages and system update add to the inbox.</summary>
    public long Adding => installs.Where(i => !i.InInbox).Sum(i => i.Change.Size) + (System is { Directory: not null } s ? s.Bytes : 0);

    /// <summary>
    /// Whether the changes fit on the card: the new files in the inbox first, copied while everything
    /// there now is still there (<c>stage</c> deletes what the plan no longer names only after), then
    /// each change as the handheld makes it. Uninstalling frees space the card's listing does not tell,
    /// so it is not counted; each install needs its unpacked size while its package is still in the
    /// inbox, and frees the package once done.
    /// </summary>
    public SpaceCheck Space()
    {
        var referenced = Changes.Select(c => c.File ?? c.Dir).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var freed = Card.Staged.Where(e => !referenced.Contains(e.Name)).Sum(e => e.Bytes);
        var staging = Card.FreeBytes - Adding;
        var free = staging + freed;
        var lowest = Math.Min(staging, free);
        foreach (var install in installs)
        {
            free -= install.UnpackedBytes;
            lowest = Math.Min(lowest, free);
            free += install.Change.Size;
        }
        if (System is { } system)
        {
            lowest = Math.Min(lowest, free - system.Bytes);
        }
        return new SpaceCheck(Adding, Card.FreeBytes, Math.Max(0, Margin - lowest));
    }
}
