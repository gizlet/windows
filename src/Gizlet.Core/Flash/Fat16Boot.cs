using System.Buffers.Binary;
using System.Text;
using Gizlet.Core.Card;

namespace Gizlet.Core.Flash;

/// <summary>
/// Deterministic byte overlay that updates <c>GIZLETBOOT/dtbs/selection.txt</c> inside a raw image
/// stream without modifying FAT tables or allocating clusters: updates the 4-byte LE file size in
/// its directory entry and writes the zero-padded 512-byte first sector of its pre-allocated cluster.
/// </summary>
public sealed record Fat16SelectionPatch(long DirEntrySizeOffset, long DataSectorOffset, byte[] Payload)
{
    /// <summary>Applies the 4-byte file size and 512-byte cluster sector into <paramref name="chunk"/> covering [<paramref name="chunkOffset"/>, <paramref name="chunkOffset"/> + <paramref name="chunk"/>.Length).</summary>
    public void Apply(Span<byte> chunk, long chunkOffset)
    {
        if (chunk.IsEmpty) return;
        var chunkEnd = chunkOffset + chunk.Length;

        Span<byte> sizeBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, (uint)Payload.Length);
        for (var i = 0; i < 4; i++)
        {
            var pos = DirEntrySizeOffset + i;
            if (pos >= chunkOffset && pos < chunkEnd)
            {
                chunk[(int)(pos - chunkOffset)] = sizeBytes[i];
            }
        }

        var sectorEnd = DataSectorOffset + 512;
        var overlapStart = Math.Max(chunkOffset, DataSectorOffset);
        var overlapEnd = Math.Min(chunkEnd, sectorEnd);
        for (var pos = overlapStart; pos < overlapEnd; pos++)
        {
            var rel = (int)(pos - DataSectorOffset);
            chunk[(int)(pos - chunkOffset)] = rel < Payload.Length ? Payload[rel] : (byte)0;
        }
    }
}

/// <summary>
/// Reads root and 1-level subdirectory files (<c>dtbs/boards.json</c>, <c>dtbs/selection.txt</c>)
/// from a Gizlet OS FAT16 boot partition inside an unmounted image stream or raw block device,
/// and computes <see cref="Fat16SelectionPatch"/> overlays for raw flashing.
/// </summary>
public static class Fat16Boot
{
    delegate int ReadRange(long offset, Span<byte> destination);

    sealed record Volume(
        long PartitionStart,
        long PartitionBytes,
        int SectorSize,
        int ClusterSectors,
        int Reserved,
        int FatCount,
        int RootEntries,
        int FatSectors,
        long RootStart,
        int RootBytes,
        long DataStart,
        int ClusterBytes)
    {
        public long ClusterOffset(int cluster) => PartitionStart + DataStart + (long)(cluster - 2) * ClusterBytes;
        public long FatEntryOffset(int cluster) => PartitionStart + (long)Reserved * SectorSize + cluster * 2L;
    }

    sealed record Entry(bool IsDirectory, uint Size, int FirstCluster, long DirEntryOffset, long DataOffset);

    /// <summary>Reads a file (root name or <c>"dir/file"</c>) from partition 1 of a Gizlet OS image stream.</summary>
    public static byte[]? ReadFile(Stream image, string path, int limit = 4 << 20)
    {
        if (!TryReadBootPartition(StreamReader(image), image.Length, out var partStart, out var partBytes)) return null;
        return ReadFileInternal(StreamReader(image), partStart, partBytes, path, limit);
    }

    /// <summary>Reads a file (root name or <c>"dir/file"</c>) from a FAT16 partition on a raw block device (sector-aligned).</summary>
    public static byte[]? ReadFile(IBlockDevice device, long partStart, long partBytes, string path, int limit = 4 << 20) =>
        ReadFileInternal(DeviceReader(device), partStart, partBytes, path, limit);

    /// <summary>Whether a root or 1-level file exists on a FAT16 partition on a raw block device.</summary>
    public static bool FileExists(IBlockDevice device, long partStart, long partBytes, string path)
    {
        var reader = DeviceReader(device);
        var volume = ParseVolume(reader, partStart, partBytes);
        return volume is not null && LocateEntry(reader, volume, path) is not null;
    }

    /// <summary>Reads <c>dtbs/boards.json</c> from an uncompressed Gizlet OS image stream when <c>dtbs/selection.txt</c> is also present.</summary>
    public static BoardCatalog? ReadBoardCatalog(Stream image)
    {
        var reader = StreamReader(image);
        if (!TryReadBootPartition(reader, image.Length, out var partStart, out var partBytes)) return null;
        var volume = ParseVolume(reader, partStart, partBytes);
        if (volume is null) return null;
        if (LocateEntry(reader, volume, "dtbs/selection.txt") is null) return null;
        var jsonEntry = LocateEntry(reader, volume, "dtbs/boards.json");
        if (jsonEntry is null || jsonEntry.IsDirectory) return null;
        var bytes = ReadEntry(reader, volume, jsonEntry, 256 << 10);
        return bytes is null ? null : BoardCatalog.TryParse(bytes);
    }

    /// <summary>Reads <c>dtbs/boards.json</c> from a local uncompressed disk image file, or <see langword="null"/> for compressed/older/non-Gizlet files.</summary>
    public static BoardCatalog? ReadBoardCatalogFromFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ReadBoardCatalog(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Locates <c>dtbs/selection.txt</c> in <paramref name="image"/> and returns the 2-sector patch
    /// for <paramref name="selection"/>. Returns <see langword="null"/> for non-Gizlet or pre-v0.13.0 images.
    /// </summary>
    public static Fat16SelectionPatch? TryCreateSelectionPatch(Stream image, string selection)
    {
        var payload = BoardSelection.FormatBytes(selection);
        if (payload.Length > 128) throw new GizletException(GizletError.ImageBadLayout, "board selection exceeds 128 bytes");

        var reader = StreamReader(image);
        if (!TryReadBootPartition(reader, image.Length, out var partStart, out var partBytes)) return null;
        var volume = ParseVolume(reader, partStart, partBytes);
        if (volume is null) return null;
        var entry = LocateEntry(reader, volume, "dtbs/selection.txt");
        if (entry is null) return null;

        if (entry.IsDirectory
            || volume.ClusterBytes < 512
            || entry.FirstCluster < 2
            || entry.FirstCluster >= 0xFFF0
            || entry.Size > 512
            || entry.DataOffset % 512 != 0
            || (entry.DirEntryOffset % 512) + 32 > 512
            || entry.DataOffset + 512 > partStart + partBytes)
        {
            throw new GizletException(GizletError.ImageBadLayout, "dtbs/selection.txt layout cannot be patched safely");
        }

        Span<byte> fatEntry = stackalloc byte[2];
        if (reader(volume.FatEntryOffset(entry.FirstCluster), fatEntry) != 2
            || BinaryPrimitives.ReadUInt16LittleEndian(fatEntry) < 0xFFF8)
        {
            throw new GizletException(GizletError.ImageBadLayout, "dtbs/selection.txt spans multiple clusters");
        }

        return new Fat16SelectionPatch(entry.DirEntryOffset + 28, entry.DataOffset, payload);
    }

    static ReadRange StreamReader(Stream stream) => (offset, dest) =>
    {
        if (offset < 0 || offset >= stream.Length) return 0;
        stream.Position = offset;
        var total = 0;
        while (total < dest.Length)
        {
            var n = stream.Read(dest[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    };

    static ReadRange DeviceReader(IBlockDevice device) => (offset, dest) =>
    {
        if (dest.IsEmpty || offset < 0 || offset >= device.Length) return 0;
        var sector = device.SectorSize;
        var first = offset / sector * sector;
        var skip = (int)(offset - first);
        var length = (skip + dest.Length + sector - 1) / sector * sector;
        if (first + length > device.Length)
        {
            length = (int)((device.Length - first) / sector * sector);
            if (length <= skip) return 0;
        }
        var aligned = new byte[length];
        device.Read(first, aligned);
        var copy = Math.Min(dest.Length, length - skip);
        aligned.AsSpan(skip, copy).CopyTo(dest);
        return copy;
    };

    static bool TryReadBootPartition(ReadRange read, long totalLength, out long bootStart, out long bootBytes)
    {
        bootStart = 0;
        bootBytes = 0;
        Span<byte> mbr = stackalloc byte[512];
        if (read(0, mbr) != 512) return false;
        if (mbr[510] != 0x55 || mbr[511] != 0xAA || BinaryPrimitives.ReadUInt32LittleEndian(mbr[440..]) == 0) return false;
        if (mbr[450] != 0x0E || mbr[466] != 0x83 || mbr[482] != 0x83 || mbr.Slice(494, 16).ContainsAnyExcept((byte)0)) return false;
        bootStart = (long)BinaryPrimitives.ReadUInt32LittleEndian(mbr[454..]) * 512L;
        bootBytes = (long)BinaryPrimitives.ReadUInt32LittleEndian(mbr[458..]) * 512L;
        return bootStart > 0 && bootBytes > 0 && bootStart + bootBytes <= totalLength;
    }

    static Volume? ParseVolume(ReadRange read, long partitionStart, long partitionBytes)
    {
        Span<byte> boot = stackalloc byte[512];
        if (read(partitionStart, boot) != 512) return null;
        int sectorSize = BinaryPrimitives.ReadUInt16LittleEndian(boot[11..]);
        int clusterSectors = boot[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot[14..]);
        int fatCount = boot[16];
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot[17..]);
        int fatSectors = BinaryPrimitives.ReadUInt16LittleEndian(boot[22..]);
        if (sectorSize is not (512 or 1024 or 2048 or 4096)
            || clusterSectors <= 0 || (clusterSectors & (clusterSectors - 1)) != 0
            || reserved <= 0 || fatCount <= 0 || rootEntries <= 0 || fatSectors <= 0)
        {
            return null;
        }
        var rootStart = (long)(reserved + fatCount * fatSectors) * sectorSize;
        var rootBytes = (rootEntries * 32 + sectorSize - 1) / sectorSize * sectorSize;
        var dataStart = rootStart + rootBytes;
        var clusterBytes = clusterSectors * sectorSize;
        if (dataStart >= partitionBytes) return null;
        return new Volume(partitionStart, partitionBytes, sectorSize, clusterSectors, reserved, fatCount, rootEntries, fatSectors, rootStart, rootBytes, dataStart, clusterBytes);
    }

    static byte[]? ReadFileInternal(ReadRange read, long partStart, long partBytes, string path, int limit)
    {
        var volume = ParseVolume(read, partStart, partBytes);
        if (volume is null) return null;
        var entry = LocateEntry(read, volume, path);
        if (entry is null || entry.IsDirectory) return null;
        return ReadEntry(read, volume, entry, limit);
    }

    static Entry? LocateEntry(ReadRange read, Volume volume, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (1 or 2)) return null;

        var root = new byte[volume.RootBytes];
        if (read(volume.PartitionStart + volume.RootStart, root) != root.Length) return null;

        if (parts.Length == 1)
        {
            var ln = "";
            ScanBlock(root, volume.PartitionStart + volume.RootStart, parts[0], wantDirectory: false, volume, ref ln, out var found);
            return found;
        }

        var dirLong = "";
        ScanBlock(root, volume.PartitionStart + volume.RootStart, parts[0], wantDirectory: true, volume, ref dirLong, out var dir);
        if (dir is null || dir.FirstCluster < 2 || dir.FirstCluster >= 0xFFF0) return null;

        var cluster = dir.FirstCluster;
        var visited = 0;
        var longName = "";
        var block = new byte[volume.ClusterBytes];
        Span<byte> fatEntry = stackalloc byte[2];
        while (cluster >= 2 && cluster < 0xFFF0 && visited < 4096)
        {
            visited++;
            var rel = volume.DataStart + (long)(cluster - 2) * volume.ClusterBytes;
            if (rel + volume.ClusterBytes > volume.PartitionBytes) return null;
            var blockOffset = volume.PartitionStart + rel;
            if (read(blockOffset, block) != block.Length) return null;

            var status = ScanBlock(block, blockOffset, parts[1], wantDirectory: false, volume, ref longName, out var found);
            if (status == ScanStatus.Found) return found;
            if (status == ScanStatus.EndOfDirectory) return null;

            if (read(volume.FatEntryOffset(cluster), fatEntry) != 2) return null;
            cluster = BinaryPrimitives.ReadUInt16LittleEndian(fatEntry);
        }
        return null;
    }

    enum ScanStatus { Continue, Found, EndOfDirectory }

    static ScanStatus ScanBlock(ReadOnlySpan<byte> block, long baseOffset, string wanted, bool wantDirectory, Volume volume, ref string longName, out Entry? found)
    {
        found = null;
        ReadOnlySpan<int> nameOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        Span<char> fragment = stackalloc char[13];
        var limit = block.Length - (block.Length % 32);
        for (var offset = 0; offset < limit; offset += 32)
        {
            var entry = block.Slice(offset, 32);
            var first = entry[0];
            if (first == 0) return ScanStatus.EndOfDirectory;
            if (first == 0xE5)
            {
                longName = "";
                continue;
            }
            var attr = entry[11];
            if (attr == 0x0F)
            {
                if ((first & 0x40) != 0) longName = "";
                var count = 0;
                foreach (var index in nameOffsets)
                {
                    var ch = BinaryPrimitives.ReadUInt16LittleEndian(entry[index..]);
                    if (ch is 0 or 0xFFFF) break;
                    fragment[count++] = (char)ch;
                }
                if (longName.Length < 260) longName = new string(fragment[..count]) + longName;
                continue;
            }
            var currentLong = longName;
            longName = "";
            if ((attr & 0x08) != 0) continue; // volume label
            var isDir = (attr & 0x10) != 0;
            if (isDir != wantDirectory) continue;

            var baseName = Encoding.ASCII.GetString(entry[..8]).TrimEnd(' ');
            var ext = Encoding.ASCII.GetString(entry.Slice(8, 3)).TrimEnd(' ');
            var shortName = ext.Length == 0 ? baseName : $"{baseName}.{ext}";
            var matched = currentLong.Length > 0
                ? string.Equals(currentLong, wanted, StringComparison.OrdinalIgnoreCase)
                : string.Equals(shortName, wanted, StringComparison.OrdinalIgnoreCase);
            if (!matched) continue;

            var size = BinaryPrimitives.ReadUInt32LittleEndian(entry[28..]);
            int cluster = BinaryPrimitives.ReadUInt16LittleEndian(entry[26..]);
            var dataOffset = cluster >= 2 ? volume.ClusterOffset(cluster) : 0;
            found = new Entry(isDir, size, cluster, baseOffset + offset, dataOffset);
            return ScanStatus.Found;
        }
        return ScanStatus.Continue;
    }

    static byte[]? ReadEntry(ReadRange read, Volume volume, Entry entry, int limit)
    {
        var wantedBytes = (int)Math.Min(entry.Size, (uint)limit);
        var result = new byte[wantedBytes];
        var cluster = entry.FirstCluster;
        var done = 0;
        var visited = 0;
        Span<byte> fatEntry = stackalloc byte[2];
        while (done < wantedBytes)
        {
            if (cluster < 2 || cluster >= 0xFFF0 || visited >= 65536) return null;
            visited++;
            var rel = volume.DataStart + (long)(cluster - 2) * volume.ClusterBytes;
            if (rel + volume.ClusterBytes > volume.PartitionBytes) return null;
            var want = Math.Min(volume.ClusterBytes, wantedBytes - done);
            if (read(volume.PartitionStart + rel, result.AsSpan(done, want)) != want) return null;
            done += want;
            if (done >= wantedBytes) break;
            if (read(volume.FatEntryOffset(cluster), fatEntry) != 2) return null;
            cluster = BinaryPrimitives.ReadUInt16LittleEndian(fatEntry);
        }
        return result;
    }
}
