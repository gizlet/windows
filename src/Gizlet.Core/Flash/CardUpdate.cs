using System.Buffers.Binary;
using Gizlet.Core.Card;

namespace Gizlet.Core.Flash;

/// <summary>A file preserved from <c>GIZLETBOOT</c> across a keep-data system update.</summary>
public sealed record PreservedBootFile(string Name, byte[] Data)
{
    public const int MaxFileBytes = 1 << 20;
    public static IReadOnlyList<string> PreservedNames { get; } = ["authorized_keys", "setup.ini"];

    public static bool IsPreservedName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".."
            || name.Contains('/') || name.Contains('\\') || name.Contains('\0'))
        {
            return false;
        }
        return PreservedNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }
}

public static class CardUpdate
{
    const int SectorSize = 512;
    const int BootEntry = 446;
    const int RootEntry = 462;
    const int DataEntry = 478;
    /// <summary>MBR disk signature at offset 440 of a Rockchip RK3326 Gizlet OS image.</summary>
    public const uint Rk3326DiskSignature = 0x36335030;
    /// <summary>MBR disk signature at offset 440 of an Allwinner H700 Gizlet OS image.</summary>
    public const uint H700DiskSignature = 0x48373030;
    /// <summary>MBR disk signature at offset 440 of an Allwinner A133 Gizlet OS image.</summary>
    public const uint A133DiskSignature = 0x41313333;
    static ReadOnlySpan<byte> ProfilesUuid => [0xce, 0xf5, 0x8f, 0x4f, 0xa7, 0xa3, 0x40, 0xac, 0x9c, 0xb3, 0xbd, 0x8d, 0x89, 0xaa, 0xb6, 0x5f];

    /// <summary>The canonical Gizlet OS board for a known MBR disk signature, or <see langword="null"/> if unrecognized.</summary>
    public static string? BoardForDiskSignature(uint signature) => signature switch
    {
        Rk3326DiskSignature => OsImages.Rk3326,
        H700DiskSignature => OsImages.H700,
        A133DiskSignature => OsImages.A133,
        _ => null,
    };

    /// <summary>Whether <paramref name="signature"/> is a known Gizlet OS MBR disk signature.</summary>
    public static bool IsKnownDiskSignature(uint signature) => BoardForDiskSignature(signature) is not null;

    /// <summary>
    /// Prepares a keep-data system update that writes the target image's bootloader, boot partition,
    /// and rootfs (<c>[0, dataStart)</c>) while preserving the card's existing partition 3
    /// (<c>GIZLETVAR</c> / legacy <c>GIZLETDATA</c>) and partition 4 (<c>GIZLETDATA</c> exFAT on
    /// <c>storage-v2</c> cards) entries and contents. Refuses to downgrade an already 4-partition
    /// card to an image lacking <c>storage-v2</c> in <c>p1/features</c> before writing anything.
    /// Allows cross-SoC updates (e.g. A133 → RK3326) whenever the partition layout and ext4
    /// filesystem match.
    /// </summary>
    public static CardPlan Prepare(Stream image, IBlockDevice card, string? boardSelection = null)
    {
        if (card.SectorSize != SectorSize) throw Incompatible("logical sector size is not 512 bytes");
        var imageMbr = new byte[SectorSize];
        var cardMbr = new byte[SectorSize];
        image.Position = 0;
        image.ReadExactly(imageMbr);
        card.Read(0, cardMbr);

        var imageLayout = CardLayout.ParseMbr(imageMbr, image.Length);
        var cardLayout = CardLayout.ParseMbr(cardMbr, card.Length);
        var imageStart = imageLayout.DataStartBytes;
        var cardStart = cardLayout.DataStartBytes;
        if (imageStart != cardStart || cardLayout.Data.SectorCount < imageLayout.Data.SectorCount
            || !SamePartition(imageMbr, cardMbr, BootEntry) || !SamePartition(imageMbr, cardMbr, RootEntry))
        {
            throw Incompatible("the image and card partitions differ");
        }

        // Anti-downgrade guard: never update an already 4-partition storage-v2 card with an image
        // whose p1/features lacks storage-v2 (0 bytes written).
        if (cardLayout.IsFourPartition && !BootInfo.ImageFeatures(image).Contains(BootInfo.StorageV2))
        {
            throw new GizletException(GizletError.CardUpdateDowngrade, "cannot update a 4-partition storage-v2 card with an image lacking storage-v2");
        }

        Span<byte> superblock = stackalloc byte[1024];
        image.Position = imageStart + 1024;
        image.ReadExactly(superblock);
        CheckDataFilesystem(superblock);
        card.Read(cardStart + 1024, superblock);
        CheckDataFilesystem(superblock);
        var bootStart = cardLayout.Boot.StartBytes;
        var bootLength = cardLayout.Boot.LengthBytes;
        var preservedBootFiles = ReadPreservedBootFiles(card, bootStart, bootLength);

        // Explicit user board selection always wins; otherwise preserve existing dtbs/selection.txt
        // (or migrate legacy force-* once) only when staying on the same SoC. When switching SoCs
        // without an explicit selection, keep the target image's own default dtbs/selection.txt.
        var sameSoC = U32(imageMbr, 440) == U32(cardMbr, 440);
        string? effectiveSelection = null;
        if (!string.IsNullOrEmpty(boardSelection))
        {
            effectiveSelection = boardSelection;
        }
        else if (sameSoC)
        {
            if (Fat16Boot.ReadFile(card, bootStart, bootLength, "dtbs/selection.txt", limit: 4096) is { } existingSel)
            {
                var slice = existingSel.Length > 512 ? existingSel.AsSpan(0, 512) : existingSel.AsSpan();
                if (BoardSelection.TryParse(System.Text.Encoding.UTF8.GetString(slice), out var parsed)
                    && !string.Equals(parsed, BoardSelection.Auto, StringComparison.Ordinal))
                {
                    effectiveSelection = parsed;
                }
            }
            else
            {
                var migrated = BoardSelection.MigrateLegacyForceFlag(flag => Fat16Boot.FileExists(card, bootStart, bootLength, flag));
                if (!string.Equals(migrated, BoardSelection.Auto, StringComparison.Ordinal))
                {
                    effectiveSelection = migrated;
                }
            }
        }
        var selectionPatch = effectiveSelection is not null ? Fat16Boot.TryCreateSelectionPatch(image, effectiveSelection) : null;

        // Preserve both p3 (478..494) and p4 (494..510) from the card's MBR.
        cardMbr.AsSpan(DataEntry, 32).CopyTo(imageMbr.AsSpan(DataEntry));
        return new CardPlan(cardStart, imageMbr, [])
        {
            PartitionTableLast = true,
            SelectionPatch = selectionPatch,
            PreservedBootFiles = preservedBootFiles,
        };
    }

    /// <summary>
    /// The byte offset of a Gizlet OS card's ext4 system/data partition (partition 3), from its MBR,
    /// after checking the card has a valid 3-partition or 4-partition Gizlet OS layout.
    /// </summary>
    public static long DataOffset(ReadOnlySpan<byte> mbr, long diskBytes) => CardLayout.ParseMbr(mbr, diskBytes).DataStartBytes;

    static bool SamePartition(ReadOnlySpan<byte> image, ReadOnlySpan<byte> card, int entry) =>
        image[entry + 4] == card[entry + 4] && image.Slice(entry + 8, 8).SequenceEqual(card.Slice(entry + 8, 8));

    static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);

    static void CheckDataFilesystem(ReadOnlySpan<byte> superblock)
    {
        if (U16(superblock, 56) != 0xef53 || !superblock.Slice(104, 16).SequenceEqual(ProfilesUuid))
            throw Incompatible("the data partition is not a Gizlet OS local profiles filesystem");
    }

    /// <summary>
    /// Reads <c>authorized_keys</c> and <c>setup.ini</c> from a raw FAT16 boot partition before overwriting it.
    /// Rejects directories, duplicate case-insensitive entries, files larger than 1 MiB, and corrupt,
    /// cyclic, or truncated cluster chains without modifying the card.
    /// </summary>
    public static IReadOnlyList<PreservedBootFile> ReadPreservedBootFiles(
        IBlockDevice card,
        long offset,
        long length,
        int maxBytes = PreservedBootFile.MaxFileBytes)
    {
        if (maxBytes < 0) throw BootFilesInvalid("invalid size limit for preserved boot files");
        Span<byte> sector = stackalloc byte[SectorSize];
        card.Read(offset, sector);
        var rootEntries = U16(sector, 17);
        var reserved = U16(sector, 14);
        var fatCount = sector[16];
        var fatSectors = U16(sector, 22);
        var clusterSectors = sector[13];
        if (U16(sector, 11) != SectorSize || reserved == 0 || fatCount == 0 || fatSectors == 0 || rootEntries == 0)
        {
            throw Incompatible("cannot inspect the FAT16 boot partition");
        }
        long rootStart;
        long rootBytes;
        long dataStart;
        long fatTableBytes;
        try
        {
            rootStart = checked((reserved + (long)fatCount * fatSectors) * SectorSize);
            rootBytes = checked(((long)rootEntries * 32 + SectorSize - 1) / SectorSize * SectorSize);
            dataStart = checked(rootStart + rootBytes);
            fatTableBytes = checked((long)fatSectors * SectorSize);
        }
        catch (OverflowException)
        {
            throw Incompatible("cannot inspect the FAT16 boot partition");
        }
        if (dataStart > length)
        {
            throw Incompatible("cannot inspect the FAT16 boot partition");
        }

        var longName = "";
        ReadOnlySpan<int> nameOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        Span<char> fragment = stackalloc char[13];
        Span<byte> fatEntry = stackalloc byte[2];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preserved = new List<PreservedBootFile>();
        for (long position = 0; position < rootBytes; position += SectorSize)
        {
            card.Read(offset + rootStart + position, sector);
            for (var entryOffset = 0; entryOffset < SectorSize; entryOffset += 32)
            {
                var entry = sector.Slice(entryOffset, 32);
                if (entry[0] == 0)
                {
                    preserved.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                    return preserved;
                }
                var attr = entry[11];
                if (entry[0] != 0xe5 && attr == 0x0f)
                {
                    if ((entry[0] & 0x40) != 0) longName = "";
                    var count = 0;
                    foreach (var index in nameOffsets)
                    {
                        var character = U16(entry, index);
                        if (character is 0 or 0xffff) break;
                        fragment[count++] = (char)character;
                    }
                    if (longName.Length < 260) longName = new string(fragment[..count]) + longName;
                    continue;
                }
                var currentLong = longName;
                longName = "";
                if (entry[0] == 0xe5 || (attr & 0x08) != 0) continue;

                string? matchedName = null;
                if (currentLong.Length > 0)
                {
                    if (PreservedBootFile.IsPreservedName(currentLong)) matchedName = currentLong;
                }
                else if (entry[..11].SequenceEqual("SETUP   INI"u8))
                {
                    matchedName = "setup.ini";
                }
                if (matchedName is null) continue;

                if ((attr & 0x10) != 0)
                {
                    throw BootFilesInvalid($"'{matchedName}' on GIZLETBOOT is a directory, not a regular file.");
                }
                if (!seen.Add(matchedName))
                {
                    throw BootFilesInvalid($"GIZLETBOOT contains duplicate entries for '{matchedName}'.");
                }
                var fileSize = U32(entry, 28);
                if (fileSize > (uint)maxBytes)
                {
                    throw BootFilesInvalid($"'{matchedName}' exceeds the {maxBytes} byte limit.");
                }
                if (fileSize == 0)
                {
                    preserved.Add(new PreservedBootFile(matchedName, []));
                    continue;
                }

                if (clusterSectors == 0 || (clusterSectors & (clusterSectors - 1)) != 0 || dataStart >= length)
                {
                    throw BootFilesInvalid($"'{matchedName}' cannot be read because the FAT16 geometry is invalid.");
                }
                var clusterBytes = clusterSectors * SectorSize;
                int cluster = U16(entry, 26);
                var visited = new HashSet<int>();
                var contents = new byte[(int)fileSize];
                var done = 0;
                while (done < contents.Length)
                {
                    if (cluster < 2 || cluster >= 0xFFF0 || !visited.Add(cluster))
                    {
                        throw BootFilesInvalid($"'{matchedName}' has a damaged or cyclic cluster chain.");
                    }
                    long rel;
                    long clusterEnd;
                    try
                    {
                        rel = checked(dataStart + (long)(cluster - 2) * clusterBytes);
                        clusterEnd = checked(rel + clusterBytes);
                    }
                    catch (OverflowException)
                    {
                        throw BootFilesInvalid($"'{matchedName}' extends beyond the boot partition.");
                    }
                    if (clusterEnd > length)
                    {
                        throw BootFilesInvalid($"'{matchedName}' extends beyond the boot partition.");
                    }
                    var want = Math.Min(clusterBytes, contents.Length - done);
                    var readBytes = ReadAligned(card, offset + rel, contents.AsSpan(done, want));
                    if (readBytes != want)
                    {
                        throw BootFilesInvalid($"'{matchedName}' ended early while reading from GIZLETBOOT.");
                    }
                    done += want;
                    if (done >= contents.Length) break;

                    var fatOffsetInTable = (long)cluster * 2;
                    if (fatOffsetInTable + 2 > fatTableBytes)
                    {
                        throw BootFilesInvalid($"'{matchedName}' points outside the FAT16 allocation table.");
                    }
                    if (ReadAligned(card, offset + (long)reserved * SectorSize + fatOffsetInTable, fatEntry) != 2)
                    {
                        throw BootFilesInvalid($"'{matchedName}' failed while reading the FAT16 allocation table.");
                    }
                    cluster = BinaryPrimitives.ReadUInt16LittleEndian(fatEntry);
                }
                preserved.Add(new PreservedBootFile(matchedName, contents));
            }
        }
        preserved.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return preserved;
    }

    static int ReadAligned(IBlockDevice card, long offset, Span<byte> destination)
    {
        if (destination.IsEmpty || offset < 0 || offset >= card.Length) return 0;
        var sectorSize = card.SectorSize;
        var first = offset / sectorSize * sectorSize;
        var skip = (int)(offset - first);
        var alignedLen = (skip + destination.Length + sectorSize - 1) / sectorSize * sectorSize;
        if (first + alignedLen > card.Length)
        {
            alignedLen = (int)((card.Length - first) / sectorSize * sectorSize);
            if (alignedLen <= skip) return 0;
        }
        var buffer = new byte[alignedLen];
        card.Read(first, buffer);
        var copy = Math.Min(destination.Length, alignedLen - skip);
        buffer.AsSpan(skip, copy).CopyTo(destination);
        return copy;
    }

    /// <summary>
    /// Writes a recoverable backup copy of <paramref name="files"/> into a unique subdirectory under
    /// <paramref name="backupRoot"/> using <see cref="FileMode.CreateNew"/> before overwriting the boot partition.
    /// </summary>
    public static string SaveRecoveryBackup(IReadOnlyList<PreservedBootFile> files, string backupRoot)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupRoot);
        if (files.Count == 0) throw new ArgumentException("No files to back up.", nameof(files));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!PreservedBootFile.IsPreservedName(file.Name))
            {
                throw new ArgumentException($"Refused unexpected boot file name: {file.Name}", nameof(files));
            }
            if (!seen.Add(file.Name))
            {
                throw new ArgumentException($"Duplicate preserved boot file: {file.Name}", nameof(files));
            }
            if (file.Data.Length > PreservedBootFile.MaxFileBytes)
            {
                throw new IOException($"'{file.Name}' exceeds the {PreservedBootFile.MaxFileBytes} byte limit.");
            }
        }

        Directory.CreateDirectory(backupRoot);
        var backupDir = Path.Combine(
            backupRoot,
            $"boot-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}");
        var fullRoot = Path.GetFullPath(backupDir);
        Directory.CreateDirectory(fullRoot);
        try
        {
            foreach (var file in files)
            {
                var target = Path.GetFullPath(Path.Combine(fullRoot, file.Name));
                if (!target.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new IOException($"Unsafe backup path for '{file.Name}'.");
                }
                using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(file.Data);
                stream.Flush(flushToDisk: true);
            }
            return fullRoot;
        }
        catch
        {
            DeleteRecoveryBackup(fullRoot);
            throw;
        }
    }

    /// <summary>Best-effort cleanup of a recovery backup directory once restore verification succeeds.</summary>
    public static void DeleteRecoveryBackup(string? backupDir)
    {
        if (string.IsNullOrEmpty(backupDir)) return;
        try
        {
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    static GizletException BootFilesInvalid(string detail) => new(GizletError.CardUpdateBootFiles, detail);

    static GizletException Incompatible(string detail) => new(GizletError.CardUpdateIncompatible, detail);
}
