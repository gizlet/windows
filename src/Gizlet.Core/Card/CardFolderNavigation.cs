namespace Gizlet.Core.Card;

public enum CardFolderState
{
    Loading,
    Listed,
    /// <summary>The folder could not be read: an error, a card that did not answer in time, or one that closed.</summary>
    Failed,
}

/// <summary>
/// Where the TF card page's Files tab is and what it may do there. Going elsewhere (another profile, a
/// part of the path, Up, Try again) stays possible whatever the listing did, loading, failed, timed out
/// or cut off by a closed card, so the pane always has a way out; only file actions need a listing that
/// came back. A listing that returns after a newer one started is dropped.
/// </summary>
public sealed class CardFolderNavigation
{
    /// <summary>How long a folder's listing is waited for before the pane says the card did not answer.</summary>
    public static TimeSpan ListTimeout { get; } = TimeSpan.FromSeconds(30);

    int generation;

    public CardProfile? Profile { get; private set; }
    public IReadOnlyList<string> Path { get; private set; } = [];
    public CardFolderState State { get; private set; } = CardFolderState.Loading;
    public string? Error { get; private set; }

    /// <summary>Starts listing a folder of <paramref name="profile"/>'s home; the listing's result is taken with the token returned.</summary>
    public int Go(CardProfile profile, IReadOnlyList<string> path)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(path);
        Profile = profile;
        Path = [.. path];
        State = CardFolderState.Loading;
        Error = null;
        return ++generation;
    }

    /// <summary>Lists the folder shown again (Try again, or after a file operation); null before a profile is shown.</summary>
    public int? Reload() => Profile is { } profile ? Go(profile, Path) : null;

    /// <summary>The listing of <paramref name="token"/> came back; false when a newer one started, so it is dropped.</summary>
    public bool Done(int token)
    {
        if (token != generation) return false;
        State = CardFolderState.Listed;
        return true;
    }

    /// <summary>The listing of <paramref name="token"/> failed; false when a newer one started, so it is dropped.</summary>
    public bool Fail(int token, string error)
    {
        if (token != generation) return false;
        State = CardFolderState.Failed;
        Error = error;
        return true;
    }

    /// <summary>Up: the parent folder, or null at a home folder.</summary>
    public IReadOnlyList<string>? Parent => Path.Count > 0 ? [.. Path.Take(Path.Count - 1)] : null;

    /// <summary>The path's parts, each with where it leads: the profile first (its home), then each folder below.</summary>
    public IReadOnlyList<(string Name, IReadOnlyList<string> Path)> Crumbs =>
        Profile is null ? [] : [(Profile.Name, []), .. Path.Select((part, i) => (part, (IReadOnlyList<string>)[.. Path.Take(i + 1)]))];

    /// <summary>Whether the pane may go elsewhere: whenever no file operation or card write runs, whatever the listing did.</summary>
    public static bool CanNavigate(bool busy) => !busy;

    /// <summary>Whether file actions may run: only on a listing that came back, while nothing else runs.</summary>
    public bool CanAct(bool busy) => !busy && State == CardFolderState.Listed;
}
