using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Card;

/// <summary>
/// Resolves transitive shared-runtime dependencies (<c>runner</c> and <c>runtimes</c>) for handheld
/// packages before they are staged or written to a card.
/// </summary>
public static class RuntimeResolver
{
    public delegate Task<CachedPackage> FetchRuntime(
        string spec, StoreRuntimePackage? offer, HandheldTarget target, CancellationToken cancellationToken);

    public sealed record Plan(
        IReadOnlyList<InstallSource> Ready,
        IReadOnlyList<(string Spec, StoreRuntimePackage? Offer)> Missing);

    /// <summary>
    /// Computes which runtime dependencies are already ready (installed, staged, or cached on this PC)
    /// and which still need to be downloaded from the Store.
    /// </summary>
    public static Plan Check(
        IReadOnlyList<string> specs,
        IReadOnlyList<StoreRuntimePackage>? offers,
        HandheldCache cache,
        HandheldTarget target,
        Func<string, string?, IReadOnlyList<string>?>? onCard,
        Func<string, string?, InstallSource?>? staged,
        string language)
    {
        ArgumentNullException.ThrowIfNull(specs);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(target);

        var offerList = offers ?? [];
        var ready = new List<InstallSource>();
        var missing = new List<(string Spec, StoreRuntimePackage? Offer)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addedIds = new HashSet<string>(StringComparer.Ordinal);
        var missingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string spec, StoreRuntimePackage? offer)
        {
            var key = VisitKey(spec, offer);
            if (!visited.Add(key)) return;
            if (offer?.Id is { Length: > 0 } offerId) visited.Add(offerId);

            if (MatchOnCard(spec, offer, onCard) is { } cardDeps)
            {
                foreach (var dep in cardDeps) Visit(dep, MatchOffer(dep, offerList));
                return;
            }
            if (MatchStaged(spec, offer, staged) is { } existing)
            {
                if (cache.Find(existing.Id) is { RuntimeDeps: { } stagedDeps })
                {
                    foreach (var dep in stagedDeps) Visit(dep, MatchOffer(dep, offerList));
                }
                if (addedIds.Add(existing.Id)) ready.Add(existing);
                return;
            }
            if (FindCached(spec, offer, cache, target) is { } cached)
            {
                if (cached.RuntimeDeps is { } subDeps)
                {
                    foreach (var dep in subDeps) Visit(dep, MatchOffer(dep, offerList));
                }
                if (addedIds.Add(cached.Id)) ready.Add(cached.Source(favorite: false, language));
                return;
            }
            if (missingKeys.Add(key)) missing.Add((spec, offer));
        }

        foreach (var (spec, offer) in PairSpecs(specs, offerList)) Visit(spec, offer);
        return new Plan(ready, missing);
    }

    /// <summary>
    /// Resolves every missing direct and transitive shared runtime needed for <paramref name="specs"/>,
    /// downloading uncached or outdated runtimes via <paramref name="fetch"/> and returning all required
    /// runtimes in leaf-first order.
    /// </summary>
    public static async Task<IReadOnlyList<InstallSource>> ResolveAsync(
        IReadOnlyList<string> specs,
        IReadOnlyList<StoreRuntimePackage>? offers,
        HandheldCache cache,
        HandheldTarget target,
        Func<string, string?, IReadOnlyList<string>?>? onCard,
        Func<string, string?, InstallSource?>? staged,
        FetchRuntime fetch,
        string language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specs);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(fetch);

        var offerList = offers ?? [];
        var resolved = new List<InstallSource>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addedIds = new HashSet<string>(StringComparer.Ordinal);

        async Task VisitAsync(string spec, StoreRuntimePackage? offer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = VisitKey(spec, offer);
            if (!visited.Add(key)) return;
            if (offer?.Id is { Length: > 0 } offerId) visited.Add(offerId);

            if (MatchOnCard(spec, offer, onCard) is { } cardDeps)
            {
                foreach (var dep in cardDeps) await VisitAsync(dep, MatchOffer(dep, offerList)).ConfigureAwait(false);
                return;
            }
            if (MatchStaged(spec, offer, staged) is { } existing)
            {
                if (cache.Find(existing.Id) is { } stagedCached)
                {
                    var deps = await DependenciesOfAsync(stagedCached, target, cancellationToken).ConfigureAwait(false);
                    foreach (var dep in deps) await VisitAsync(dep, MatchOffer(dep, offerList)).ConfigureAwait(false);
                }
                else if (existing.Path is { Length: > 0 } && File.Exists(existing.Path))
                {
                    var info = await Task.Run(() => HandheldPackage.Read(existing.Path, target, cancellationToken), cancellationToken).ConfigureAwait(false);
                    foreach (var dep in info.RuntimeDependencies) await VisitAsync(dep, MatchOffer(dep, offerList)).ConfigureAwait(false);
                }
                if (addedIds.Add(existing.Id)) resolved.Add(existing);
                return;
            }
            var cached = FindCached(spec, offer, cache, target)
                ?? await fetch(spec, offer, target, cancellationToken).ConfigureAwait(false);
            if (!target.Runs(cached.Target)) throw new GizletException(GizletError.HandheldWrongTarget, cached.Target);
            if (!target.RunsTier(cached.Tier)) throw new GizletException(GizletError.HandheldNeedsFull, cached.Tier);
            var subDeps = await DependenciesOfAsync(cached, target, cancellationToken).ConfigureAwait(false);
            foreach (var dep in subDeps) await VisitAsync(dep, MatchOffer(dep, offerList)).ConfigureAwait(false);
            if (addedIds.Add(cached.Id)) resolved.Add(cached.Source(favorite: false, language));
        }

        foreach (var (spec, offer) in PairSpecs(specs, offerList)) await VisitAsync(spec, offer).ConfigureAwait(false);
        return resolved;
    }

    static IReadOnlyList<string> MatchOnCardOrEmpty(IReadOnlyList<string>? deps) => deps ?? [];

    static IReadOnlyList<string>? MatchOnCard(string spec, StoreRuntimePackage? offer, Func<string, string?, IReadOnlyList<string>?>? onCard)
    {
        if (onCard is null) return null;
        if (offer is not null)
        {
            if (onCard(offer.Id, offer.Version) is { } byOffer) return MatchOnCardOrEmpty(byOffer);
            if (onCard(spec, offer.Version) is { } bySpec) return MatchOnCardOrEmpty(bySpec);
            return null;
        }
        return onCard(spec, null);
    }

    static InstallSource? MatchStaged(string spec, StoreRuntimePackage? offer, Func<string, string?, InstallSource?>? staged)
    {
        if (staged is null) return null;
        if (offer is not null)
        {
            return staged(offer.Id, offer.Version) ?? staged(spec, offer.Version);
        }
        return staged(spec, null);
    }

    static CachedPackage? FindCached(string spec, StoreRuntimePackage? offer, HandheldCache cache, HandheldTarget target)
    {
        var minVersion = offer?.Version;
        var found = offer?.Id is { Length: > 0 } offerId
            ? cache.FindRuntime(offerId, minVersion) ?? cache.FindRuntime(spec, minVersion)
            : cache.FindRuntime(spec, minVersion);
        if (found is null) return null;
        return target.Runs(found.Target) && target.RunsTier(found.Tier) ? found : null;
    }

    static async Task<IReadOnlyList<string>> DependenciesOfAsync(CachedPackage cached, HandheldTarget target, CancellationToken cancellationToken)
    {
        if (cached.RuntimeDeps is { } recorded) return recorded;
        if (string.IsNullOrEmpty(cached.Path) || !File.Exists(cached.Path)) return [];
        var info = await Task.Run(() => HandheldPackage.Read(cached.Path, target, cancellationToken), cancellationToken).ConfigureAwait(false);
        return info.RuntimeDependencies;
    }

    static string VisitKey(string spec, StoreRuntimePackage? offer) =>
        offer?.Id is { Length: > 0 } id ? id : spec.Trim();

    static StoreRuntimePackage? MatchOffer(string spec, IReadOnlyList<StoreRuntimePackage> offers) =>
        offers.FirstOrDefault(o =>
            string.Equals(o.Id, spec, StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Repo, spec, StringComparison.OrdinalIgnoreCase));

    static IEnumerable<(string Spec, StoreRuntimePackage? Offer)> PairSpecs(
        IReadOnlyList<string> specs, IReadOnlyList<StoreRuntimePackage> offers)
    {
        var matchedOffers = new HashSet<int>();
        foreach (var raw in specs)
        {
            if (raw.Trim() is not { Length: > 0 } spec) continue;
            var index = -1;
            for (var i = 0; i < offers.Count; i++)
            {
                if (string.Equals(offers[i].Id, spec, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(offers[i].Repo, spec, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    matchedOffers.Add(i);
                    break;
                }
            }
            yield return (spec, index >= 0 ? offers[index] : null);
        }
        for (var i = 0; i < offers.Count; i++)
        {
            if (matchedOffers.Contains(i) || string.IsNullOrWhiteSpace(offers[i].Id)) continue;
            yield return (offers[i].Id, offers[i]);
        }
    }
}
