using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Gizlet.Core.Packages;

/// <summary>A package unpacked into a folder and checked: every rule below held.</summary>
public sealed record UnpackedPackage(PackageManifest Manifest, string Directory, long Bytes)
{
    /// <summary>Hosted <c>.gzla</c> asset packs actually installed into <see cref="Directory"/> (in manifest order).</summary>
    public IReadOnlyList<ManifestAsset> InstalledAssets { get; init; } = [];
}

/// <summary>
/// One companion <c>.gzla</c> asset pack for installing a Schema 4 <c>.gzl</c>: either a local
/// <c>.gzla</c> archive (<see cref="FilePath"/>) or a directive to zero-copy reuse the verified
/// installed copy (<see cref="Reuse"/>).
/// </summary>
public sealed record AssetInput(string Name, string Mount, long Size, string Sha256, string? FilePath = null, bool Reuse = false);

/// <summary>
/// Unpacks a <c>.gzl</c> (and for Schema 4, its companion <c>.gzla</c> asset packs) into a new
/// folder and checks it before anything installed is touched: canonical entry paths that stay
/// inside the folder and do not collide on Windows, no links, devices or encryption, size limits,
/// <c>CHECKSUMS</c> covering exactly the other files, a readable app manifest for a target this
/// machine runs, and an entry that is a PE executable for that target's machine.
/// </summary>
public static class PackageReader
{
    public const long MaxPackageBytes = 1L << 30;
    public const long MaxUnpackedBytes = 4L << 30;
    public const int MaxEntries = 50_000;
    public const int MaxChecksumsBytes = 4 << 20;
    const string ManifestName = "manifest.json";
    const string AssetMetaName = "asset.json";
    const string ChecksumsName = "CHECKSUMS";
    const string AssetDirsSuffix = "DIRS";

    /// <summary>The largest <c>manifest.json</c> or <c>asset.json</c> read.</summary>
    public const int MaxManifestBytes = 64 * 1024;

    /// <summary>
    /// A package's <c>manifest.json</c>, for any target, without unpacking anything else: entry
    /// names are checked with target-neutral canonical rules (so handheld packages with names
    /// Windows forbids are accepted), the files are not unpacked. The publish console reads each
    /// <c>.gzl</c>'s target and tier with it.
    /// </summary>
    public static PackageManifest ReadManifest(string packagePath)
    {
        using var file = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        if (file.Length > MaxPackageBytes) throw new GizletException(GizletError.PackageTooLarge, $"{file.Length} bytes");
        try
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
            var files = CheckEntries(archive, windowsRules: false);
            if (!files.TryGetValue(ManifestName, out var entry)) throw new GizletException(GizletError.PackageNoManifest, ManifestName);
            if (entry.Length > MaxManifestBytes) throw new GizletException(GizletError.PackageBadManifest, $"{ManifestName} is larger than {MaxManifestBytes} bytes");
            return PackageManifest.Parse(ReadBounded(entry, MaxManifestBytes, GizletError.PackageBadManifest, ManifestName));
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
    }

    /// <summary>
    /// Reads and validates root <c>asset.json</c> (Schema 1) from a <c>.gzla</c> shared asset pack
    /// without unpacking its payload entries.
    /// </summary>
    public static AssetPackMeta ReadAssetMeta(string assetPath)
    {
        using var file = new FileStream(assetPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        if (file.Length > PackageManifest.MaxAssetPackBytes) throw new GizletException(GizletError.PackageTooLarge, $"{file.Length} bytes");
        try
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
            var files = CheckEntries(archive, windowsRules: false, maxEntries: PackageManifest.MaxSplitEntries, isAssetPack: true);
            if (!files.TryGetValue(AssetMetaName, out var metaEntry))
                throw new GizletException(GizletError.PackageBadAsset, $"{AssetMetaName} is missing");
            if (!files.ContainsKey(ChecksumsName))
                throw new GizletException(GizletError.PackageBadAsset, $"{ChecksumsName} is missing");
            if (metaEntry.Length > MaxManifestBytes)
                throw new GizletException(GizletError.PackageBadAsset, $"{AssetMetaName} is larger than {MaxManifestBytes} bytes");
            return AssetPackMeta.Parse(ReadBounded(metaEntry, MaxManifestBytes, GizletError.PackageBadAsset, AssetMetaName));
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageBadAsset, e.Message, e);
        }
    }

    /// <summary>
    /// Locates sibling <c>&lt;id&gt;-assets-&lt;name&gt;.gzla</c> files beside a local Schema 4 or Schema 5 <c>.gzl</c>.
    /// Required hosted slots throw <see cref="GizletError.PackageMissingAsset"/> if missing; optional hosted slots
    /// are included when present; <c>download = false</c> local slots are skipped.
    /// </summary>
    public static IReadOnlyList<AssetInput> FindSiblingAssets(string packagePath, PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.IsSplit) return [];
        var folder = Path.GetDirectoryName(Path.GetFullPath(packagePath)) ?? "";
        var inputs = new List<AssetInput>(manifest.Assets.Count);
        foreach (var asset in manifest.Assets)
        {
            if (!asset.Download) continue;
            var fileName = PackageManifest.AssetFileName(manifest.Id, asset.Name);
            var full = Path.Combine(folder, fileName);
            if (!File.Exists(full))
            {
                if (asset.Required) throw new GizletException(GizletError.PackageMissingAsset, fileName);
                continue;
            }
            inputs.Add(new AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: full));
        }
        return inputs;
    }

    /// <summary>
    /// Checks whether <paramref name="installedDirectory"/> currently holds an intact, verified copy
    /// of <paramref name="declared"/> that can be zero-copy reused on update without re-downloading.
    /// </summary>
    public static bool CanReuseAsset(string installedDirectory, ManifestAsset declared, CancellationToken cancellationToken = default)
    {
        try
        {
            VerifyReusableAsset(installedDirectory, declared, cancellationToken);
            return true;
        }
        catch (Exception e) when (e is GizletException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static UnpackedPackage Unpack(string packagePath, string directory, WindowsTarget target, CancellationToken cancellationToken = default) =>
        Unpack(packagePath, directory, target, assets: null, reuseSourceDirectory: null, cancellationToken);

    public static UnpackedPackage Unpack(
        string packagePath,
        string directory,
        WindowsTarget target,
        IReadOnlyList<AssetInput>? assets,
        string? reuseSourceDirectory = null,
        CancellationToken cancellationToken = default) =>
        Unpack(packagePath, directory, target, assets, reuseSourceDirectory, reuseDirectoryForId: null, resolveSiblingAssets: false, cancellationToken);

    internal static UnpackedPackage Unpack(
        string packagePath,
        string directory,
        WindowsTarget target,
        IReadOnlyList<AssetInput>? assets,
        string? reuseSourceDirectory,
        Func<string, string?>? reuseDirectoryForId,
        bool resolveSiblingAssets,
        CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return UnpackCore(file, packagePath, directory, target, assets, reuseSourceDirectory, reuseDirectoryForId, resolveSiblingAssets, cancellationToken);
    }

    public static UnpackedPackage Unpack(Stream package, string directory, WindowsTarget target, CancellationToken cancellationToken = default) =>
        Unpack(package, directory, target, assets: null, reuseSourceDirectory: null, cancellationToken);

    public static UnpackedPackage Unpack(
        Stream package,
        string directory,
        WindowsTarget target,
        IReadOnlyList<AssetInput>? assets,
        string? reuseSourceDirectory = null,
        CancellationToken cancellationToken = default) =>
        UnpackCore(package, packagePath: null, directory, target, assets, reuseSourceDirectory, reuseDirectoryForId: null, resolveSiblingAssets: false, cancellationToken);

    static UnpackedPackage UnpackCore(
        Stream package,
        string? packagePath,
        string directory,
        WindowsTarget target,
        IReadOnlyList<AssetInput>? assets,
        string? reuseSourceDirectory,
        Func<string, string?>? reuseDirectoryForId,
        bool resolveSiblingAssets,
        CancellationToken cancellationToken)
    {
        if (package.CanSeek && package.Length > MaxPackageBytes) throw new GizletException(GizletError.PackageTooLarge, $"{package.Length} bytes");
        if (System.IO.Directory.Exists(directory) || File.Exists(directory)) throw new IOException($"{directory} already exists");
        System.IO.Directory.CreateDirectory(directory);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
        using (archive)
        {
            Dictionary<string, ZipArchiveEntry> files;
            var occupied = new PathOccupancy(windowsRules: true);
            try
            {
                files = CheckEntries(archive, windowsRules: true, occupied: occupied);
            }
            catch (InvalidDataException e)
            {
                throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
            }
            if (!files.ContainsKey(ManifestName)) throw new GizletException(GizletError.PackageNoManifest, ManifestName);
            if (!files.ContainsKey(ChecksumsName)) throw new GizletException(GizletError.PackageChecksums, $"{ChecksumsName} is missing");
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            long total = 0;
            var totalEntries = archive.Entries.Count;
            var buffer = new byte[1 << 16];
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (path, isDirectory) = Split(entry.FullName);
                var full = PackagePath.Resolve(directory, path);
                if (isDirectory)
                {
                    System.IO.Directory.CreateDirectory(full);
                    continue;
                }
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                try
                {
                    using var input = entry.Open();
                    using var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                    long written = 0;
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        written += read;
                        total += read;
                        if (written > entry.Length || total > MaxUnpackedBytes) throw new GizletException(GizletError.PackageTooLarge, path);
                        hash.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                    if (written != entry.Length) throw new GizletException(GizletError.PackageUnreadable, $"{path} is cut short");
                }
                catch (InvalidDataException e)
                {
                    throw new GizletException(GizletError.PackageUnreadable, $"{path}: {e.Message}", e);
                }
                hashes[path] = Convert.ToHexStringLower(hash.GetHashAndReset());
            }

            CheckChecksums(File.ReadAllBytes(PackagePath.Resolve(directory, ChecksumsName)), hashes);
            var manifest = PackageManifest.Parse(File.ReadAllBytes(PackagePath.Resolve(directory, ManifestName)));
            if (manifest.Kind == "service") throw new GizletException(GizletError.PackageService, manifest.Id);
            if (manifest.Kind != "app") throw new GizletException(GizletError.PackageWrongPlatform, manifest.Id);
            var machine = target.Machine(manifest.Target)
                ?? throw new GizletException(GizletError.PackageWrongPlatform, manifest.Target);
            if (manifest.Runner is not null || manifest.Rootfs is not null || manifest.Payload is not null || manifest.NonEmptyEntry is not { } entryPath)
                throw new GizletException(GizletError.PackageWrongPlatform, manifest.Id);

            var allFiles = new HashSet<string>(hashes.Keys, StringComparer.Ordinal);
            var installedHostedAssets = new List<ManifestAsset>();
            if (manifest.Schema < 4)
            {
                if (assets is { Count: > 0 })
                    throw new GizletException(GizletError.PackageBadAsset, "unexpected asset packs for non-split package");
            }
            else
            {
                // Schema 4/5: forbid reserved .gizlet/ entries inside code .gzl too.
                var unhostedMounts = manifest.Assets.Where(a => !a.Download && a.Mount.Length > 0).ToList();
                foreach (var entry in archive.Entries)
                {
                    var (path, isDirectory) = Split(entry.FullName);
                    if (PackageManifest.IsGizletPath(path))
                        throw new GizletException(GizletError.PackageBadPath, $"{path} writes to reserved .gizlet/");
                    foreach (var localSlot in unhostedMounts)
                    {
                        if (CollidesWithLocalMount(path, isDirectory, localSlot.Mount))
                            throw new GizletException(GizletError.PackageBadAsset, $"{path} collides with local asset mount `{localSlot.Mount}`");
                    }
                }
                if (totalEntries > PackageManifest.MaxSplitEntries)
                    throw new GizletException(GizletError.PackageTooLarge, $"{totalEntries} entries");
                var effectiveAssets = assets is null && resolveSiblingAssets && packagePath is not null
                    ? FindSiblingAssets(packagePath, manifest)
                    : assets ?? [];

                var resolvedReuseDir = reuseSourceDirectory ?? reuseDirectoryForId?.Invoke(manifest.Id);
                var toInstall = ResolveAssetsToInstall(manifest, effectiveAssets);
                foreach (var (declared, provided) in toInstall)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (provided.Reuse)
                    {
                        if (string.IsNullOrEmpty(resolvedReuseDir))
                            throw new GizletException(GizletError.AssetReuseInvalid, declared.Name);
                        ReuseAssetIntoStaging(
                            resolvedReuseDir,
                            directory,
                            declared,
                            unhostedMounts,
                            occupied,
                            allFiles,
                            ref totalEntries,
                            ref total,
                            cancellationToken);
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(provided.FilePath))
                            throw new GizletException(GizletError.PackageMissingAsset, PackageManifest.AssetFileName(manifest.Id, declared.Name));
                        UnpackAssetIntoStaging(
                            provided.FilePath,
                            directory,
                            manifest.Id,
                            declared,
                            unhostedMounts,
                            occupied,
                            allFiles,
                            ref totalEntries,
                            ref total,
                            cancellationToken);
                    }
                    installedHostedAssets.Add(declared.ToOriginAsset());
                }
            }

            if (!allFiles.Contains(entryPath)) throw new GizletException(GizletError.PackageNoEntry, entryPath);
            var head = new byte[4096];
            int filled;
            using (var entryFile = File.OpenRead(PackagePath.Resolve(directory, entryPath)))
            {
                filled = entryFile.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            }
            var found = PortableExecutable.Machine(head.AsSpan(0, filled));
            if (entryPath.EndsWith(".wasm", StringComparison.Ordinal))
            {
                if (!head.AsSpan(0, filled).StartsWith((ReadOnlySpan<byte>)[0, 97, 115, 109, 1, 0, 0, 0]) ||
                    new FileInfo(PackagePath.Resolve(directory, entryPath)).Length > 4 * 1024 * 1024)
                    throw new GizletException(GizletError.PackageEntryNotExecutable, "Invalid hosted game module");
            }
            else if (found != machine)
            {
                throw new GizletException(GizletError.PackageEntryNotExecutable,
                    found is null ? $"{entryPath} is not a Windows executable" : $"{entryPath} is for machine 0x{found:x4}, not 0x{machine:x4}");
            }

            if (manifest.Icon is not null && !allFiles.Contains(manifest.Icon)) manifest = manifest with { Icon = null };
            return new UnpackedPackage(manifest, directory, total) { InstalledAssets = installedHostedAssets };
        }
    }

    static bool CollidesWithLocalMount(string path, bool isDirectory, string localMount)
    {
        if (localMount.Length == 0) return false;
        var pKey = PackagePath.CollisionKey(path);
        var mKey = PackagePath.CollisionKey(localMount);
        if (string.Equals(pKey, mKey, StringComparison.Ordinal)
            || pKey.StartsWith(mKey + "/", StringComparison.Ordinal))
        {
            return true;
        }
        // A regular file at an ancestor path obstructs creating the mount underneath it;
        // an explicit ancestor directory (e.g. `rom/` above `rom/game.gba`) is valid.
        return !isDirectory && mKey.StartsWith(pKey + "/", StringComparison.Ordinal);
    }

    internal static List<(ManifestAsset Declared, AssetInput Provided)> ResolveAssetsToInstall(
        PackageManifest manifest,
        IReadOnlyList<AssetInput> effectiveAssets)
    {
        var result = new List<(ManifestAsset, AssetInput)>();
        if (manifest.Schema == 4)
        {
            if (effectiveAssets.Count == 0)
                throw new GizletException(GizletError.PackageMissingAsset, manifest.Assets[0].Name);
            if (effectiveAssets.Count != manifest.Assets.Count)
                throw new GizletException(GizletError.PackageBadAsset, $"expected {manifest.Assets.Count} assets, got {effectiveAssets.Count}");
            for (var i = 0; i < manifest.Assets.Count; i++)
            {
                var declared = manifest.Assets[i];
                var provided = effectiveAssets[i];
                ValidateAssetMatch(declared, provided);
                result.Add((declared, provided));
            }
            return result;
        }

        // Schema 5: assets[] passes only hosted (download = true) slots to install.
        var byName = new Dictionary<string, AssetInput>(StringComparer.Ordinal);
        foreach (var provided in effectiveAssets)
        {
            if (!byName.TryAdd(provided.Name, provided))
                throw new GizletException(GizletError.PackageBadAsset, $"duplicate asset `{provided.Name}`");
            var declared = manifest.Assets.FirstOrDefault(a => string.Equals(a.Name, provided.Name, StringComparison.Ordinal));
            if (declared is null)
                throw new GizletException(GizletError.PackageBadAsset, $"unknown asset `{provided.Name}`");
            if (!declared.Download)
                throw new GizletException(GizletError.PackageBadAsset, $"asset `{provided.Name}` has download=false and cannot be supplied as .gzla");
            ValidateAssetMatch(declared, provided);
        }
        foreach (var declared in manifest.Assets)
        {
            if (!declared.Download) continue;
            if (byName.TryGetValue(declared.Name, out var provided))
            {
                result.Add((declared, provided));
            }
            else if (declared.Required)
            {
                throw new GizletException(GizletError.PackageMissingAsset, PackageManifest.AssetFileName(manifest.Id, declared.Name));
            }
        }
        return result;
    }

    static void ValidateAssetMatch(ManifestAsset declared, AssetInput provided)
    {
        if (!string.Equals(declared.Name, provided.Name, StringComparison.Ordinal)
            || !string.Equals(declared.Mount, provided.Mount, StringComparison.Ordinal)
            || declared.Size != provided.Size
            || !string.Equals(declared.Sha256, provided.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new GizletException(GizletError.PackageBadAsset, $"asset `{declared.Name}` metadata mismatch");
        }
    }

    static void UnpackAssetIntoStaging(
        string assetPath,
        string stagingDirectory,
        string appId,
        ManifestAsset declared,
        IReadOnlyList<ManifestAsset> unhostedMounts,
        PathOccupancy occupied,
        HashSet<string> allFiles,
        ref int totalEntries,
        ref long totalUnpacked,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(assetPath))
            throw new GizletException(GizletError.PackageMissingAsset, Path.GetFileName(assetPath));
        if (IsReparsePoint(assetPath))
            throw new GizletException(GizletError.PackageLink, Path.GetFileName(assetPath));

        using var file = new FileStream(assetPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        if (file.Length > PackageManifest.MaxAssetPackBytes)
            throw new GizletException(GizletError.PackageTooLarge, $"{declared.Name}: {file.Length} bytes");
        if (file.Length != declared.Size)
            throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: size {file.Length}, expected {declared.Size}");

        // Stream-verify the whole .gzla SHA-256 against manifest.assets[].sha256.
        using (var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[1 << 16];
            int read;
            while ((read = file.Read(buf)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fileHash.AppendData(buf, 0, read);
            }
            var actualFileSha = Convert.ToHexStringLower(fileHash.GetHashAndReset());
            if (!string.Equals(actualFileSha, declared.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: SHA-256 mismatch");
        }
        file.Position = 0;

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {e.Message}", e);
        }

        using (archive)
        {
            if (totalEntries + archive.Entries.Count > PackageManifest.MaxSplitEntries)
                throw new GizletException(GizletError.PackageTooLarge, $"combined entries exceed {PackageManifest.MaxSplitEntries}");

            Dictionary<string, ZipArchiveEntry> files;
            try
            {
                files = CheckEntries(archive, windowsRules: true, maxEntries: PackageManifest.MaxSplitEntries, isAssetPack: true);
            }
            catch (InvalidDataException e)
            {
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {e.Message}", e);
            }

            if (!files.TryGetValue(AssetMetaName, out var metaEntry))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {AssetMetaName} is missing");
            if (metaEntry.Length > MaxManifestBytes)
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {AssetMetaName} exceeds {MaxManifestBytes} bytes");
            if (!files.TryGetValue(ChecksumsName, out var checksumsEntry))
                throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {ChecksumsName} is missing");
            if (checksumsEntry.Length > MaxChecksumsBytes)
                throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {ChecksumsName} exceeds {MaxChecksumsBytes} bytes");

            var metaBytes = ReadBounded(metaEntry, MaxManifestBytes, GizletError.PackageBadAsset, AssetMetaName);
            var meta = AssetPackMeta.Parse(metaBytes);
            if (!string.Equals(meta.Id, appId, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json id `{meta.Id}` != `{appId}`");
            if (!string.Equals(meta.Name, declared.Name, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json name `{meta.Name}` != `{declared.Name}`");
            if (!string.Equals(meta.Mount, declared.Mount, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json mount `{meta.Mount}` != `{declared.Mount}`");

            var checksumsBytes = ReadBounded(checksumsEntry, MaxChecksumsBytes, GizletError.PackageChecksums, ChecksumsName);
            var listedHashes = ParseChecksums(checksumsBytes);

            // Validate mounted paths and register cross-pack occupancy before writing any file.
            var regularNames = new HashSet<string>(StringComparer.Ordinal);
            var explicitDirs = new List<string>();
            foreach (var entry in archive.Entries)
            {
                var (rel, isDirectory) = Split(entry.FullName);
                if (!isDirectory && rel != ChecksumsName) regularNames.Add(rel);
                if (rel is AssetMetaName or ChecksumsName) continue;
                var mounted = PackageManifest.JoinMount(declared.Mount, rel);
                if (!PackagePath.IsValid(mounted))
                    throw new GizletException(GizletError.PackageBadPath, mounted);
                if (PackageManifest.IsGizletPath(mounted) || PackageManifest.HasManifestBasename(mounted))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: mounts onto reserved path `{mounted}`");
                foreach (var localSlot in unhostedMounts)
                {
                    if (CollidesWithLocalMount(mounted, isDirectory, localSlot.Mount))
                        throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: `{mounted}` collides with local mount `{localSlot.Mount}`");
                }
                occupied.Add(mounted, isDirectory);
                if (isDirectory) explicitDirs.Add(rel);
            }

            // 1:1 coverage check before unpacking.
            foreach (var rel in regularNames)
            {
                if (!listedHashes.ContainsKey(rel))
                    throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {rel} is not listed");
            }
            foreach (var rel in listedHashes.Keys)
            {
                if (!regularNames.Contains(rel))
                    throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {rel} is listed but missing");
            }
            var actualMetaHash = Convert.ToHexStringLower(SHA256.HashData(metaBytes));
            if (!string.Equals(listedHashes[AssetMetaName], actualMetaHash, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {AssetMetaName} does not match");

            // Account for asset.json and CHECKSUMS sizes in combined unpacked limit.
            totalUnpacked += metaBytes.Length + checksumsBytes.Length;
            if (totalUnpacked > PackageManifest.MaxSplitUnpackedBytes)
                throw new GizletException(GizletError.PackageTooLarge, $"{declared.Name}: combined unpacked size exceeds 4 GiB");

            var buffer = new byte[1 << 16];
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (rel, isDirectory) = Split(entry.FullName);
                if (rel is AssetMetaName or ChecksumsName) continue;
                var mounted = PackageManifest.JoinMount(declared.Mount, rel);
                var full = PackagePath.Resolve(stagingDirectory, mounted);
                if (isDirectory)
                {
                    System.IO.Directory.CreateDirectory(full);
                    continue;
                }
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                try
                {
                    using var input = entry.Open();
                    using var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                    long written = 0;
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        written += read;
                        totalUnpacked += read;
                        if (written > entry.Length || totalUnpacked > PackageManifest.MaxSplitUnpackedBytes)
                            throw new GizletException(GizletError.PackageTooLarge, mounted);
                        hash.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                    if (written != entry.Length)
                        throw new GizletException(GizletError.PackageBadAsset, $"{mounted} is cut short");
                }
                catch (InvalidDataException e)
                {
                    throw new GizletException(GizletError.PackageBadAsset, $"{mounted}: {e.Message}", e);
                }
                var actualHash = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(listedHashes[rel], actualHash, StringComparison.Ordinal))
                    throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {rel} does not match");
                allFiles.Add(mounted);
            }

            explicitDirs.Sort(StringComparer.Ordinal);
            var dirsBytes = explicitDirs.Count == 0
                ? []
                : Encoding.UTF8.GetBytes(string.Join('\n', explicitDirs) + '\n');
            WriteAssetMetadata(stagingDirectory, declared.Name, checksumsBytes, dirsBytes);
            totalEntries += archive.Entries.Count;
        }
    }

    sealed record VerifiedReusableAsset(
        byte[] ChecksumsBytes,
        byte[] DirsBytes,
        List<(string Mounted, string SourceFullPath)> Files,
        List<string> Directories,
        int EntryCount,
        long TotalBytes);

    static List<string> ParseAssetDirs(byte[] raw, string assetName)
    {
        if (raw.Length == 0) return [];
        var text = Encoding.UTF8.GetString(raw);
        if (text.Contains('\r', StringComparison.Ordinal))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: DIRS contains CR");
        var lines = text.Split('\n');
        if (lines[^1].Length != 0)
            throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: DIRS missing trailing newline");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(lines.Length - 1);
        for (var i = 0; i < lines.Length - 1; i++)
        {
            var rel = lines[i];
            if (!PackagePath.IsValid(rel) || rel is AssetMetaName or ChecksumsName
                || PackageManifest.IsGizletPath(rel) || PackageManifest.HasManifestBasename(rel))
            {
                throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: invalid DIRS entry `{rel}`");
            }
            if (!seen.Add(PackagePath.CollisionKey(rel)))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: duplicate DIRS entry `{rel}`");
            result.Add(rel);
        }
        return result;
    }

    static void AddAncestors(HashSet<string> dirs, string collisionKey)
    {
        for (var slash = collisionKey.IndexOf('/', StringComparison.Ordinal); slash > 0; slash = collisionKey.IndexOf('/', slash + 1))
            dirs.Add(collisionKey[..slash]);
    }

    static VerifiedReusableAsset VerifyReusableAsset(string oldAppDir, ManifestAsset declared, CancellationToken cancellationToken)
    {
        if (!System.IO.Directory.Exists(oldAppDir) || IsReparsePoint(oldAppDir))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: installed directory missing or link");

        var oldManifestPath = Path.Combine(oldAppDir, ManifestName);
        if (!File.Exists(oldManifestPath) || IsReparsePoint(oldManifestPath))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: installed manifest missing");
        var oldManifest = PackageManifest.Parse(File.ReadAllBytes(oldManifestPath));
        if (oldManifest.Schema is not (4 or 5) || !oldManifest.Assets.Any(a => a.SameContent(declared)))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: installed manifest does not match");

        var gizletDir = Path.Combine(oldAppDir, ".gizlet");
        var assetsDir = Path.Combine(gizletDir, "assets");
        if (!System.IO.Directory.Exists(gizletDir) || IsReparsePoint(gizletDir)
            || !System.IO.Directory.Exists(assetsDir) || IsReparsePoint(assetsDir))
        {
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: missing .gizlet/assets");
        }
        var metaBase = AssetMetaBaseName(declared.Name);
        var sumsPath = Path.Combine(assetsDir, $"{metaBase}.{ChecksumsName}");
        if (!File.Exists(sumsPath) || IsReparsePoint(sumsPath))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: missing checksums");
        var sumsInfo = new FileInfo(sumsPath);
        if (sumsInfo.Length > MaxChecksumsBytes)
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: checksums too large");

        var dirsPath = Path.Combine(assetsDir, $"{metaBase}.{AssetDirsSuffix}");
        if (!File.Exists(dirsPath) || IsReparsePoint(dirsPath))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: missing directory manifest");
        var dirsInfo = new FileInfo(dirsPath);
        if (dirsInfo.Length > MaxChecksumsBytes)
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: directory manifest too large");

        var checksumsBytes = File.ReadAllBytes(sumsPath);
        var dirsBytes = File.ReadAllBytes(dirsPath);
        var recordedDirs = ParseAssetDirs(dirsBytes, declared.Name);
        Dictionary<string, string> listed;
        try
        {
            listed = ParseChecksums(checksumsBytes);
        }
        catch (GizletException e)
        {
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: {e.Detail}", e);
        }
        if (!listed.ContainsKey(AssetMetaName))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: CHECKSUMS missing {AssetMetaName}");

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var verifiedFiles = new List<(string Mounted, string SourceFullPath)>();
        var verifiedDirs = new List<string>(recordedDirs.Count);
        long totalBytes = checksumsBytes.Length;
        var buffer = new byte[1 << 16];

        foreach (var rel in recordedDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mounted = PackageManifest.JoinMount(declared.Mount, rel);
            if (!PackagePath.IsValid(mounted) || PackageManifest.IsGizletPath(mounted) || PackageManifest.HasManifestBasename(mounted))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: forbidden mounted directory {mounted}");
            var cur = oldAppDir;
            foreach (var part in mounted.Split('/'))
            {
                cur = Path.Combine(cur, part);
                if (!System.IO.Directory.Exists(cur) || IsReparsePoint(cur))
                    throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: missing or linked directory {mounted}");
            }
            if (verifiedDirs.Count >= PackageManifest.MaxSplitEntries)
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: exceeds {PackageManifest.MaxSplitEntries} entries");
            verifiedDirs.Add(mounted);
        }

        foreach (var (rel, expectedSha) in listed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seenKeys.Add(PackagePath.CollisionKey(rel)))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: duplicate entry {rel}");
            if (rel == AssetMetaName) continue;
            if (!PackagePath.IsValid(rel) || PackageManifest.IsGizletPath(rel) || PackageManifest.HasManifestBasename(rel) || rel == ChecksumsName)
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: forbidden path {rel}");

            var mounted = PackageManifest.JoinMount(declared.Mount, rel);
            if (!PackagePath.IsValid(mounted) || PackageManifest.IsGizletPath(mounted) || PackageManifest.HasManifestBasename(mounted))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: forbidden mounted path {mounted}");

            // Walk every component from oldAppDir to ensure no reparse points or symlinks anywhere.
            var parts = mounted.Split('/');
            var cur = oldAppDir;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                cur = Path.Combine(cur, parts[i]);
                if (!System.IO.Directory.Exists(cur) || IsReparsePoint(cur))
                    throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: invalid directory along {mounted}");
            }
            cur = Path.Combine(cur, parts[^1]);
            if (!File.Exists(cur) || IsReparsePoint(cur))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: missing or linked file {mounted}");

            using var stream = new FileStream(cur, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                totalBytes += read;
                if (totalBytes > PackageManifest.MaxSplitUnpackedBytes)
                    throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: exceeds 4 GiB");
            }
            var actualSha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: {mounted} SHA-256 mismatch");
            if (verifiedFiles.Count + verifiedDirs.Count >= PackageManifest.MaxSplitEntries)
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: exceeds {PackageManifest.MaxSplitEntries} entries");
            verifiedFiles.Add((mounted, cur));
        }

        // Reject unexpected extra files, directories, or reparse points under non-empty mount directories.
        if (declared.Mount.Length > 0)
        {
            var mountKey = PackagePath.CollisionKey(declared.Mount);
            var mountPrefix = mountKey + "/";
            var childMounts = oldManifest.Assets
                .Where(other => !string.Equals(other.Name, declared.Name, StringComparison.Ordinal))
                .Select(other => PackagePath.CollisionKey(other.Mount))
                .Where(m => m.StartsWith(mountPrefix, StringComparison.Ordinal))
                .ToList();

            var allowed = new HashSet<string>(verifiedFiles.Select(f => PackagePath.CollisionKey(f.Mounted)), StringComparer.Ordinal);
            var allowedDirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in allowed) AddAncestors(allowedDirs, f);
            foreach (var d in verifiedDirs)
            {
                var dk = PackagePath.CollisionKey(d);
                allowedDirs.Add(dk);
                AddAncestors(allowedDirs, dk);
            }
            foreach (var child in childMounts) AddAncestors(allowedDirs, child);

            var codeSumsPath = Path.Combine(oldAppDir, ChecksumsName);
            if (File.Exists(codeSumsPath) && !IsReparsePoint(codeSumsPath))
            {
                try
                {
                    foreach (var codeRel in ParseChecksums(File.ReadAllBytes(codeSumsPath)).Keys)
                    {
                        var ck = PackagePath.CollisionKey(codeRel);
                        allowed.Add(ck);
                        AddAncestors(allowedDirs, ck);
                    }
                }
                catch (GizletException)
                {
                }
            }
            // Include sibling assets whose mount overlaps (root "" or same/ancestor mount) so extra entries are still caught.
            foreach (var other in oldManifest.Assets)
            {
                if (string.Equals(other.Name, declared.Name, StringComparison.Ordinal)) continue;
                var otherMountKey = PackagePath.CollisionKey(other.Mount);
                if (other.Mount.Length != 0
                    && !string.Equals(otherMountKey, mountKey, StringComparison.Ordinal)
                    && !mountKey.StartsWith(otherMountKey + "/", StringComparison.Ordinal))
                    continue;
                var otherMetaBase = AssetMetaBaseName(other.Name);
                var otherSumsPath = Path.Combine(assetsDir, $"{otherMetaBase}.{ChecksumsName}");
                if (File.Exists(otherSumsPath) && !IsReparsePoint(otherSumsPath))
                {
                    try
                    {
                        foreach (var otherRel in ParseChecksums(File.ReadAllBytes(otherSumsPath)).Keys)
                        {
                            if (otherRel == AssetMetaName) continue;
                            var ok = PackagePath.CollisionKey(PackageManifest.JoinMount(other.Mount, otherRel));
                            allowed.Add(ok);
                            AddAncestors(allowedDirs, ok);
                        }
                    }
                    catch (GizletException)
                    {
                    }
                }
                var otherDirsPath = Path.Combine(assetsDir, $"{otherMetaBase}.{AssetDirsSuffix}");
                if (File.Exists(otherDirsPath) && !IsReparsePoint(otherDirsPath))
                {
                    try
                    {
                        foreach (var otherRel in ParseAssetDirs(File.ReadAllBytes(otherDirsPath), other.Name))
                        {
                            var dk = PackagePath.CollisionKey(PackageManifest.JoinMount(other.Mount, otherRel));
                            allowedDirs.Add(dk);
                            AddAncestors(allowedDirs, dk);
                        }
                    }
                    catch (GizletException)
                    {
                    }
                }
            }

            var cur = oldAppDir;
            var mountExists = true;
            foreach (var part in declared.Mount.Split('/'))
            {
                cur = Path.Combine(cur, part);
                if (System.IO.Directory.Exists(cur))
                {
                    if (IsReparsePoint(cur))
                        throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: symlinked mount directory");
                }
                else if (File.Exists(cur))
                {
                    throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: mount path is a file");
                }
                else
                {
                    mountExists = false;
                    break;
                }
            }
            if (mountExists)
            {
                CheckNoExtraUnderMount(cur, declared.Mount, allowed, allowedDirs, childMounts, declared.Name, cancellationToken);
            }
        }

        return new VerifiedReusableAsset(checksumsBytes, dirsBytes, verifiedFiles, verifiedDirs, verifiedFiles.Count + verifiedDirs.Count + 2, totalBytes);
    }

    static void CheckNoExtraUnderMount(
        string directory,
        string relPrefix,
        HashSet<string> allowedFiles,
        HashSet<string> allowedDirs,
        List<string> childMounts,
        string assetName,
        CancellationToken cancellationToken)
    {
        if (IsReparsePoint(directory))
            throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: reparse point at {relPrefix}");

        foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            var rel = $"{relPrefix}/{name}";
            var relKey = PackagePath.CollisionKey(rel);
            if (childMounts.Any(child => relKey == child || relKey.StartsWith(child + "/", StringComparison.Ordinal)))
                continue;
            if (IsReparsePoint(entry))
                throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: reparse point at {rel}");
            if (System.IO.Directory.Exists(entry))
            {
                if (!allowedDirs.Contains(relKey))
                    throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: unexpected extra directory {rel}");
                CheckNoExtraUnderMount(entry, rel, allowedFiles, allowedDirs, childMounts, assetName, cancellationToken);
            }
            else if (!allowedFiles.Contains(relKey))
            {
                throw new GizletException(GizletError.AssetReuseInvalid, $"{assetName}: unexpected extra file {rel}");
            }
        }
    }

    static void ReuseAssetIntoStaging(
        string oldAppDir,
        string stagingDirectory,
        ManifestAsset declared,
        IReadOnlyList<ManifestAsset> unhostedMounts,
        PathOccupancy occupied,
        HashSet<string> allFiles,
        ref int totalEntries,
        ref long totalUnpacked,
        CancellationToken cancellationToken)
    {
        var verified = VerifyReusableAsset(oldAppDir, declared, cancellationToken);
        if (totalEntries + verified.EntryCount > PackageManifest.MaxSplitEntries)
            throw new GizletException(GizletError.PackageTooLarge, $"combined entries exceed {PackageManifest.MaxSplitEntries}");
        if (totalUnpacked + verified.TotalBytes > PackageManifest.MaxSplitUnpackedBytes)
            throw new GizletException(GizletError.PackageTooLarge, "combined unpacked size exceeds 4 GiB");

        foreach (var mountedDir in verified.Directories)
        {
            foreach (var localSlot in unhostedMounts)
            {
                if (CollidesWithLocalMount(mountedDir, isDirectory: true, localSlot.Mount))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: `{mountedDir}` collides with local mount `{localSlot.Mount}`");
            }
            occupied.Add(mountedDir, isDirectory: true);
        }
        foreach (var (mounted, _) in verified.Files)
        {
            foreach (var localSlot in unhostedMounts)
            {
                if (CollidesWithLocalMount(mounted, isDirectory: false, localSlot.Mount))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: `{mounted}` collides with local mount `{localSlot.Mount}`");
            }
            occupied.Add(mounted, isDirectory: false);
        }
        foreach (var mountedDir in verified.Directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            System.IO.Directory.CreateDirectory(PackagePath.Resolve(stagingDirectory, mountedDir));
        }
        foreach (var (mounted, sourceFullPath) in verified.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dest = PackagePath.Resolve(stagingDirectory, mounted);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            try
            {
                FileLinks.LinkOrCopy(sourceFullPath, dest);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new GizletException(GizletError.AssetReuseInvalid, $"{declared.Name}: failed to link {mounted}: {e.Message}", e);
            }
            allFiles.Add(mounted);
        }

        WriteAssetMetadata(stagingDirectory, declared.Name, verified.ChecksumsBytes, verified.DirsBytes);
        totalEntries += verified.EntryCount;
        totalUnpacked += verified.TotalBytes;
    }

    /// <summary>Encodes Windows reserved device names (e.g. <c>aux</c>, <c>nul</c>, <c>con.data</c>) with a collision-free <c>~</c> prefix for local metadata files.</summary>
    internal static string AssetMetaBaseName(string assetName) =>
        WindowsNames.IsDevice(assetName) ? $"~{assetName}" : assetName;

    static void WriteAssetMetadata(string stagingDirectory, string assetName, byte[] checksumsBytes, byte[] dirsBytes)
    {
        var dir = Path.Combine(stagingDirectory, ".gizlet", "assets");
        System.IO.Directory.CreateDirectory(dir);
        var metaBase = AssetMetaBaseName(assetName);
        File.WriteAllBytes(Path.Combine(dir, $"{metaBase}.{ChecksumsName}"), checksumsBytes);
        File.WriteAllBytes(Path.Combine(dir, $"{metaBase}.{AssetDirsSuffix}"), dirsBytes);
    }

    /// <summary>
    /// Returns the hosted asset slot names currently installed in <paramref name="appDirectory"/>
    /// (verified by presence of <c>.gizlet/assets/&lt;name&gt;.CHECKSUMS</c>, ignoring <c>.adding-*</c>).
    /// </summary>
    public static IReadOnlyList<string> ListInstalledHostedAssets(string appDirectory, PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.IsSplit || !System.IO.Directory.Exists(appDirectory) || IsReparsePoint(appDirectory)) return [];
        var gizletDir = Path.Combine(appDirectory, ".gizlet");
        var assetsDir = Path.Combine(gizletDir, "assets");
        if (!System.IO.Directory.Exists(gizletDir) || IsReparsePoint(gizletDir)
            || !System.IO.Directory.Exists(assetsDir) || IsReparsePoint(assetsDir))
        {
            return [];
        }
        var installed = new List<string>();
        foreach (var slot in manifest.Assets)
        {
            if (!slot.Download) continue;
            var sumsPath = Path.Combine(assetsDir, $"{AssetMetaBaseName(slot.Name)}.{ChecksumsName}");
            if (File.Exists(sumsPath) && !IsReparsePoint(sumsPath)) installed.Add(slot.Name);
        }
        installed.Sort(StringComparer.Ordinal);
        return installed;
    }

    /// <summary>
    /// Installs or replaces a single hosted (<c>download = true</c>) <c>.gzla</c> asset pack into an
    /// already installed Schema 4 or Schema 5 app directory, checking collisions against code files,
    /// other installed assets, and <c>download = false</c> local mounts before writing.
    /// </summary>
    public static void InstallAsset(
        string appDirectory,
        PackageManifest manifest,
        ManifestAsset slot,
        string gzlaPath,
        CancellationToken cancellationToken = default) =>
        InstallAssetCore(appDirectory, manifest, slot, gzlaPath, beforeCommitMove: null, cancellationToken);

    internal static void InstallAssetCore(
        string appDirectory,
        PackageManifest manifest,
        ManifestAsset slot,
        string gzlaPath,
        Action<string>? beforeCommitMove,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(slot);
        if (manifest.Schema is not (4 or 5))
            throw new GizletException(GizletError.PackageBadAsset, "single asset install requires schema 4 or 5");
        var declared = manifest.Assets.FirstOrDefault(a => string.Equals(a.Name, slot.Name, StringComparison.Ordinal))
            ?? throw new GizletException(GizletError.PackageBadAsset, $"asset `{slot.Name}` not declared in manifest");
        if (!declared.Download)
            throw new GizletException(GizletError.PackageBadAsset, $"asset `{slot.Name}` has download=false");
        if (!declared.SameContent(slot))
            throw new GizletException(GizletError.PackageBadAsset, $"asset `{slot.Name}` metadata mismatch");
        if (!System.IO.Directory.Exists(appDirectory) || IsReparsePoint(appDirectory))
            throw new GizletException(GizletError.AppNotInstalled, manifest.Id);
        if (!File.Exists(gzlaPath))
            throw new GizletException(GizletError.PackageMissingAsset, Path.GetFileName(gzlaPath));
        if (IsReparsePoint(gzlaPath))
            throw new GizletException(GizletError.PackageLink, Path.GetFileName(gzlaPath));

        using var file = new FileStream(gzlaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        if (file.Length > PackageManifest.MaxAssetPackBytes)
            throw new GizletException(GizletError.PackageTooLarge, $"{declared.Name}: {file.Length} bytes");
        if (file.Length != declared.Size)
            throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: size {file.Length}, expected {declared.Size}");

        using (var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[1 << 16];
            int read;
            while ((read = file.Read(buf)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fileHash.AppendData(buf, 0, read);
            }
            if (!string.Equals(Convert.ToHexStringLower(fileHash.GetHashAndReset()), declared.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: SHA-256 mismatch");
        }
        file.Position = 0;

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {e.Message}", e);
        }

        using (archive)
        {
            var files = CheckEntries(archive, windowsRules: true, maxEntries: PackageManifest.MaxSplitEntries, isAssetPack: true);
            if (!files.TryGetValue(AssetMetaName, out var metaEntry) || metaEntry.Length > MaxManifestBytes)
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {AssetMetaName} missing or too large");
            if (!files.TryGetValue(ChecksumsName, out var checksumsEntry) || checksumsEntry.Length > MaxChecksumsBytes)
                throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {ChecksumsName} missing or too large");

            var metaBytes = ReadBounded(metaEntry, MaxManifestBytes, GizletError.PackageBadAsset, AssetMetaName);
            var meta = AssetPackMeta.Parse(metaBytes);
            if (!string.Equals(meta.Id, manifest.Id, StringComparison.Ordinal)
                || !string.Equals(meta.Name, declared.Name, StringComparison.Ordinal)
                || !string.Equals(meta.Mount, declared.Mount, StringComparison.Ordinal))
            {
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json mismatch");
            }

            var checksumsBytes = ReadBounded(checksumsEntry, MaxChecksumsBytes, GizletError.PackageChecksums, ChecksumsName);
            var listedHashes = ParseChecksums(checksumsBytes);

            // Seed occupancy with code CHECKSUMS and other installed hosted slots so collisions are rejected before writing.
            var occupied = new PathOccupancy(windowsRules: true);
            var totalEntries = archive.Entries.Count;
            var codeSumsPath = Path.Combine(appDirectory, ChecksumsName);
            if (File.Exists(codeSumsPath) && !IsReparsePoint(codeSumsPath))
            {
                var codeSums = ParseChecksums(File.ReadAllBytes(codeSumsPath));
                totalEntries += codeSums.Count;
                foreach (var rel in codeSums.Keys) occupied.Add(rel, isDirectory: false);
            }

            var assetsDir = Path.Combine(appDirectory, ".gizlet", "assets");
            foreach (var other in manifest.Assets)
            {
                if (!other.Download || string.Equals(other.Name, declared.Name, StringComparison.Ordinal)) continue;
                var otherMetaBase = AssetMetaBaseName(other.Name);
                var otherSumsPath = Path.Combine(assetsDir, $"{otherMetaBase}.{ChecksumsName}");
                if (File.Exists(otherSumsPath) && !IsReparsePoint(otherSumsPath))
                {
                    var otherSums = ParseChecksums(File.ReadAllBytes(otherSumsPath));
                    totalEntries += otherSums.Count;
                    foreach (var rel in otherSums.Keys)
                    {
                        if (rel == AssetMetaName) continue;
                        occupied.Add(PackageManifest.JoinMount(other.Mount, rel), isDirectory: false);
                    }
                }
                var otherDirsPath = Path.Combine(assetsDir, $"{otherMetaBase}.{AssetDirsSuffix}");
                if (File.Exists(otherDirsPath) && !IsReparsePoint(otherDirsPath))
                {
                    foreach (var rel in ParseAssetDirs(File.ReadAllBytes(otherDirsPath), other.Name))
                    {
                        occupied.Add(PackageManifest.JoinMount(other.Mount, rel), isDirectory: true);
                    }
                }
            }
            if (totalEntries > PackageManifest.MaxSplitEntries)
                throw new GizletException(GizletError.PackageTooLarge, $"combined entries exceed {PackageManifest.MaxSplitEntries}");

            var unhostedMounts = manifest.Assets.Where(a => !a.Download && a.Mount.Length > 0).ToList();
            var regularNames = new HashSet<string>(StringComparer.Ordinal);
            var explicitDirs = new List<string>();
            var newMountedFiles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                var (rel, isDirectory) = Split(entry.FullName);
                if (!isDirectory && rel != ChecksumsName) regularNames.Add(rel);
                if (rel is AssetMetaName or ChecksumsName) continue;
                var mounted = PackageManifest.JoinMount(declared.Mount, rel);
                if (!PackagePath.IsValid(mounted))
                    throw new GizletException(GizletError.PackageBadPath, mounted);
                if (PackageManifest.IsGizletPath(mounted) || PackageManifest.HasManifestBasename(mounted))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: mounts onto reserved path `{mounted}`");
                foreach (var localSlot in unhostedMounts)
                {
                    if (CollidesWithLocalMount(mounted, isDirectory, localSlot.Mount))
                        throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: `{mounted}` collides with local mount `{localSlot.Mount}`");
                }
                occupied.Add(mounted, isDirectory);
                if (isDirectory) explicitDirs.Add(rel);
                else newMountedFiles.Add(mounted);
            }

            foreach (var rel in regularNames)
            {
                if (!listedHashes.ContainsKey(rel))
                    throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {rel} is not listed");
            }
            foreach (var rel in listedHashes.Keys)
            {
                if (!regularNames.Contains(rel))
                    throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {rel} is listed but missing");
            }
            if (!string.Equals(listedHashes[AssetMetaName], Convert.ToHexStringLower(SHA256.HashData(metaBytes)), StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {AssetMetaName} does not match");

            // Track previous files of this slot (if replacing/repairing) so stale entries are pruned afterward.
            EnsureSafeRelativePath(appDirectory, ".gizlet/assets");
            var metaBase = AssetMetaBaseName(declared.Name);
            var prevMountedFiles = new List<string>();
            var finalSumsPath = Path.Combine(assetsDir, $"{metaBase}.{ChecksumsName}");
            if (File.Exists(finalSumsPath) && !IsReparsePoint(finalSumsPath))
            {
                try
                {
                    foreach (var rel in ParseChecksums(File.ReadAllBytes(finalSumsPath)).Keys)
                    {
                        if (rel != AssetMetaName) prevMountedFiles.Add(PackageManifest.JoinMount(declared.Mount, rel));
                    }
                }
                catch (GizletException)
                {
                }
            }
            // Validate every target path (new entries + stale files) before modifying anything in appDirectory.
            foreach (var entry in archive.Entries)
            {
                var (rel, _) = Split(entry.FullName);
                if (rel is AssetMetaName or ChecksumsName) continue;
                EnsureSafeRelativePath(appDirectory, PackageManifest.JoinMount(declared.Mount, rel));
            }
            foreach (var oldMounted in prevMountedFiles)
            {
                if (newMountedFiles.Contains(oldMounted)) continue;
                if (!PackagePath.IsValid(oldMounted) || PackageManifest.IsGizletPath(oldMounted) || PackageManifest.HasManifestBasename(oldMounted))
                    continue;
                EnsureSafeRelativePath(appDirectory, oldMounted);
            }

            // Phase 1: Stage and SHA-256-verify the entire .gzla pack under .gizlet/ (same filesystem)
            // BEFORE modifying any live files under appDirectory.
            var gizletDir = Path.Combine(appDirectory, ".gizlet");
            System.IO.Directory.CreateDirectory(gizletDir);
            var stagingDir = Path.Combine(gizletDir, $"staging-{metaBase}-{Guid.NewGuid():N}");
            var backupDir = Path.Combine(stagingDir, ".backup");
            System.IO.Directory.CreateDirectory(stagingDir);
            var stagedDirs = new List<string>();
            var stagedFiles = new List<(string Mounted, string StagedPath)>();
            try
            {
                long totalUnpacked = metaBytes.Length + checksumsBytes.Length;
                var buffer = new byte[1 << 16];
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (rel, isDirectory) = Split(entry.FullName);
                    if (rel is AssetMetaName or ChecksumsName) continue;
                    var mounted = PackageManifest.JoinMount(declared.Mount, rel);
                    if (isDirectory)
                    {
                        stagedDirs.Add(mounted);
                        continue;
                    }
                    var stagedPath = PackagePath.Resolve(stagingDir, mounted);
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    try
                    {
                        using var input = entry.Open();
                        using var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                        long written = 0;
                        int read;
                        while ((read = input.Read(buffer)) > 0)
                        {
                            written += read;
                            totalUnpacked += read;
                            if (written > entry.Length || totalUnpacked > PackageManifest.MaxSplitUnpackedBytes)
                                throw new GizletException(GizletError.PackageTooLarge, mounted);
                            hash.AppendData(buffer, 0, read);
                            output.Write(buffer, 0, read);
                        }
                        if (written != entry.Length)
                            throw new GizletException(GizletError.PackageBadAsset, $"{mounted} is cut short");
                    }
                    catch (InvalidDataException e)
                    {
                        throw new GizletException(GizletError.PackageBadAsset, $"{mounted}: {e.Message}", e);
                    }
                    var actualHash = Convert.ToHexStringLower(hash.GetHashAndReset());
                    if (!string.Equals(listedHashes[rel], actualHash, StringComparison.Ordinal))
                        throw new GizletException(GizletError.PackageChecksums, $"{declared.Name}: {rel} does not match");
                    stagedFiles.Add((mounted, stagedPath));
                }

                // Phase 2: Commit staged files into live appDirectory with full backup & rollback on failure.
                System.IO.Directory.CreateDirectory(assetsDir);
                var addingSumsPath = Path.Combine(assetsDir, $".adding-{metaBase}.{ChecksumsName}");
                var dirsPath = Path.Combine(assetsDir, $"{metaBase}.{AssetDirsSuffix}");
                var appRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
                var createdDirs = new List<string>();
                var committedFiles = new List<(string LivePath, string? BackupPath)>();
                string? dirsBackupPath = null;
                var wroteDirs = false;
                try
                {
                    File.WriteAllBytes(addingSumsPath, checksumsBytes);
                    foreach (var mountedDir in stagedDirs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        EnsureSafeRelativePath(appDirectory, mountedDir);
                        CreateDirectoriesTracked(appRootFull, PackagePath.Resolve(appDirectory, mountedDir), createdDirs);
                    }
                    foreach (var (mounted, stagedPath) in stagedFiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        EnsureSafeRelativePath(appDirectory, mounted);
                        var livePath = PackagePath.Resolve(appDirectory, mounted);
                        CreateDirectoriesTracked(appRootFull, Path.GetDirectoryName(livePath)!, createdDirs);
                        beforeCommitMove?.Invoke(mounted);
                        string? backupPath = null;
                        if (File.Exists(livePath))
                        {
                            var attrs = File.GetAttributes(livePath);
                            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(livePath, attrs & ~FileAttributes.ReadOnly);
                            System.IO.Directory.CreateDirectory(backupDir);
                            backupPath = Path.Combine(backupDir, $"file-{committedFiles.Count:D6}.bak");
                            File.Move(livePath, backupPath);
                        }
                        File.Move(stagedPath, livePath);
                        committedFiles.Add((livePath, backupPath));
                    }

                    explicitDirs.Sort(StringComparer.Ordinal);
                    var dirsBytes = explicitDirs.Count == 0 ? [] : Encoding.UTF8.GetBytes(string.Join('\n', explicitDirs) + '\n');
                    if (File.Exists(dirsPath) && !IsReparsePoint(dirsPath))
                    {
                        System.IO.Directory.CreateDirectory(backupDir);
                        dirsBackupPath = Path.Combine(backupDir, "meta.DIRS.bak");
                        File.Copy(dirsPath, dirsBackupPath, overwrite: true);
                    }
                    File.WriteAllBytes(dirsPath, dirsBytes);
                    wroteDirs = true;
                    File.Move(addingSumsPath, finalSumsPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(addingSumsPath) && !IsReparsePoint(addingSumsPath)) File.Delete(addingSumsPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    if (wroteDirs)
                    {
                        try
                        {
                            if (dirsBackupPath is not null && File.Exists(dirsBackupPath))
                                File.Move(dirsBackupPath, dirsPath, overwrite: true);
                            else if (File.Exists(dirsPath) && !IsReparsePoint(dirsPath))
                                File.Delete(dirsPath);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    for (var i = committedFiles.Count - 1; i >= 0; i--)
                    {
                        var (livePath, backupPath) = committedFiles[i];
                        try
                        {
                            if (File.Exists(livePath) && !IsReparsePoint(livePath))
                            {
                                var attrs = File.GetAttributes(livePath);
                                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(livePath, attrs & ~FileAttributes.ReadOnly);
                                File.Delete(livePath);
                            }
                            if (backupPath is not null && File.Exists(backupPath))
                            {
                                File.Move(backupPath, livePath, overwrite: true);
                            }
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    for (var i = createdDirs.Count - 1; i >= 0; i--)
                    {
                        var dir = createdDirs[i];
                        try
                        {
                            if (System.IO.Directory.Exists(dir) && !IsReparsePoint(dir)
                                && !System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                            {
                                System.IO.Directory.Delete(dir, recursive: false);
                            }
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    throw;
                }
            }
            finally
            {
                try { SafeDeleteDirectory(stagingDir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            // Prune stale files from a previous install of this exact slot, verifying every component from appDirectory.
            foreach (var oldMounted in prevMountedFiles)
            {
                if (newMountedFiles.Contains(oldMounted)) continue;
                if (!PackagePath.IsValid(oldMounted) || PackageManifest.IsGizletPath(oldMounted) || PackageManifest.HasManifestBasename(oldMounted))
                    continue;
                EnsureSafeRelativePath(appDirectory, oldMounted);
                var full = PackagePath.Resolve(appDirectory, oldMounted);
                if (File.Exists(full))
                {
                    var attrs = File.GetAttributes(full);
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, attrs & ~FileAttributes.ReadOnly);
                    File.Delete(full);
                    PruneEmptyParents(Path.GetDirectoryName(full)!, appDirectory);
                }
            }
        }
    }

    /// <summary>
    /// Removes an optional hosted (<c>download = true</c>, <c>required = false</c>) asset pack from an
    /// installed app directory using <c>.gizlet/assets/&lt;name&gt;.CHECKSUMS</c>, keeping the base app,
    /// other assets, and all saves intact. Returns <see langword="true"/> if files were removed.
    /// </summary>
    public static bool RemoveAsset(string appDirectory, PackageManifest manifest, string assetName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var declared = manifest.Assets.FirstOrDefault(a => string.Equals(a.Name, assetName, StringComparison.Ordinal))
            ?? throw new GizletException(GizletError.PackageBadAsset, $"asset `{assetName}` not declared in manifest");
        if (!declared.Download)
            throw new GizletException(GizletError.PackageBadAsset, $"asset `{assetName}` has download=false");
        if (declared.Required)
            throw new GizletException(GizletError.AssetRequired, assetName);
        if (!System.IO.Directory.Exists(appDirectory) || IsReparsePoint(appDirectory))
            throw new GizletException(GizletError.AppNotInstalled, manifest.Id);

        var assetsDir = Path.Combine(appDirectory, ".gizlet", "assets");
        EnsureSafeRelativePath(appDirectory, ".gizlet/assets");
        var metaBase = AssetMetaBaseName(assetName);
        var addingPath = Path.Combine(assetsDir, $".adding-{metaBase}.{ChecksumsName}");
        if (File.Exists(addingPath) && !IsReparsePoint(addingPath)) File.Delete(addingPath);

        var sumsPath = Path.Combine(assetsDir, $"{metaBase}.{ChecksumsName}");
        var dirsPath = Path.Combine(assetsDir, $"{metaBase}.{AssetDirsSuffix}");
        if (!File.Exists(sumsPath))
        {
            if (File.Exists(dirsPath) && !IsReparsePoint(dirsPath)) File.Delete(dirsPath);
            return false;
        }
        if (IsReparsePoint(sumsPath))
            throw new GizletException(GizletError.PackageLink, sumsPath);

        // Collect protected paths owned by code CHECKSUMS and other installed hosted slots.
        var protectedKeys = new HashSet<string>(StringComparer.Ordinal);
        var codeSumsPath = Path.Combine(appDirectory, ChecksumsName);
        if (File.Exists(codeSumsPath) && !IsReparsePoint(codeSumsPath))
        {
            foreach (var rel in ParseChecksums(File.ReadAllBytes(codeSumsPath)).Keys)
                protectedKeys.Add(PackagePath.CollisionKey(rel));
        }
        foreach (var other in manifest.Assets)
        {
            if (!other.Download || string.Equals(other.Name, assetName, StringComparison.Ordinal)) continue;
            var otherSumsPath = Path.Combine(assetsDir, $"{AssetMetaBaseName(other.Name)}.{ChecksumsName}");
            if (File.Exists(otherSumsPath) && !IsReparsePoint(otherSumsPath))
            {
                foreach (var rel in ParseChecksums(File.ReadAllBytes(otherSumsPath)).Keys)
                {
                    if (rel != AssetMetaName) protectedKeys.Add(PackagePath.CollisionKey(PackageManifest.JoinMount(other.Mount, rel)));
                }
            }
        }

        var listed = ParseChecksums(File.ReadAllBytes(sumsPath));
        var mountedFiles = new List<string>(listed.Count);
        foreach (var rel in listed.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rel == AssetMetaName) continue;
            if (!PackagePath.IsValid(rel) || PackageManifest.IsGizletPath(rel) || PackageManifest.HasManifestBasename(rel) || rel == ChecksumsName)
                throw new GizletException(GizletError.PackageBadPath, rel);
            var mounted = PackageManifest.JoinMount(declared.Mount, rel);
            if (!PackagePath.IsValid(mounted) || PackageManifest.IsGizletPath(mounted) || PackageManifest.HasManifestBasename(mounted))
                throw new GizletException(GizletError.PackageBadPath, mounted);
            if (protectedKeys.Contains(PackagePath.CollisionKey(mounted)))
                throw new GizletException(GizletError.PackageBadAsset, $"{assetName}: {mounted} overlaps protected file");
            mountedFiles.Add(mounted);
        }

        var recordedDirs = new List<string>();
        if (File.Exists(dirsPath) && !IsReparsePoint(dirsPath))
        {
            foreach (var rel in ParseAssetDirs(File.ReadAllBytes(dirsPath), assetName))
                recordedDirs.Add(PackageManifest.JoinMount(declared.Mount, rel));
        }

        // Validate every path component from appDirectory down to each deletion target before deleting anything.
        foreach (var mounted in mountedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeRelativePath(appDirectory, mounted);
        }

        foreach (var mounted in mountedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeRelativePath(appDirectory, mounted);
            var full = PackagePath.Resolve(appDirectory, mounted);
            if (File.Exists(full))
            {
                var attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, attrs & ~FileAttributes.ReadOnly);
                File.Delete(full);
            }
            if (Path.GetDirectoryName(full) is { } parent) PruneEmptyParents(parent, appDirectory);
        }

        // Remove recorded directories deepest-first when empty.
        foreach (var dirRel in recordedDirs.OrderByDescending(d => d.Length))
        {
            var fullDir = PackagePath.Resolve(appDirectory, dirRel);
            PruneEmptyParents(fullDir, appDirectory);
        }
        if (declared.Mount.Length > 0)
        {
            PruneEmptyParents(PackagePath.Resolve(appDirectory, declared.Mount), appDirectory);
        }

        File.Delete(sumsPath);
        if (File.Exists(dirsPath) && !IsReparsePoint(dirsPath)) File.Delete(dirsPath);
        return true;
    }

    static void CreateDirectoriesTracked(string rootFull, string targetDirFull, List<string> createdDirs)
    {
        if (System.IO.Directory.Exists(targetDirFull)) return;
        var toCreate = new Stack<string>();
        var cur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirFull));
        while (cur.Length > rootFull.Length
            && cur.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !System.IO.Directory.Exists(cur))
        {
            toCreate.Push(cur);
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent)) break;
            cur = Path.TrimEndingDirectorySeparator(parent);
        }
        while (toCreate.Count > 0)
        {
            var dir = toCreate.Pop();
            System.IO.Directory.CreateDirectory(dir);
            createdDirs.Add(dir);
        }
    }

    static void EnsureSafeRelativePath(string root, string mountedRelPath)
    {
        if (TryIsReparsePoint(root))
            throw new GizletException(GizletError.PackageLink, mountedRelPath);
        var cur = root;
        foreach (var part in mountedRelPath.Split('/'))
        {
            cur = Path.Combine(cur, part);
            if (TryIsReparsePoint(cur))
                throw new GizletException(GizletError.PackageLink, mountedRelPath);
        }
    }

    static bool HasReparsePointFromRoot(string rootFull, string targetFull)
    {
        if (TryIsReparsePoint(rootFull)) return true;
        var rel = Path.GetRelativePath(rootFull, targetFull);
        if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal)) return true;
        var cur = rootFull;
        foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            if (TryIsReparsePoint(cur)) return true;
        }
        return false;
    }

    static void PruneEmptyParents(string directory, string stopAtRoot)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAtRoot));
        var gizletFull = Path.Combine(rootFull, ".gizlet");
        var cur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (HasReparsePointFromRoot(rootFull, cur)) return;
        while (cur.Length > rootFull.Length
            && cur.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(cur, gizletFull, StringComparison.OrdinalIgnoreCase)
                || cur.StartsWith(gizletFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (!System.IO.Directory.Exists(cur) || IsReparsePoint(cur)) break;
            try
            {
                if (System.IO.Directory.EnumerateFileSystemEntries(cur).Any()) break;
                System.IO.Directory.Delete(cur, recursive: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                break;
            }
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent)) break;
            cur = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    /// <summary>
    /// Recursively deletes <paramref name="directory"/> without ever traversing into NTFS junctions or
    /// symbolic links: reparse point directories are unlinked directly via <c>Directory.Delete(path, false)</c>,
    /// guaranteeing user disk files mounted into an app directory are never deleted or modified.
    /// </summary>
    public static void SafeDeleteDirectory(string directory)
    {
        if (!System.IO.Directory.Exists(directory)) return;
        if (IsReparsePoint(directory))
        {
            System.IO.Directory.Delete(directory, recursive: false);
            return;
        }
        foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(directory))
        {
            var attrs = File.GetAttributes(entry);
            var isLink = (attrs & FileAttributes.ReparsePoint) != 0;
            if ((attrs & FileAttributes.Directory) != 0)
            {
                if (isLink || new DirectoryInfo(entry).LinkTarget is not null)
                    System.IO.Directory.Delete(entry, recursive: false);
                else
                    SafeDeleteDirectory(entry);
            }
            else
            {
                if (!isLink && new FileInfo(entry).LinkTarget is null && (attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        var dirAttrs = File.GetAttributes(directory);
        if ((dirAttrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(directory, dirAttrs & ~FileAttributes.ReadOnly);
        System.IO.Directory.Delete(directory, recursive: false);
    }

    static bool TryIsReparsePoint(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) return true;
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
            return (attrs & FileAttributes.Directory) != 0 && new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    static bool IsReparsePoint(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) return true;
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
        FileSystemInfo info = (attrs & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
        return info.LinkTarget is not null;
    }

    static byte[] ReadBounded(ZipArchiveEntry entry, int maxBytes, GizletError tooLargeError, string label)
    {
        using var input = entry.Open();
        var buffer = new byte[maxBytes + 1];
        var read = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read > maxBytes)
            throw new GizletException(tooLargeError, $"{label} is larger than {maxBytes} bytes");
        return buffer.AsSpan(0, read).ToArray();
    }

    static (string Path, bool IsDirectory) Split(string name) =>
        name.EndsWith('/') ? (name[..^1], true) : (name, false);

    /// <summary>Tracks occupied paths and ancestor directories across code <c>.gzl</c> and mounted <c>.gzla</c> packs.</summary>
    internal sealed class PathOccupancy(bool windowsRules)
    {
        readonly Dictionary<string, bool> entries = new(StringComparer.Ordinal);

        string Key(string path) => windowsRules ? PackagePath.CollisionKey(path) : path;

        public void Add(string path, bool isDirectory)
        {
            for (var slash = path.IndexOf('/', StringComparison.Ordinal); slash > 0; slash = path.IndexOf('/', slash + 1))
            {
                var parent = Key(path[..slash]);
                if (entries.TryGetValue(parent, out var parentIsDir))
                {
                    if (!parentIsDir) throw new GizletException(GizletError.PackageDuplicatePath, path);
                }
                else
                {
                    entries[parent] = true;
                }
            }
            var key = Key(path);
            if (entries.TryGetValue(key, out var existingIsDir))
            {
                if (isDirectory && existingIsDir) return;
                throw new GizletException(GizletError.PackageDuplicatePath, path);
            }
            entries[key] = isDirectory;
        }
    }

    /// <summary>The package's files by path, after checking every entry's name and type.</summary>
    static Dictionary<string, ZipArchiveEntry> CheckEntries(
        ZipArchive archive,
        bool windowsRules = true,
        int maxEntries = MaxEntries,
        bool isAssetPack = false,
        PathOccupancy? occupied = null)
    {
        if (archive.Entries.Count > maxEntries) throw new GizletException(GizletError.PackageTooLarge, $"{archive.Entries.Count} entries");
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        occupied ??= new PathOccupancy(windowsRules);
        long declared = 0;
        foreach (var entry in archive.Entries)
        {
            var (path, isDirectory) = Split(entry.FullName);
            var valid = windowsRules ? PackagePath.IsValid(path) : Card.HandheldPackage.IsCanonical(path);
            if (!valid) throw new GizletException(GizletError.PackageBadPath, entry.FullName);
            if (entry.IsEncrypted) throw new GizletException(GizletError.PackageEncrypted, path);
            // Unix file types and special permission bits in the high half of external attributes.
            var mode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            var type = mode & 0xF000;
            if (type == 0xA000) throw new GizletException(GizletError.PackageLink, path);
            if (type != 0 && type != (isDirectory ? 0x4000 : 0x8000)) throw new GizletException(GizletError.PackageBadPath, $"{path} is not a regular file");
            if (isAssetPack && (mode & 0x0C00) != 0) throw new GizletException(GizletError.PackageBadAsset, $"{path} has setuid/setgid bit");
            if (isDirectory && entry.Length != 0) throw new GizletException(GizletError.PackageBadPath, entry.FullName);
            if (isAssetPack)
            {
                if (PackageManifest.HasManifestBasename(path))
                    throw new GizletException(GizletError.PackageBadAsset, $"{path} is forbidden in .gzla");
                if (PackageManifest.IsGizletPath(path))
                    throw new GizletException(GizletError.PackageBadAsset, $"{path} writes to reserved .gizlet/");
            }
            occupied.Add(path, isDirectory);
            if (isDirectory) continue;
            declared += entry.Length;
            if (declared > MaxUnpackedBytes) throw new GizletException(GizletError.PackageTooLarge, $"{declared} bytes unpacked");
            files[path] = entry;
        }
        return files;
    }

    internal static Dictionary<string, string> ParseChecksums(byte[] checksums)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(checksums);
        }
        catch (DecoderFallbackException)
        {
            throw new GizletException(GizletError.PackageChecksums, "not UTF-8");
        }
        var listed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line.Length < 67 || line[64] != ' ' || (line[65] != ' ' && line[65] != '*'))
            {
                throw new GizletException(GizletError.PackageChecksums, $"malformed line: {line}");
            }
            var hex = line[..64];
            if (!hex.All(Uri.IsHexDigit)) throw new GizletException(GizletError.PackageChecksums, $"malformed line: {line}");
            var path = line[66..];
            if (!listed.TryAdd(path, hex.ToLowerInvariant())) throw new GizletException(GizletError.PackageChecksums, $"{path} is listed twice");
        }
        return listed;
    }

    /// <summary>
    /// <c>CHECKSUMS</c> lists the SHA-256 of every other file, one <c>&lt;hex&gt;  &lt;path&gt;</c> line each, and nothing else.
    /// </summary>
    internal static void CheckChecksums(byte[] checksums, Dictionary<string, string> hashes)
    {
        var listed = ParseChecksums(checksums);
        foreach (var (path, hash) in hashes)
        {
            if (path == ChecksumsName) continue;
            if (!listed.Remove(path, out var expected)) throw new GizletException(GizletError.PackageChecksums, $"{path} is not listed");
            if (expected != hash) throw new GizletException(GizletError.PackageChecksums, $"{path} does not match");
        }
        if (listed.Count > 0) throw new GizletException(GizletError.PackageChecksums, $"{listed.Keys.First()} is listed but missing");
    }
}
