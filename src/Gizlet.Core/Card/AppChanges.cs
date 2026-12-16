namespace Gizlet.Core.Card;

/// <summary>
/// An app change this PC makes on the card itself: an uninstall (<see cref="Install"/> null), or an install
/// or update from a package of this PC or of the card's inbox.
/// </summary>
public sealed record AppChange(Pending Op, string Id, string Name, InstallSource? Install, string Kind = "app")
{
    public string? Version => Install?.Change.Version;
    public bool IsRuntime => Kind == "runtime";
}

/// <summary>An app change made: the version installed and the one it replaced, or for an uninstall, both null.</summary>
public sealed record AppDone(AppChange Change, string? Version, string? Replaced, IReadOnlyList<string>? GcRuntimes = null);

/// <summary>
/// Writing stopped at <see cref="Failed"/>: the changes before it (<see cref="Done"/>) were made and stay
/// made, those after it (<see cref="Left"/>) were not tried. <see cref="Exception.InnerException"/> says why.
/// </summary>
public sealed class AppsStoppedException(IReadOnlyList<AppDone> done, AppChange failed, IReadOnlyList<AppChange> left, Exception inner)
    : Exception(inner.Message, inner)
{
    public IReadOnlyList<AppDone> Done { get; } = done;
    public AppChange Failed { get; } = failed;
    public IReadOnlyList<AppChange> Left { get; } = left;

    /// <summary>The failed change and those after it: what writing again would make.</summary>
    public IReadOnlyList<AppChange> NotMade => [Failed, .. Left];
}

public static class AppChanges
{
    /// <summary>
    /// Makes <paramref name="changes"/> on the card one at a time, in order, each with its progress.
    /// The first that fails stops the rest: <see cref="AppsStoppedException"/> says which were made.
    /// Every await resumes on the caller's context, so <paramref name="starting"/> is called on the UI
    /// thread for every change, not only the first.
    /// </summary>
    /// <param name="starting">Called before each change, with its index, on the caller's context.</param>
    public static Task<IReadOnlyList<AppDone>> MakeAsync(CardClient client, IReadOnlyList<AppChange> changes, Action<int, AppChange>? starting = null,
        IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default) =>
        MakeAsync(client, changes, starting, progress, made: null, recoverReuse: null, cancellationToken);

    /// <param name="made">Told of each change as soon as it is made, whatever happens after.</param>
    /// <param name="recoverReuse">
    /// Optional fallback invoked when <c>gizlet-card</c> rejects a <c>reuse: true</c> asset with
    /// <see cref="CardToolException.ReuseInvalid"/>: returns an updated <see cref="InstallSource"/> with
    /// concrete <c>src</c> paths for the missing <c>.gzla</c> pack(s) to retry once.
    /// </param>
    internal static async Task<IReadOnlyList<AppDone>> MakeAsync(CardClient client, IReadOnlyList<AppChange> changes, Action<int, AppChange>? starting,
        IProgress<CardProgress>? progress, Action<AppDone>? made,
        Func<InstallSource, CardToolException, CancellationToken, Task<InstallSource?>>? recoverReuse,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(changes);
        var done = new List<AppDone>();
        for (var i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                starting?.Invoke(i, change);
                if (change.Install is { } install)
                {
                    CardInstall installed;
                    try
                    {
                        installed = await client.InstallAsync(InstallRequest.For(install), progress, cancellationToken).ConfigureAwait(true);
                    }
                    catch (CardToolException e) when (e.Code == CardToolException.ReuseInvalid && recoverReuse is not null && install.Assets.Any(a => a.Reuse))
                    {
                        var recovered = await recoverReuse(install, e, cancellationToken).ConfigureAwait(true);
                        if (recovered is null) throw;
                        installed = await client.InstallAsync(InstallRequest.For(recovered), progress, cancellationToken).ConfigureAwait(true);
                    }
                    done.Add(new AppDone(change, installed.Version, installed.Replaced));
                    made?.Invoke(done[^1]);
                }
                else
                {
                    // Not there any more is as good as uninstalled.
                    var uninstalled = await client.UninstallAsync(change.Id, change.Kind, cancellationToken).ConfigureAwait(true);
                    done.Add(new AppDone(change, null, null, uninstalled.GcRuntimes));
                    made?.Invoke(done[^1]);
                }
            }
            catch (Exception e) when (e is CardToolException or OperationCanceledException)
            {
                throw new AppsStoppedException(done, change, changes.Skip(i + 1).ToList(), e);
            }
        }
        return done;
    }
}

/// <summary>
/// How far a write got, kept by the page through a failure at any step so that what the write did not make
/// stays pending (<see cref="CardEditor.AfterFailedWrite"/>): whether the inbox holds what the write put
/// there, and each app change made, in order.
/// </summary>
public sealed class CardWriteState
{
    readonly List<AppDone> made = [];

    /// <summary>The write's first <c>stage</c> finished, or it had none to run: the inbox holds its services, system and plan.</summary>
    public bool InboxWritten { get; internal set; }

    /// <summary>The app changes made, which stay made whatever fails after them.</summary>
    public IReadOnlyList<AppDone> Made => made;

    internal void Add(AppDone done) => made.Add(done);
}

/// <summary>A step of <see cref="CardWrite.RunAsync"/>, announced as it begins.</summary>
public enum CardWriteStep
{
    /// <summary>The first <c>stage</c>: the services, the system update and the plan the write keeps while it runs.</summary>
    Inbox,
    /// <summary>One app change, by its index in <see cref="CardEditor.Apps"/>.</summary>
    App,
    /// <summary>The last <c>stage</c>: the older desktop's app changes, now made, leave the plan.</summary>
    Plan,
}

/// <summary>
/// Writes a card's changes after its check, in this order: <c>stage</c> the inbox with the services, the
/// system update and the app changes an older desktop left there (<see cref="CardEditor.WritingPlan"/>),
/// when anything of it changed; each app change made on the card (<see cref="AppChanges.MakeAsync"/>);
/// then <c>stage</c> again without those older app changes (<see cref="CardEditor.Plan"/>), when there were
/// any. An older app change thus stays in <c>plan.json</c> until it is made: a write stopped before the last
/// <c>stage</c> leaves it for the handheld, which installs the same version again from the inbox at worst.
/// Every <c>stage</c> after the first keeps what is in the inbox (<see cref="CardEditor.StageKept"/>): nothing
/// of this PC is copied twice.
/// </summary>
public static class CardWrite
{
    /// <param name="starting">Called as each step begins, on the caller's context: the step and, for an app, its index.</param>
    /// <param name="state">Kept up to date as the write goes, so a caller that catches a failure knows what was made.</param>
    /// <exception cref="AppsStoppedException">An app change failed or the write was stopped: what was made stays, and while
    /// the card still answers, its plan is written again keeping only the older desktop's app changes not made.</exception>
    public static Task<IReadOnlyList<AppDone>> RunAsync(CardClient client, CardEditor edit, string from, Action<CardWriteStep, int>? starting = null,
        IProgress<CardProgress>? progress = null, CardWriteState? state = null, CancellationToken cancellationToken = default) =>
        RunAsync(client, edit, from, starting, progress, state, recoverReuse: null, cancellationToken);

    public static async Task<IReadOnlyList<AppDone>> RunAsync(CardClient client, CardEditor edit, string from, Action<CardWriteStep, int>? starting,
        IProgress<CardProgress>? progress, CardWriteState? state,
        Func<InstallSource, CardToolException, CancellationToken, Task<InstallSource?>>? recoverReuse,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(edit);
        state ??= new CardWriteState();
        if (edit.InboxChanged)
        {
            starting?.Invoke(CardWriteStep.Inbox, 0);
            await client.StageAsync(edit.Stage(edit.WritingPlan(from, DateTimeOffset.UtcNow)), progress, cancellationToken).ConfigureAwait(true);
        }
        state.InboxWritten = true;
        IReadOnlyList<AppDone> made;
        try
        {
            made = await AppChanges.MakeAsync(client, edit.Apps, (i, _) => starting?.Invoke(CardWriteStep.App, i), progress, state.Add, recoverReuse, cancellationToken).ConfigureAwait(true);
        }
        catch (AppsStoppedException stopped) when (stopped.Done.Any(d => edit.Waiting(d.Change.Id)) && !client.IsClosed)
        {
            // The older desktop's changes made leave the plan; those not made stay, for the handheld or the next write.
            try
            {
                await client.StageAsync(edit.StageKept(edit.PlanKeeping(stopped.NotMade.Select(c => c.Id), from, DateTimeOffset.UtcNow)), cancellationToken: CancellationToken.None).ConfigureAwait(true);
            }
            catch (CardToolException)
            {
                // The plan the write began with stays: the handheld makes again what was made, the same version.
            }
            throw;
        }
        if (edit.DropsWaiting)
        {
            starting?.Invoke(CardWriteStep.Plan, 0);
            await client.StageAsync(edit.StageKept(edit.Plan(from, DateTimeOffset.UtcNow)), progress, CancellationToken.None).ConfigureAwait(true);
        }
        return made;
    }
}
