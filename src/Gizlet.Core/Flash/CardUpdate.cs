using System.Buffers.Binary;
using Gizlet.Core.Card;

namespace Gizlet.Core.Flash;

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
    /// and rootfs (<c>[0, dataStart)</c>) while preserving the card's existing <c>GIZLETDATA</c>
    /// partition entry and contents. Allows cross-SoC updates (e.g. A133 → RK3326) whenever the
    /// partition layout and <c>GIZLETDATA</c> filesystem match.
    /// </summary>
    public static CardPlan Prepare(Stream image, IBlockDevice card, string? boardSelection = null)
    {
        if (card.SectorSize != SectorSize) throw Incompatible("logical sector size is not 512 bytes");
        var imageMbr = new byte[SectorSize];
        var cardMbr = new byte[SectorSize];
        image.Position = 0;
        image.ReadExactly(imageMbr);
        card.Read(0, cardMbr);

        var imageStart = CheckLayout(imageMbr, image.Length);
        var cardStart = CheckLayout(cardMbr, card.Length);
        if (imageStart != cardStart || Sectors(cardMbr, DataEntry) < Sectors(imageMbr, DataEntry)
            || !SamePartition(imageMbr, cardMbr, BootEntry) || !SamePartition(imageMbr, cardMbr, RootEntry))
        {
            throw Incompatible("the image and card partitions differ");
        }

        Span<byte> superblock = stackalloc byte[1024];
        image.Position = imageStart + 1024;
        image.ReadExactly(superblock);
        CheckDataFilesystem(superblock);
        card.Read(cardStart + 1024, superblock);
        CheckDataFilesystem(superblock);
        var bootStart = Start(cardMbr, BootEntry);
        var bootLength = Sectors(cardMbr, BootEntry) * SectorSize;
        CheckBootFiles(card, bootStart, bootLength);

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

        cardMbr.AsSpan(DataEntry, 16).CopyTo(imageMbr.AsSpan(DataEntry));
        return new CardPlan(cardStart, imageMbr, []) { PartitionTableLast = true, SelectionPatch = selectionPatch };
    }

    /// <summary>
    /// The byte offset of a Gizlet OS card's data partition (partition 3), from its MBR, after
    /// checking the card is laid out as Gizlet OS lays it out.
    /// </summary>
    public static long DataOffset(ReadOnlySpan<byte> mbr, long diskBytes) => CheckLayout(mbr, diskBytes);

    static long CheckLayout(ReadOnlySpan<byte> mbr, long length)
    {
        if (mbr.Length < SectorSize || mbr[510] != 0x55 || mbr[511] != 0xaa || U32(mbr, 440) == 0
            || mbr[BootEntry + 4] != 0x0e || mbr[RootEntry + 4] != 0x83 || mbr[DataEntry + 4] != 0x83
            || mbr.Slice(494, 16).ContainsAnyExcept((byte)0))
        {
            throw Incompatible("the card or image lacks the Gizlet OS partition layout");
        }

        long end = 1;
        foreach (var entry in new[] { BootEntry, RootEntry, DataEntry })
        {
            var start = Start(mbr, entry) / SectorSize;
            var count = Sectors(mbr, entry);
            if (start < end || count == 0 || start + count > length / SectorSize)
                throw Incompatible("a partition overlaps or extends past the disk");
            end = start + count;
        }

        var dataStart = Start(mbr, DataEntry);
        if (dataStart < 2 * 1024 * 1024 || dataStart % (1024 * 1024) != 0 || Sectors(mbr, DataEntry) < 4)
            throw Incompatible("invalid data partition");
        return dataStart;
    }

    static bool SamePartition(ReadOnlySpan<byte> image, ReadOnlySpan<byte> card, int entry) =>
        image[entry + 4] == card[entry + 4] && image.Slice(entry + 8, 8).SequenceEqual(card.Slice(entry + 8, 8));

    static long Start(ReadOnlySpan<byte> mbr, int entry) => (long)U32(mbr, entry + 8) * SectorSize;
    static long Sectors(ReadOnlySpan<byte> mbr, int entry) => U32(mbr, entry + 12);
    static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);

    static void CheckDataFilesystem(ReadOnlySpan<byte> superblock)
    {
        if (U16(superblock, 56) != 0xef53 || !superblock.Slice(104, 16).SequenceEqual(ProfilesUuid))
            throw Incompatible("the data partition is not a Gizlet OS local profiles filesystem");
    }

    static void CheckBootFiles(IBlockDevice card, long offset, long length)
    {
        Span<byte> sector = stackalloc byte[SectorSize];
        card.Read(offset, sector);
        var rootEntries = U16(sector, 17);
        var reserved = U16(sector, 14);
        var fatCount = sector[16];
        var fatSectors = U16(sector, 22);
        var rootStart = (reserved + (long)fatCount * fatSectors) * SectorSize;
        var rootBytes = (rootEntries * 32 + SectorSize - 1) / SectorSize * SectorSize;
        if (U16(sector, 11) != SectorSize || reserved == 0 || fatCount == 0 || fatSectors == 0
            || rootEntries == 0 || rootStart + rootBytes > length)
        {
            throw Incompatible("cannot inspect the FAT16 boot partition");
        }

        var longName = "";
        ReadOnlySpan<int> nameOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        Span<char> fragment = stackalloc char[13];
        for (var position = 0; position < rootBytes; position += SectorSize)
        {
            card.Read(offset + rootStart + position, sector);
            for (var entryOffset = 0; entryOffset < SectorSize; entryOffset += 32)
            {
                var entry = sector.Slice(entryOffset, 32);
                if (entry[0] == 0) return;
                if (entry[0] != 0xe5 && entry[11] == 0x0f)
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
                if (entry[0] != 0xe5 && (entry[..11].SequenceEqual("SETUP   INI"u8)
                    || string.Equals(longName, "authorized_keys", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(longName, "setup.ini", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new GizletException(GizletError.CardUpdateBootFiles, "the boot partition contains setup.ini or authorized_keys");
                }
                longName = "";
            }
        }
    }

    static GizletException Incompatible(string detail) => new(GizletError.CardUpdateIncompatible, detail);
}
