using System.Text.Json;

namespace Gizlet.Core.Card;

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
    public required long RepositoryId { get; init; }
    public required string Channel { get; init; }
    public required string File { get; init; }
    public required string Target { get; init; }
    public required string Tier { get; init; }
    public long UnpackedBytes { get; init; }
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = [];
    public string? Category { get; init; }
    public string? Color { get; init; }
    public DateTimeOffset Downloaded { get; init; }

    /// <summary>The package file, set when read from the cache.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Path { get; init; } = "";

    public bool IsService => Kind == "service";
    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name.Length > 0 ? Name : Id;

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
        lock (gate)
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
                if (package is null || package.Id != id || System.IO.Path.GetFileName(file) != package.File) continue;
                var info = new FileInfo(file);
                if (!info.Exists || info.Length != package.Size) continue;
                if (newest is null || GizletVersion.Compare(package.Version, newest.Version) > 0) newest = package with { Path = file };
            }
            return newest;
        }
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
    /// not copied.
    /// </summary>
    public CachedPackage Add(string downloaded, CachedPackage package)
    {
        if (!PlanChange.IsPlainName(package.File) || !package.File.EndsWith(".gzl", StringComparison.Ordinal)) throw new ArgumentException($"Not a package name: {package.File}", nameof(package));
        lock (gate)
        {
            var folder = Folder(package.Id);
            Directory.CreateDirectory(folder);
            var file = System.IO.Path.Combine(folder, package.File);
            System.IO.File.Move(downloaded, file, overwrite: true);
            JsonFile.Write(file + ".json", package);
            foreach (var other in Directory.EnumerateFiles(folder))
            {
                var name = System.IO.Path.GetFileName(other);
                if (name != package.File && name != package.File + ".json" && !Used(other)) TryDelete(other);
            }
            return package with { Path = file };
        }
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
