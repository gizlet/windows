using System.Buffers.Binary;

namespace Gizlet.Core.Flash;

/// <summary>
/// Gizlet OS TF1 MBR partition table parsing and offline growth:
/// <list type="bullet">
/// <item>Legacy 3-partition images (no <c>storage-v2</c> in <c>p1/features</c>): partition 3 is
/// extended to the end of the card (1 MiB aligned, up to MBR's 2 TiB limit) and its ext4
/// filesystem is grown offline.</item>
/// <item><c>storage-v2</c> images: partition 3 (<c>GIZLETVAR</c>, ext4) is grown only to
/// <see cref="TargetP3MiB"/> (1536 / 2048 / 4096 MiB), and when at least 512 MiB remains,
/// MBR partition 4 (<c>0x07</c> exFAT, <c>GIZLETDATA</c>) is created 1 MiB aligned to the end
/// of the card.</item>
/// </list>
/// </summary>
public static class CardLayout
{
    public const int SectorSize = 512;
    public const int Partition1 = 446;
    public const int Partition2 = 462;
    public const int Partition3 = 478;
    public const int Partition4 = 494;
    public const byte BootPartitionType = 0x0E;
    public const byte LinuxPartitionType = 0x83;
    public const byte ExFatPartitionType = 0x07;
    public const long MinUserDataMiB = 512;

    const long SectorsPerMiB = 2048;

    /// <summary>A 4 KiB block to write at a byte offset of the card.</summary>
    public sealed record Block(long Offset, byte[] Data);

    /// <summary>
    /// A 4 KiB-aligned byte range to write past the image (e.g. exFAT metadata and zeroed FAT or
    /// empty directory clusters). When <see cref="Data"/> is <see langword="null"/>,
    /// <see cref="Length"/> zero bytes are written and verified in streaming chunks.
    /// </summary>
    public sealed record WriteExtent(long Offset, long Length, byte[]? Data = null);

    /// <summary>One MBR primary partition entry.</summary>
    public readonly record struct MbrPartition(byte Status, byte Type, uint StartSector, uint SectorCount)
    {
        public long StartBytes => (long)StartSector * SectorSize;
        public long LengthBytes => (long)SectorCount * SectorSize;
        public long EndSector => (long)StartSector + SectorCount;
    }

    /// <summary>Validated Gizlet OS 3-partition or 4-partition MBR layout.</summary>
    public sealed record MbrLayout(
        uint DiskSignature,
        MbrPartition Boot,
        MbrPartition Root,
        MbrPartition Data,
        MbrPartition? UserData)
    {
        /// <summary>Whether MBR partition 4 (<c>0x07</c> exFAT <c>GIZLETDATA</c>) is present.</summary>
        public bool IsFourPartition => UserData is not null;

        public long DataStartBytes => Data.StartBytes;
    }

    /// <summary>
    /// Target size in MiB for partition 3 (<c>GIZLETVAR</c> ext4) on a freshly written
    /// <c>storage-v2</c> card of <paramref name="diskBytes"/>:
    /// &lt; 10 GiB → 1536 MiB, &lt; 24 GiB → 2048 MiB, ≥ 24 GiB → 4096 MiB.
    /// </summary>
    public static long TargetP3MiB(long diskBytes) =>
        diskBytes < 0 ? 1536
        : (ulong)diskBytes < (10UL << 30) ? 1536
        : (ulong)diskBytes < (24UL << 30) ? 2048
        : 4096;

    /// <summary>
    /// Validates a Gizlet OS MBR partition table, accepting both legacy 3-partition MBRs
    /// (entry 4 all zeros) and <c>storage-v2</c> 4-partition MBRs (entry 4 type <c>0x07</c> exFAT,
    /// non-overlapping, non-empty, within <paramref name="diskBytes"/>).
    /// </summary>
    public static bool TryParseMbr(ReadOnlySpan<byte> mbr, long diskBytes, out MbrLayout? layout, out string? error)
    {
        layout = null;
        if (mbr.Length < SectorSize || mbr[510] != 0x55 || mbr[511] != 0xAA)
        {
            error = "the card or image lacks a valid MBR signature";
            return false;
        }
        var signature = BinaryPrimitives.ReadUInt32LittleEndian(mbr[440..]);
        if (signature == 0
            || mbr[Partition1 + 4] != BootPartitionType
            || mbr[Partition2 + 4] != LinuxPartitionType
            || mbr[Partition3 + 4] != LinuxPartitionType)
        {
            error = "the card or image lacks the Gizlet OS partition layout";
            return false;
        }

        var diskSectors = diskBytes / SectorSize;
        var p1 = ReadEntry(mbr, Partition1);
        var p2 = ReadEntry(mbr, Partition2);
        var p3 = ReadEntry(mbr, Partition3);
        long end = 1;
        foreach (var p in new[] { p1, p2, p3 })
        {
            if (p.StartSector < end || p.SectorCount == 0 || p.EndSector > diskSectors)
            {
                error = "a partition overlaps or extends past the disk";
                return false;
            }
            end = p.EndSector;
        }

        if (p3.StartBytes < 2L << 20 || p3.StartBytes % (1L << 20) != 0 || p3.SectorCount < 4)
        {
            error = "invalid data partition";
            return false;
        }

        MbrPartition? p4 = null;
        var entry4 = mbr.Slice(Partition4, 16);
        if (entry4.ContainsAnyExcept((byte)0))
        {
            var candidate = ReadEntry(mbr, Partition4);
            if (candidate.Status is not (0x00 or 0x80) || candidate.Type != ExFatPartitionType)
            {
                error = "partition 4 is not an exFAT partition";
                return false;
            }
            if (candidate.StartSector < end || candidate.SectorCount == 0 || candidate.EndSector > diskSectors)
            {
                error = "partition 4 overlaps or extends past the disk";
                return false;
            }
            p4 = candidate;
        }

        layout = new MbrLayout(signature, p1, p2, p3, p4);
        error = null;
        return true;
    }

    /// <summary>Parses a Gizlet OS MBR or throws <see cref="GizletError.CardUpdateIncompatible"/>.</summary>
    public static MbrLayout ParseMbr(ReadOnlySpan<byte> mbr, long diskBytes) =>
        TryParseMbr(mbr, diskBytes, out var layout, out var error)
            ? layout!
            : throw new GizletException(GizletError.CardUpdateIncompatible, error!);

    static MbrPartition ReadEntry(ReadOnlySpan<byte> mbr, int offset) => new(
        mbr[offset],
        mbr[offset + 4],
        BinaryPrimitives.ReadUInt32LittleEndian(mbr[(offset + 8)..]),
        BinaryPrimitives.ReadUInt32LittleEndian(mbr[(offset + 12)..]));

    /// <summary>The legacy 3-partition image's MBR with partition 3 extended to a card of <paramref name="diskBytes"/>.</summary>
    public static byte[] GrowPartition(ReadOnlySpan<byte> imageMbr, long diskBytes)
    {
        if (imageMbr.Length < SectorSize || imageMbr[510] != 0x55 || imageMbr[511] != 0xAA) throw new GizletException(GizletError.ImageBadLayout, "no MBR");
        var mbr = imageMbr[..SectorSize].ToArray();
        long start = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(Partition3 + 8));
        long sectors = diskBytes / SectorSize / SectorsPerMiB * SectorsPerMiB - start;
        if (start + sectors > uint.MaxValue) sectors = uint.MaxValue - start;
        if (mbr[Partition3 + 4] != LinuxPartitionType || start <= 0 || sectors <= 0) throw new GizletException(GizletError.ImageBadLayout, "partition 3 is not a Linux partition");
        long imageSectors = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(Partition3 + 12));
        if (sectors < imageSectors) throw new GizletException(GizletError.ImageTooLarge, $"{diskBytes} bytes");
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(Partition3 + 12), (uint)sectors);
        return mbr;
    }

    /// <summary>
    /// The <c>storage-v2</c> image's MBR with partition 3 grown only to <see cref="TargetP3MiB"/>
    /// and partition 4 (<c>0x07</c> exFAT) appended 1 MiB aligned from <c>p3_end</c> to the end of
    /// the card whenever at least <see cref="MinUserDataMiB"/> (512 MiB) remains.
    /// </summary>
    public static byte[] GrowPartitionV2(ReadOnlySpan<byte> imageMbr, long diskBytes, out MbrPartition? userData)
    {
        if (imageMbr.Length < SectorSize || imageMbr[510] != 0x55 || imageMbr[511] != 0xAA)
            throw new GizletException(GizletError.ImageBadLayout, "no MBR");
        var mbr = imageMbr[..SectorSize].ToArray();
        long p3Start = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(Partition3 + 8));
        long imageP3Sectors = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(Partition3 + 12));
        if (mbr[Partition3 + 4] != LinuxPartitionType || p3Start <= 0 || imageP3Sectors <= 0)
            throw new GizletException(GizletError.ImageBadLayout, "partition 3 is not a Linux partition");

        long diskEndSector = Math.Min(diskBytes / SectorSize / SectorsPerMiB * SectorsPerMiB, (long)uint.MaxValue);
        long availableSectors = diskEndSector - p3Start;
        if (availableSectors < imageP3Sectors)
            throw new GizletException(GizletError.ImageTooLarge, $"{diskBytes} bytes");

        long desiredP3Sectors = Math.Max(TargetP3MiB(diskBytes) * SectorsPerMiB, imageP3Sectors);
        // Keep p3 end 1 MiB aligned so p4 starts on a 1 MiB boundary.
        long p3End = (p3Start + desiredP3Sectors + SectorsPerMiB - 1) / SectorsPerMiB * SectorsPerMiB;
        long remainingSectors = diskEndSector - p3End;
        const long minP4Sectors = MinUserDataMiB * SectorsPerMiB;

        if (remainingSectors >= minP4Sectors && p3End <= uint.MaxValue)
        {
            long p3Sectors = p3End - p3Start;
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(Partition3 + 12), (uint)p3Sectors);
            mbr[Partition4] = 0x00;
            mbr[Partition4 + 1] = 0xFE;
            mbr[Partition4 + 2] = 0xFF;
            mbr[Partition4 + 3] = 0xFF;
            mbr[Partition4 + 4] = ExFatPartitionType;
            mbr[Partition4 + 5] = 0xFE;
            mbr[Partition4 + 6] = 0xFF;
            mbr[Partition4 + 7] = 0xFF;
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(Partition4 + 8), (uint)p3End);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(Partition4 + 12), (uint)remainingSectors);
            userData = new MbrPartition(0x00, ExFatPartitionType, (uint)p3End, (uint)remainingSectors);
        }
        else
        {
            long p3Sectors = availableSectors;
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(Partition3 + 12), (uint)p3Sectors);
            mbr.AsSpan(Partition4, 16).Clear();
            userData = null;
        }
        return mbr;
    }

    /// <summary>Byte offset of partition 3 in an MBR.</summary>
    public static long DataStart(ReadOnlySpan<byte> mbr) => (long)BinaryPrimitives.ReadUInt32LittleEndian(mbr[(Partition3 + 8)..]) * SectorSize;

    /// <summary>
    /// The blocks that grow the image's ext4 data filesystem to fill partition 3 of the grown
    /// <paramref name="mbr"/>. <paramref name="head"/> is the image's first 8 KiB of partition 3. An
    /// image laid out otherwise gives none, and the card's first boot grows the filesystem instead.
    /// </summary>
    public static IReadOnlyList<Block> GrowFilesystem(ReadOnlySpan<byte> mbr, byte[] head)
    {
        long startSector = BinaryPrimitives.ReadUInt32LittleEndian(mbr[(Partition3 + 8)..]);
        long sectors = BinaryPrimitives.ReadUInt32LittleEndian(mbr[(Partition3 + 12)..]);
        return Ext4Grow.Blocks(head, startSector, sectors);
    }

    /// <summary>
    /// The image's bytes with the card's changes over them: the grown MBR at offset 0 and the grow
    /// blocks inside the image's length. Blocks past the image are written separately.
    /// </summary>
    public static void Overlay(Span<byte> chunk, long offset, byte[] mbr, IReadOnlyList<Block> blocks)
    {
        Apply(chunk, offset, 0, mbr);
        foreach (var block in blocks) Apply(chunk, offset, block.Offset, block.Data);
    }

    static void Apply(Span<byte> chunk, long chunkOffset, long at, byte[] data)
    {
        var start = Math.Max(chunkOffset, at);
        var end = Math.Min(chunkOffset + chunk.Length, at + data.Length);
        if (start >= end) return;
        data.AsSpan((int)(start - at), (int)(end - start)).CopyTo(chunk[(int)(start - chunkOffset)..]);
    }
}
