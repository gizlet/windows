namespace Gizlet.Core.Card;

/// <summary>
/// An app change this PC makes on the card itself: an uninstall (<see cref="Install"/> null), or an install
/// or update from a package of this PC or of the card's inbox.
/// </summary>
public sealed record AppChange(Pending Op, string Id, string Name, InstallSource? Install)
{
    public string? Version => Install?.Change.Version;
}

/// <summary>An app change made: the version installed and the one it replaced, or for an uninstall, both null.</summary>
public sealed record AppDone(AppChange Change, string? Version, string? Replaced);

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
    public static async Task<IReadOnlyList<AppDone>> MakeAsync(CardClient client, IReadOnlyList<AppChange> changes, Action<int, AppChange>? starting = null,
        IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default)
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
                    var installed = await client.InstallAsync(InstallRequest.For(install), progress, cancellationToken).ConfigureAwait(true);
                    done.Add(new AppDone(change, installed.Version, installed.Replaced));
                }
                else
                {
                    // Not there any more is as good as uninstalled.
                    await client.UninstallAsync(change.Id, cancellationToken).ConfigureAwait(true);
                    done.Add(new AppDone(change, null, null));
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
