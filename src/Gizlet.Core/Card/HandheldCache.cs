using System.Text.Json;

namespace Gizlet.Core.Card;

/// <summary>One cached shared <c>.gzla</c> asset pack stored by content hash in <c>device/store/handheld/.assets/</c>.</summary>
public sealed record CachedAsset
{
    public required string Name { get; init; }
    public string Mount { get; init; } = "";
    public required string File { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public long UnpackedBytes { get; init; }

    /// <summary>Full path to the cached <c>.gzla</c> blob, populated when loaded from <see cref="HandheldCache"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Path { get; init; } = "";
}

/// <summary>
/// A cached handheld package: <c>device/store/handheld/&lt;id&gt;/&lt;file&gt;</c> and, beside it,
/// <c>&lt;file&gt;.json</c> with the fields of its <c>install</c> change and what the TF card page shows.
/// </summary>
public sealed record CachedPackage
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Kind { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public required string Repo { get; init; }
    public long? RepositoryId { get; init; }
    public required string Channel { get; init; }
    public required string File { get; init; }
    public required string Target { get; init; }
    public required string Tier { get; init; }
    public long UnpackedBytes { get; init; }
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = [];
    public string? Category { get; init; }
    public string? Color { get; init; }
    /// <summary>What its manifest declares it needs, as <see cref="HandheldPackageInfo.Capabilities"/>; null when an older version cached it.</summary>
    public List<string>? Capabilities { get; init; }
    /// <summary>What its manifest declares as runtime dependencies (<c>runner</c> and <c>runtimes</c>); null when an older version cached it.</summary>
    public List<string>? RuntimeDeps { get; init; }
    /// <summary>Runtime packages returned by the Store beside this gizlet when cached.</summary>
    public List<Store.StoreRuntimePackage>? Runtimes { get; init; }
    /// <summary>Shared <c>.gzla</c> asset packs attached to a Schema 4 cached package; null/empty for non-split packages.</summary>
    public List<CachedAsset>? Assets { get; init; }
    public DateTimeOffset Downloaded { get; init; }

    /// <summary>The package file, set when read from the cache.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Path { get; init; } = "";

    public bool IsService => Kind == "service";
    public bool IsRuntime => Kind == "runtime";
    public bool IsSplit => Assets is { Count: > 0 };
    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name.Length > 0 ? Name : Id;

    public InstallSource Source(bool favorite, string language) =>
        new(Change(favorite), Path, Math.Max(UnpackedBytes, Size + (Assets?.Sum(a => a.Size) ?? 0)), NameIn(language))
        {
            Assets = Assets is { Count: > 0 }
                ? Assets.Select(a => new InstallAsset(a.Name, a.Mount, a.Size, a.Sha256, Source: a.Path, UnpackedBytes: Math.Max(a.UnpackedBytes, a.Size))).ToList()
                : [],
        };

    /// <summary>The <c>install</c> change that puts this package on a card.</summary>
    public PlanChange Change(bool favorite) => new()
    {
        Op = PlanChange.Install,
        File = File,
        Id = Id,
        Version = Version,
        Kind = Kind,
        Size = Size,
        Sha256 = Sha256,
        Repo = Repo,
        RepositoryId = RepositoryId,
        Channel = Channel,
        Favorite = favorite,
        Assets = Assets is { Count: > 0 }
            ? Assets.Select(a => new InboxAsset(a.Name, a.Mount, a.Size, a.Sha256, File: a.File, Reuse: false)).ToList()
            : [],
    };
}

/// <summary>
/// Handheld packages kept on this PC so favorites can be written to a card offline: the newest
/// package of each gizlet, in <c>device/store/handheld/&lt;id&gt;/</c>, shared by every profile.
/// </summary>
public sealed class HandheldCache(DataLayout layout)
{
    readonly Lock gate = new();

    public string Root => System.IO.Path.Combine(layout.Store, "handheld");

    /// <summary>Content-addressed shared <c>.gzla</c> asset cache (<c>device/store/handheld/.assets/&lt;sha256&gt;.gzla</c>).</summary>
    public string AssetsRoot => System.IO.Path.Combine(Root, ".assets");

    /// <summary>Full cache path for a <c>.gzla</c> blob identified by its lowercase SHA-256.</summary>
    public string AssetPath(string sha256)
    {
        if (!Packages.PackageManifest.IsSha256Hex(sha256)) throw new ArgumentException($"Not a SHA-256: {sha256}", nameof(sha256));
        return System.IO.Path.Combine(AssetsRoot, $"{sha256.ToLowerInvariant()}.gzla");
    }

    /// <summary>Returns the cached <c>.gzla</c> path if it exists with the expected byte size and SHA-256; otherwise null (removing unreferenced corrupted blobs).</summary>
    public string? FindAsset(string sha256, long size)
    {
        if (!Packages.PackageManifest.IsSha256Hex(sha256) || size <= 0) return null;
        lock (gate)
        {
            var path = AssetPath(sha256);
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (info.Length == size && MatchesSha256(path, sha256)) return path;
            if (!Used(path)) TryDelete(path);
            return null;
        }
    }

    /// <summary>Moves a verified downloaded <c>.gzla</c> into the content-addressed cache and returns its path.</summary>
    public string AddAsset(string downloaded, string sha256, long size)
    {
        if (!Packages.PackageManifest.IsSha256Hex(sha256)) throw new ArgumentException($"Not a SHA-256: {sha256}", nameof(sha256));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        lock (gate)
        {
            Directory.CreateDirectory(AssetsRoot);
            var target = AssetPath(sha256);
            var existing = new FileInfo(target);
            if (existing.Exists && existing.Length == size && MatchesSha256(target, sha256))
            {
                if (!string.Equals(System.IO.Path.GetFullPath(downloaded), System.IO.Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                    TryDelete(downloaded);
                return target;
            }
            System.IO.File.Move(downloaded, target, overwrite: true);
            return target;
        }
    }

    static bool MatchesSha256(string path, string expectedSha256)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A new temporary file inside the asset cache to download into, ignored until moved by <see cref="AddAsset"/>.</summary>
    public string DownloadAsset()
    {
        Directory.CreateDirectory(AssetsRoot);
        return System.IO.Path.Combine(AssetsRoot, $".{Guid.NewGuid():N}.part");
    }

    string Folder(string id) => Packages.PackageManifest.IsValidId(id) ? System.IO.Path.Combine(Root, id) : throw new ArgumentException($"Not an app id: {id}", nameof(id));

    public IReadOnlyList<CachedPackage> List()
    {
        var found = new List<CachedPackage>();
        if (!Directory.Exists(Root)) return found;
        foreach (var folder in Directory.EnumerateDirectories(Root))
        {
            var id = System.IO.Path.GetFileName(folder);
            if (Packages.PackageManifest.IsValidId(id) && Find(id) is { } package) found.Add(package);
        }
        return found;
    }

    /// <summary>The cached package of <paramref name="id"/>, when its file is there whole.</summary>
    public CachedPackage? Find(string id)
    {
        if (!Packages.PackageManifest.IsValidId(id)) return null;
        lock (gate) return Newest(id);
    }

    /// <summary>A cached runtime matching <paramref name="spec"/> (ID or origin repo) with at least <paramref name="minVersion"/>.</summary>
    public CachedPackage? FindRuntime(string spec, string? minVersion = null)
    {
        var found = Packages.PackageManifest.IsValidId(spec)
            ? Find(spec) is { IsRuntime: true } byId ? byId : null
            : List().FirstOrDefault(p => p.IsRuntime && string.Equals(p.Repo, spec, StringComparison.OrdinalIgnoreCase));
        if (found is null) return null;
        return minVersion is null || GizletVersion.Compare(found.Version, minVersion) >= 0 ? found : null;
    }

    CachedPackage? Newest(string id)
    {
        var folder = Folder(id);
        if (!Directory.Exists(folder)) return null;
        CachedPackage? newest = null;
        foreach (var sidecar in Directory.EnumerateFiles(folder, "*.gzl.json"))
        {
            CachedPackage? package;
            try
            {
                using var stream = System.IO.File.OpenRead(sidecar);
                package = JsonSerializer.Deserialize<CachedPackage>(stream, JsonFile.Options);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                continue;
            }
            var file = sidecar[..^".json".Length];
            if (package is null || package.Id != id || !IsStoredAs(System.IO.Path.GetFileName(file), package.File)) continue;
            var info = new FileInfo(file);
            if (!info.Exists || info.Length != package.Size) continue;
            List<CachedAsset>? resolvedAssets = null;
            if (package.Assets is { Count: > 0 })
            {
                var allPresent = true;
                resolvedAssets = new List<CachedAsset>(package.Assets.Count);
                foreach (var asset in package.Assets)
                {
                    if (!Packages.PackageManifest.IsSha256Hex(asset.Sha256) || asset.Size <= 0)
                    {
                        allPresent = false;
                        break;
                    }
                    var assetPath = AssetPath(asset.Sha256);
                    var assetInfo = new FileInfo(assetPath);
                    if (!assetInfo.Exists || assetInfo.Length != asset.Size)
                    {
                        allPresent = false;
                        break;
                    }
                    resolvedAssets.Add(asset with { Path = assetPath });
                }
                if (!allPresent) continue;
            }
            // The same version twice is a release published again under its name: the later download.
            var order = newest is null ? 1 : GizletVersion.Compare(package.Version, newest.Version);
            if (order > 0 || (order == 0 && package.Downloaded > newest!.Downloaded))
                newest = package with { Path = file, Assets = resolvedAssets };
        }
        return newest;
    }

    /// <summary>
    /// Whether a package file (a full path) is still to be read by a pending card change or a write in
    /// progress: such a file is kept when a newer one replaces it or its gizlet is unstarred, and removed
    /// by a later refresh once it is not.
    /// </summary>
    public Func<string, bool>? InUse { get; set; }

    bool Used(string file)
    {
        if (InUse is not { } check) return false;
        var package = file.EndsWith(".gzl.json", StringComparison.Ordinal) ? file[..^".json".Length] : file;
        try
        {
            return check(System.IO.Path.GetFullPath(package));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    /// <summary>
    /// Moves a downloaded and checked package into the cache as the gizlet's newest, removing the
    /// one it replaces unless a pending change still reads it (<see cref="InUse"/>). The file is moved,
    /// not copied. It is stored under its release name, or, when a file a pending change reads has that
    /// name (a release published again under the same name), beside it as <c>&lt;name&gt;~&lt;8 hex&gt;.gzl</c>:
    /// a file in use is never overwritten.
    /// </summary>
    public CachedPackage Add(string downloaded, CachedPackage package)
    {
        if (!PlanChange.IsPlainName(package.File) || !package.File.EndsWith(".gzl", StringComparison.Ordinal)) throw new ArgumentException($"Not a package name: {package.File}", nameof(package));
        lock (gate)
        {
            var folder = Folder(package.Id);
            Directory.CreateDirectory(folder);
            // Of two of the same version, the later download is the newest.
            if (Newest(package.Id) is { } current && GizletVersion.Compare(current.Version, package.Version) == 0 && current.Downloaded >= package.Downloaded)
            {
                package = package with { Downloaded = current.Downloaded.AddTicks(1) };
            }
            var file = System.IO.Path.Combine(folder, package.File);
            while (System.IO.File.Exists(file) && Used(file))
            {
                file = System.IO.Path.Combine(folder, $"{package.File[..^".gzl".Length]}~{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}.gzl");
            }
            System.IO.File.Move(downloaded, file, overwrite: true);
            JsonFile.Write(file + ".json", package);
            Tidy(folder, file);
            var resolvedAssets = package.Assets is { Count: > 0 }
                ? package.Assets.Select(a => a with { Path = AssetPath(a.Sha256) }).ToList()
                : package.Assets;
            return package with { Path = file, Assets = resolvedAssets };
        }
    }

    /// <summary>Removes the files of <paramref name="id"/>'s older packages that no pending change reads any more.</summary>
    public void Tidy(string id)
    {
        if (!Packages.PackageManifest.IsValidId(id)) return;
        lock (gate)
        {
            if (Newest(id) is { } newest) Tidy(System.IO.Path.GetDirectoryName(newest.Path)!, newest.Path);
        }
    }

    void Tidy(string folder, string keep)
    {
        var name = System.IO.Path.GetFileName(keep);
        foreach (var other in Directory.EnumerateFiles(folder))
        {
            var otherName = System.IO.Path.GetFileName(other);
            if (otherName != name && otherName != name + ".json" && !Used(other)) TryDelete(other);
        }
    }

    /// <summary>Whether <paramref name="stored"/>, a file in the cache, holds the package released as <paramref name="file"/>.</summary>
    static bool IsStoredAs(string stored, string file)
    {
        if (stored == file) return true;
        var stem = file.EndsWith(".gzl", StringComparison.Ordinal) ? file[..^".gzl".Length] + "~" : null;
        return stem is not null && stored.Length == stem.Length + 12 && stored.StartsWith(stem, StringComparison.Ordinal) && stored.EndsWith(".gzl", StringComparison.Ordinal)
            && stored[stem.Length..^".gzl".Length].All(char.IsAsciiHexDigitLower);
    }

    public void Remove(string id)
    {
        if (!Packages.PackageManifest.IsValidId(id)) return;
        lock (gate)
        {
            try
            {
                var folder = Folder(id);
                if (!Directory.Exists(folder)) return;
                var files = Directory.GetFiles(folder);
                if (!files.Any(Used))
                {
                    Directory.Delete(folder, recursive: true);
                    return;
                }
                foreach (var file in files.Where(file => !Used(file))) TryDelete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Removes every gizlet's cache but <paramref name="keep"/>'s.</summary>
    public void Prune(IEnumerable<string> keep)
    {
        var kept = keep.ToHashSet(StringComparer.Ordinal);
        if (!Directory.Exists(Root)) return;
        foreach (var folder in Directory.EnumerateDirectories(Root))
        {
            var id = System.IO.Path.GetFileName(folder);
            if (!kept.Contains(id)) Remove(id);
        }
        PruneAssets();
    }

    /// <summary>Removes cached <c>.gzla</c> blobs that no remaining cached package or active card change references.</summary>
    public void PruneAssets()
    {
        lock (gate)
        {
            if (!Directory.Exists(AssetsRoot)) return;
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(Root))
            {
                foreach (var folder in Directory.EnumerateDirectories(Root))
                {
                    var id = System.IO.Path.GetFileName(folder);
                    if (!Packages.PackageManifest.IsValidId(id)) continue;
                    foreach (var sidecar in Directory.EnumerateFiles(folder, "*.gzl.json"))
                    {
                        try
                        {
                            using var stream = System.IO.File.OpenRead(sidecar);
                            var pkg = JsonSerializer.Deserialize<CachedPackage>(stream, JsonFile.Options);
                            if (pkg?.Assets is null) continue;
                            foreach (var asset in pkg.Assets)
                            {
                                if (Packages.PackageManifest.IsSha256Hex(asset.Sha256))
                                    referenced.Add($"{asset.Sha256.ToLowerInvariant()}.gzla");
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                        {
                        }
                    }
                }
            }
            foreach (var blob in Directory.EnumerateFiles(AssetsRoot, "*.gzla"))
            {
                var name = System.IO.Path.GetFileName(blob);
                if (!referenced.Contains(name) && !Used(blob)) TryDelete(blob);
            }
        }
    }

    /// <summary>
    /// Removes every gizlet's cache except <paramref name="favorites"/> and any cached shared runtimes
    /// directly or transitively referenced by them.
    /// </summary>
    public void PruneKeepingRuntimes(IEnumerable<string> favorites)
    {
        ArgumentNullException.ThrowIfNull(favorites);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var id in favorites)
        {
            if (!kept.Add(id)) continue;
            if (Find(id) is { } fav) EnqueueDeps(fav, queue);
        }
        while (queue.TryDequeue(out var spec))
        {
            if (FindRuntime(spec) is { } runtime && kept.Add(runtime.Id)) EnqueueDeps(runtime, queue);
        }
        Prune(kept);

        static void EnqueueDeps(CachedPackage pkg, Queue<string> target)
        {
            if (pkg.RuntimeDeps is { } deps)
            {
                foreach (var dep in deps) target.Enqueue(dep);
            }
            if (pkg.Runtimes is { } offers)
            {
                foreach (var offer in offers) target.Enqueue(offer.Id);
            }
        }
    }

    /// <summary>A new file in <paramref name="id"/>'s folder to download into, named to be ignored until added.</summary>
    public string Download(string id)
    {
        var folder = Folder(id);
        Directory.CreateDirectory(folder);
        return System.IO.Path.Combine(folder, $".{Guid.NewGuid():N}.part");
    }

    static void TryDelete(string path)
    {
        try
        {
            System.IO.File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
