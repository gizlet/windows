using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gizlet.Core.Card;

/// <summary>
/// What a card's handheld runs, from its <c>device/info.json</c>: the targets (its own first, then
/// static musl programs of its CPU) and the tier. A card without the file is an R36: lite, aarch64.
/// </summary>
public sealed record HandheldTarget(IReadOnlyList<string> Targets, string Tier)
{
    public const string Gnu = "aarch64-unknown-linux-gnu";
    public const string Musl = "aarch64-unknown-linux-musl";

    public static HandheldTarget R36 { get; } = new([Gnu, Musl], "lite");

    public static HandheldTarget Of(DeviceInfo? info) => new(
        info?.Targets is { Count: > 0 } targets ? targets : R36.Targets,
        info?.Tier is "full" ? "full" : "lite");

    public bool Runs(string target) => Targets.Contains(target, StringComparer.Ordinal);

    /// <summary><c>lite</c> packages run on every handheld, <c>full</c> ones only on full-tier handhelds.</summary>
    public bool RunsTier(string tier) => tier == "lite" || (tier == "full" && Tier == "full");

    /// <summary>Whether a Store gizlet has a package for handhelds such as this one, by its targets.</summary>
    public static bool ForHandhelds(IEnumerable<string> targets) => targets.Any(t => t is Gnu or Musl);
}

/// <summary>A handheld package, checked: its manifest, size, SHA-256 and unpacked size.</summary>
public sealed record HandheldPackageInfo
{
    public int Schema { get; init; } = 1;
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
    public required string Version { get; init; }
    public required string Target { get; init; }
    public required string Tier { get; init; }
    public string? Category { get; init; }
    public string? Color { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public required long UnpackedBytes { get; init; }
    /// <summary>
    /// The kernel capabilities a service declares (<c>capabilities</c>: <c>CAP_NET_ADMIN</c>,
    /// <c>CAP_NET_BIND_SERVICE</c>, <c>CAP_NET_RAW</c>), which a handheld that runs services without root gives it.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public string? Entry { get; init; }
    public string? Rootfs { get; init; }
    public string? Runner { get; init; }
    public IReadOnlyList<string> Runtimes { get; init; } = [];
    public IReadOnlyList<string> Args { get; init; } = [];
    public string? Payload { get; init; }
    public IReadOnlyList<string> MountNames { get; init; } = [];
    public string? Platform { get; init; }
    /// <summary>Gizlet OS app permissions declared in <c>manifest.json</c> (e.g. <c>assets.scan</c>, <c>store.install</c>).</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];
    /// <summary>Shared <c>.gzla</c> asset packs declared in a Schema 4 manifest; empty for non-split packages.</summary>
    public IReadOnlyList<Packages.ManifestAsset> Assets { get; init; } = [];
    /// <summary>Per-asset unpacked payload bytes when validated via <see cref="HandheldPackage.ReadWithAssets"/>.</summary>
    public IReadOnlyDictionary<string, long> AssetUnpackedBytes { get; init; } = new Dictionary<string, long>();

    public bool IsService => Kind == "service";
    public bool IsRuntime => Kind == "runtime";
    public bool IsSplit => Schema is 4 or 5 && Assets.Count > 0;
    public IReadOnlyList<Packages.ManifestAsset> HostedAssets => Assets.Where(a => a.Download).ToList();
    public IReadOnlyList<Packages.ManifestAsset> RequiredHostedAssets => Assets.Where(a => a.IsRequiredHosted).ToList();
    public IReadOnlyList<Packages.ManifestAsset> OptionalHostedAssets => Assets.Where(a => a.IsOptionalHosted).ToList();
    public IReadOnlyList<string> RuntimeDependencies => Packages.PackageManifest.CollectRuntimeDeps(Runner, Runtimes);

    /// <summary>The name the inbox gives it, as the Store names release assets.</summary>
    public string File => PlanChange.PackageFile(Id, Version, Target, Tier);

    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name;
}

/// <summary>
/// Checks a <c>.gzl</c> for a handheld as the handheld's installer does, without unpacking it:
/// canonical entry names, no links, devices or encryption, the size limits, <c>CHECKSUMS</c>
/// covering exactly the other files, a manifest with a valid ID, kind, target and tier, and an entry
/// file; then that the card's handheld runs its target and tier.
/// </summary>
public static class HandheldPackage
{
    const int MaxEntries = 20_000;
    const long MaxTotalBytes = 8L << 30;
    const long MaxManifestBytes = 64 << 10;
    const long MaxChecksumsBytes = 4 << 20;

    public static HandheldPackageInfo Read(string path, HandheldTarget target, CancellationToken cancellationToken = default) =>
        Read(path, target, verifyProgress: null, cancellationToken);

    /// <summary>Reads and verifies a handheld <c>.gzl</c>, reporting monotonic <c>0..1</c> verification progress.</summary>
    public static HandheldPackageInfo Read(string path, HandheldTarget target, IProgress<double>? verifyProgress, CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Read(file, target, verifyProgress, cancellationToken);
    }

    /// <summary>
    /// Reads only the Schema 4 or Schema 5 split asset declaration (<c>id</c> and <c>assets[]</c>) from a handheld
    /// <c>.gzl</c> using POSIX-compatible rules (never rejecting valid Linux paths such as <c>bin/aux</c>).
    /// Returns <see langword="null"/> for non-split packages (<c>schema &lt; 4</c>).
    /// </summary>
    internal static (string Id, IReadOnlyList<Packages.ManifestAsset> Assets)? ReadSplitDeclaration(string packagePath)
    {
        using var file = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        try
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
            var manifestEntry = archive.Entries.FirstOrDefault(e => e.FullName == "manifest.json");
            if (manifestEntry is null) return null;
            using var input = manifestEntry.Open();
            var buffer = new byte[MaxManifestBytes + 1];
            var read = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read > MaxManifestBytes) throw new GizletException(GizletError.PackageBadManifest, "manifest.json is larger than 64 KiB");
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read), new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("schema", out var schemaEl)
                || schemaEl.ValueKind != JsonValueKind.Number
                || !schemaEl.TryGetInt32(out var schema)
                || schema is not (4 or 5))
            {
                return null;
            }
            if (!doc.RootElement.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                throw new GizletException(GizletError.PackageBadManifest, "manifest.json id is missing");
            var id = idEl.GetString()!;
            if (!Packages.PackageManifest.IsValidId(id))
                throw new GizletException(GizletError.PackageBadManifest, $"invalid id `{id}`");
            var assets = Packages.PackageManifest.ParseAssets(doc.RootElement, schema);
            return (id, assets);
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
        catch (JsonException e)
        {
            throw new GizletException(GizletError.PackageBadManifest, e.Message, e);
        }
    }

    /// <summary>
    /// Checks a handheld <c>.gzl</c> together with its companion Schema 1 <c>.gzla</c> asset packs:
    /// validates every <c>.gzla</c> archive's size, SHA-256, <c>asset.json</c> and <c>CHECKSUMS</c>,
    /// enforces entry-level and file-vs-directory ancestor disjointness across the code pack and all
    /// mounted asset packs, checks combined 20,000-entry and 4 GiB limits, and confirms a runner app's
    /// <c>entry</c> exists across the merged tree.
    /// </summary>
    public static HandheldPackageInfo ReadWithAssets(
        string packagePath,
        IReadOnlyList<Packages.AssetInput>? assets,
        HandheldTarget target,
        bool resolveSiblingAssets = false,
        CancellationToken cancellationToken = default) =>
        ReadWithAssets(packagePath, assets, target, verifyProgress: null, resolveSiblingAssets, cancellationToken);

    /// <summary>
    /// Checks a handheld <c>.gzl</c> together with its companion Schema 1 <c>.gzla</c> asset packs,
    /// reporting monotonic <c>0..1</c> verification progress across the code archive and all local asset packs.
    /// </summary>
    public static HandheldPackageInfo ReadWithAssets(
        string packagePath,
        IReadOnlyList<Packages.AssetInput>? assets,
        HandheldTarget target,
        IProgress<double>? verifyProgress,
        bool resolveSiblingAssets = false,
        CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        long codeWeight = Math.Max(file.Length, 1L);
        long plannedAssetWeight = assets is { Count: > 0 }
            ? assets.Where(a => !a.Reuse && a.Size > 0).Sum(a => a.Size)
            : 0L;
        if (assets is null && resolveSiblingAssets && ReadSplitDeclaration(packagePath) is { Assets: { Count: > 0 } decls })
        {
            plannedAssetWeight = decls.Where(a => a.Download && a.Size > 0).Sum(a => a.Size);
        }
        double totalWeight = codeWeight + plannedAssetWeight;
        Action<double>? codeReport = verifyProgress is null
            ? null
            : p => verifyProgress.Report(Math.Clamp(p * codeWeight / totalWeight, 0, 1));
        var (info, codeFiles, codeEntryCount, occupied) = ReadInternal(file, target, codeReport, cancellationToken);
        if (!info.IsSplit)
        {
            if (assets is { Count: > 0 })
                throw new GizletException(GizletError.PackageBadAsset, "unexpected asset packs for non-split package");
            verifyProgress?.Report(1.0);
            return info;
        }

        IReadOnlyList<Packages.AssetInput>? effectiveAssets = assets;
        if (effectiveAssets is null && resolveSiblingAssets)
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(packagePath)) ?? "";
            var found = new List<Packages.AssetInput>(info.Assets.Count);
            foreach (var asset in info.Assets)
            {
                if (!asset.Download) continue;
                var fileName = Packages.PackageManifest.AssetFileName(info.Id, asset.Name);
                var full = Path.Combine(folder, fileName);
                if (!File.Exists(full))
                {
                    if (asset.Required) throw new GizletException(GizletError.PackageMissingAsset, fileName);
                    continue;
                }
                found.Add(new Packages.AssetInput(asset.Name, asset.Mount, asset.Size, asset.Sha256, FilePath: full));
            }
            effectiveAssets = found;
        }
        effectiveAssets ??= [];

        var toCheck = ResolveHandheldAssetsToCheck(info, effectiveAssets);
        var unhostedMounts = info.Assets.Where(a => !a.Download && a.Mount.Length > 0).ToList();

        var totalEntries = codeEntryCount;
        var totalUnpacked = info.UnpackedBytes;
        if (totalUnpacked > Packages.PackageManifest.MaxSplitUnpackedBytes)
            throw new GizletException(GizletError.PackageTooLarge, $"{totalUnpacked} bytes unpacked");

        var combinedFiles = new HashSet<string>(codeFiles, StringComparer.Ordinal);
        var perAssetUnpacked = new Dictionary<string, long>(StringComparer.Ordinal);
        var allLocal = true;

        var actualLocalAssetWeight = toCheck.Where(pair => !pair.Provided.Reuse).Sum(pair => Math.Max(pair.Declared.Size, 1L));
        var finalTotalWeight = (double)(codeWeight + actualLocalAssetWeight);
        double weightOffset = codeWeight;

        foreach (var (declared, provided) in toCheck)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provided.Reuse)
            {
                allLocal = false;
                continue;
            }
            if (string.IsNullOrEmpty(provided.FilePath))
                throw new GizletException(GizletError.PackageMissingAsset, Packages.PackageManifest.AssetFileName(info.Id, declared.Name));

            var thisWeight = Math.Max(declared.Size, 1L);
            var startWeight = weightOffset;
            Action<double>? assetReport = verifyProgress is null
                ? null
                : p => verifyProgress.Report(Math.Clamp((startWeight + p * thisWeight) / finalTotalWeight, 0, 1));
            var (assetFiles, assetEntries, assetBytes) = ReadAssetPack(provided.FilePath, info.Id, declared, unhostedMounts, occupied, assetReport, cancellationToken);
            weightOffset += thisWeight;
            totalEntries += assetEntries;
            if (totalEntries > MaxEntries)
                throw new GizletException(GizletError.PackageTooLarge, $"{totalEntries} entries");
            totalUnpacked += assetBytes;
            if (totalUnpacked > Packages.PackageManifest.MaxSplitUnpackedBytes)
                throw new GizletException(GizletError.PackageTooLarge, $"{totalUnpacked} bytes unpacked");
            foreach (var mounted in assetFiles) combinedFiles.Add(mounted);
            perAssetUnpacked[declared.Name] = assetBytes;
        }

        if (allLocal && info.Entry is { } entryPath && info.Payload is null && info.Rootfs is null
            && !combinedFiles.Contains(entryPath)
            && !(info.Schema == 5 && info.Runner is not null && Packages.PackageManifest.IsEntryCoveredByLocalSlot(info.Assets, entryPath)))
        {
            throw new GizletException(GizletError.PackageNoEntry, entryPath);
        }

        verifyProgress?.Report(1.0);
        return info with { UnpackedBytes = totalUnpacked, AssetUnpackedBytes = perAssetUnpacked };
    }

    static List<(Packages.ManifestAsset Declared, Packages.AssetInput Provided)> ResolveHandheldAssetsToCheck(
        HandheldPackageInfo info,
        IReadOnlyList<Packages.AssetInput> effectiveAssets)
    {
        var result = new List<(Packages.ManifestAsset, Packages.AssetInput)>();
        if (info.Schema == 4)
        {
            if (effectiveAssets.Count == 0)
                throw new GizletException(GizletError.PackageMissingAsset, Packages.PackageManifest.AssetFileName(info.Id, info.Assets[0].Name));
            if (effectiveAssets.Count != info.Assets.Count)
                throw new GizletException(GizletError.PackageBadAsset, $"expected {info.Assets.Count} assets, got {effectiveAssets.Count}");
            for (var i = 0; i < info.Assets.Count; i++)
            {
                var declared = info.Assets[i];
                var provided = effectiveAssets[i];
                ValidateHandheldAssetMatch(declared, provided);
                result.Add((declared, provided));
            }
            return result;
        }

        var byName = new Dictionary<string, Packages.AssetInput>(StringComparer.Ordinal);
        foreach (var provided in effectiveAssets)
        {
            if (!byName.TryAdd(provided.Name, provided))
                throw new GizletException(GizletError.PackageBadAsset, $"duplicate asset `{provided.Name}`");
            var declared = info.Assets.FirstOrDefault(a => string.Equals(a.Name, provided.Name, StringComparison.Ordinal));
            if (declared is null)
                throw new GizletException(GizletError.PackageBadAsset, $"unknown asset `{provided.Name}`");
            if (!declared.Download)
                throw new GizletException(GizletError.PackageBadAsset, $"asset `{provided.Name}` has download=false and cannot be supplied as .gzla");
            ValidateHandheldAssetMatch(declared, provided);
        }
        foreach (var declared in info.Assets)
        {
            if (!declared.Download) continue;
            if (byName.TryGetValue(declared.Name, out var provided))
            {
                result.Add((declared, provided));
            }
            else if (declared.Required)
            {
                throw new GizletException(GizletError.PackageMissingAsset, Packages.PackageManifest.AssetFileName(info.Id, declared.Name));
            }
        }
        return result;
    }

    static void ValidateHandheldAssetMatch(Packages.ManifestAsset declared, Packages.AssetInput provided)
    {
        if (!string.Equals(declared.Name, provided.Name, StringComparison.Ordinal)
            || !string.Equals(declared.Mount, provided.Mount, StringComparison.Ordinal)
            || declared.Size != provided.Size
            || !string.Equals(declared.Sha256, provided.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new GizletException(GizletError.PackageBadAsset, $"asset `{declared.Name}` metadata mismatch");
        }
    }

    static bool CollidesPosixMount(string path, bool isDirectory, string mount)
    {
        if (mount.Length == 0) return false;
        if (string.Equals(path, mount, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(mount + "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // A regular file at an ancestor path obstructs creating the mount underneath it;
        // an explicit ancestor directory (e.g. `rom/` above `rom/game.gba`) is valid.
        return !isDirectory && mount.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
    }

    public static HandheldPackageInfo Read(Stream package, HandheldTarget target, CancellationToken cancellationToken = default) =>
        Read(package, target, verifyProgress: null, cancellationToken);

    /// <summary>Reads and verifies a handheld <c>.gzl</c> stream, reporting monotonic <c>0..1</c> verification progress.</summary>
    public static HandheldPackageInfo Read(Stream package, HandheldTarget target, IProgress<double>? verifyProgress, CancellationToken cancellationToken = default)
    {
        var result = ReadInternal(package, target, verifyProgress is null ? null : verifyProgress.Report, cancellationToken).Info;
        verifyProgress?.Report(1.0);
        return result;
    }

    const long VerifyReportStrideBytes = 256 << 10;

    static (HandheldPackageInfo Info, HashSet<string> Files, int EntryCount, PosixOccupancy Occupied) ReadInternal(
        Stream package, HandheldTarget target, Action<double>? reportProgress, CancellationToken cancellationToken)
    {
        string sha256;
        var outerTotal = Math.Max(package.Length, 1L);
        long outerDone = 0;
        long nextOuterReport = VerifyReportStrideBytes;
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            package.Position = 0;
            var buffer = new byte[1 << 16];
            int read;
            while ((read = package.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                outerDone += read;
                if (reportProgress is not null && outerDone >= nextOuterReport)
                {
                    reportProgress(0.5 * Math.Clamp((double)outerDone / outerTotal, 0, 1));
                    nextOuterReport = outerDone + VerifyReportStrideBytes;
                }
            }
            sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            reportProgress?.Invoke(0.5);
        }
        package.Position = 0;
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
            if (archive.Entries.Count > MaxEntries) throw new GizletException(GizletError.PackageTooLarge, $"{archive.Entries.Count} entries");
            var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            var occupied = new PosixOccupancy();
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.EndsWith('/') ? entry.FullName[..^1] : entry.FullName;
                var isDirectory = entry.FullName.EndsWith('/');
                if (!IsCanonical(name)) throw new GizletException(GizletError.PackageBadPath, entry.FullName);
                if (entry.IsEncrypted) throw new GizletException(GizletError.PackageEncrypted, name);
                var type = (entry.ExternalAttributes >> 16) & 0xF000;
                if (type == 0xA000) throw new GizletException(GizletError.PackageLink, name);
                if (type != 0 && type != (isDirectory ? 0x4000 : 0x8000)) throw new GizletException(GizletError.PackageBadPath, $"{name} is not a regular file");
                if (isDirectory)
                {
                    if (!occupied.TryAddDirectory(name)) throw new GizletException(GizletError.PackageDuplicatePath, name);
                    continue;
                }
                if (!occupied.TryAddFile(name) || !files.TryAdd(name, entry)) throw new GizletException(GizletError.PackageDuplicatePath, name);
                total += entry.Length;
                if (total > MaxTotalBytes) throw new GizletException(GizletError.PackageTooLarge, $"{total} bytes unpacked");
            }
            if (!files.TryGetValue("manifest.json", out var manifestEntry)) throw new GizletException(GizletError.PackageNoManifest, "manifest.json");
            if (manifestEntry.Length > MaxManifestBytes) throw new GizletException(GizletError.PackageBadManifest, "manifest.json is larger than 64 KiB");
            if (!files.TryGetValue("CHECKSUMS", out var checksumsEntry)) throw new GizletException(GizletError.PackageChecksums, "CHECKSUMS is missing");
            if (checksumsEntry.Length > MaxChecksumsBytes) throw new GizletException(GizletError.PackageChecksums, "CHECKSUMS is larger than 4 MiB");

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            byte[]? manifestBytes = null, checksumsBytes = null;
            var chunk = new byte[1 << 16];
            var innerTotal = Math.Max(total, 1L);
            long innerDone = 0;
            long nextInnerReport = VerifyReportStrideBytes;
            foreach (var (name, entry) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var kept = name is "manifest.json" or "CHECKSUMS" ? new MemoryStream() : null;
                try
                {
                    using var input = entry.Open();
                    long written = 0;
                    int read;
                    while ((read = input.Read(chunk)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        written += read;
                        if (written > entry.Length) throw new GizletException(GizletError.PackageUnreadable, $"{name} is longer than it says");
                        hash.AppendData(chunk, 0, read);
                        kept?.Write(chunk, 0, read);
                        innerDone += read;
                        if (reportProgress is not null && innerDone >= nextInnerReport)
                        {
                            reportProgress(0.5 + 0.5 * Math.Clamp((double)innerDone / innerTotal, 0, 1));
                            nextInnerReport = innerDone + VerifyReportStrideBytes;
                        }
                    }
                    if (written != entry.Length) throw new GizletException(GizletError.PackageUnreadable, $"{name} is cut short");
                }
                catch (InvalidDataException e)
                {
                    throw new GizletException(GizletError.PackageUnreadable, $"{name}: {e.Message}", e);
                }
                hashes[name] = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (name == "manifest.json") manifestBytes = kept!.ToArray();
                if (name == "CHECKSUMS") checksumsBytes = kept!.ToArray();
            }
            reportProgress?.Invoke(1.0);
            Packages.PackageReader.CheckChecksums(checksumsBytes!, hashes);
            var info = Manifest(manifestBytes!, files.Keys, package.Length, sha256, total);
            if (info.IsSplit)
            {
                var unhostedMounts = info.Assets.Where(a => !a.Download && a.Mount.Length > 0).ToList();
                foreach (var entry in archive.Entries)
                {
                    var isDirectory = entry.FullName.EndsWith('/');
                    var name = isDirectory ? entry.FullName[..^1] : entry.FullName;
                    if (Packages.PackageManifest.IsGizletPath(name))
                        throw new GizletException(GizletError.PackageBadPath, $"{name} writes to reserved .gizlet/");
                    foreach (var localSlot in unhostedMounts)
                    {
                        if (CollidesPosixMount(name, isDirectory, localSlot.Mount))
                            throw new GizletException(GizletError.PackageBadAsset, $"{name} collides with local asset mount `{localSlot.Mount}`");
                    }
                }
            }
            if (!target.Runs(info.Target)) throw new GizletException(GizletError.HandheldWrongTarget, info.Target);
            if (!target.RunsTier(info.Tier)) throw new GizletException(GizletError.HandheldNeedsFull, info.Tier);
            return (info, new HashSet<string>(files.Keys, StringComparer.Ordinal), archive.Entries.Count, occupied);
        }
    }

    static (List<string> MountedFiles, int EntryCount, long UnpackedBytes) ReadAssetPack(
        string assetPath,
        string appId,
        Packages.ManifestAsset declared,
        IReadOnlyList<Packages.ManifestAsset> unhostedMounts,
        PosixOccupancy occupied,
        Action<double>? reportProgress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(assetPath))
            throw new GizletException(GizletError.PackageMissingAsset, Path.GetFileName(assetPath));
        using var file = new FileStream(assetPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        if (file.Length > Packages.PackageManifest.MaxAssetPackBytes)
            throw new GizletException(GizletError.PackageTooLarge, $"{declared.Name}: {file.Length} bytes");
        if (file.Length != declared.Size)
            throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: size {file.Length}, expected {declared.Size}");
        var outerTotal = Math.Max(file.Length, 1L);
        long outerDone = 0;
        long nextOuterReport = VerifyReportStrideBytes;
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[1 << 16];
            int read;
            while ((read = file.Read(buf)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buf, 0, read);
                outerDone += read;
                if (reportProgress is not null && outerDone >= nextOuterReport)
                {
                    reportProgress(0.5 * Math.Clamp((double)outerDone / outerTotal, 0, 1));
                    nextOuterReport = outerDone + VerifyReportStrideBytes;
                }
            }
            if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), declared.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: SHA-256 mismatch");
            reportProgress?.Invoke(0.5);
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
            if (archive.Entries.Count > MaxEntries)
                throw new GizletException(GizletError.PackageTooLarge, $"{declared.Name}: {archive.Entries.Count} entries");
            var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            var localOccupied = new PosixOccupancy();
            long payloadUnpacked = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.EndsWith('/') ? entry.FullName[..^1] : entry.FullName;
                var isDirectory = entry.FullName.EndsWith('/');
                if (!IsCanonical(name)) throw new GizletException(GizletError.PackageBadPath, entry.FullName);
                if (Packages.PackageManifest.IsGizletPath(name))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: forbidden .gizlet/ entry {name}");
                if (Packages.PackageManifest.HasManifestBasename(name))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: forbidden manifest.json entry {name}");
                if (entry.IsEncrypted) throw new GizletException(GizletError.PackageEncrypted, name);
                var type = (entry.ExternalAttributes >> 16) & 0xF000;
                if (type == 0xA000) throw new GizletException(GizletError.PackageLink, name);
                if (type != 0 && type != (isDirectory ? 0x4000 : 0x8000)) throw new GizletException(GizletError.PackageBadPath, $"{name} is not a regular file");
                if (isDirectory)
                {
                    if (!localOccupied.TryAddDirectory(name)) throw new GizletException(GizletError.PackageDuplicatePath, name);
                    continue;
                }
                if (!localOccupied.TryAddFile(name) || !files.TryAdd(name, entry)) throw new GizletException(GizletError.PackageDuplicatePath, name);
                if (name is not ("asset.json" or "CHECKSUMS"))
                {
                    payloadUnpacked += entry.Length;
                    if (payloadUnpacked > Packages.PackageManifest.MaxSplitUnpackedBytes)
                        throw new GizletException(GizletError.PackageTooLarge, $"{declared.Name}: {payloadUnpacked} bytes unpacked");
                }
            }
            if (!files.TryGetValue("asset.json", out var metaEntry))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json is missing");
            if (metaEntry.Length > MaxManifestBytes)
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json is larger than 64 KiB");
            if (!files.TryGetValue("CHECKSUMS", out var sumsEntry))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: CHECKSUMS is missing");
            if (sumsEntry.Length > MaxChecksumsBytes)
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: CHECKSUMS is larger than 4 MiB");

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            byte[]? metaBytes = null, sumsBytes = null;
            var chunk = new byte[1 << 16];
            var innerTotal = Math.Max(payloadUnpacked + metaEntry.Length + sumsEntry.Length, 1L);
            long innerDone = 0;
            long nextInnerReport = VerifyReportStrideBytes;
            foreach (var (name, entry) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var kept = name is "asset.json" or "CHECKSUMS" ? new MemoryStream() : null;
                try
                {
                    using var input = entry.Open();
                    long written = 0;
                    int read;
                    while ((read = input.Read(chunk)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        written += read;
                        if (written > entry.Length) throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {name} is longer than it says");
                        hash.AppendData(chunk, 0, read);
                        kept?.Write(chunk, 0, read);
                        innerDone += read;
                        if (reportProgress is not null && innerDone >= nextInnerReport)
                        {
                            reportProgress(0.5 + 0.5 * Math.Clamp((double)innerDone / innerTotal, 0, 1));
                            nextInnerReport = innerDone + VerifyReportStrideBytes;
                        }
                    }
                    if (written != entry.Length) throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {name} is cut short");
                }
                catch (InvalidDataException e)
                {
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {name}: {e.Message}", e);
                }
                hashes[name] = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (name == "asset.json") metaBytes = kept!.ToArray();
                if (name == "CHECKSUMS") sumsBytes = kept!.ToArray();
            }
            reportProgress?.Invoke(1.0);
            try
            {
                Packages.PackageReader.CheckChecksums(sumsBytes!, hashes);
            }
            catch (GizletException e)
            {
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: {e.Detail}", e);
            }
            var meta = Packages.AssetPackMeta.Parse(metaBytes!);
            if (!string.Equals(meta.Id, appId, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json id `{meta.Id}` does not match `{appId}`");
            if (!string.Equals(meta.Name, declared.Name, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json name `{meta.Name}` does not match `{declared.Name}`");
            if (!string.Equals(meta.Mount, declared.Mount, StringComparison.Ordinal))
                throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: asset.json mount `{meta.Mount}` does not match `{declared.Mount}`");

            var mountedFiles = new List<string>(files.Count);
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.EndsWith('/') ? entry.FullName[..^1] : entry.FullName;
                var isDirectory = entry.FullName.EndsWith('/');
                if (!isDirectory && name is "asset.json" or "CHECKSUMS") continue;
                var mounted = Packages.PackageManifest.JoinMount(declared.Mount, name);
                if (!IsCanonical(mounted) || Packages.PackageManifest.IsGizletPath(mounted) || Packages.PackageManifest.HasManifestBasename(mounted))
                    throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: forbidden mounted path {mounted}");
                foreach (var localSlot in unhostedMounts)
                {
                    if (CollidesPosixMount(mounted, isDirectory, localSlot.Mount))
                        throw new GizletException(GizletError.PackageBadAsset, $"{declared.Name}: `{mounted}` collides with local mount `{localSlot.Mount}`");
                }
                if (isDirectory)
                {
                    if (!occupied.TryAddDirectory(mounted, allowExistingDir: true))
                        throw new GizletException(GizletError.PackageDuplicatePath, mounted);
                }
                else
                {
                    if (!occupied.TryAddFile(mounted))
                        throw new GizletException(GizletError.PackageDuplicatePath, mounted);
                    mountedFiles.Add(mounted);
                }
            }
            return (mountedFiles, archive.Entries.Count, payloadUnpacked + sumsBytes!.Length);
        }
    }

    sealed class PosixOccupancy
    {
        readonly HashSet<string> files = new(StringComparer.Ordinal);
        readonly HashSet<string> explicitDirs = new(StringComparer.Ordinal);
        readonly HashSet<string> impliedDirs = new(StringComparer.Ordinal);

        public bool TryAddDirectory(string path, bool allowExistingDir = false)
        {
            if (!RegisterAncestors(path)) return false;
            if (files.Contains(path)) return false;
            if (!allowExistingDir && !explicitDirs.Add(path)) return false;
            impliedDirs.Add(path);
            return true;
        }

        public bool TryAddFile(string path)
        {
            if (!RegisterAncestors(path)) return false;
            if (impliedDirs.Contains(path) || explicitDirs.Contains(path)) return false;
            return files.Add(path);
        }

        bool RegisterAncestors(string path)
        {
            var slash = path.IndexOf('/');
            while (slash > 0)
            {
                var ancestor = path[..slash];
                if (files.Contains(ancestor)) return false;
                impliedDirs.Add(ancestor);
                slash = path.IndexOf('/', slash + 1);
            }
            return true;
        }
    }

    /// <summary>A relative, <c>/</c>-separated name with no empty, <c>.</c> or <c>..</c> part, as the handheld accepts.</summary>
    internal static bool IsCanonical(string name) =>
        name.Length is > 0 and <= 4096 && name[0] != '/' && !name.Contains('\\', StringComparison.Ordinal) && !name.Contains('\0', StringComparison.Ordinal)
        && !name.Contains(':', StringComparison.Ordinal) && name.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    static HandheldPackageInfo Manifest(byte[] bytes, IEnumerable<string> files, long size, string sha256, long unpacked)
    {
        var fileSet = files as IReadOnlySet<string> ?? files.ToHashSet(StringComparer.Ordinal);
        JsonObject manifest;
        try
        {
            manifest = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as JsonObject
                ?? throw Bad("manifest.json must be a JSON object");
        }
        catch (JsonException e)
        {
            throw Bad($"not JSON: {e.Message}");
        }
        var schema = Nodes.Number(manifest["schema"]) ?? 1;
        var kind = Nodes.Text(manifest["kind"]);
        switch (schema)
        {
            case 1 when kind is null or "app":
                kind = "app";
                break;
            case 2 when kind is "app" or "service":
                break;
            case 3 when kind is "app" or "service" or "runtime":
                break;
            case 4 or 5 when kind is "app" or "service":
                break;
            default:
                throw Bad($"schema {schema} with kind {kind ?? "(none)"} is not supported");
        }
        List<Packages.ManifestAsset> assets;
        if (schema is 4 or 5)
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            assets = Packages.PackageManifest.ParseAssets(doc.RootElement, (int)schema);
        }
        else if (manifest["assets"] is not null)
        {
            throw Bad($"schema {schema} manifest cannot declare assets");
        }
        else
        {
            assets = [];
        }
        if (Nodes.Number(manifest["runtime"]) is { } runtime && runtime != 1) throw Bad($"unsupported Gizlet runtime {runtime}");
        string Required(string field) => Nodes.Text(manifest[field]) is { } value && value.Trim().Length > 0 ? value : throw Bad($"manifest has no {field}");
        List<string> StringList(string field)
        {
            if (manifest[field] is not { } node) return [];
            if (node is not JsonArray list) throw Bad($"manifest.{field} must be an array");
            var items = new List<string>(list.Count);
            foreach (var item in list)
            {
                items.Add(Nodes.Text(item) ?? throw Bad($"manifest.{field} must contain only strings"));
            }
            return items;
        }

        var id = Required("id");
        var name = Required("name");
        var version = Required("version");
        var entry = Nodes.Text(manifest["entry"]);
        var tier = Nodes.Text(manifest["tier"]) ?? "";
        var target = Nodes.Text(manifest["target"]) ?? "";
        var runner = Nodes.Text(manifest["runner"]);
        var runtimes = StringList("runtimes");
        var args = StringList("args");
        var mountNames = StringList("mount_names");
        var rootfs = Nodes.Text(manifest["rootfs"]);
        var payload = Nodes.Text(manifest["payload"]);
        var platform = Nodes.Text(manifest["platform"]);
        var permissions = StringList("permissions");
        var capabilities = StringList("capabilities");
        if (!Packages.PackageManifest.IsValidId(id) || id.Length > 128) throw new GizletException(GizletError.HandheldBadId, id);
        if (tier is not ("lite" or "full")) throw Bad($"tier {tier} must be lite or full");
        if (target.Split('-').Length < 3) throw Bad($"target {target} is not a target triple");
        if (runner is not null && !Packages.PackageManifest.IsValidDep(runner)) throw Bad($"runner {runner} is invalid");
        foreach (var dep in runtimes)
        {
            if (!Packages.PackageManifest.IsValidDep(dep)) throw Bad($"runtime dependency {dep} is invalid");
        }
        if (kind == "runtime")
        {
            if (string.IsNullOrWhiteSpace(rootfs)) throw Bad($"{id} is a runtime and must declare rootfs");
            if (entry is { Length: > 0 } && string.IsNullOrWhiteSpace(entry)) throw new GizletException(GizletError.PackageNoEntry, entry);
        }
        else if (schema >= 3 && kind == "app" && runner is not null)
        {
            if (entry is { Length: > 0 } && string.IsNullOrWhiteSpace(entry)) throw new GizletException(GizletError.PackageNoEntry, entry);
        }
        else if (string.IsNullOrWhiteSpace(entry))
        {
            throw Bad("manifest has no entry");
        }
        var nonEmptyEntry = string.IsNullOrEmpty(entry) ? null : entry;
        var entryMayBeInAsset = schema is 4 or 5 && kind == "app" && runner is not null;
        if (nonEmptyEntry is not null && (!IsCanonical(nonEmptyEntry) || (payload is null && rootfs is null && !entryMayBeInAsset && !fileSet.Contains(nonEmptyEntry))))
            throw new GizletException(GizletError.PackageNoEntry, nonEmptyEntry);
        if (rootfs is not null)
        {
            if (kind == "service") throw Bad($"{id} is a service, which cannot have rootfs");
            if (!IsCanonical(rootfs)) throw Bad($"rootfs {rootfs} is not a canonical relative path");
            if (!fileSet.Contains(rootfs)) throw new GizletException(GizletError.PackageNoEntry, rootfs);
        }
        if (payload is not null)
        {
            if (kind != "app") throw Bad($"{id} cannot declare payload");
            if (!IsCanonical(payload) || payload.Contains('/', StringComparison.Ordinal)) throw Bad($"payload {payload} must be a single filename");
            if (!fileSet.Contains(payload)) throw new GizletException(GizletError.PackageNoEntry, payload);
        }
        foreach (var mountName in mountNames)
        {
            if (!IsCanonical(mountName) || mountName.Contains('/', StringComparison.Ordinal))
                throw Bad($"mount_names entry {mountName} must be a single filename");
        }
        if (capabilities.Count > 0)
        {
            if (kind != "service") throw Bad($"{id} is not a service; only services may declare capabilities");
            var seenCaps = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cap in capabilities)
            {
                if (!Packages.PackageManifest.IsSupportedCapability(cap)) throw Bad($"unsupported capability `{cap}`");
                if (!seenCaps.Add(cap)) throw Bad($"duplicate capability `{cap}`");
            }
        }
        if (!PlanChange.IsPlainName(PlanChange.PackageFile(id, version, target, tier)) || version.Contains('/', StringComparison.Ordinal))
            throw Bad($"version {version} cannot name a file");
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (manifest["names"] is JsonObject languages)
        {
            foreach (var (language, value) in languages)
            {
                if (Nodes.Text(value) is { Length: > 0 } text) names[language] = text;
            }
        }
        return new HandheldPackageInfo
        {
            Schema = (int)schema,
            Id = id,
            Kind = kind,
            Name = name,
            Names = names,
            Version = version,
            Target = target,
            Tier = tier,
            Category = Nodes.Text(manifest["category"]),
            Color = Nodes.Text(manifest["color"]),
            Entry = nonEmptyEntry,
            Rootfs = rootfs,
            Runner = runner,
            Runtimes = runtimes,
            Args = args,
            Payload = payload,
            MountNames = mountNames,
            Platform = platform,
            Permissions = permissions,
            Size = size,
            Sha256 = sha256,
            UnpackedBytes = unpacked,
            Capabilities = capabilities,
            Assets = assets,
        };
    }

    static GizletException Bad(string detail) => new(GizletError.PackageBadManifest, detail);
}
