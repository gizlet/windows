using System.Buffers.Binary;
using System.Globalization;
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

    public static BootInfo Unknown { get; } = new(null, null, new HashSet<string>());

    /// <summary>The kernel's <c>Machine model:</c> exactly, as an image's update models list it (<see cref="Flash.UpdateModels"/>).</summary>
    public string? MachineModel { get; init; }

    /// <summary>Canonical SoC board detected from <c>GIZLETBOOT</c> (<c>boot.scr</c> or root <c>*.dtb</c> files), or <see langword="null"/> if unknown.</summary>
    public string? Board { get; init; }

    /// <summary>Board selection metadata from <c>GIZLETBOOT/dtbs/</c>, or <see langword="null"/> on older OS cards.</summary>
    public CardBoardConfig? BoardConfig { get; init; }

    /// <summary>Whether the desktop may change the card's apps and files.</summary>
    public bool Manageable => Features.Contains(CardInbox);

    [GeneratedRegex(@"^\[\s*[0-9.]+\] Machine model: (.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex MachineModelLine();

    [GeneratedRegex(@"PARTUUID=([0-9a-fA-F]{8})-")]
    private static partial Regex PartUuidPrefix();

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
        var board = DetectBoard(root);
        var boardConfig = CardBootLogs.ReadBoardConfig(new BootLogVolume(root, null, CardBootLogs.GizletBootLabel));
        return new BootInfo(model, lastBoot, features) { MachineModel = machine, Board = board, BoardConfig = boardConfig };
    }

    /// <summary>
    /// Detects the canonical SoC board from a mounted <c>GIZLETBOOT</c> folder without administrator rights:
    /// first by parsing the MBR disk signature in <c>boot.scr</c>'s <c>PARTUUID=&lt;8-hex&gt;-</c>, then falling
    /// back to root <c>*.dtb</c> filenames when unambiguous.
    /// </summary>
    public static string? DetectBoard(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            var scriptPath = Path.Combine(root, "boot.scr");
            var info = new FileInfo(scriptPath);
            if (info.Exists && info.Length > 0 && info.Length <= 64 << 10
                && BoardFromBootScript(File.ReadAllBytes(scriptPath)) is { } fromScript)
            {
                return fromScript;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        try
        {
            if (Directory.Exists(root))
            {
                return BoardFromBootFileNames(Directory.EnumerateFiles(root).Select(Path.GetFileName).OfType<string>());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return null;
    }

    /// <summary>Extracts a known Gizlet OS canonical board from <c>PARTUUID=&lt;8-hex&gt;-</c> in raw <c>boot.scr</c> bytes.</summary>
    public static string? BoardFromBootScript(ReadOnlySpan<byte> scriptBytes)
    {
        if (scriptBytes.IsEmpty) return null;
        var text = Encoding.ASCII.GetString(scriptBytes);
        var found = new HashSet<string>(StringComparer.Ordinal);
        for (var match = PartUuidPrefix().Match(text); match.Success; match = match.NextMatch())
        {
            if (uint.TryParse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var signature)
                && CardUpdate.BoardForDiskSignature(signature) is { } board)
            {
                found.Add(board);
            }
        }
        return found.Count == 1 ? found.First() : null;
    }

    /// <summary>Infers a canonical board from root boot partition filenames (<c>*.dtb</c>), returning <see langword="null"/> if none or ambiguous.</summary>
    public static string? BoardFromBootFileNames(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in names)
        {
            if (string.IsNullOrEmpty(raw) || !raw.EndsWith(".dtb", StringComparison.OrdinalIgnoreCase)) continue;
            if (raw.StartsWith("sun50i-a133-", StringComparison.OrdinalIgnoreCase)) found.Add(OsImages.A133);
            else if (raw.StartsWith("sun50i-h700-", StringComparison.OrdinalIgnoreCase)) found.Add(OsImages.H700);
            else if (raw.StartsWith("rk3326-", StringComparison.OrdinalIgnoreCase)) found.Add(OsImages.Rk3326);
        }
        return found.Count == 1 ? found.First() : null;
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
