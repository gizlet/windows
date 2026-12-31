using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Store;

namespace Gizlet.Launcher.Services;

/// <summary>
/// The handheld packages of every profile's favorites, kept in <c>device/store/handheld/&lt;id&gt;/</c>
/// so they can be written to a TF card offline: downloaded in the background when a gizlet with a
/// handheld package is starred, brought up to date at start and when the TF card page opens (on
/// stable, or on dev for a gizlet with only development releases), and removed when no profile
/// stars it any more. Downloads show on the Store detail page and in Settings → Store.
/// </summary>
sealed class Handhelds(Launcher launcher)
{
    public enum Status { None, Downloading, Ready, NoPackage, Failed, Cancelled }

    public sealed record HandheldState(
        Status Status,
        string? Error,
        CachedPackage? Package,
        StoreDownloadSnapshot? Progress = null,
        string? RuntimeWarning = null);

    readonly record struct Entry(Status Status, string? Error, string? RuntimeWarning);

    readonly Lock gate = new();
    readonly Dictionary<string, Entry> states = new(StringComparer.Ordinal);
    readonly SemaphoreSlim refreshing = new(1, 1);

    public HandheldCache Cache { get; } = new(launcher.Layout);

    /// <summary>A favorite's package stage, completion, removal or error changed.</summary>
    public event EventHandler? Changed;

    public static string DownloadKey(string id) => "handheld:" + id;

    /// <summary>What is known about <paramref name="id"/>'s handheld package, including live download progress.</summary>
    public HandheldState For(string id)
    {
        var cached = Cache.Find(id);
        Entry entry;
        bool hasEntry;
        lock (gate)
        {
            hasEntry = states.TryGetValue(id, out entry);
        }
        if (hasEntry && entry.Status == Status.Downloading)
        {
            var progress = launcher.FindDownload(DownloadKey(id))?.Snapshot;
            return new HandheldState(Status.Downloading, null, cached, progress, null);
        }
        if (cached is not null)
        {
            var warning = hasEntry ? entry.RuntimeWarning : null;
            return new HandheldState(Status.Ready, null, cached, null, warning);
        }
        return hasEntry
            ? new HandheldState(entry.Status, entry.Error, null, null, null)
            : new HandheldState(Status.None, null, null, null, null);
    }

    /// <summary>Removes the package once no profile stars it.</summary>
    public void Forget(string id)
    {
        if (launcher.CardFavorites().ContainsKey(id)) return;
        launcher.CancelStoreDownload(DownloadKey(id));
        Cache.Remove(id);
        Cache.PruneKeepingRuntimes(launcher.CardFavorites().Keys);
        lock (gate) states.Remove(id);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes what no profile stars (except runtimes they need) and brings every favorite's package up to date, one at a time.</summary>
    public async Task RefreshAsync()
    {
        if (!await refreshing.WaitAsync(0)) return;
        try
        {
            await launcher.Ready;
            var favorites = launcher.CardFavorites();
            Cache.PruneKeepingRuntimes(favorites.Keys);
            foreach (var (id, (repo, name)) in favorites)
            {
                bool userCancelled;
                lock (gate) userCancelled = states.TryGetValue(id, out var s) && s.Status == Status.Cancelled;
                if (userCancelled) continue;
                await FetchAsync(id, repo, name);
            }
        }
        catch (Exception e)
        {
            App.Log(e);
        }
        finally
        {
            refreshing.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Downloads <paramref name="id"/>'s newest handheld package unless it is cached already.</summary>
    public async Task FetchAsync(string id, string repo, string name)
    {
        var download = new Launcher.StoreDownload(repo, S.HandheldDownload(name)) { Key = DownloadKey(id), Handheld = true };
        if (!launcher.TrackDownload(download)) return;
        download.Tracker.BeginPreparing();
        lock (gate) states[id] = new Entry(Status.Downloading, null, null);
        launcher.NotifyDownloadChanged(download, immediate: true);
        Changed?.Invoke(this, EventArgs.Empty);

        var token = download.Cancellation.Token;
        string? file = null;
        var tempAssetFiles = new List<string>();
        try
        {
            var store = launcher.Store;
            var channel = ReleaseChannel.Stable;
            StoreInstall install;
            try
            {
                install = await store.HandheldInstallAsync(repo, channel, token);
            }
            catch (GizletException e) when (e.Error == GizletError.StoreNoPackage)
            {
                // A gizlet with only development releases is installed from, and follows, dev.
                channel = ReleaseChannel.Dev;
                install = await store.HandheldInstallAsync(repo, channel, token);
            }
            if (install.Id != id) throw new GizletException(GizletError.HandheldBadId, install.Id);
            var package = install.Package!;
            var requiredHosted = package.RequiredHostedAssets;
            if (Cache.Find(id) is { } cached && string.Equals(cached.Sha256, package.Sha256, StringComparison.OrdinalIgnoreCase) && cached.RuntimeDeps is not null
                && AssetsMatch(cached.Assets, requiredHosted))
            {
                // Older files kept for a change that has been written or undone since go now.
                Cache.Tidy(id);
                var cachedWarning = await PrefetchRuntimesAsync(download, cached.RuntimeDeps, install.Runtimes, token);
                lock (gate)
                {
                    if (cachedWarning is not null) states[id] = new Entry(Status.Ready, null, cachedWarning);
                    else states.Remove(id);
                }
                return;
            }

            void OnBytes(long delta)
            {
                download.Tracker.AdvanceBytes(delta);
                launcher.NotifyDownloadChanged(download);
            }

            var verifyProgress = new Progress<double>(p =>
            {
                download.Tracker.ReportVerifyProgress(p);
                launcher.NotifyDownloadChanged(download);
            });

            HandheldPackageInfo checkedPackage;
            List<CachedAsset>? cachedAssets = null;
            if (!package.IsSplit || requiredHosted.Count == 0)
            {
                download.Tracker.BeginDownloading(package.Size is > 0 ? package.Size : null, itemCount: 1);
                launcher.NotifyDownloadChanged(download, immediate: true);
                file = await store.DownloadPackageBytesAsync(package, launcher.Layout.Downloads, OnBytes, token);

                download.Tracker.BeginVerifying();
                launcher.NotifyDownloadChanged(download, immediate: true);
                Changed?.Invoke(this, EventArgs.Empty);
                checkedPackage = await Task.Run(() => package.IsSplit
                    ? HandheldPackage.ReadWithAssets(file, [], HandheldTarget.R36, verifyProgress, resolveSiblingAssets: false, token)
                    : HandheldPackage.Read(file, HandheldTarget.R36, verifyProgress, token), token);
            }
            else
            {
                var uncachedAssets = requiredHosted.Where(a => Cache.FindAsset(a.Sha256, a.Size) is null).ToList();
                var totalBytes = (package.Size ?? 0) + uncachedAssets.Sum(a => a.Size);
                var totalItems = 1 + uncachedAssets.Count;
                download.Tracker.BeginDownloading(totalBytes > 0 ? totalBytes : null, totalItems, package.File);
                launcher.NotifyDownloadChanged(download, immediate: true);

                file = await store.DownloadPackageBytesAsync(package, launcher.Layout.Downloads, OnBytes, token);
                var assetInputs = new List<Core.Packages.AssetInput>(requiredHosted.Count);
                var assetFilesByName = new Dictionary<string, (string Path, bool FromCache)>(StringComparer.Ordinal);
                var itemIndex = 1;
                foreach (var asset in requiredHosted)
                {
                    if (Cache.FindAsset(asset.Sha256, asset.Size) is { } existingAsset)
                    {
                        assetFilesByName[asset.Name] = (existingAsset, true);
                        assetInputs.Add(new Core.Packages.AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: existingAsset));
                    }
                    else
                    {
                        itemIndex++;
                        download.Tracker.BeginItem(itemIndex, asset.TitleIn(S.Language), totalItems);
                        launcher.NotifyDownloadChanged(download, immediate: true);
                        var assetFile = await store.DownloadAssetBytesAsync(asset, launcher.Layout.Downloads, OnBytes, token);
                        tempAssetFiles.Add(assetFile);
                        assetFilesByName[asset.Name] = (assetFile, false);
                        assetInputs.Add(new Core.Packages.AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: assetFile));
                    }
                }

                download.Tracker.BeginVerifying();
                launcher.NotifyDownloadChanged(download, immediate: true);
                Changed?.Invoke(this, EventArgs.Empty);
                checkedPackage = await Task.Run(() => HandheldPackage.ReadWithAssets(file, assetInputs, HandheldTarget.R36, verifyProgress, resolveSiblingAssets: false, token), token);
                if (checkedPackage.Id != id) throw new GizletException(GizletError.HandheldBadId, checkedPackage.Id);
                // Unstarred while it downloaded: nothing to keep.
                if (!launcher.CardFavorites().ContainsKey(id)) return;

                cachedAssets = new List<CachedAsset>(requiredHosted.Count);
                foreach (var asset in requiredHosted)
                {
                    var (assetPath, fromCache) = assetFilesByName[asset.Name];
                    if (!fromCache)
                    {
                        Cache.AddAsset(assetPath, asset.Sha256, asset.Size);
                        tempAssetFiles.Remove(assetPath);
                    }
                    var fileName = !string.IsNullOrEmpty(asset.File) ? asset.File : Core.Packages.PackageManifest.AssetFileName(checkedPackage.Id, asset.Name);
                    cachedAssets.Add(new CachedAsset
                    {
                        Name = asset.Name,
                        Mount = asset.Mount,
                        File = fileName,
                        Size = asset.Size,
                        Sha256 = asset.Sha256.ToLowerInvariant(),
                        UnpackedBytes = checkedPackage.AssetUnpackedBytes.GetValueOrDefault(asset.Name, asset.Size),
                    });
                }
            }
            if (checkedPackage.Id != id) throw new GizletException(GizletError.HandheldBadId, checkedPackage.Id);
            // Unstarred while it downloaded: nothing to keep.
            if (!launcher.CardFavorites().ContainsKey(id)) return;
            var cachedEntry = Cache.Add(file, MakeCachedPackage(install, checkedPackage, channel, cachedAssets));
            file = null;
            App.Log($"Handheld package: {id} {checkedPackage.Version} ({checkedPackage.Target}) cached.");

            var runtimeWarning = await PrefetchRuntimesAsync(download, cachedEntry.RuntimeDeps ?? [], install.Runtimes, token);
            lock (gate)
            {
                if (runtimeWarning is not null) states[id] = new Entry(Status.Ready, null, runtimeWarning);
                else states.Remove(id);
            }
        }
        catch (Exception e) when (StoreDownloadErrors.IsUserCancelled(e, token))
        {
            lock (gate)
            {
                if (launcher.CardFavorites().ContainsKey(id))
                    states[id] = new Entry(Status.Cancelled, null, null);
                else
                    states.Remove(id);
            }
        }
        catch (GizletException e) when (e.Error == GizletError.StoreNoPackage)
        {
            lock (gate) states[id] = new Entry(Status.NoPackage, null, null);
        }
        catch (Exception e)
        {
            var message = StoreDownloadErrors.IsTimeout(e, token) ? S.Error(GizletError.DownloadTimedOut) : S.Error(e);
            lock (gate) states[id] = new Entry(Status.Failed, message, null);
            App.Log($"Could not download {id}'s handheld package", e);
        }
        finally
        {
            if (file is not null)
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
            }
            foreach (var temp in tempAssetFiles)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                }
            }
            launcher.UntrackDownload(download);
            download.Cancellation.Dispose();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    async Task<string?> PrefetchRuntimesAsync(
        Launcher.StoreDownload download,
        List<string> specs,
        List<StoreRuntimePackage> offers,
        CancellationToken cancellationToken)
    {
        if (specs.Count == 0 && offers.Count == 0) return null;
        var plan = RuntimeResolver.Check(specs, offers, Cache, HandheldTarget.R36, onCard: null, staged: null, S.Language);

        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long? initialTotal = plan.Missing.Count > 0 ? 0 : null;
        foreach (var (spec, offer) in plan.Missing)
        {
            if (offer is { Size: > 0 } sized)
            {
                if (initialTotal is not null) initialTotal += sized.Size.Value;
                if (sized.Id.Length > 0) knownIds.Add(sized.Id);
                if (sized.Repo.Length > 0) knownIds.Add(sized.Repo);
                knownIds.Add(spec);
            }
            else
            {
                initialTotal = null;
            }
        }
        if (initialTotal == 0) initialTotal = null;

        var runtimeTotal = plan.Missing.Count;
        var runtimeIndex = 0;
        var prefetchStarted = false;
        if (plan.Missing.Count > 0)
        {
            prefetchStarted = true;
            var firstName = RuntimeDisplayName(plan.Missing[0].Spec, plan.Missing[0].Offer);
            download.Tracker.BeginPrefetchingRuntimes(initialTotal, runtimeTotal, firstName);
            launcher.NotifyDownloadChanged(download, immediate: true);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        try
        {
            // Always run RuntimeResolver.ResolveAsync even when Check reports 0 missing so older cached
            // runtimes with RuntimeDeps == null still have their archives inspected for transitive deps.
            await RuntimeResolver.ResolveAsync(specs, offers, Cache, HandheldTarget.R36, onCard: null, staged: null,
                (spec, offer, target, ct) => EnsureRuntimeAsync(
                    spec,
                    offer,
                    target,
                    onRuntimeStarted: (rtId, rtSize) =>
                    {
                        runtimeIndex++;
                        if (runtimeIndex > runtimeTotal) runtimeTotal = runtimeIndex;
                        var displayName = RuntimeDisplayName(rtId, offer);
                        if (!prefetchStarted)
                        {
                            prefetchStarted = true;
                            initialTotal = rtSize is > 0 ? rtSize.Value : null;
                            if (initialTotal is not null) knownIds.Add(rtId);
                            download.Tracker.BeginPrefetchingRuntimes(initialTotal, runtimeTotal, displayName);
                        }
                        else if (initialTotal is not null && !knownIds.Contains(rtId) && !knownIds.Contains(spec))
                        {
                            if (rtSize is > 0)
                            {
                                initialTotal += rtSize.Value;
                                download.Tracker.AddTotalBytes(rtSize.Value);
                            }
                            else
                            {
                                initialTotal = null;
                                download.Tracker.SetTotalBytes(null);
                            }
                            knownIds.Add(rtId);
                        }
                        else if (initialTotal is null && runtimeTotal == 1 && rtSize is > 0)
                        {
                            initialTotal = rtSize.Value;
                            knownIds.Add(rtId);
                            download.Tracker.SetTotalBytes(rtSize.Value);
                        }
                        download.Tracker.BeginItem(runtimeIndex, displayName, runtimeTotal);
                        launcher.NotifyDownloadChanged(download, immediate: true);
                        Changed?.Invoke(this, EventArgs.Empty);
                    },
                    onBytes: delta =>
                    {
                        download.Tracker.AdvanceBytes(delta);
                        launcher.NotifyDownloadChanged(download);
                    },
                    cancellationToken: ct),
                S.Language,
                cancellationToken);
            return null;
        }
        catch (Exception e) when (StoreDownloadErrors.IsUserCancelled(e, cancellationToken))
        {
            return null;
        }
        catch (Exception e)
        {
            var reason = StoreDownloadErrors.IsTimeout(e, cancellationToken) ? S.Error(GizletError.DownloadTimedOut) : S.Error(e);
            App.Log($"Runtime prefetch failed: {e.Message}", e);
            return reason;
        }
    }

    static string RuntimeDisplayName(string spec, StoreRuntimePackage? offer)
    {
        var source = offer?.Repo is { Length: > 0 } repo ? repo : spec;
        var slash = source.LastIndexOf('/');
        return slash >= 0 && slash < source.Length - 1 ? source[(slash + 1)..] : source;
    }

    /// <summary>
    /// Ensures a required shared runtime matching <paramref name="spec"/> (and optional Store <paramref name="offer"/>)
    /// is downloaded, checked for <paramref name="target"/>, and cached locally.
    /// </summary>
    public Task<CachedPackage> EnsureRuntimeAsync(string spec, StoreRuntimePackage? offer, HandheldTarget target, CancellationToken cancellationToken = default) =>
        EnsureRuntimeAsync(spec, offer, target, onRuntimeStarted: null, onBytes: null, cancellationToken);

    async Task<CachedPackage> EnsureRuntimeAsync(
        string spec,
        StoreRuntimePackage? offer,
        HandheldTarget target,
        Action<string, long?>? onRuntimeStarted,
        Action<long>? onBytes,
        CancellationToken cancellationToken)
    {
        var minVersion = offer?.Version;
        if (Cache.FindRuntime(offer?.Id is { Length: > 0 } offerId ? offerId : spec, minVersion) is { RuntimeDeps: not null } alreadyCached
            && target.Runs(alreadyCached.Target) && target.RunsTier(alreadyCached.Tier))
        {
            return alreadyCached;
        }
        var store = launcher.Store;
        string? file = null;
        try
        {
            StoreInstall install;
            ReleaseChannel channel;
            if (offer is { Url: not null, Sha256: not null, Size: not null })
            {
                if (!Core.Packages.PackageManifest.IsValidId(offer.Id)) throw new GizletException(GizletError.HandheldBadId, offer.Id);
                channel = ReleaseChannels.Parse(offer.Channel);
                var package = offer.AsPackage(target.Targets.Count > 0 ? target.Targets[0] : HandheldTarget.Gnu, target.Tier);
                install = new StoreInstall
                {
                    Repo = offer.Repo,
                    RepositoryId = offer.RepositoryId,
                    Id = offer.Id,
                    Name = offer.Id,
                    Kind = "runtime",
                    Version = offer.Version,
                    Tag = offer.Tag ?? $"v{offer.Version}",
                    Package = package,
                };
            }
            else
            {
                var repo = offer?.Repo is { Length: > 0 } offerRepo ? offerRepo : spec;
                if (!RepoKey.TryParse(repo, out _)) throw new GizletException(GizletError.StoreNoPackage, spec);
                channel = ReleaseChannels.Parse(offer?.Channel);
                try
                {
                    install = await store.HandheldInstallAsync(repo, channel, cancellationToken);
                }
                catch (GizletException e) when (e.Error == GizletError.StoreNoPackage && channel == ReleaseChannel.Stable)
                {
                    channel = ReleaseChannel.Dev;
                    install = await store.HandheldInstallAsync(repo, channel, cancellationToken);
                }
            }

            if (install.Package is not { Url: not null, Sha256: not null, Size: not null } storePackage)
                throw new GizletException(GizletError.StoreNotReady, install.Repo);
            if (Cache.Find(install.Id) is { } existing && string.Equals(existing.Sha256, storePackage.Sha256, StringComparison.OrdinalIgnoreCase) && existing.RuntimeDeps is not null)
                return existing;

            onRuntimeStarted?.Invoke(install.Id, storePackage.Size);
            file = await store.DownloadPackageBytesAsync(storePackage, launcher.Layout.Downloads, onBytes, cancellationToken);
            var checkedPackage = await Task.Run(() => HandheldPackage.Read(file, target, cancellationToken), cancellationToken);
            if (checkedPackage.Id != install.Id) throw new GizletException(GizletError.HandheldBadId, checkedPackage.Id);
            if (!checkedPackage.IsRuntime) throw new GizletException(GizletError.PackageBadManifest, $"{checkedPackage.Id} is {checkedPackage.Kind}, not runtime");
            var added = Cache.Add(file, MakeCachedPackage(install, checkedPackage, channel));
            file = null;
            App.Log($"Handheld runtime: {added.Id} {added.Version} ({added.Target}) cached.");
            return added;
        }
        finally
        {
            if (file is not null)
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    static bool AssetsMatch(List<CachedAsset>? cached, IReadOnlyList<StoreAsset> offered)
    {
        var cachedCount = cached?.Count ?? 0;
        if (cachedCount != offered.Count) return false;
        for (var i = 0; i < offered.Count; i++)
        {
            var a = cached![i];
            var b = offered[i];
            if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)
                || !string.Equals(a.Mount, b.Mount, StringComparison.Ordinal)
                || a.Size != b.Size
                || !string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    static CachedPackage MakeCachedPackage(StoreInstall install, HandheldPackageInfo checkedPackage, ReleaseChannel channel, List<CachedAsset>? assets = null) => new()
    {
        Id = checkedPackage.Id,
        Version = checkedPackage.Version,
        Kind = checkedPackage.Kind,
        Size = checkedPackage.Size,
        Sha256 = checkedPackage.Sha256,
        Repo = install.Repo,
        RepositoryId = install.RepositoryId,
        Channel = channel.Name(),
        File = checkedPackage.File,
        Target = checkedPackage.Target,
        Tier = checkedPackage.Tier,
        UnpackedBytes = checkedPackage.UnpackedBytes,
        Name = checkedPackage.Name,
        Names = new Dictionary<string, string>(checkedPackage.Names),
        Category = checkedPackage.Category,
        Color = checkedPackage.Color,
        Capabilities = checkedPackage.Capabilities.ToList(),
        RuntimeDeps = checkedPackage.RuntimeDependencies.ToList(),
        Runtimes = install.Runtimes.Count > 0 ? install.Runtimes.ToList() : null,
        Assets = assets is { Count: > 0 } ? assets : null,
        Downloaded = DateTimeOffset.UtcNow,
    };
}
