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
        states.Remove(id);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes what no profile stars and brings every favorite's package up to date, one at a time.</summary>
    public async Task RefreshAsync()
    {
        if (!await refreshing.WaitAsync(0)) return;
        try
        {
            await launcher.Ready;
            var favorites = launcher.CardFavorites();
            Cache.Prune(favorites.Keys);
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
            if (Cache.Find(id) is { } cached && string.Equals(cached.Sha256, package.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // Older files kept for a change that has been written or undone since go now.
                Cache.Tidy(id);
                states.Remove(id);
                return;
            }
            file = await store.DownloadAsync(package, launcher.Layout.Downloads, new Progress<double>(p => launcher.DownloadProgress(download, p)), token);
            var checkedPackage = await Task.Run(() => HandheldPackage.Read(file, HandheldTarget.R36, token), token);
            if (checkedPackage.Id != id) throw new GizletException(GizletError.HandheldBadId, checkedPackage.Id);
            // Unstarred while it downloaded: nothing to keep.
            if (!launcher.CardFavorites().ContainsKey(id)) return;
            Cache.Add(file, new CachedPackage
            {
                Id = id,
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
                Downloaded = DateTimeOffset.UtcNow,
            });
            file = null;
            states.Remove(id);
            App.Log($"Handheld package: {id} {checkedPackage.Version} ({checkedPackage.Target}) cached.");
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
            launcher.UntrackDownload(download);
            download.Cancellation.Dispose();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
