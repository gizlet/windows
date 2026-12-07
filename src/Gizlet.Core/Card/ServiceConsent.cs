namespace Gizlet.Core.Card;

/// <summary>
/// The background services a person confirmed on this PC, each for the exact package confirmed (its
/// SHA-256). A service runs as root on the handheld, which does not ask again for one put in its inbox;
/// so right before a card is written, every package going to it is read again from its own file
/// (<see cref="Unconfirmed"/>), and one that is a service by its own manifest without having been
/// confirmed as one (a gizlet that a cache refresh turned from an app into a service after it was
/// chosen) is confirmed then, or left out.
/// </summary>
public sealed class ServiceConsent
{
    readonly Lock gate = new();
    readonly HashSet<string> confirmed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records that the service package with this SHA-256 was confirmed.</summary>
    public void Confirm(string sha256)
    {
        lock (gate) confirmed.Add(sha256);
    }

    public bool IsConfirmed(string sha256)
    {
        lock (gate) return confirmed.Contains(sha256);
    }

    /// <summary>
    /// The items whose package file, read now and checked as the handheld checks it, is a background
    /// service that was not confirmed, with what was read. Nothing recorded when they were chosen is
    /// trusted: the kind and the SHA-256 come from the file itself. A file that cannot be read throws, so
    /// nothing is written.
    /// </summary>
    public IReadOnlyList<(T Item, HandheldPackageInfo Package)> Unconfirmed<T>(IEnumerable<T> items, Func<T, string> path, HandheldTarget target, CancellationToken cancellationToken = default) =>
        Read(items, path, target, cancellationToken).Where(found => found.Package.Kind == "service" && !IsConfirmed(found.Package.Sha256)).ToList();

    /// <summary>
    /// Every item's package file, read now and checked as the handheld checks it: its kind decides whether
    /// it goes through the card's inbox (a service) or is installed on the card by this PC (an app), so it
    /// is taken from the file, not from what was recorded when it was chosen. A file that cannot be read
    /// throws, so nothing is written.
    /// </summary>
    public static IReadOnlyList<(T Item, HandheldPackageInfo Package)> Read<T>(IEnumerable<T> items, Func<T, string> path, HandheldTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(path);
        return items.Select(item => (item, HandheldPackage.Read(path(item), target, cancellationToken))).ToList();
    }
}
