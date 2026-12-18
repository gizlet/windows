using System.Text.Json;
using System.Text.Json.Serialization;
using Gizlet.Core.Assets;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Library;

/// <summary>
/// Where a Store install came from, one entry of <c>device/store/origins.json</c>, so updates and the
/// channel it follows know which Store entry to ask. Every install overwrites it. The file has the same
/// layout as on a Gizlet OS card, so fields this version does not know are kept when it is written again.
/// </summary>
public sealed record AppOrigin(string Repo, long? RepositoryId, string Tag)
{
    /// <summary>
    /// The update channel as stored, <c>stable</c> or <c>dev</c>, shared by every profile. Missing
    /// (as every install before channels) or a value this version does not know follows stable.
    /// </summary>
    public string? Channel { get; init; }

    /// <summary>Shared asset packs mounted into this install for Schema 4 packages; omitted for non-split packages.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ManifestAsset>? Assets { get; init; }

    /// <summary>Fields this version does not know, written back as they were read.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }

    [JsonIgnore]
    public ReleaseChannel UpdateChannel => ReleaseChannels.Parse(Channel);

    public bool SameSource(string repo, long? repositoryId) =>
        (RepositoryId, repositoryId) switch
        {
            ({ } a, { } b) => a == b,
            (null, null) => string.Equals(Repo, repo, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
}

public sealed record InstalledApp(PackageManifest Manifest, string Directory, AppOrigin? Origin)
{
    public string Id => Manifest.Id;
    public string EntryPath => Manifest.NonEmptyEntry is { } entry
        ? PackagePath.Resolve(Directory, entry)
        : throw new GizletException(GizletError.PackageNoEntry, Manifest.Id);
    public string? IconPath => Manifest.Icon is null ? null : PackagePath.Resolve(Directory, Manifest.Icon);

    /// <summary>Sorted hosted asset slot names currently installed in <see cref="Directory"/>.</summary>
    public IReadOnlyList<string> InstalledHostedAssets() => PackageReader.ListInstalledHostedAssets(Directory, Manifest);
}

/// <summary>
/// The apps installed for every profile, in <c>device/apps/&lt;id&gt;/</c>. Installing unpacks
/// and checks the package in a staging folder first, so a bad package changes nothing; only then is
/// the installed folder swapped for it. Profiles' saves are never touched here.
/// </summary>
public sealed class AppLibrary(DataLayout layout, WindowsTarget target)
{
    readonly Lock gate = new();
    readonly AssetRulesStore rulesStore = new(layout.AssetRules);
    readonly AssetIndexStore indexStore = new(layout.AssetIndex);

    public IReadOnlyList<InstalledApp> List()
    {
        lock (gate) return LoadAllUnlocked(ReadOrigins());
    }

    public InstalledApp? Find(string id)
    {
        if (!PackageManifest.IsValidId(id)) return null;
        lock (gate)
        {
            var directory = layout.App(id);
            return Directory.Exists(directory) && Load(directory, ReadOrigins()) is { } app && app.Id == id ? app : null;
        }
    }

    /// <summary>
    /// Returns whether the installed app with <paramref name="id"/> currently holds an intact, verified
    /// copy of <paramref name="asset"/> that can be zero-copy reused without re-downloading. Matches by
    /// <paramref name="id"/> alone so cross-repo same-ID replacements can reuse identical asset packs too.
    /// </summary>
    public bool CanReuseAsset(string id, ManifestAsset asset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!PackageManifest.IsValidId(id)) return false;
        var installed = Find(id);
        if (installed is null) return false;
        if (installed.Origin?.Assets is { } originAssets && !originAssets.Any(a => a.SameContent(asset)))
            return false;
        return PackageReader.CanReuseAsset(installed.Directory, asset, cancellationToken);
    }

    /// <summary>
    /// Installs a package, replacing an installed app with the same ID wherever it came from: the same
    /// repository, another one or a file. Profiles' saves stay. A Store install (<paramref name="origin"/>
    /// set) records it over the earlier record; over one from the same repository it keeps the channel
    /// (unless <paramref name="origin"/> names one) and the fields this version does not know. A file
    /// install forgets where the app came from.
    /// </summary>
    public InstalledApp Install(string packagePath, AppOrigin? origin, Func<string, bool> isRunning, CancellationToken cancellationToken = default) =>
        Install(packagePath, origin, assets: null, isRunning, cancellationToken);

    /// <summary>
    /// Installs a package with explicit Schema 4 companion <paramref name="assets"/> (downloaded files
    /// and/or zero-copy reuse directives). When <paramref name="assets"/> is null and the package is
    /// Schema 4, sibling <c>&lt;id&gt;-assets-&lt;name&gt;.gzla</c> files beside <paramref name="packagePath"/>
    /// are verified and unpacked automatically.
    /// </summary>
    public InstalledApp Install(
        string packagePath,
        AppOrigin? origin,
        IReadOnlyList<AssetInput>? assets,
        Func<string, bool> isRunning,
        CancellationToken cancellationToken = default)
    {
        var staging = Path.Combine(layout.Apps, ".staging", Guid.NewGuid().ToString("N"));
        try
        {
            var unpacked = PackageReader.Unpack(
                packagePath,
                staging,
                target,
                assets,
                reuseSourceDirectory: null,
                reuseDirectoryForId: id =>
                {
                    var dir = layout.App(id);
                    return Directory.Exists(dir) ? dir : null;
                },
                resolveSiblingAssets: assets is null,
                cancellationToken: cancellationToken);
            var id = unpacked.Manifest.Id;
            var installedAssets = unpacked.InstalledAssets.Count > 0 ? unpacked.InstalledAssets : null;
            lock (gate)
            {
                var origins = ReadOrigins();
                if (isRunning(id)) throw new GizletException(GizletError.AppRunning, id);
                var final = layout.App(id);
                string? old = null;
                if (Directory.Exists(final))
                {
                    old = Path.Combine(layout.Apps, ".trash", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(Path.GetDirectoryName(old)!);
                    try
                    {
                        Directory.Move(final, old);
                    }
                    catch (IOException e)
                    {
                        throw new GizletException(GizletError.AppRunning, $"{id}: {e.Message}", e);
                    }
                }
                try
                {
                    Directory.Move(staging, final);
                }
                catch
                {
                    if (old is not null) Directory.Move(old, final);
                    throw;
                }
                if (origin is null) origins.Remove(id);
                else
                {
                    var stamped = origin with { Assets = installedAssets };
                    origins[id] = origins.TryGetValue(id, out var before) && before.SameSource(stamped.Repo, stamped.RepositoryId)
                        ? stamped with { Channel = stamped.Channel ?? before.Channel, Unknown = Merge(before.Unknown, stamped.Unknown) }
                        : stamped;
                }
                WriteOrigins(origins);
                if (old is not null) TryDelete(old);
                var installed = Load(final, origins) ?? throw new GizletException(GizletError.PackageBadManifest, id);
                IReadOnlyList<InstalledApp>? allApps = null;
                IReadOnlyList<InstalledApp> GetAll() => allApps ??= LoadAllUnlocked(origins);
                var sync = rulesStore.UpsertInstalledRules(installed, GetAll);
                if (sync.MigratedFromLegacySchema)
                {
                    PruneStaleAssetIndex(GetAll(), sync.Catalog);
                }
                return installed;
            }
        }
        finally
        {
            TryDelete(staging);
        }
    }

    /// <summary>
    /// Sets the update channel of a Store install, for every profile. The installed package stays
    /// until an update from the new channel is installed.
    /// </summary>
    public InstalledApp SetChannel(string id, ReleaseChannel channel)
    {
        lock (gate)
        {
            var origins = ReadOrigins();
            if (!Directory.Exists(layout.App(id)) || !origins.TryGetValue(id, out var origin))
            {
                throw new GizletException(GizletError.AppNotInstalled, $"{id} is not a Store install");
            }
            origins[id] = origin with { Channel = channel.Name() };
            WriteOrigins(origins);
            return Load(layout.App(id), origins) ?? throw new GizletException(GizletError.AppNotInstalled, id);
        }
    }

    /// <summary>
    /// Installs or replaces a single hosted (<c>download = true</c>) <c>.gzla</c> asset pack for an
    /// already installed Schema 4 or Schema 5 app and syncs <c>origins.json</c> in manifest order.
    /// </summary>
    public InstalledApp InstallAsset(
        string id,
        string assetName,
        string gzlaPath,
        Func<string, bool> isRunning,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gzlaPath);
        if (!PackageManifest.IsValidId(id)) throw new GizletException(GizletError.AppNotInstalled, id);
        lock (gate)
        {
            var final = layout.App(id);
            if (!Directory.Exists(final)) throw new GizletException(GizletError.AppNotInstalled, id);
            if (isRunning(id)) throw new GizletException(GizletError.AppRunning, id);
            var manifest = PackageManifest.Parse(File.ReadAllBytes(Path.Combine(final, "manifest.json")));
            var slot = manifest.Assets.FirstOrDefault(a => string.Equals(a.Name, assetName, StringComparison.Ordinal))
                ?? throw new GizletException(GizletError.PackageBadAsset, $"asset `{assetName}` not declared in manifest");
            PackageReader.InstallAsset(final, manifest, slot, gzlaPath, cancellationToken);
            var origins = ReadOrigins();
            SyncOriginAssets(origins, id, final, manifest);
            return Load(final, origins) ?? throw new GizletException(GizletError.PackageBadManifest, id);
        }
    }

    /// <summary>
    /// Removes an optional hosted (<c>download = true</c>, <c>required = false</c>) asset pack from an
    /// installed app using <c>.gizlet/assets/&lt;name&gt;.CHECKSUMS</c>, keeping the base app and saves intact.
    /// </summary>
    public bool RemoveAsset(
        string id,
        string assetName,
        Func<string, bool> isRunning,
        CancellationToken cancellationToken = default)
    {
        if (!PackageManifest.IsValidId(id)) throw new GizletException(GizletError.AppNotInstalled, id);
        lock (gate)
        {
            var final = layout.App(id);
            if (!Directory.Exists(final)) throw new GizletException(GizletError.AppNotInstalled, id);
            if (isRunning(id)) throw new GizletException(GizletError.AppRunning, id);
            var manifest = PackageManifest.Parse(File.ReadAllBytes(Path.Combine(final, "manifest.json")));
            var removed = PackageReader.RemoveAsset(final, manifest, assetName, cancellationToken);
            var origins = ReadOrigins();
            SyncOriginAssets(origins, id, final, manifest);
            return removed;
        }
    }

    void SyncOriginAssets(Dictionary<string, AppOrigin> origins, string id, string appDirectory, PackageManifest manifest)
    {
        if (!origins.TryGetValue(id, out var origin)) return;
        var installedNames = PackageReader.ListInstalledHostedAssets(appDirectory, manifest).ToHashSet(StringComparer.Ordinal);
        var updated = manifest.Assets
            .Where(a => a.Download && installedNames.Contains(a.Name))
            .Select(a => a.ToOriginAsset())
            .ToList();
        origins[id] = origin with { Assets = updated.Count > 0 ? updated : null };
        WriteOrigins(origins);
    }

    /// <summary>Removes an app's package and Store record. Every profile keeps its saves.</summary>
    public void Uninstall(string id, Func<string, bool> isRunning)
    {
        lock (gate)
        {
            var final = layout.App(id);
            if (!Directory.Exists(final)) throw new GizletException(GizletError.AppNotInstalled, id);
            if (isRunning(id)) throw new GizletException(GizletError.AppRunning, id);
            var old = Path.Combine(layout.Apps, ".trash", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            try
            {
                Directory.Move(final, old);
            }
            catch (IOException e)
            {
                throw new GizletException(GizletError.AppRunning, $"{id}: {e.Message}", e);
            }
            var origins = ReadOrigins();
            if (origins.Remove(id)) WriteOrigins(origins);
            TryDelete(old);
            IReadOnlyList<InstalledApp>? remaining = null;
            IReadOnlyList<InstalledApp> GetRemaining() => remaining ??= LoadAllUnlocked(origins);
            var sync = rulesStore.RemoveInstalledRules(id, GetRemaining);
            if (sync.MigratedFromLegacySchema || !AssetRulesStore.AppIdsOf(sync.Catalog).Contains(id))
            {
                PruneStaleAssetIndex(GetRemaining(), sync.Catalog);
            }
        }
    }

    /// <summary>Removes what an interrupted install or uninstall left behind.</summary>
    public void Clean()
    {
        lock (gate)
        {
            TryDelete(Path.Combine(layout.Apps, ".staging"));
            TryDelete(Path.Combine(layout.Apps, ".trash"));
        }
    }

    List<InstalledApp> LoadAllUnlocked(Dictionary<string, AppOrigin> origins)
    {
        var apps = new List<InstalledApp>();
        if (!Directory.Exists(layout.Apps)) return apps;
        foreach (var directory in Directory.EnumerateDirectories(layout.Apps))
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith('.')) continue;
            if (Load(directory, origins) is { } app && app.Id == name) apps.Add(app);
        }
        apps.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Manifest.Name, b.Manifest.Name));
        return apps;
    }

    void PruneStaleAssetIndex(IReadOnlyList<InstalledApp> installedApps, AssetRulesCatalog catalog)
    {
        var installedIds = installedApps.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var ruleIds = AssetRulesStore.AppIdsOf(catalog);
        indexStore.PruneStaleApps(installedIds, ruleIds);
    }

    static InstalledApp? Load(string directory, Dictionary<string, AppOrigin> origins)
    {
        try
        {
            var manifest = PackageManifest.Parse(File.ReadAllBytes(Path.Combine(directory, "manifest.json")));
            return new InstalledApp(manifest, directory, origins.GetValueOrDefault(manifest.Id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or GizletException)
        {
            return null;
        }
    }

    Dictionary<string, AppOrigin> ReadOrigins() =>
        JsonFile.Read<Dictionary<string, AppOrigin>>(layout.Origins) is { } read
            ? new Dictionary<string, AppOrigin>(read.Where(pair => PackageManifest.IsValidId(pair.Key)), StringComparer.Ordinal)
            : new Dictionary<string, AppOrigin>(StringComparer.Ordinal);

    void WriteOrigins(Dictionary<string, AppOrigin> origins) => JsonFile.Write(layout.Origins, origins);

    static Dictionary<string, JsonElement>? Merge(Dictionary<string, JsonElement>? kept, Dictionary<string, JsonElement>? given)
    {
        if (kept is null || kept.Count == 0) return given;
        if (given is null || given.Count == 0) return kept;
        var merged = new Dictionary<string, JsonElement>(kept, StringComparer.Ordinal);
        foreach (var (name, value) in given) merged[name] = value;
        return merged;
    }

    static void TryDelete(string directory)
    {
        try
        {
            PackageReader.SafeDeleteDirectory(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
