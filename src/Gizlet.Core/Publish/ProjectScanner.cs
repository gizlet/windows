using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Publish;

/// <summary>A store file <c>gizlet.toml</c> names, found in the project folder.</summary>
/// <param name="Path">Its repository path, as <c>inspect</c> lists it (<c>store/icon.png</c>).</param>
public sealed record ScannedFile(string Path, string FullPath, long Size, string Sha256, DateTime Modified = default);

/// <summary>The newest <c>.gzl</c> for one <c>[[packages]]</c> entry.</summary>
public sealed record ScannedPackage(string Target, string Tier, string Platform, string FullPath, long Size, string Sha256, DateTime Modified);

/// <summary>
/// What a project folder holds for a build: its <c>gizlet.toml</c>, the exact store files it names
/// (reusing missing ones carried by the previous ready release) and, for each <c>[[packages]]</c>
/// entry, the newest matching <c>.gzl</c>.
/// </summary>
public sealed record ProjectScan
{
    public required string Folder { get; init; }
    public required string GizletToml { get; init; }
    public required TomlInspection Toml { get; init; }

    /// <summary>Where the packages were looked for: <c>dist</c>, else the project folder.</summary>
    public required string PackageFolder { get; init; }

    public List<ScannedFile> Files { get; init; } = [];

    /// <summary>Store art paths absent locally that will be reused from the previous ready release.</summary>
    public List<string> ReusedFiles { get; init; } = [];

    /// <summary>Store files <c>gizlet.toml</c> names that are neither local nor reusable.</summary>
    public List<string> MissingFiles { get; init; } = [];

    public List<ScannedPackage> Packages { get; init; } = [];

    /// <summary>The <c>[[packages]]</c> entries no <c>.gzl</c> was found for.</summary>
    public List<TomlPackage> MissingPackages { get; init; } = [];

    /// <summary><c>.gzl</c> files skipped: unreadable, or another gizlet's.</summary>
    public List<string> Skipped { get; init; } = [];

    /// <summary>Everything <c>gizlet.toml</c> asks for is present (or reusable).</summary>
    public bool Complete => MissingFiles.Count == 0 && MissingPackages.Count == 0;

    public long Bytes => Files.Sum(f => f.Size) + Packages.Sum(p => p.Size);

    /// <summary>
    /// The sha256 of what a build of this scan would hold: <c>gizlet.toml</c>, each store file by
    /// path (or reuse marker) and each package by target and tier. Equal fingerprints upload the same build.
    /// </summary>
    public string Fingerprint
    {
        get
        {
            var lines = new List<string> { "gizlet.toml " + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(GizletToml))) };
            lines.AddRange(Files.Select(f => $"file {f.Path} {f.Sha256}").Order(StringComparer.Ordinal));
            lines.AddRange(ReusedFiles.Select(p => $"reuse {p}").Order(StringComparer.Ordinal));
            lines.AddRange(Packages.Select(p => $"package {p.Target} {p.Tier} {p.Sha256}").Order(StringComparer.Ordinal));
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        }
    }

    /// <summary>The Step 1 request (<c>POST …/builds</c>): <c>gizlet.toml</c> and store art entries.</summary>
    public OpenBuildRequest Request() => new()
    {
        GizletToml = GizletToml,
        Art = [.. Files.Select(f => BuildArt.File(f.Path, f.Size, f.Sha256)), .. ReusedFiles.Select(BuildArt.Reused)],
    };

    /// <summary>A platform's packages, and the entries of it not found.</summary>
    public (IReadOnlyList<ScannedPackage> Found, IReadOnlyList<TomlPackage> Missing) Platform(string platform) =>
        (Packages.Where(p => p.Platform == platform).ToList(), MissingPackages.Where(p => p.Platform == platform).ToList());
}

/// <summary>One upload preview belongs to one repo, one sign-in and one completed folder scan.</summary>
public sealed record UploadPreview(long Session, HostedState Project, ProjectScan Scan, UploadedBuild? Uploaded)
{
    public bool WrongId => Project.Id is { Length: > 0 } && Scan.Toml.Id != Project.Id;
    public bool WrongRepo => Scan.Toml.Hosted is { Length: > 0 } hosted && hosted != Project.Repo;
    public bool Unchanged => Uploaded?.Same(Scan.Fingerprint) == true;
    public bool Ready => Project.CanManage && !WrongId && !WrongRepo && Scan.Complete && Scan.Packages.Count > 0 && !Unchanged;

    public string? EstimatedTag
    {
        get
        {
            var version = Scan.Toml.Version is { Length: > 0 } scanned ? scanned : Project.Version;
            return Project.NextBuild > 0 && version.Length > 0 ? $"v{version}-dev.{Project.NextBuild}" : null;
        }
    }
}

/// <summary>
/// Scans a project folder for a build: only the exact store art paths named in <c>gizlet.toml</c>
/// (reusing missing ones from <c>latest_art</c>) and the <c>.gzl</c> files in <c>dist</c> (or the
/// project folder root). Never recursively walks the project root.
/// </summary>
public sealed class ProjectScanner
{
    public const string DistFolder = "dist";

    readonly Dictionary<(string Path, long Size, DateTime Modified), string> hashes = [];
    readonly Lock gate = new();

    public async Task<ProjectScan> ScanAsync(string folder, string gizletToml, TomlInspection toml,
        IProgress<double>? progress = null, IReadOnlySet<string>? reusableArt = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toml);
        folder = Path.GetFullPath(folder);
        var root = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;

        var files = new List<(string Path, FileInfo Info)>();
        var reusedFiles = new List<string>();
        var missingFiles = new List<string>();
        foreach (var path in toml.Files.Distinct(StringComparer.Ordinal))
        {
            if (!PackagePath.IsValid(path))
            {
                missingFiles.Add(path);
                continue;
            }
            var full = Path.GetFullPath(Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar)));
            var info = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? new FileInfo(full) : null;
            if (info is { Exists: true }) files.Add((path, info));
            else if (reusableArt is not null && reusableArt.Contains(path)) reusedFiles.Add(path);
            else missingFiles.Add(path);
        }

        var dist = Path.Combine(folder, DistFolder);
        var packageFolder = Directory.Exists(dist) ? dist : folder;
        var candidates = Directory.Exists(dist)
            ? Directory.EnumerateFiles(dist, "*.gzl", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive })
            : Directory.EnumerateFiles(folder, "*.gzl", new EnumerationOptions { IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive });
        var newest = new Dictionary<(string Target, string Tier), FileInfo>();
        var skipped = new List<string>();
        foreach (var path in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            PackageManifest manifest;
            try
            {
                manifest = await Task.Run(() => PackageReader.ReadManifest(path), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is GizletException or IOException or UnauthorizedAccessException)
            {
                skipped.Add(path);
                continue;
            }
            if (manifest.Id != toml.Id)
            {
                skipped.Add(path);
                continue;
            }
            var slot = (manifest.Target, manifest.Tier);
            if (!newest.TryGetValue(slot, out var found) || info.LastWriteTimeUtc > found.LastWriteTimeUtc) newest[slot] = info;
        }

        var packages = new List<(TomlPackage Entry, FileInfo Info)>();
        var missingPackages = new List<TomlPackage>();
        foreach (var entry in toml.Packages)
        {
            if (newest.TryGetValue((entry.Target, entry.Tier), out var info)) packages.Add((entry, info));
            else missingPackages.Add(entry);
        }

        var total = files.Sum(f => f.Info.Length) + packages.Sum(p => p.Info.Length);
        long done = 0;
        void Advance(long bytes)
        {
            done += bytes;
            if (total > 0) progress?.Report((double)done / total);
        }
        var scannedFiles = new List<ScannedFile>();
        foreach (var (path, info) in files)
        {
            var sha = await HashAsync(info, Advance, cancellationToken).ConfigureAwait(false);
            scannedFiles.Add(new ScannedFile(path, info.FullName, info.Length, sha, info.LastWriteTimeUtc));
        }
        var scannedPackages = new List<ScannedPackage>();
        foreach (var (entry, info) in packages)
        {
            var sha = await HashAsync(info, Advance, cancellationToken).ConfigureAwait(false);
            scannedPackages.Add(new ScannedPackage(entry.Target, entry.Tier, entry.Platform, info.FullName, info.Length, sha, info.LastWriteTimeUtc));
        }
        progress?.Report(1);
        return new ProjectScan
        {
            Folder = folder,
            GizletToml = gizletToml,
            Toml = toml,
            PackageFolder = packageFolder,
            Files = scannedFiles,
            ReusedFiles = reusedFiles,
            MissingFiles = missingFiles,
            Packages = scannedPackages,
            MissingPackages = missingPackages,
            Skipped = skipped,
        };
    }

    /// <summary>A file's sha256 as lower-case hex, from the cache while its size and time are unchanged.</summary>
    async Task<string> HashAsync(FileInfo info, Action<long> advance, CancellationToken cancellationToken)
    {
        info.Refresh();
        var key = (info.FullName, info.Length, info.LastWriteTimeUtc);
        lock (gate)
        {
            if (hashes.TryGetValue(key, out var known))
            {
                advance(info.Length);
                return known;
            }
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[1 << 16];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                advance(read);
            }
        }
        var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
        lock (gate) hashes[key] = sha;
        return sha;
    }
}
