using System.Buffers.Binary;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Gizlet.Core.Flash;

namespace Gizlet.Core.Card;

/// <summary>
/// What a Gizlet OS card's FAT boot partition (<c>GIZLETBOOT</c>) tells without administrator
/// rights: the model and time of the last boot from <c>gizlet.log</c>, and the image's
/// <c>features</c>. A card whose features lack <c>card-inbox</c> can be viewed but not changed.
/// </summary>
public sealed partial record BootInfo(string? Model, DateTimeOffset? LastBoot, IReadOnlySet<string> Features)
{
    public const string CardInbox = "card-inbox";
    /// <summary>
    /// The system takes the stars of apps installed on a card before its first start (<c>device/inbox-stars</c>),
    /// from Gizlet OS v0.5.2: without it, a new card's favourite apps go through the inbox to be starred.
    /// </summary>
    public const string CardInstall = "card-install";
    /// <summary>
    /// The system supports the TF1 4-partition storage-v2 layout (fixed-size ext4 p3 <c>GIZLETVAR</c>
    /// at <c>/var/lib/gizlet</c> + exFAT p4 <c>GIZLETDATA</c> at <c>/media/tf1</c>).
    /// </summary>
    public const string StorageV2 = "storage-v2";

    public static BootInfo Unknown { get; } = new(null, null, new HashSet<string>());

    /// <summary>The kernel's <c>Machine model:</c> from <c>gizlet.log</c>, if booted before.</summary>
    public string? MachineModel { get; init; }

    /// <summary>Board selection metadata from <c>GIZLETBOOT/dtbs/</c>, or <see langword="null"/> on older OS cards.</summary>
    public CardBoardConfig? BoardConfig { get; init; }

    /// <summary>
    /// Canonical SoC board detected from the card's boot partition (<c>dtbs/boards.json</c> <c>PARTUUID=</c>,
    /// <c>boot.scr</c> <c>PARTUUID=</c>, DTB filenames, or <c>gizlet.log</c> <c>Machine model:</c>).
    /// Used only as a non-locking initial default when selecting a card.
    /// </summary>
    public string? Board { get; init; }

    /// <summary>Whether the desktop may change the card's apps and files.</summary>
    public bool Manageable => Features.Contains(CardInbox);

    /// <summary>Whether the boot partition's <c>features</c> declares <see cref="StorageV2"/>.</summary>
    public bool HasStorageV2 => Features.Contains(StorageV2);

    [GeneratedRegex(@"^\[\s*[0-9.]+\] Machine model: (.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex MachineModelLine();

    /// <summary>Reads the boot partition mounted at <paramref name="root"/> (a drive or <c>\\?\Volume{…}\</c>).</summary>
    public static BootInfo Read(string root)
    {
        string? model = null, machine = null;
        DateTimeOffset? lastBoot = null;
        var log = Path.Combine(root, "gizlet.log");
        try
        {
            var info = new FileInfo(log);
            if (info.Exists && info.Length < 8 << 20)
            {
                machine = ModelFrom(File.ReadAllText(log));
                model = Display(machine);
                // FAT keeps no time zone; Gizlet OS writes it in UTC, which Windows reads as local time.
                lastBoot = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTime, DateTimeKind.Utc));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        var features = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var path = Path.Combine(root, "features");
            if (File.Exists(path) && new FileInfo(path).Length < 64 << 10) features = ParseFeatures(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        var boardConfig = CardBootLogs.ReadBoardConfig(new BootLogVolume(root, null, CardBootLogs.GizletBootLabel));
        var board = DetectBoard(root, boardConfig, machine);
        return new BootInfo(model, lastBoot, features) { MachineModel = machine, BoardConfig = boardConfig, Board = board };
    }

    /// <summary>
    /// Detects the canonical SoC board of a mounted <c>GIZLETBOOT</c> volume from <c>dtbs/boards.json</c>,
    /// <c>boot.scr</c> <c>PARTUUID=</c>, DTB filenames, or <c>gizlet.log</c> <c>Machine model:</c>.
    /// Ignores symlinks and reparse points.
    /// </summary>
    public static string? DetectBoard(string root, CardBoardConfig? boardConfig = null, string? machineModel = null)
    {
        // Prefer explicit PARTUUID evidence from boards.json and boot.scr before DTB-filename inference
        // so a rootless H700 boards.json never shadows an explicit LPDDR3 PARTUUID in boot.scr.
        if (boardConfig?.Catalog?.DetectedPartUuidBoard is { } fromCatalogPartUuid)
        {
            return fromCatalogPartUuid;
        }
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            if (CardBootLogs.TryResolveSafeFile(root, "boot.scr", out var bootScrPath)
                && TryReadHeadBytes(bootScrPath, 64 << 10) is { } bootScrBytes
                && BoardFromPartUuid(bootScrBytes) is { } fromBootScr)
            {
                return fromBootScr;
            }
        }
        if (boardConfig?.Catalog?.DetectedBoard is { } fromCatalogDtbs)
        {
            return fromCatalogDtbs;
        }
        if (boardConfig is { AvailableDtbs.Count: > 0 }
            && BoardFromDtbNames(boardConfig.AvailableDtbs) is { } fromDtbs)
        {
            return fromDtbs;
        }
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root)
            && BoardFromDtbNames(ListRegularDtbNames(root)) is { } fromRootDtbs)
        {
            return fromRootDtbs;
        }
        return BoardFromMachineModel(machineModel);
    }

    /// <summary>Parses known Gizlet OS <c>PARTUUID=&lt;8-hex&gt;-...</c> disk signatures from UTF-8 text.</summary>
    public static string? BoardFromPartUuid(string? text) =>
        string.IsNullOrEmpty(text) ? null : BoardFromPartUuid(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Scans raw bytes (such as <c>boot.scr</c> with its binary U-Boot header) for known
    /// <c>PARTUUID=&lt;8-hex&gt;</c> disk signatures. Returns <see langword="null"/> if none match or multiple SoCs conflict.
    /// </summary>
    public static string? BoardFromPartUuid(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> prefix = "partuuid="u8;
        if (bytes.Length < prefix.Length + 8) return null;
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var limit = bytes.Length - prefix.Length - 8;
        var i = 0;
        while (i <= limit)
        {
            var isMatch = true;
            for (var j = 0; j < prefix.Length; j++)
            {
                var b = bytes[i + j];
                var lower = b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;
                if (lower != prefix[j])
                {
                    isMatch = false;
                    break;
                }
            }
            if (isMatch)
            {
                var hexStart = i + prefix.Length;
                uint sig = 0;
                var validHex = true;
                for (var k = 0; k < 8; k++)
                {
                    var nibble = HexValue(bytes[hexStart + k]);
                    if (nibble < 0)
                    {
                        validHex = false;
                        break;
                    }
                    sig = (sig << 4) | (uint)nibble;
                }
                var nextIndex = hexStart + 8;
                var boundaryOk = nextIndex == bytes.Length || HexValue(bytes[nextIndex]) < 0;
                if (validHex && boundaryOk && CardUpdate.BoardForDiskSignature(sig) is { } found)
                {
                    matched.Add(found);
                }
                i = nextIndex;
            }
            else
            {
                i++;
            }
        }
        return matched.Count == 1 ? matched.First() : null;
    }

    /// <summary>
    /// Infers a canonical SoC board from <c>*.dtb</c> filenames (<c>dtbs/</c> or boot root).
    /// Returns <see langword="null"/> when unrecognized or when names from multiple distinct SoCs are mixed.
    /// </summary>
    public static string? BoardFromDtbNames(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in names)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var slash = raw.AsSpan().LastIndexOfAny('/', '\\');
            var name = (slash >= 0 ? raw[(slash + 1)..] : raw).ToLowerInvariant();
            if (!name.EndsWith(".dtb", StringComparison.Ordinal)) continue;
            if (name.StartsWith("sun50i-a133-", StringComparison.Ordinal))
            {
                matched.Add(OsImages.A133);
            }
            else if (name.StartsWith("sun50i-h700-", StringComparison.Ordinal))
            {
                matched.Add(OsImages.H700);
            }
            else if (name.StartsWith("rk3566-", StringComparison.Ordinal) || name.StartsWith("rg353", StringComparison.Ordinal))
            {
                matched.Add(OsImages.Rk3566);
            }
            else if (name.StartsWith("rk3326-", StringComparison.Ordinal)
                || name.StartsWith("r36s-", StringComparison.Ordinal)
                || name.StartsWith("r36max-", StringComparison.Ordinal)
                || name.StartsWith("rg351", StringComparison.Ordinal)
                || name is "k36.dtb" or "g80c.dtb" or "rgb10x.dtb" or "rgb20s.dtb")
            {
                matched.Add(OsImages.Rk3326);
            }
        }
        return matched.Count == 1 ? matched.First() : null;
    }

    /// <summary>Fallback canonical SoC board inference from the kernel <c>Machine model:</c> string.</summary>
    public static string? BoardFromMachineModel(string? model)
    {
        if (string.IsNullOrEmpty(model)) return null;
        var lower = model.ToLowerInvariant();
        if (lower.Contains("a133", StringComparison.Ordinal) || lower.Contains("trimui brick", StringComparison.Ordinal))
        {
            return OsImages.A133;
        }
        if (lower.Contains("h700", StringComparison.Ordinal)
            || lower.Contains("rg35xx", StringComparison.Ordinal)
            || lower.Contains("rg40xx", StringComparison.Ordinal)
            || lower.Contains("rg28xx", StringComparison.Ordinal)
            || lower.Contains("rgcubexx", StringComparison.Ordinal)
            || lower.Contains("rg34xx", StringComparison.Ordinal))
        {
            return OsImages.H700;
        }
        if (lower.Contains("rk3566", StringComparison.Ordinal) || lower.Contains("rg353", StringComparison.Ordinal))
        {
            return OsImages.Rk3566;
        }
        if (lower.Contains("rk3326", StringComparison.Ordinal)
            || lower.Contains("r36s", StringComparison.Ordinal)
            || lower.Contains("r36max", StringComparison.Ordinal)
            || lower.Contains("k36", StringComparison.Ordinal)
            || lower.Contains("g80c", StringComparison.Ordinal)
            || lower.Contains("rg351", StringComparison.Ordinal)
            || lower.Contains("rgb10x", StringComparison.Ordinal)
            || lower.Contains("rgb20s", StringComparison.Ordinal))
        {
            return OsImages.Rk3326;
        }
        return null;
    }

    static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1,
    };

    static byte[]? TryReadHeadBytes(string path, int limit)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var toRead = (int)Math.Min(stream.Length, limit);
            if (toRead <= 0) return null;
            var buffer = new byte[toRead];
            var read = stream.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
            return read == toRead ? buffer : buffer[..read];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    static List<string> ListRegularDtbNames(string root)
    {
        var names = new List<string>();
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive,
            };
            foreach (var fullPath in Directory.EnumerateFiles(root, "*.dtb", options))
            {
                var name = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                if (!CardBootLogs.TryResolveSafeFile(root, name, out _)) continue;
                names.Add(name.ToLowerInvariant());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
        return names;
    }

    /// <summary>The first <c>[ &lt;time&gt;] Machine model: &lt;model&gt;</c> line's model, as <c>flash.sh</c> reads it.</summary>
    public static string? ModelFrom(string log) => MachineModelLine().Match(log) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>The model as a person reads it: without a leading "Game Console ".</summary>
    public static string? Display(string? machineModel) =>
        machineModel is null ? null : machineModel.StartsWith("Game Console ", StringComparison.Ordinal) ? machineModel["Game Console ".Length..] : machineModel;

    /// <summary>One feature name per line.</summary>
    public static HashSet<string> ParseFeatures(string text) =>
        text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#')).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The <c>features</c> of a card image, read from the FAT16 boot partition (partition 1) inside
    /// it; empty when the image has none, as images before Gizlet OS v0.5.0.
    /// </summary>
    public static HashSet<string> ImageFeatures(Stream image)
    {
        try
        {
            return ReadImageFile(image, "FEATURES   ") is { } bytes ? ParseFeatures(Encoding.UTF8.GetString(bytes)) : [];
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>A small file in the root folder of the image's FAT16 boot partition, by its 8.3 name.</summary>
    static byte[]? ReadImageFile(Stream image, string shortName)
    {
        Span<byte> mbr = stackalloc byte[512];
        image.Position = 0;
        image.ReadExactly(mbr);
        if (mbr[510] != 0x55 || mbr[511] != 0xAA) return null;
        long start = BinaryPrimitives.ReadUInt32LittleEndian(mbr[(446 + 8)..]) * 512L;
        if (start <= 0 || start >= image.Length) return null;
        var boot = new byte[512];
        image.Position = start;
        image.ReadExactly(boot);
        int sectorSize = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
        int perCluster = boot[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(14));
        int fats = boot[16];
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(17));
        int fatSectors = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(22));
        if (sectorSize is not (512 or 1024 or 2048 or 4096) || perCluster == 0 || reserved == 0 || fats == 0 || rootEntries == 0 || fatSectors == 0) return null;
        var fat = start + (long)reserved * sectorSize;
        var root = fat + (long)fats * fatSectors * sectorSize;
        var data = root + ((rootEntries * 32L) + sectorSize - 1) / sectorSize * sectorSize;
        var directory = new byte[rootEntries * 32];
        image.Position = root;
        image.ReadExactly(directory);
        for (var at = 0; at < directory.Length; at += 32)
        {
            var entry = directory.AsSpan(at, 32);
            if (entry[0] == 0) break;
            if (entry[0] == 0xE5 || entry[11] == 0x0F || (entry[11] & 0x18) != 0) continue;
            if (!entry[..11].SequenceEqual(Encoding.ASCII.GetBytes(shortName))) continue;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(entry[28..]);
            if (size > 64 << 10) return null;
            int cluster = BinaryPrimitives.ReadUInt16LittleEndian(entry[26..]);
            var bytes = new byte[size];
            var clusterBytes = perCluster * sectorSize;
            var table = new byte[2];
            for (var done = 0; done < size;)
            {
                if (cluster < 2 || cluster >= 0xFFF0) return null;
                image.Position = data + (long)(cluster - 2) * clusterBytes;
                var length = (int)Math.Min(clusterBytes, size - done);
                image.ReadExactly(bytes, done, length);
                done += length;
                image.Position = fat + cluster * 2L;
                image.ReadExactly(table);
                cluster = BinaryPrimitives.ReadUInt16LittleEndian(table);
            }
            return bytes;
        }
        return null;
    }
}
