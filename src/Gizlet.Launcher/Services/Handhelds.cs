using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Store;

namespace Gizlet.Launcher.Services;

/// <summary>
/// The handheld packages of every profile's favorites, kept in <c>device/store/handheld/&lt;id&gt;/</c>
/// so they can be written to a TF card offline: downloaded in the background when a gizlet with a
/// handheld package is starred, brought up to date at start and when the TF card page opens (on
/// stable, or on dev for a gizlet with only development releases), and removed when no profile
/// stars it any more. Downloads show in Settings → Store.
/// </summary>
sealed class Handhelds(Launcher launcher)
{
    public enum Status { None, Downloading, Ready, NoPackage, Failed }

    readonly Dictionary<string, (Status Status, string? Error)> states = new(StringComparer.Ordinal);
    readonly SemaphoreSlim refreshing = new(1, 1);

    public HandheldCache Cache { get; } = new(launcher.Layout);

    /// <summary>A favorite's package was downloaded, removed or failed.</summary>
    public event EventHandler? Changed;

    /// <summary>What is known about <paramref name="id"/>'s handheld package.</summary>
    public (Status Status, string? Error, CachedPackage? Package) For(string id)
    {
        var cached = Cache.Find(id);
        if (states.TryGetValue(id, out var state) && state.Status == Status.Downloading) return (Status.Downloading, null, cached);
        if (cached is not null) return (Status.Ready, null, cached);
        return states.TryGetValue(id, out state) ? (state.Status, state.Error, null) : (Status.None, null, null);
    }

    /// <summary>Removes the package once no profile stars it.</summary>
    public void Forget(string id)
    {
        if (launcher.CardFavorites().ContainsKey(id)) return;
        launcher.CancelStoreDownload(Key(id));
        Cache.Remove(id);
        Cache.PruneKeepingRuntimes(launcher.CardFavorites().Keys);
        states.Remove(id);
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
            foreach (var (id, (repo, name)) in favorites) await FetchAsync(id, repo, name);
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

    static string Key(string id) => "handheld:" + id;

    /// <summary>Downloads <paramref name="id"/>'s newest handheld package unless it is cached already.</summary>
    public async Task FetchAsync(string id, string repo, string name)
    {
        var download = new Launcher.StoreDownload(repo, S.HandheldDownload(name)) { Key = Key(id), Handheld = true };
        if (!launcher.TrackDownload(download)) return;
        states[id] = (Status.Downloading, null);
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
                states.Remove(id);
                await PrefetchRuntimesAsync(cached.RuntimeDeps, install.Runtimes, token);
                return;
            }

            HandheldPackageInfo checkedPackage;
            List<CachedAsset>? cachedAssets = null;
            if (!package.IsSplit || requiredHosted.Count == 0)
            {
                file = await store.DownloadAsync(package, launcher.Layout.Downloads, new Progress<double>(p => launcher.DownloadProgress(download, p)), token);
                checkedPackage = await Task.Run(() => package.IsSplit
                    ? HandheldPackage.ReadWithAssets(file, [], HandheldTarget.R36, cancellationToken: token)
                    : HandheldPackage.Read(file, HandheldTarget.R36, token), token);
            }
            else
            {
                var uncachedAssets = requiredHosted.Where(a => Cache.FindAsset(a.Sha256, a.Size) is null).ToList();
                var totalBytes = Math.Max((package.Size ?? 0) + uncachedAssets.Sum(a => a.Size), 1L);
                IProgress<double> progress = new Progress<double>(p => launcher.DownloadProgress(download, p));
                long receivedBytes = 0;
                void OnBytes(long delta)
                {
                    var now = Interlocked.Add(ref receivedBytes, delta);
                    progress.Report(Math.Clamp((double)now / totalBytes, 0, 1));
                }

                file = await store.DownloadPackageBytesAsync(package, launcher.Layout.Downloads, OnBytes, token);
                var assetInputs = new List<Core.Packages.AssetInput>(requiredHosted.Count);
                var assetFilesByName = new Dictionary<string, (string Path, bool FromCache)>(StringComparer.Ordinal);
                foreach (var asset in requiredHosted)
                {
                    if (Cache.FindAsset(asset.Sha256, asset.Size) is { } existingAsset)
                    {
                        assetFilesByName[asset.Name] = (existingAsset, true);
                        assetInputs.Add(new Core.Packages.AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: existingAsset));
                    }
                    else
                    {
                        var assetFile = await store.DownloadAssetBytesAsync(asset, launcher.Layout.Downloads, OnBytes, token);
                        tempAssetFiles.Add(assetFile);
                        assetFilesByName[asset.Name] = (assetFile, false);
                        assetInputs.Add(new Core.Packages.AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: assetFile));
                    }
                }

                checkedPackage = await Task.Run(() => HandheldPackage.ReadWithAssets(file, assetInputs, HandheldTarget.R36, cancellationToken: token), token);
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
            states.Remove(id);
            App.Log($"Handheld package: {id} {checkedPackage.Version} ({checkedPackage.Target}) cached.");
            await PrefetchRuntimesAsync(cachedEntry.RuntimeDeps ?? [], install.Runtimes, token);
        }
        catch (GizletException e) when (e.Error == GizletError.StoreNoPackage)
        {
            states[id] = (Status.NoPackage, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or GizletException { Error: GizletError.StoreUnavailable })
        {
            // Offline: not downloaded yet, and tried again at the next start or visit of the TF card page.
            states.Remove(id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            states.Remove(id);
        }
        catch (Exception e)
        {
            states[id] = (Status.Failed, S.Error(e));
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

    async Task PrefetchRuntimesAsync(List<string> specs, List<StoreRuntimePackage> offers, CancellationToken cancellationToken)
    {
        if (specs.Count == 0 && offers.Count == 0) return;
        try
        {
            await RuntimeResolver.ResolveAsync(specs, offers, Cache, HandheldTarget.R36, onCard: null, staged: null,
                (spec, offer, target, ct) => EnsureRuntimeAsync(spec, offer, target, ct), S.Language, cancellationToken);
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or GizletException)
        {
            App.Log($"Runtime prefetch skipped: {e.Message}");
        }
    }

    /// <summary>
    /// Ensures a required shared runtime matching <paramref name="spec"/> (and optional Store <paramref name="offer"/>)
    /// is downloaded, checked for <paramref name="target"/>, and cached locally.
    /// </summary>
    public async Task<CachedPackage> EnsureRuntimeAsync(string spec, StoreRuntimePackage? offer, HandheldTarget target, CancellationToken cancellationToken = default)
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

            file = await store.DownloadAsync(storePackage, launcher.Layout.Downloads, progress: null, cancellationToken);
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
