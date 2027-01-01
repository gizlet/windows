using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Core.Lan;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Tests;

public class StorageV2Tests
{
    const int SectorSize = 512;
    const int DataOffset = 2 << 20; // 2 MiB (4096 sectors) for compact synthetic test images

    /// <summary>
    /// Sparse page-backed <see cref="IBlockDevice"/> supporting multi-GiB tests (8/16/64/512 GiB)
    /// in a few megabytes of memory, with optional write-corruption and pre-existing junk simulation.
    /// </summary>
    sealed class SparseBlockDevice(long size, int sectorSize = 512, byte fillByte = 0) : IBlockDevice
    {
        const int PageSize = 65536;
        readonly Dictionary<long, byte[]> pages = [];

        public long Length => size;
        public int SectorSize => sectorSize;
        public int Writes { get; private set; }
        public int Flushes { get; private set; }
        public long LastWrite { get; private set; }
        public long? CorruptAt { get; set; }
        public Action<long, int>? OnWrite { get; set; }

        public void Write(long offset, ReadOnlySpan<byte> data)
        {
            Assert.Equal(0, offset % sectorSize);
            Assert.Equal(0, data.Length % sectorSize);
            Assert.True(offset >= 0 && offset + data.Length <= size);
            var pos = 0;
            while (pos < data.Length)
            {
                var at = offset + pos;
                var pageIndex = at / PageSize;
                var pageOff = (int)(at % PageSize);
                var len = Math.Min(PageSize - pageOff, data.Length - pos);
                if (!pages.TryGetValue(pageIndex, out var page))
                {
                    page = new byte[PageSize];
                    if (fillByte != 0) Array.Fill(page, fillByte);
                    pages[pageIndex] = page;
                }
                data.Slice(pos, len).CopyTo(page.AsSpan(pageOff, len));
                pos += len;
            }
            if (CorruptAt is { } bad && bad >= offset && bad < offset + data.Length)
            {
                var p = pages[bad / PageSize];
                p[bad % PageSize] ^= 0xFF;
            }
            Writes++;
            LastWrite = offset;
            OnWrite?.Invoke(offset, data.Length);
        }

        public void Read(long offset, Span<byte> data)
        {
            Assert.Equal(0, offset % sectorSize);
            Assert.Equal(0, data.Length % sectorSize);
            Assert.True(offset >= 0 && offset + data.Length <= size);
            var pos = 0;
            while (pos < data.Length)
            {
                var at = offset + pos;
                var pageIndex = at / PageSize;
                var pageOff = (int)(at % PageSize);
                var len = Math.Min(PageSize - pageOff, data.Length - pos);
                if (pages.TryGetValue(pageIndex, out var page))
                    page.AsSpan(pageOff, len).CopyTo(data.Slice(pos, len));
                else
                    data.Slice(pos, len).Fill(fillByte);
                pos += len;
            }
        }

        public byte[] ReadBytes(long offset, int count)
        {
            var alignedStart = offset / sectorSize * sectorSize;
            var lead = (int)(offset - alignedStart);
            var alignedLen = (lead + count + sectorSize - 1) / sectorSize * sectorSize;
            var buf = new byte[alignedLen];
            Read(alignedStart, buf);
            return buf.AsSpan(lead, count).ToArray();
        }

        public void Flush() => Flushes++;
    }

    static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>
    /// Builds a valid Gizlet OS image with FAT16 p1 (optional <c>features</c> &amp; <c>dtbs/</c>),
    /// SquashFS-sized p2, and ext4 p3 (either synthetic superblock or real <c>ext4-data-seed</c>).
    /// </summary>
    static byte[] BuildImage(
        string? features = null,
        uint diskSignature = CardUpdate.Rk3326DiskSignature,
        string? boardsJson = null,
        string? selection = null,
        byte[]? realExt4P3 = null)
    {
        var p3Bytes = realExt4P3?.Length ?? (1 << 20);
        var image = new byte[DataOffset + p3Bytes];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(440), diskSignature);
        var p3Sectors = (uint)(p3Bytes / SectorSize);
        foreach (var (entry, type, start, count) in new (int, byte, uint, uint)[]
        {
            (CardLayout.Partition1, CardLayout.BootPartitionType, 64, 128),
            (CardLayout.Partition2, CardLayout.LinuxPartitionType, 192, (uint)(DataOffset / SectorSize - 192)),
            (CardLayout.Partition3, CardLayout.LinuxPartitionType, (uint)(DataOffset / SectorSize), p3Sectors),
        })
        {
            image[entry + 4] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 8), start);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 12), count);
        }
        image[510] = 0x55;
        image[511] = 0xAA;

        // FAT16 p1 at sector 64 (1 sector/cluster, 1 reserved, 2 FATs of 1 sector each, 16 root entries).
        const int bootOffset = 64 * SectorSize;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOffset + 11), SectorSize);
        image[bootOffset + 13] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOffset + 14), 1);
        image[bootOffset + 16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOffset + 17), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOffset + 22), 1);
        const int fat1 = bootOffset + SectorSize;
        const int root = bootOffset + 3 * SectorSize;
        const int fatData = bootOffset + 4 * SectorSize;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1), 0xFFF8);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + 2), 0xFFFF);

        var rootPos = root;
        var nextCluster = 2;
        if (features is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(features);
            "FEATURES   "u8.CopyTo(image.AsSpan(rootPos, 11));
            image[rootPos + 11] = 0x20;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(rootPos + 26), (ushort)nextCluster);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(rootPos + 28), (uint)bytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + nextCluster * 2), 0xFFFF);
            bytes.CopyTo(image, fatData + (nextCluster - 2) * SectorSize);
            rootPos += 32;
            nextCluster++;
        }

        if (selection is not null || boardsJson is not null)
        {
            var dtbsCluster = nextCluster++;
            "DTBS       "u8.CopyTo(image.AsSpan(rootPos, 11));
            image[rootPos + 11] = 0x10;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(rootPos + 26), (ushort)dtbsCluster);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + dtbsCluster * 2), 0xFFFF);
            rootPos += 32;

            var dtbsPos = fatData + (dtbsCluster - 2) * SectorSize;
            void WriteLfn(string name, ReadOnlySpan<byte> short83, int cluster, int size)
            {
                var chunks = (name.Length + 12) / 13;
                byte sum = 0;
                foreach (var b in short83) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
                ReadOnlySpan<int> nameOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
                for (var seq = chunks; seq >= 1; seq--)
                {
                    image[dtbsPos] = (byte)(seq | (seq == chunks ? 0x40 : 0));
                    image[dtbsPos + 11] = 0x0F;
                    image[dtbsPos + 13] = sum;
                    var startChar = (seq - 1) * 13;
                    for (var idx = 0; idx < 13; idx++)
                    {
                        var pos = startChar + idx;
                        ushort code = pos < name.Length ? name[pos] : pos == name.Length ? (ushort)0 : (ushort)0xFFFF;
                        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(dtbsPos + nameOffsets[idx]), code);
                    }
                    dtbsPos += 32;
                }
                short83.CopyTo(image.AsSpan(dtbsPos, 11));
                image[dtbsPos + 11] = 0x20;
                BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(dtbsPos + 26), (ushort)cluster);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(dtbsPos + 28), (uint)size);
                dtbsPos += 32;
            }

            if (selection is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(selection);
                var c = nextCluster++;
                WriteLfn("selection.txt", "SELECT~1TXT"u8, c, bytes.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + c * 2), 0xFFFF);
                bytes.CopyTo(image, fatData + (c - 2) * SectorSize);
            }
            if (boardsJson is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(boardsJson);
                var c = nextCluster++;
                WriteLfn("boards.json", "BOARDS~1JSO"u8, c, bytes.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + c * 2), 0xFFFF);
                bytes.CopyTo(image, fatData + (c - 2) * SectorSize);
            }
        }

        if (realExt4P3 is not null)
        {
            realExt4P3.CopyTo(image, DataOffset);
        }
        else
        {
            Convert.FromHexString("53ef").CopyTo(image, DataOffset + 1024 + 56);
            Convert.FromHexString("cef58f4fa7a340ac9cb3bd8d89aab65f").CopyTo(image, DataOffset + 1024 + 104);
        }
        return image;
    }

    static void WriteMbrPartition4(Span<byte> mbr, byte status, byte type, uint startSector, uint sectorCount)
    {
        mbr.Slice(CardLayout.Partition4, 16).Clear();
        mbr[CardLayout.Partition4] = status;
        mbr[CardLayout.Partition4 + 1] = 0xFE;
        mbr[CardLayout.Partition4 + 2] = 0xFF;
        mbr[CardLayout.Partition4 + 3] = 0xFF;
        mbr[CardLayout.Partition4 + 4] = type;
        mbr[CardLayout.Partition4 + 5] = 0xFE;
        mbr[CardLayout.Partition4 + 6] = 0xFF;
        mbr[CardLayout.Partition4 + 7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(mbr[(CardLayout.Partition4 + 8)..], startSector);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr[(CardLayout.Partition4 + 12)..], sectorCount);
    }

    static byte[] DecompressFixture(string name)
    {
        using var gz = new GZipStream(File.OpenRead(Fixtures.Path(name)), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        gz.CopyTo(raw);
        return raw.ToArray();
    }

    // ---------- 1. 4-Partition MBR Parsing ----------

    [Fact]
    public void ParsesLegacy3PartitionAndV2FourPartitionMbrs()
    {
        var image3 = BuildImage("card-inbox\ncard-install\n");
        var layout3 = CardLayout.ParseMbr(image3.AsSpan(0, 512), image3.Length);
        Assert.False(layout3.IsFourPartition);
        Assert.Null(layout3.UserData);
        Assert.Equal(DataOffset, layout3.DataStartBytes);
        Assert.Equal(DataOffset, CardUpdate.DataOffset(image3.AsSpan(0, 512), image3.Length));

        // 4-partition MBR on a 16 MiB disk (p3 = 2 MiB..6 MiB, p4 = 6 MiB..16 MiB type 0x07).
        const long diskBytes = 16L << 20;
        var mbr4 = image3.AsSpan(0, 512).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(mbr4.AsSpan(CardLayout.Partition3 + 12), 8192); // 4 MiB p3 ending at sector 12288
        WriteMbrPartition4(mbr4, 0x00, CardLayout.ExFatPartitionType, 12288, 20480); // 10 MiB p4
        var layout4 = CardLayout.ParseMbr(mbr4, diskBytes);
        Assert.True(layout4.IsFourPartition);
        Assert.NotNull(layout4.UserData);
        Assert.Equal(CardLayout.ExFatPartitionType, layout4.UserData!.Value.Type);
        Assert.Equal(12288u, layout4.UserData.Value.StartSector);
        Assert.Equal(20480u, layout4.UserData.Value.SectorCount);
        Assert.Equal(DataOffset, CardUpdate.DataOffset(mbr4, diskBytes));

        // Fat16Boot reads boards.json on a 4-partition image too.
        var catalogJson = """{"schema_version":1,"default_dtb":"r36s-v30.dtb","boards":[{"id":"r36s","dtb":"r36s-v30.dtb","name":"R36S"}]}""";
        var img4 = BuildImage("card-inbox\nstorage-v2\n", boardsJson: catalogJson, selection: "auto\n");
        var padded4 = new byte[16 << 20];
        img4.CopyTo(padded4, 0);
        WriteMbrPartition4(padded4.AsSpan(0, 512), 0x00, CardLayout.ExFatPartitionType, 6144, 4096);
        using var s4 = new MemoryStream(padded4);
        var catalog = Fat16Boot.ReadBoardCatalog(s4);
        Assert.NotNull(catalog);
        Assert.Single(catalog.Boards);
    }

    [Theory]
    [InlineData(0x00, 0x0B, 12288u, 4096u)] // FAT32 type rejected
    [InlineData(0x00, 0x0C, 12288u, 4096u)] // FAT32 LBA rejected
    [InlineData(0x00, 0x83, 12288u, 4096u)] // Linux ext4 rejected in p4
    [InlineData(0x00, 0x05, 12288u, 4096u)] // Extended partition rejected
    [InlineData(0x00, 0xEE, 12288u, 4096u)] // Protective GPT rejected
    [InlineData(0x00, 0x00, 12288u, 4096u)] // Type 0 with non-zero LBA rejected
    [InlineData(0x01, 0x07, 12288u, 4096u)] // Invalid MBR boot status byte rejected
    [InlineData(0x00, 0x07, 12287u, 4096u)] // Overlaps p3 (p3 ends at 12288)
    [InlineData(0x00, 0x07, 12288u, 0u)]    // Zero sectors rejected
    [InlineData(0x00, 0x07, 12288u, 20481u)] // Extends past 16 MiB (32768 sectors)
    public void RejectsInvalidOrOverlappingPartition4(byte status, byte type, uint start, uint sectors)
    {
        const long diskBytes = 16L << 20;
        var mbr = BuildImage().AsSpan(0, 512).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(CardLayout.Partition3 + 12), 8192); // ends at sector 12288
        WriteMbrPartition4(mbr, status, type, start, sectors);
        Assert.False(CardLayout.TryParseMbr(mbr, diskBytes, out _, out _));
        Assert.Equal(GizletError.CardUpdateIncompatible, Assert.Throws<GizletException>(() => CardUpdate.DataOffset(mbr, diskBytes)).Error);
    }

    // ---------- 2. All 4 CardUpdate Combinations + Anti-Downgrade Guard ----------

    [Fact]
    public void UpdateSystemHandlesAllFourCardAndImageCombinations()
    {
        var v2Image = BuildImage("card-inbox\ncard-install\nstorage-v2\n");
        v2Image[64 * SectorSize + 256] = 0x5A; // marker in boot/system region
        var legacyImage = BuildImage("card-inbox\ncard-install\n");
        legacyImage[64 * SectorSize + 256] = 0x3C;
        var noFeaturesImage = BuildImage(features: null);

        // (1) 3-partition card + storage-v2 image -> succeeds, keeps p3, p4 remains zero.
        {
            var card3 = new SparseBlockDevice(8L << 20);
            card3.Write(0, legacyImage);
            var mbr = card3.ReadBytes(0, 512);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(CardLayout.Partition3 + 12), 12288); // 6 MiB p3
            card3.Write(0, mbr);
            var p3Payload = Enumerable.Repeat((byte)0xA1, 4096).ToArray();
            card3.Write(DataOffset + 4096, p3Payload);

            using var stream = new MemoryStream(v2Image);
            var plan = CardUpdate.Prepare(stream, card3);
            CardWriter.Write(plan, stream, card3);
            CardWriter.Verify(plan, stream, card3);

            Assert.Equal(0, card3.LastWrite);
            var updatedMbr = card3.ReadBytes(0, 512);
            Assert.Equal(12288u, BinaryPrimitives.ReadUInt32LittleEndian(updatedMbr.AsSpan(CardLayout.Partition3 + 12)));
            Assert.False(updatedMbr.AsSpan(CardLayout.Partition4, 16).ContainsAnyExcept((byte)0));
            Assert.Equal(0x5A, card3.ReadBytes(64 * SectorSize + 256, 1)[0]);
            Assert.Equal(p3Payload, card3.ReadBytes(DataOffset + 4096, 4096));
        }

        // (2) 4-partition card + storage-v2 image -> succeeds, preserves BOTH p3 and p4 entries & contents!
        {
            var card4 = new SparseBlockDevice(16L << 20);
            card4.Write(0, v2Image);
            var mbr = card4.ReadBytes(0, 512);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(CardLayout.Partition3 + 12), 8192); // p3: 2..6 MiB
            WriteMbrPartition4(mbr, 0x00, CardLayout.ExFatPartitionType, 12288, 20480); // p4: 6..16 MiB
            card4.Write(0, mbr);
            var savedP3Entry = mbr.AsSpan(CardLayout.Partition3, 16).ToArray();
            var savedP4Entry = mbr.AsSpan(CardLayout.Partition4, 16).ToArray();
            var p3Payload = Enumerable.Repeat((byte)0xB2, 4096).ToArray();
            var p4Payload = Enumerable.Repeat((byte)0xC3, 4096).ToArray();
            card4.Write(DataOffset + 4096, p3Payload);
            card4.Write(12288L * SectorSize, p4Payload);

            var newerV2 = BuildImage("card-inbox\ncard-install\nstorage-v2\n");
            newerV2[64 * SectorSize + 256] = 0x7E;
            using var stream = new MemoryStream(newerV2);
            var plan = CardUpdate.Prepare(stream, card4);
            CardWriter.Write(plan, stream, card4);
            CardWriter.Verify(plan, stream, card4);

            Assert.Equal(0, card4.LastWrite);
            var updatedMbr = card4.ReadBytes(0, 512);
            Assert.Equal(savedP3Entry, updatedMbr.AsSpan(CardLayout.Partition3, 16).ToArray());
            Assert.Equal(savedP4Entry, updatedMbr.AsSpan(CardLayout.Partition4, 16).ToArray());
            Assert.Equal(0x7E, card4.ReadBytes(64 * SectorSize + 256, 1)[0]);
            Assert.Equal(p3Payload, card4.ReadBytes(DataOffset + 4096, 4096));
            Assert.Equal(p4Payload, card4.ReadBytes(12288L * SectorSize, 4096));
        }

        // (3) 3-partition card + legacy image -> succeeds, preserves p3.
        {
            var card3 = new SparseBlockDevice(8L << 20);
            card3.Write(0, v2Image);
            var mbr = card3.ReadBytes(0, 512);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(CardLayout.Partition3 + 12), 12288);
            card3.Write(0, mbr);

            using var stream = new MemoryStream(legacyImage);
            var plan = CardUpdate.Prepare(stream, card3);
            CardWriter.Write(plan, stream, card3);
            CardWriter.Verify(plan, stream, card3);
            Assert.Equal(0x3C, card3.ReadBytes(64 * SectorSize + 256, 1)[0]);
            Assert.Equal(12288u, BinaryPrimitives.ReadUInt32LittleEndian(card3.ReadBytes(0, 512).AsSpan(CardLayout.Partition3 + 12)));
        }

        // (4) 4-partition card + legacy image (no storage-v2) -> REJECTED with CardUpdateDowngrade, 0 bytes written!
        foreach (var older in new[] { legacyImage, noFeaturesImage })
        {
            var card4 = new SparseBlockDevice(16L << 20);
            card4.Write(0, v2Image);
            var mbr = card4.ReadBytes(0, 512);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(CardLayout.Partition3 + 12), 8192);
            WriteMbrPartition4(mbr, 0x00, CardLayout.ExFatPartitionType, 12288, 20480);
            card4.Write(0, mbr);
            var writesBefore = card4.Writes;
            var mbrBefore = card4.ReadBytes(0, 512);

            using var stream = new MemoryStream(older);
            var ex = Assert.Throws<GizletException>(() => CardUpdate.Prepare(stream, card4));
            Assert.Equal(GizletError.CardUpdateDowngrade, ex.Error);
            Assert.Equal(writesBefore, card4.Writes);
            Assert.Equal(mbrBefore, card4.ReadBytes(0, 512));
        }
    }

    [Fact]
    public void CrossSoCUpdateOn4PartitionCardPreservesBothP3AndP4()
    {
        var a133V2 = BuildImage("card-inbox\ncard-install\nstorage-v2\n", diskSignature: CardUpdate.A133DiskSignature, selection: "sun50i-a133-trimui-brick.dtb\n");
        var rk3326V2 = BuildImage("card-inbox\ncard-install\nstorage-v2\n", diskSignature: CardUpdate.Rk3326DiskSignature, selection: "auto\n");

        var card = new SparseBlockDevice(16L << 20);
        card.Write(0, a133V2);
        var mbr = card.ReadBytes(0, 512);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(CardLayout.Partition3 + 12), 8192);
        WriteMbrPartition4(mbr, 0x00, CardLayout.ExFatPartitionType, 12288, 20480);
        card.Write(0, mbr);
        var savedP3P4 = mbr.AsSpan(CardLayout.Partition3, 32).ToArray();
        var p4Sentinel = Enumerable.Repeat((byte)0x9D, 4096).ToArray();
        card.Write(12288L * SectorSize, p4Sentinel);

        using var stream = new MemoryStream(rk3326V2);
        var plan = CardUpdate.Prepare(stream, card);
        CardWriter.Write(plan, stream, card);
        CardWriter.Verify(plan, stream, card);

        var updatedMbr = card.ReadBytes(0, 512);
        Assert.Equal(CardUpdate.Rk3326DiskSignature, BinaryPrimitives.ReadUInt32LittleEndian(updatedMbr.AsSpan(440)));
        Assert.Equal(savedP3P4, updatedMbr.AsSpan(CardLayout.Partition3, 32).ToArray());
        Assert.Equal(p4Sentinel, card.ReadBytes(12288L * SectorSize, 4096));
    }

    // ---------- 3. Erase and Write: storage-v2 vs Legacy + TargetP3MiB Thresholds ----------

    [Theory]
    [InlineData(4L << 30, 1536)]
    [InlineData((10L << 30) - 1, 1536)]
    [InlineData(10L << 30, 2048)]
    [InlineData(16L << 30, 2048)]
    [InlineData((24L << 30) - 1, 2048)]
    [InlineData(24L << 30, 4096)]
    [InlineData(32L << 30, 4096)]
    [InlineData(64L << 30, 4096)]
    [InlineData(128L << 30, 4096)]
    public void ComputesExactTargetP3MiBThresholds(long diskBytes, long expectedMiB)
    {
        Assert.Equal(expectedMiB, CardLayout.TargetP3MiB(diskBytes));
    }

    [Fact]
    public void LegacyEraseAndWriteKeepsFullDiskThreePartitionBehavior()
    {
        var ext4 = DecompressFixture("ext4-data-seed.img.gz");
        var legacyImage = BuildImage("card-inbox\ncard-install\n", realExt4P3: ext4);
        const long diskBytes = 16L << 30;
        var disk = new SparseBlockDevice(diskBytes);

        using var stream = new MemoryStream(legacyImage);
        var plan = CardWriter.Prepare(stream, legacyImage.Length, Sha(legacyImage), diskBytes);
        Assert.Empty(plan.Extents);
        Assert.Null(plan.UserDataFreeBytes);
        Assert.Null(plan.UserDataTotalBytes);
        Assert.False(plan.Mbr.AsSpan(CardLayout.Partition4, 16).ContainsAnyExcept((byte)0));
        var p3Start = BinaryPrimitives.ReadUInt32LittleEndian(plan.Mbr.AsSpan(CardLayout.Partition3 + 8));
        var p3Sectors = BinaryPrimitives.ReadUInt32LittleEndian(plan.Mbr.AsSpan(CardLayout.Partition3 + 12));
        Assert.Equal((uint)(diskBytes / SectorSize - p3Start), p3Sectors);

        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);
    }

    [Theory]
    [InlineData(8L << 30, 1536L, 6)]   // < 10 GiB -> 1536 MiB p3, ~6.5 GiB p4 (32 KiB clusters)
    [InlineData(16L << 30, 2048L, 6)]  // 10..24 GiB -> 2048 MiB p3, ~14 GiB p4 (32 KiB clusters)
    [InlineData(64L << 30, 4096L, 8)]  // >= 24 GiB -> 4096 MiB p3, ~60 GiB p4 (128 KiB clusters)
    public void StorageV2EraseAndWriteGrowsP3ToTargetAndFormatsExFatP4(long diskBytes, long expectedP3MiB, int expectedClusterShift)
    {
        var ext4 = DecompressFixture("ext4-data-seed.img.gz");
        var v2Image = BuildImage("card-inbox\ncard-install\nstorage-v2\n", realExt4P3: ext4);
        // Pre-fill disk with non-zero junk (0xCC) to prove formatter zeroes FAT, bitmap, and empty dir clusters!
        var disk = new SparseBlockDevice(diskBytes, fillByte: 0xCC);

        using var stream = new MemoryStream(v2Image);
        var plan = CardWriter.Prepare(stream, v2Image.Length, Sha(v2Image), diskBytes);

        // Verify MBR layout.
        var layout = CardLayout.ParseMbr(plan.Mbr, diskBytes);
        Assert.True(layout.IsFourPartition);
        var p3Start = layout.Data.StartSector;
        var expectedP3Sectors = (uint)(expectedP3MiB * 2048);
        Assert.Equal(expectedP3Sectors, layout.Data.SectorCount);

        var p4 = layout.UserData!.Value;
        Assert.Equal(CardLayout.ExFatPartitionType, p4.Type);
        Assert.Equal(p3Start + expectedP3Sectors, p4.StartSector);
        Assert.Equal(0L, p4.StartSector % 2048); // 1 MiB aligned
        Assert.Equal((uint)(diskBytes / SectorSize - p4.StartSector), p4.SectorCount);

        // Verify ext4 grow blocks stay strictly inside p3 and never touch p4.
        Assert.NotEmpty(plan.Blocks);
        Assert.All(plan.Blocks, b => Assert.True(b.Offset + 4096 <= p4.StartBytes));
        Assert.NotEmpty(plan.Extents);
        var expectedExFat = ExFatFormat.Plan(p4.StartSector, p4.SectorCount);
        Assert.Equal(expectedExFat.FreeDataBytes, plan.UserDataFreeBytes);
        Assert.Equal(expectedExFat.TotalDataBytes, plan.UserDataTotalBytes);

        // Write and verify entire plan on the sparse disk; verify [0..4096) stays zeroed until the final MBR commit.
        var nonHeadWritesChecked = 0;
        var flushesBeforeFinalMbr = 0;
        disk.OnWrite = (offset, _) =>
        {
            if (offset != 0)
            {
                Assert.False(disk.ReadBytes(0, 4096).AsSpan().ContainsAnyExcept((byte)0));
                nonHeadWritesChecked++;
            }
            else if (nonHeadWritesChecked > 0)
            {
                flushesBeforeFinalMbr = disk.Flushes;
            }
        };
        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);
        Assert.True(nonHeadWritesChecked > 0);
        Assert.Equal(0, disk.LastWrite);
        Assert.True(flushesBeforeFinalMbr >= 2); // flush after initial head clear + flush before final MBR commit
        Assert.True(disk.Flushes > flushesBeforeFinalMbr); // final flush after MBR commit

        // Verify grown ext4 primary superblock reflects targetP3MiB (not full disk!).
        var sb = disk.ReadBytes(layout.DataStartBytes + 1024, 1024);
        Assert.Equal(0xEF53, BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(0x38)));
        long ext4Blocks = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(0x04));
        Assert.Equal(expectedP3MiB * 256, ext4Blocks); // 256 * 4 KiB blocks per MiB

        // Verify exFAT p4 structure on disk.
        AssertValidExFatVolume(disk, p4.StartSector, p4.SectorCount, expectedClusterShift);
    }

    [Fact]
    public void StorageV2EraseAndWriteSkipsPartition4WhenRemainingIsBelow512MiB()
    {
        var v2Image = BuildImage("card-inbox\ncard-install\nstorage-v2\n");
        // Disk is 1800 MiB: p3Start = 2 MiB, targetP3 = 1536 MiB -> remaining = 262 MiB < 512 MiB -> no p4.
        const long diskBytes = 1800L << 20;
        var disk = new SparseBlockDevice(diskBytes);

        using var stream = new MemoryStream(v2Image);
        var plan = CardWriter.Prepare(stream, v2Image.Length, Sha(v2Image), diskBytes);
        var layout = CardLayout.ParseMbr(plan.Mbr, diskBytes);
        Assert.False(layout.IsFourPartition);
        Assert.Equal((uint)(diskBytes / SectorSize - DataOffset / SectorSize), layout.Data.SectorCount);
        Assert.Empty(plan.Extents);
        Assert.Null(plan.UserDataFreeBytes);
        Assert.Null(plan.UserDataTotalBytes);

        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);
    }

    [Fact]
    public void VerifyDetectsCorruptionInExFatMetadataAndZeroedFatExtents()
    {
        var v2Image = BuildImage("card-inbox\ncard-install\nstorage-v2\n");
        const long diskBytes = 3L << 30; // 3 GiB: 1536 MiB p3 + ~1534 MiB p4
        using var stream = new MemoryStream(v2Image);
        var plan = CardWriter.Prepare(stream, v2Image.Length, Sha(v2Image), diskBytes);
        Assert.NotEmpty(plan.Extents);

        // Corrupt a data extent (exFAT main boot sector).
        var bootExtent = plan.Extents.First(e => e.Data is not null);
        var disk1 = new SparseBlockDevice(diskBytes) { CorruptAt = bootExtent.Offset + 37 };
        CardWriter.Write(plan, stream, disk1);
        var ex1 = Assert.Throws<GizletException>(() => CardWriter.Verify(plan, stream, disk1));
        Assert.Equal(GizletError.DiskVerifyFailed, ex1.Error);
        Assert.Equal(bootExtent.Offset + 37, ex1.Offset);

        // Corrupt a zero-filled extent (FAT tail).
        var zeroExtent = plan.Extents.First(e => e.Data is null);
        var disk2 = new SparseBlockDevice(diskBytes) { CorruptAt = zeroExtent.Offset + 512 };
        CardWriter.Write(plan, stream, disk2);
        var ex2 = Assert.Throws<GizletException>(() => CardWriter.Verify(plan, stream, disk2));
        Assert.Equal(GizletError.DiskVerifyFailed, ex2.Error);
        Assert.Equal(zeroExtent.Offset + 512, ex2.Offset);
    }

    // ---------- 4. Deep exFAT Formatter Validation ----------

    [Fact]
    public void ExFatUpcaseTableAndNameHashesMatchMicrosoftSpec()
    {
        var upcase = ExFatFormat.BuildUpcaseTable();
        Assert.Equal(ExFatFormat.CanonicalUpcaseBytes, upcase.Length);
        Assert.Equal(ExFatFormat.CanonicalUpcaseChecksum, ExFatFormat.Checksum32(upcase));

        // Exact hashes verified against macOS exfat.kext & Microsoft spec §7.6.4.
        Assert.Equal((ushort)0x8236, ExFatFormat.NameHash("apps"));
        Assert.Equal((ushort)0x8236, ExFatFormat.NameHash("APPS"));
        Assert.Equal((ushort)0xE08D, ExFatFormat.NameHash("shared"));
        Assert.Equal((ushort)0xE08D, ExFatFormat.NameHash("SHARED"));
    }

    [Theory]
    [InlineData(64L << 20, 3)]    // 64 MiB -> 4 KiB clusters
    [InlineData(16L << 30, 6)]    // 16 GiB -> 32 KiB clusters
    [InlineData(64L << 30, 8)]    // 64 GiB -> 128 KiB clusters
    [InlineData(512L << 30, 9)]   // 512 GiB -> 256 KiB clusters
    public void ExFatFormatterProducesSpecCompliantVolumesAcrossSizes(long volumeBytes, int expectedClusterShift)
    {
        const long p4Start = 2048; // 1 MiB offset
        var p4Sectors = volumeBytes / SectorSize;
        var extents = ExFatFormat.FormatExtents(p4Start, p4Sectors, ExFatFormat.DefaultLabel, volumeSerial: 0x12345678u,
            timestamp: new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));

        // Extents must be strictly ascending, non-overlapping, and 4 KiB aligned.
        long prevEnd = p4Start * SectorSize;
        foreach (var e in extents)
        {
            Assert.True(e.Offset >= prevEnd);
            Assert.Equal(0L, e.Offset % 4096);
            Assert.True(e.Length > 0 && e.Length % 4096 == 0);
            if (e.Data is not null) Assert.Equal(e.Length, e.Data.Length);
            prevEnd = e.Offset + e.Length;
        }

        var disk = new SparseBlockDevice(p4Start * SectorSize + volumeBytes, fillByte: 0xEE);
        var zeroChunk = new byte[1 << 20];
        foreach (var e in extents)
        {
            if (e.Data is { } d)
            {
                disk.Write(e.Offset, d);
            }
            else
            {
                for (long pos = 0; pos < e.Length;)
                {
                    var len = (int)Math.Min(zeroChunk.Length, e.Length - pos);
                    disk.Write(e.Offset + pos, zeroChunk.AsSpan(0, len));
                    pos += len;
                }
            }
        }
        AssertValidExFatVolume(disk, p4Start, p4Sectors, expectedClusterShift);
    }

    static void AssertValidExFatVolume(SparseBlockDevice disk, long partStartSector, long partSectors, int expectedClusterShift)
    {
        var partStart = partStartSector * SectorSize;
        var mainBoot = disk.ReadBytes(partStart, 12 * SectorSize);
        var backupBoot = disk.ReadBytes(partStart + 12 * SectorSize, 12 * SectorSize);
        Assert.Equal(mainBoot, backupBoot);

        // Sector 0 fields.
        Assert.Equal([0xEB, 0x76, 0x90], mainBoot[..3]);
        Assert.Equal("EXFAT   ", Encoding.ASCII.GetString(mainBoot, 3, 8));
        Assert.Equal((ulong)partStartSector, BinaryPrimitives.ReadUInt64LittleEndian(mainBoot.AsSpan(64)));
        Assert.Equal((ulong)partSectors, BinaryPrimitives.ReadUInt64LittleEndian(mainBoot.AsSpan(72)));
        var fatOffset = BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(80));
        var fatLength = BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(84));
        var heapOffset = BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(88));
        var clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(92));
        var rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(96));
        var serial = BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(100));
        Assert.NotEqual(0u, serial);
        Assert.Equal((ushort)0x0100, BinaryPrimitives.ReadUInt16LittleEndian(mainBoot.AsSpan(104)));
        Assert.Equal((ushort)0x0000, BinaryPrimitives.ReadUInt16LittleEndian(mainBoot.AsSpan(106)));
        Assert.Equal(9, mainBoot[108]);
        Assert.Equal(expectedClusterShift, mainBoot[109]);
        Assert.Equal(1, mainBoot[110]);
        Assert.Equal(0x80, mainBoot[111]);
        Assert.True(mainBoot[112] <= 100);
        Assert.Equal(0x55, mainBoot[510]);
        Assert.Equal(0xAA, mainBoot[511]);
        Assert.True(fatOffset >= 24);
        Assert.True(fatOffset + fatLength <= heapOffset);
        Assert.True((ulong)heapOffset + (ulong)clusterCount * (1UL << expectedClusterShift) <= (ulong)partSectors);

        // Extended boot sector signatures (sectors 1..8).
        for (var s = 1; s <= 8; s++)
        {
            Assert.Equal(0x00, mainBoot[s * SectorSize + 508]);
            Assert.Equal(0x00, mainBoot[s * SectorSize + 509]);
            Assert.Equal(0x55, mainBoot[s * SectorSize + 510]);
            Assert.Equal(0xAA, mainBoot[s * SectorSize + 511]);
        }

        // Boot checksum sector (sector 11).
        var expectedChecksum = ExFatFormat.Checksum32(mainBoot.AsSpan(0, 11 * SectorSize), skipBootVolatile: true);
        for (var off = 0; off < SectorSize; off += 4)
            Assert.Equal(expectedChecksum, BinaryPrimitives.ReadUInt32LittleEndian(mainBoot.AsSpan(11 * SectorSize + off)));

        var spc = 1L << expectedClusterShift;
        var clusterBytes = (int)(spc * SectorSize);
        long ClusterOffset(uint c) => partStart + (heapOffset + (long)(c - 2) * spc) * SectorSize;

        // Root directory entries.
        var root = disk.ReadBytes(ClusterOffset(rootCluster), clusterBytes);
        // Entry 0: Volume Label "GIZLETDATA"
        Assert.Equal(0x83, root[0]);
        Assert.Equal(10, root[1]);
        Assert.Equal("GIZLETDATA", Encoding.Unicode.GetString(root, 2, 20));

        // Entry 1: Allocation Bitmap
        Assert.Equal(0x81, root[32]);
        var bmpCluster = BinaryPrimitives.ReadUInt32LittleEndian(root.AsSpan(32 + 20));
        var bmpLen = BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(32 + 24));
        Assert.Equal(2u, bmpCluster);
        Assert.Equal((ulong)((clusterCount + 7) / 8), bmpLen);

        // Entry 2: Up-case Table
        Assert.Equal(0x82, root[64]);
        var upChecksum = BinaryPrimitives.ReadUInt32LittleEndian(root.AsSpan(64 + 4));
        var upCluster = BinaryPrimitives.ReadUInt32LittleEndian(root.AsSpan(64 + 20));
        var upLen = BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(64 + 24));
        Assert.Equal(ExFatFormat.CanonicalUpcaseChecksum, upChecksum);
        Assert.Equal((ulong)ExFatFormat.CanonicalUpcaseBytes, upLen);
        var upBytes = disk.ReadBytes(ClusterOffset(upCluster), (int)upLen);
        Assert.Equal(upChecksum, ExFatFormat.Checksum32(upBytes));

        // Entry sets 3..5 ("apps") and 6..8 ("shared").
        uint AssertDirEntry(byte[] dirBytes, int offset, string expectedName, ushort expectedHash, bool expectEmpty)
        {
            var set = dirBytes.AsSpan(offset, 96);
            Assert.Equal(0x85, set[0]);
            Assert.Equal(2, set[1]);
            Assert.Equal(ExFatFormat.EntrySetChecksum(set), BinaryPrimitives.ReadUInt16LittleEndian(set[2..]));
            Assert.Equal((ushort)0x0010, BinaryPrimitives.ReadUInt16LittleEndian(set[4..]));
            Assert.NotEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(set[8..]));
            Assert.Equal(0x80, set[22]);

            Assert.Equal(0xC0, set[32]);
            Assert.Equal(0x01, set[33]);
            Assert.Equal(expectedName.Length, set[35]);
            Assert.Equal(expectedHash, BinaryPrimitives.ReadUInt16LittleEndian(set[36..]));
            Assert.Equal((ulong)clusterBytes, BinaryPrimitives.ReadUInt64LittleEndian(set[40..]));
            var firstCluster = BinaryPrimitives.ReadUInt32LittleEndian(set[52..]);
            Assert.Equal((ulong)clusterBytes, BinaryPrimitives.ReadUInt64LittleEndian(set[56..]));

            Assert.Equal(0xC1, set[64]);
            Assert.Equal(0x00, set[65]);
            Assert.Equal(expectedName, Encoding.Unicode.GetString(set.Slice(66, expectedName.Length * 2)));

            if (expectEmpty)
            {
                var dirCluster = disk.ReadBytes(ClusterOffset(firstCluster), clusterBytes);
                Assert.False(dirCluster.AsSpan().ContainsAnyExcept((byte)0));
            }
            return firstCluster;
        }

        var appsCluster = AssertDirEntry(root, 96, "apps", 0x8236, expectEmpty: true);
        var sharedCluster = AssertDirEntry(root, 192, "shared", 0xE08D, expectEmpty: false);
        // Remaining bytes in root directory cluster are zeroed.
        Assert.False(root.AsSpan(288).ContainsAnyExcept((byte)0));

        // shared/ contains launcher/ -> README.md.
        var sharedDir = disk.ReadBytes(ClusterOffset(sharedCluster), clusterBytes);
        var launcherCluster = AssertDirEntry(sharedDir, 0, "launcher", ExFatFormat.NameHash("launcher"), expectEmpty: false);
        Assert.False(sharedDir.AsSpan(96).ContainsAnyExcept((byte)0));

        var launcherDir = disk.ReadBytes(ClusterOffset(launcherCluster), clusterBytes);
        var readmeSet = launcherDir.AsSpan(0, 96);
        Assert.Equal(0x85, readmeSet[0]);
        Assert.Equal(2, readmeSet[1]);
        Assert.Equal(ExFatFormat.EntrySetChecksum(readmeSet), BinaryPrimitives.ReadUInt16LittleEndian(readmeSet[2..]));
        Assert.Equal((ushort)0x0020, BinaryPrimitives.ReadUInt16LittleEndian(readmeSet[4..]));
        Assert.Equal(0xC0, readmeSet[32]);
        Assert.Equal(0x01, readmeSet[33]);
        Assert.Equal("README.md".Length, readmeSet[35]);
        Assert.Equal(ExFatFormat.NameHash("README.md"), BinaryPrimitives.ReadUInt16LittleEndian(readmeSet[36..]));
        Assert.Equal((ulong)ExFatFormat.LauncherReadmeUtf8.Length, BinaryPrimitives.ReadUInt64LittleEndian(readmeSet[40..]));
        var readmeCluster = BinaryPrimitives.ReadUInt32LittleEndian(readmeSet[52..]);
        Assert.Equal((ulong)ExFatFormat.LauncherReadmeUtf8.Length, BinaryPrimitives.ReadUInt64LittleEndian(readmeSet[56..]));
        Assert.Equal("README.md", Encoding.Unicode.GetString(readmeSet.Slice(66, "README.md".Length * 2)));
        Assert.False(launcherDir.AsSpan(96).ContainsAnyExcept((byte)0));

        var readmeBytes = disk.ReadBytes(ClusterOffset(readmeCluster), clusterBytes);
        Assert.Equal(ExFatFormat.LauncherReadmeUtf8, readmeBytes[..ExFatFormat.LauncherReadmeUtf8.Length]);
        Assert.False(readmeBytes.AsSpan(ExFatFormat.LauncherReadmeUtf8.Length).ContainsAnyExcept((byte)0));

        // Verify FAT entries and zeroed FAT tail (sample last sector of FAT too!).
        var fatHead = disk.ReadBytes(partStart + (long)fatOffset * SectorSize, 4096);
        Assert.Equal(0xFFFFFFF8u, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan(0)));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan(4)));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan((int)(rootCluster * 4))));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan((int)(appsCluster * 4))));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan((int)(sharedCluster * 4))));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan((int)(launcherCluster * 4))));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan((int)(readmeCluster * 4))));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(fatHead.AsSpan((int)((readmeCluster + 1) * 4))));
        var fatLastSector = disk.ReadBytes(partStart + ((long)fatOffset + fatLength - 1) * SectorSize, SectorSize);
        Assert.False(fatLastSector.AsSpan().ContainsAnyExcept((byte)0));

        // Verify Allocation Bitmap marks exactly clusters 2..readmeCluster as allocated.
        var usedClusters = (int)(readmeCluster - 2 + 1);
        var bmpHead = disk.ReadBytes(ClusterOffset(bmpCluster), Math.Min(clusterBytes, 4096));
        for (var i = 0; i < usedClusters + 16; i++)
        {
            var bit = (bmpHead[i >> 3] & (1 << (i & 7))) != 0;
            Assert.Equal(i < usedClusters, bit);
        }
    }

    // ---------- 5. CardEditor, UserDataVolume & Wi-Fi Remote Storage ----------

    [Fact]
    public void CardEditorRoutesStorageV2AppsThroughInboxAndSplitsSpaceChecks()
    {
        var v2Features = new HashSet<string>(StringComparer.Ordinal) { BootInfo.CardInbox, BootInfo.CardInstall, BootInfo.StorageV2 };
        var legacyFeatures = new HashSet<string>(StringComparer.Ordinal) { BootInfo.CardInbox, BootInfo.CardInstall };

        // 4-partition card: p3 has 1 GiB free, p4 GIZLETDATA has 40 GiB free.
        var card4 = new CardInfo
        {
            FreeBytes = 1L << 30,
            UserDataFreeBytes = 40L << 30,
            UserDataTotalBytes = 56L << 30,
            BootProfile = "a1b2c3d4",
            Device = new DeviceInfo { Model = "R36S", Base = "v0.23.0", Inbox = 3 },
        };

        var legacyEdit = CardEditor.For(card4, legacyFeatures);
        Assert.False(legacyEdit.StorageV2);
        Assert.False(legacyEdit.AppsThroughInbox);

        var v2Edit = CardEditor.For(card4, v2Features);
        Assert.True(v2Edit.StorageV2);
        Assert.True(v2Edit.AppsThroughInbox);

        // Install a 400 MiB .gzl whose unpacked size is 1.5 GiB:
        // Fits on p3 inbox (400 MiB < 1 GiB - 16 MiB) AND fits on p4 GIZLETDATA (1.5 GiB < 40 GiB)!
        var change = new PlanChange
        {
            Op = PlanChange.Install,
            File = PlanChange.PackageFile("io.gizlet.biggame", "1.0.0", HandheldTarget.Gnu, "lite"),
            Id = "io.gizlet.biggame",
            Version = "1.0.0",
            Kind = "app",
            Size = 400L << 20,
            Sha256 = new string('a', 64),
            Favorite = true,
        };
        v2Edit.Install(new InstallSource(change, @"C:\biggame.gzl", 1536L << 20, "Big Game"));
        Assert.Empty(v2Edit.Apps); // Routed through inbox, not direct gizlet-card install onto p3!
        Assert.Single(v2Edit.InboxChanges);
        Assert.True(v2Edit.Space().Fits);

        // When p4 does NOT have room for unpacked bytes, Space() catches it!
        var tightP4 = CardEditor.For(card4 with { UserDataFreeBytes = 500L << 20 }, v2Features);
        tightP4.Install(new InstallSource(change, @"C:\biggame.gzl", 1536L << 20, "Big Game"));
        Assert.False(tightP4.Space().Fits);

        // Freshly flashed storage-v2 card (Device == null before first boot) allows Inbox Schema 2/3 split apps.
        var freshV2 = CardEditor.For(new CardInfo { FreeBytes = 2L << 30 }, v2Features);
        var splitChange = change with
        {
            Assets = [new InboxAsset("data", "assets", 50L << 20, new string('b', 64), "io.gizlet.biggame-assets-data.gzla")],
        };
        freshV2.Install(new InstallSource(splitChange, @"C:\biggame.gzl", 200L << 20, "Big Game")
        {
            Assets = [new InstallAsset("data", "assets", 50L << 20, new string('b', 64), Source: @"C:\data.gzla")],
        });
        Assert.False(freshV2.NeedsInboxUpgrade);
        var plan = freshV2.Plan("test", DateTimeOffset.UtcNow)!;
        var staged = freshV2.Stage(plan);
        Assert.Equal(2, staged.Files.Count);
    }

    [Fact]
    public async Task FreshlyErasedStorageV2CardChecksFavoritesSpaceAgainstFormattedPartition4()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        // 8 GiB card flashed with a storage-v2 image: p3 is 1536 MiB (~1.3 GiB free), p4 GIZLETDATA is ~6.5 GiB free.
        var v2Image = BuildImage("card-inbox\ncard-install\nstorage-v2\n");
        const long diskBytes = 8L << 30;
        using var stream = new MemoryStream(v2Image);
        var imageFeatures = BootInfo.ImageFeatures(stream);
        var plan = CardWriter.Prepare(stream, v2Image.Length, Sha(v2Image), diskBytes);
        Assert.NotNull(plan.UserDataFreeBytes);
        Assert.NotNull(plan.UserDataTotalBytes);
        Assert.True(plan.UserDataFreeBytes > (6L << 30));

        // Simulate CardPage.New.cs Erase & Write workflow over CardClient + MemoryCard:
        // p3 capacity is 1536 MiB with 200 MiB baseline -> ~1336 MiB free on p3, ~6.5 GiB free on freshly formatted p4.
        var memory = new MemoryCard
        {
            Capacity = 1536L << 20,
            Baseline = 200L << 20,
            VerifyHostFiles = false,
            WrittenUserDataFreeBytes = plan.UserDataFreeBytes,
            WrittenUserDataTotalBytes = plan.UserDataTotalBytes,
        };
        using var fake = new FakeCard(memory);
        var cardImage = new CardImage(temp.Combine("fake-v2.img"), v2Image.Length, Sha(v2Image), Official: true, Tag: "v0.23.0");
        var writtenImage = await fake.Client.WriteImageAsync(cardImage, cancellationToken: ct);
        Assert.Equal(plan.UserDataFreeBytes, writtenImage.UserDataFreeBytes);
        Assert.Equal(plan.UserDataTotalBytes, writtenImage.UserDataTotalBytes);

        var userData = writtenImage.ToEmptyUserDataSnapshot();
        Assert.NotNull(userData);
        Assert.Equal(plan.UserDataFreeBytes, userData.FreeBytes);
        Assert.Equal(plan.UserDataTotalBytes, userData.TotalBytes);

        await fake.Client.OpenAsync(ct);
        var rawFresh = await fake.Client.InfoAsync(ct);
        Assert.Null(rawFresh.UserDataFreeBytes);
        var fresh = rawFresh.WithUserData(userData);
        Assert.Equal(plan.UserDataFreeBytes, fresh.UserDataFreeBytes);
        Assert.Equal(plan.UserDataTotalBytes, fresh.UserDataTotalBytes);

        // Favorite app: 400 MiB .gzl archive expanding to 1.5 GiB (> p3's 1336 MiB free, < p4's ~6.5 GiB free).
        var bigApp = new PlanChange
        {
            Op = PlanChange.Install,
            File = PlanChange.PackageFile("io.gizlet.biggame", "1.0.0", HandheldTarget.Gnu, "lite"),
            Id = "io.gizlet.biggame",
            Version = "1.0.0",
            Kind = "app",
            Size = 400L << 20,
            Sha256 = new string('a', 64),
            Favorite = true,
        };
        var edit = CardEditor.For(fresh, imageFeatures);
        edit.Install(new InstallSource(bigApp, temp.Combine("biggame.gzl"), 1536L << 20, "Big Game"));
        Assert.Empty(edit.Apps);
        Assert.Single(edit.InboxChanges);
        Assert.True(edit.Space().Fits);

        // Staging into p3 inbox succeeds cleanly with the favorite marked for first-boot install onto p4.
        var made = await CardWrite.RunAsync(fake.Client, edit, "test", null, null, new CardWriteState(), ct);
        Assert.Empty(made);
        Assert.True(fake.Card.Inbox.ContainsKey(bigApp.File));
        Assert.NotNull(fake.Card.Plan);

        // Oversized archive (> p3 inbox free space) is still rejected before staging.
        var inboxTooBig = CardEditor.For(fresh, imageFeatures);
        inboxTooBig.Install(new InstallSource(bigApp with { Size = 1400L << 20 }, temp.Combine("huge-archive.gzl"), 1536L << 20, "Huge Archive"));
        Assert.False(inboxTooBig.Space().Fits);

        // Oversized unpacked size (> p4 GIZLETDATA free space) is still rejected.
        var p4TooBig = CardEditor.For(fresh, imageFeatures);
        p4TooBig.Install(new InstallSource(bigApp, temp.Combine("huge-unpacked.gzl"), 7L << 30, "Huge Unpacked"));
        Assert.False(p4TooBig.Space().Fits);

        // Legacy 3-partition write result leaves ToEmptyUserDataSnapshot null.
        var legacyMemory = new MemoryCard { Capacity = 8L << 30, Baseline = 200L << 20 };
        using var legacyFake = new FakeCard(legacyMemory);
        var legacyWritten = await legacyFake.Client.WriteImageAsync(cardImage, cancellationToken: ct);
        Assert.Null(legacyWritten.UserDataFreeBytes);
        Assert.Null(legacyWritten.UserDataTotalBytes);
        Assert.Null(legacyWritten.ToEmptyUserDataSnapshot());
    }

    [Fact]
    public void ReadsUserDataVolumeAppsAndMergesIntoCardInfo()
    {
        using var temp = new TempDirectory();
        var appsDir = Path.Combine(temp.Path, "apps");
        var sharedDir = Path.Combine(temp.Path, "shared");
        Directory.CreateDirectory(appsDir);
        Directory.CreateDirectory(sharedDir);

        // Expanded app directory (with user-renamed folder & hosted asset CHECKSUMS).
        var renamedDir = Path.Combine(appsDir, "My Game");
        Directory.CreateDirectory(Path.Combine(renamedDir, ".gizlet", "assets"));
        File.WriteAllText(Path.Combine(renamedDir, "manifest.json"), """
            {"schema":5,"kind":"app","id":"io.gizlet.overed","name":"Overeaten","version":"1.5.0","category":"game",
             "assets":[{"name":"hd","mount":"hd","size":100,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","download":true,"required":false}]}
            """);
        File.WriteAllText(Path.Combine(renamedDir, ".gizlet", "assets", "hd.CHECKSUMS"), "abc file\n");
        File.WriteAllBytes(Path.Combine(renamedDir, "payload.sqfs"), new byte[4096]);

        // Hidden staging dir should be ignored.
        var stagingDir = Path.Combine(appsDir, ".staging-io.gizlet.tmp");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllText(Path.Combine(stagingDir, "manifest.json"), """{"schema":2,"kind":"app","id":"io.gizlet.tmp","name":"Tmp","version":"0.1.0"}""");

        // Dropped-in .gzl file directly in apps/.
        var gzlPath = Path.Combine(appsDir, "dropped.gzl");
        using (var zip = ZipFile.Open(gzlPath, ZipArchiveMode.Create))
        {
            using var entry = zip.CreateEntry("manifest.json").Open();
            entry.Write(Encoding.UTF8.GetBytes("""{"schema":2,"kind":"app","id":"io.gizlet.dropped","name":"Dropped","version":"2.0.0"}"""));
        }

        var snapshot = UserDataVolume.Read(temp.Path, freeBytes: 50L << 30, totalBytes: 56L << 30);
        Assert.True(snapshot.HasAppsDirectory);
        Assert.True(snapshot.HasSharedDirectory);
        Assert.Equal(50L << 30, snapshot.FreeBytes);
        Assert.Equal(["io.gizlet.dropped", "io.gizlet.overed"], snapshot.Apps.Select(a => a.Id).Order());
        var overed = snapshot.Apps.Single(a => a.Id == "io.gizlet.overed");
        Assert.Equal(["hd"], overed.InstalledAssets);
        Assert.True(overed.Bytes >= 4096);

        var baseInfo = new CardInfo
        {
            FreeBytes = 3L << 30,
            Packages = [new CardPackage { Kind = "service", Id = "io.gizlet.tailscale", Name = "Tailscale", Version = "1.0.0" }],
        };
        var merged = baseInfo.WithUserData(snapshot);
        Assert.Equal(50L << 30, merged.UserDataFreeBytes);
        Assert.Equal(56L << 30, merged.UserDataTotalBytes);
        Assert.Equal(["io.gizlet.dropped", "io.gizlet.overed", "io.gizlet.tailscale"], merged.Packages.Select(p => p.Id).Order());
    }

    [Fact]
    public void ClassifiesHandheldRemoteStorageForStorageV2AndLegacy()
    {
        var sysVar = new HandheldStorage { Id = "data", Path = "/var/lib/gizlet", Fs = "ext4", Free = 3L << 30, Total = 4L << 30 };
        var sysExplicit = new HandheldStorage { Id = "system", Path = "/var/lib/gizlet", Fs = "ext4", Free = 3L << 30, Total = 4L << 30 };
        var tf1 = new HandheldStorage { Id = "tf1", Path = "/media/tf1", Fs = "exfat", Free = 52L << 30, Total = 56L << 30 };
        var tf2 = new HandheldStorage { Id = "tf2", Path = "/media/tf2", Fs = "exfat", Free = 100L << 30, Total = 120L << 30 };
        var legacyData = new HandheldStorage { Id = "data", Path = "/data", Fs = "ext4", Free = 20L << 30, Total = 28L << 30 };

        Assert.True(tf1.IsTf1);
        Assert.False(tf1.IsTf2);
        Assert.True(tf2.IsTf2);
        Assert.False(tf2.IsTf1);
        Assert.True(sysVar.IsSystemPartition(hasTf1: true));
        Assert.True(sysVar.IsSystemPartition(hasTf1: false));
        Assert.True(sysExplicit.IsSystemPartition(hasTf1: true));
        Assert.True(legacyData.IsSystemPartition(hasTf1: true));
        Assert.False(legacyData.IsSystemPartition(hasTf1: false));
    }
}
