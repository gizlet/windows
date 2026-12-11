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

    public bool IsService => Kind == "service";
    public bool IsRuntime => Kind == "runtime";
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

    public static HandheldPackageInfo Read(string path, HandheldTarget target, CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Read(file, target, cancellationToken);
    }

    public static HandheldPackageInfo Read(Stream package, HandheldTarget target, CancellationToken cancellationToken = default)
    {
        string sha256;
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            package.Position = 0;
            var buffer = new byte[1 << 16];
            int read;
            while ((read = package.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }
            sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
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
            var directories = new HashSet<string>(StringComparer.Ordinal);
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
                    if (files.ContainsKey(name) || !directories.Add(name)) throw new GizletException(GizletError.PackageDuplicatePath, name);
                    continue;
                }
                if (directories.Contains(name) || !files.TryAdd(name, entry)) throw new GizletException(GizletError.PackageDuplicatePath, name);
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
                        written += read;
                        if (written > entry.Length) throw new GizletException(GizletError.PackageUnreadable, $"{name} is longer than it says");
                        hash.AppendData(chunk, 0, read);
                        kept?.Write(chunk, 0, read);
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
            Packages.PackageReader.CheckChecksums(checksumsBytes!, hashes);
            var info = Manifest(manifestBytes!, files.Keys, package.Length, sha256, total);
            if (!target.Runs(info.Target)) throw new GizletException(GizletError.HandheldWrongTarget, info.Target);
            if (!target.RunsTier(info.Tier)) throw new GizletException(GizletError.HandheldNeedsFull, info.Tier);
            return info;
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
            default:
                throw Bad($"schema {schema} with kind {kind ?? "(none)"} is not supported");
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
        else if (schema == 3 && kind == "app" && runner is not null)
        {
            if (entry is { Length: > 0 } && string.IsNullOrWhiteSpace(entry)) throw new GizletException(GizletError.PackageNoEntry, entry);
        }
        else if (string.IsNullOrWhiteSpace(entry))
        {
            throw Bad("manifest has no entry");
        }
        var nonEmptyEntry = string.IsNullOrEmpty(entry) ? null : entry;
        if (nonEmptyEntry is not null && (!IsCanonical(nonEmptyEntry) || (payload is null && rootfs is null && !fileSet.Contains(nonEmptyEntry))))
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
            Size = size,
            Sha256 = sha256,
            UnpackedBytes = unpacked,
            Capabilities = capabilities,
        };
    }

    static GizletException Bad(string detail) => new(GizletError.PackageBadManifest, detail);
}
