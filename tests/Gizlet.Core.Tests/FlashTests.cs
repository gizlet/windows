using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Flash;

namespace Gizlet.Core.Tests;

sealed class MemoryDisk(long size, int sectorSize = 512) : IBlockDevice
{
    public byte[] Data { get; } = new byte[size];
    public long Length => Data.Length;
    public int SectorSize => sectorSize;
    public int Writes { get; private set; }
    public int Flushes { get; private set; }
    public long LastWrite { get; private set; }
    public long? CorruptAt { get; set; }
    public List<(long Offset, int Length)> WriteLog { get; } = [];
    public List<string> Operations { get; } = [];
    public Action<long, int>? OnWrite { get; set; }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        Assert.Equal(0, offset % sectorSize);
        Assert.Equal(0, data.Length % sectorSize);
        data.CopyTo(Data.AsSpan((int)offset));
        if (CorruptAt is { } at && at >= offset && at < offset + data.Length) Data[at] ^= 0xFF;
        Writes++;
        LastWrite = offset;
        WriteLog.Add((offset, data.Length));
        Operations.Add($"W:{offset}:{data.Length}");
        OnWrite?.Invoke(offset, data.Length);
    }

    public void Read(long offset, Span<byte> data) => Data.AsSpan((int)offset, data.Length).CopyTo(data);

    public void Flush()
    {
        Flushes++;
        Operations.Add("F");
    }
}

public class FlashTests
{
    /// <summary>An image laid out as the R36S card is, scaled down: partition 3 at 1 MiB, 1 MiB long.</summary>
    static byte[] Image()
    {
        var image = new byte[2 << 20];
        RandomNumberGenerator.Fill(image.AsSpan(512));
        image.AsSpan(0, 512).Clear();
        image[510] = 0x55;
        image[511] = 0xAA;
        image[478 + 4] = 0x83;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(478 + 8), 2048);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(478 + 12), 2048);
        return image;
    }

    static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    const int DataOffset = 2 << 20;

    static byte[] UpdateImage(uint diskSignature = CardUpdate.Rk3326DiskSignature)
    {
        var image = new byte[3 << 20];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(440), diskSignature);
        foreach (var (entry, type, start, count) in new (int, byte, uint, uint)[] { (446, 0x0e, 64, 128), (462, 0x83, 192, 3904), (478, 0x83, 4096, 2048) })
        {
            image[entry + 4] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 8), start);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 12), count);
        }
        image[510] = 0x55;
        image[511] = 0xaa;
        var boot = image.AsSpan(64 * 512);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[11..], 512);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[14..], 1);
        boot[16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[17..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[22..], 1);
        Convert.FromHexString("53ef").CopyTo(image, DataOffset + 1024 + 56);
        Convert.FromHexString("cef58f4fa7a340ac9cb3bd8d89aab65f").CopyTo(image, DataOffset + 1024 + 104);
        return image;
    }

    [Fact]
    public void UpdatesOnlyTheSystemAndCommitsThePartitionTableLast()
    {
        var image = UpdateImage();
        var disk = new MemoryDisk(5 << 20);
        image.CopyTo(disk.Data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(disk.Data.AsSpan(490), 6144);
        disk.Data.AsSpan(DataOffset + 2048).Fill(0xab);
        var saved = disk.Data.AsSpan(DataOffset).ToArray();
        image[32768 + 4096] = 0x42;
        using var stream = new MemoryStream(image);
        var plan = CardUpdate.Prepare(stream, disk);
        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);
        Assert.Equal(0, disk.LastWrite);
        Assert.Equal(6144u, BinaryPrimitives.ReadUInt32LittleEndian(disk.Data.AsSpan(490)));
        Assert.Equal(0x42, disk.Data[32768 + 4096]);
        Assert.True(disk.Data.AsSpan(DataOffset).SequenceEqual(saved));
    }

    [Theory]
    [InlineData(492, GizletError.CardUpdateIncompatible)]
    [InlineData(DataOffset + 1024 + 104, GizletError.CardUpdateIncompatible)]
    public void RefusesAnUnsafeUpdateBeforeWriting(int offset, GizletError expected)
    {
        var image = UpdateImage();
        var disk = new MemoryDisk(5 << 20);
        image.CopyTo(disk.Data, 0);
        disk.Data[offset] ^= 1;
        using var stream = new MemoryStream(image);
        Assert.Equal(expected, Assert.Throws<GizletException>(() => CardUpdate.Prepare(stream, disk)).Error);
        Assert.Equal(0, disk.Writes);
    }

    static byte[] UpdateImageWithBootFiles(
        int bootSectors,
        int clusterSectors,
        int fatSectors,
        params (string? LongName, byte[] Short83, byte Attr, byte[] Data)[] rootFiles)
    {
        var p2Start = 64 + bootSectors;
        var p3Start = Math.Max(4096, p2Start + 256);
        var dataOff = p3Start * 512;
        var image = new byte[dataOff + (1 << 20)];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(440), CardUpdate.Rk3326DiskSignature);
        foreach (var (entry, type, start, count) in new (int, byte, uint, uint)[]
        {
            (446, 0x0e, 64, (uint)bootSectors),
            (462, 0x83, (uint)p2Start, (uint)(p3Start - p2Start)),
            (478, 0x83, (uint)p3Start, 2048),
        })
        {
            image[entry + 4] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 8), start);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 12), count);
        }
        image[510] = 0x55;
        image[511] = 0xaa;
        var bootOff = 64 * 512;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOff + 11), 512);
        image[bootOff + 13] = (byte)clusterSectors;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOff + 14), 1);
        image[bootOff + 16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOff + 17), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(bootOff + 22), (ushort)fatSectors);
        Convert.FromHexString("53ef").CopyTo(image, dataOff + 1024 + 56);
        Convert.FromHexString("cef58f4fa7a340ac9cb3bd8d89aab65f").CopyTo(image, dataOff + 1024 + 104);

        var fat1 = bootOff + 512;
        var root = fat1 + 2 * fatSectors * 512;
        var fatData = root + 512;
        var clusterBytes = clusterSectors * 512;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1), 0xFFF8);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + 2), 0xFFFF);

        var rootPos = root;
        var nextCluster = 2;
        int[] nameOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        foreach (var (longName, short83, attr, data) in rootFiles)
        {
            var startCluster = data.Length == 0 ? 0 : nextCluster;
            if (longName is not null)
            {
                var chunks = (longName.Length + 12) / 13;
                byte sum = 0;
                foreach (var b in short83) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
                for (var seq = chunks; seq >= 1; seq--)
                {
                    image[rootPos] = (byte)(seq | (seq == chunks ? 0x40 : 0));
                    image[rootPos + 11] = 0x0F;
                    image[rootPos + 13] = sum;
                    var startChar = (seq - 1) * 13;
                    for (var idx = 0; idx < 13; idx++)
                    {
                        var pos = startChar + idx;
                        ushort code = pos < longName.Length ? longName[pos] : pos == longName.Length ? (ushort)0 : (ushort)0xFFFF;
                        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(rootPos + nameOffsets[idx]), code);
                    }
                    rootPos += 32;
                }
            }
            short83.CopyTo(image, rootPos);
            image[rootPos + 11] = attr;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(rootPos + 26), (ushort)startCluster);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(rootPos + 28), (uint)data.Length);
            rootPos += 32;

            if (data.Length > 0)
            {
                var clusterCount = (data.Length + clusterBytes - 1) / clusterBytes;
                for (var idx = 0; idx < clusterCount; idx++)
                {
                    var cluster = startCluster + idx;
                    var next = idx + 1 == clusterCount ? (ushort)0xFFFF : (ushort)(cluster + 1);
                    BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + cluster * 2), next);
                    var srcStart = idx * clusterBytes;
                    var len = Math.Min(clusterBytes, data.Length - srcStart);
                    data.AsSpan(srcStart, len).CopyTo(image.AsSpan(fatData + (cluster - 2) * clusterBytes));
                }
                nextCluster += clusterCount;
            }
        }
        return image;
    }

    [Fact]
    public void PreservesOnlyAuthorizedKeysOnlySetupIniAndBoth()
    {
        var sshKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIMockKeyForUnitTests user@host\n"u8.ToArray();
        var setupIni = "wifi_ssid=Home\nwifi_psk=secret\n"u8.ToArray();
        var multiClusterKey = Enumerable.Range(0, 1400).Select(i => (byte)(i & 0x7f)).ToArray();
        var image = UpdateImage();
        using var stream = new MemoryStream(image);

        // 1. Only authorized_keys
        var keysCard = UpdateImageWithBootFiles(128, 1, 1, ("authorized_keys", "AUTHOR~1   "u8.ToArray(), 0x20, sshKey));
        var keysDisk = new MemoryDisk(keysCard.Length);
        keysCard.CopyTo(keysDisk.Data, 0);
        var keysPlan = CardUpdate.Prepare(stream, keysDisk);
        Assert.Single(keysPlan.PreservedBootFiles);
        Assert.Equal("authorized_keys", keysPlan.PreservedBootFiles[0].Name);
        Assert.Equal(sshKey, keysPlan.PreservedBootFiles[0].Data);

        // 2. Only setup.ini (8.3 short name, no LFN)
        var shortCard = UpdateImageWithBootFiles(128, 1, 1, (null, "SETUP   INI"u8.ToArray(), 0x20, setupIni));
        var shortDisk = new MemoryDisk(shortCard.Length);
        shortCard.CopyTo(shortDisk.Data, 0);
        var shortPlan = CardUpdate.Prepare(stream, shortDisk);
        Assert.Single(shortPlan.PreservedBootFiles);
        Assert.Equal("setup.ini", shortPlan.PreservedBootFiles[0].Name);
        Assert.Equal(setupIni, shortPlan.PreservedBootFiles[0].Data);

        // 3. Only Setup.ini (mixed-case LFN preserved)
        var lfnCard = UpdateImageWithBootFiles(128, 1, 1, ("Setup.ini", "SETUP   INI"u8.ToArray(), 0x20, setupIni));
        var lfnDisk = new MemoryDisk(lfnCard.Length);
        lfnCard.CopyTo(lfnDisk.Data, 0);
        var lfnPlan = CardUpdate.Prepare(stream, lfnDisk);
        Assert.Single(lfnPlan.PreservedBootFiles);
        Assert.Equal("Setup.ini", lfnPlan.PreservedBootFiles[0].Name);
        Assert.Equal(setupIni, lfnPlan.PreservedBootFiles[0].Data);

        // 4. Both files (multi-cluster authorized_keys + setup.ini)
        var bothCard = UpdateImageWithBootFiles(
            128, 1, 1,
            ("setup.ini", "SETUP   INI"u8.ToArray(), 0x20, setupIni),
            ("authorized_keys", "AUTHOR~1   "u8.ToArray(), 0x20, multiClusterKey));
        var bothDisk = new MemoryDisk(bothCard.Length);
        bothCard.CopyTo(bothDisk.Data, 0);
        var bothPlan = CardUpdate.Prepare(stream, bothDisk);
        Assert.Equal(2, bothPlan.PreservedBootFiles.Count);
        Assert.Equal("authorized_keys", bothPlan.PreservedBootFiles[0].Name);
        Assert.Equal(multiClusterKey, bothPlan.PreservedBootFiles[0].Data);
        Assert.Equal("setup.ini", bothPlan.PreservedBootFiles[1].Name);
        Assert.Equal(setupIni, bothPlan.PreservedBootFiles[1].Data);

        // 5. Empty 0-byte setup.ini
        var emptyCard = UpdateImageWithBootFiles(128, 1, 1, (null, "SETUP   INI"u8.ToArray(), 0x20, []));
        var emptyDisk = new MemoryDisk(emptyCard.Length);
        emptyCard.CopyTo(emptyDisk.Data, 0);
        var emptyPlan = CardUpdate.Prepare(stream, emptyDisk);
        Assert.Single(emptyPlan.PreservedBootFiles);
        Assert.Equal("setup.ini", emptyPlan.PreservedBootFiles[0].Name);
        Assert.Empty(emptyPlan.PreservedBootFiles[0].Data);
    }

    [Fact]
    public void EnforcesMaxBootFileSizeAndRejectsCorruptEntriesWithoutWriting()
    {
        var largeImage = UpdateImageWithBootFiles(2560, 4, 4);
        using var largeStream = new MemoryStream(largeImage);

        // Exact 1 MiB succeeds
        var maxData = new byte[PreservedBootFile.MaxFileBytes];
        Array.Fill(maxData, (byte)0x41);
        var maxCard = UpdateImageWithBootFiles(2560, 4, 4, ("authorized_keys", "AUTHOR~1   "u8.ToArray(), 0x20, maxData));
        var maxDisk = new MemoryDisk(maxCard.Length);
        maxCard.CopyTo(maxDisk.Data, 0);
        var maxPlan = CardUpdate.Prepare(largeStream, maxDisk);
        Assert.Single(maxPlan.PreservedBootFiles);
        Assert.Equal(maxData, maxPlan.PreservedBootFiles[0].Data);

        // 1 MiB + 1 byte is refused before writing
        var overMaxData = new byte[PreservedBootFile.MaxFileBytes + 1];
        Array.Fill(overMaxData, (byte)0x42);
        var overCard = UpdateImageWithBootFiles(2560, 4, 4, ("authorized_keys", "AUTHOR~1   "u8.ToArray(), 0x20, overMaxData));
        var overDisk = new MemoryDisk(overCard.Length);
        overCard.CopyTo(overDisk.Data, 0);
        Assert.Equal(GizletError.CardUpdateBootFiles, Assert.Throws<GizletException>(() => CardUpdate.Prepare(largeStream, overDisk)).Error);
        Assert.Equal(0, overDisk.Writes);

        var image = UpdateImage();
        using var stream = new MemoryStream(image);

        // Directory named setup.ini is refused before writing
        var dirCard = UpdateImageWithBootFiles(128, 1, 1, (null, "SETUP   INI"u8.ToArray(), 0x10, []));
        var dirDisk = new MemoryDisk(dirCard.Length);
        dirCard.CopyTo(dirDisk.Data, 0);
        Assert.Equal(GizletError.CardUpdateBootFiles, Assert.Throws<GizletException>(() => CardUpdate.Prepare(stream, dirDisk)).Error);
        Assert.Equal(0, dirDisk.Writes);

        // Duplicate case-insensitive entries are refused before writing
        var dupCard = UpdateImageWithBootFiles(
            128, 1, 1,
            ("setup.ini", "SETUP   INI"u8.ToArray(), 0x20, "a=1\n"u8.ToArray()),
            ("SETUP.INI", "SETUP~1 INI"u8.ToArray(), 0x20, "a=2\n"u8.ToArray()));
        var dupDisk = new MemoryDisk(dupCard.Length);
        dupCard.CopyTo(dupDisk.Data, 0);
        Assert.Equal(GizletError.CardUpdateBootFiles, Assert.Throws<GizletException>(() => CardUpdate.Prepare(stream, dupDisk)).Error);
        Assert.Equal(0, dupDisk.Writes);

        // Cyclic cluster chain is refused before writing
        var cyclicCard = UpdateImageWithBootFiles(128, 1, 1, ("authorized_keys", "AUTHOR~1   "u8.ToArray(), 0x20, new byte[600]));
        var fat1 = 64 * 512 + 512;
        BinaryPrimitives.WriteUInt16LittleEndian(cyclicCard.AsSpan(fat1 + 2 * 2), 2);
        var cyclicDisk = new MemoryDisk(cyclicCard.Length);
        cyclicCard.CopyTo(cyclicDisk.Data, 0);
        Assert.Equal(GizletError.CardUpdateBootFiles, Assert.Throws<GizletException>(() => CardUpdate.Prepare(stream, cyclicDisk)).Error);
        Assert.Equal(0, cyclicDisk.Writes);

        // Truncated cluster chain is refused before writing
        var truncatedCard = UpdateImageWithBootFiles(128, 1, 1, ("authorized_keys", "AUTHOR~1   "u8.ToArray(), 0x20, new byte[600]));
        BinaryPrimitives.WriteUInt16LittleEndian(truncatedCard.AsSpan(fat1 + 2 * 2), 0xFFFF);
        var truncatedDisk = new MemoryDisk(truncatedCard.Length);
        truncatedCard.CopyTo(truncatedDisk.Data, 0);
        Assert.Equal(GizletError.CardUpdateBootFiles, Assert.Throws<GizletException>(() => CardUpdate.Prepare(stream, truncatedDisk)).Error);
        Assert.Equal(0, truncatedDisk.Writes);
    }

    [Fact]
    public void PreservesSetupIniWhenPrecedingLfnIsDamagedOrIncomplete()
    {
        var setupIni = "wifi_ssid=Fallback\n"u8.ToArray();
        var image = UpdateImage();
        using var stream = new MemoryStream(image);
        var root = 64 * 512 + 1536;

        // 1. Wrong checksum on preceding LFN entry ("other.txt") -> falls back to SETUP   INI
        var badChecksumCard = UpdateImageWithBootFiles(128, 1, 1, ("other.txt", "SETUP   INI"u8.ToArray(), 0x20, setupIni));
        badChecksumCard[root + 13] ^= 0xFF;
        var badChecksumDisk = new MemoryDisk(badChecksumCard.Length);
        badChecksumCard.CopyTo(badChecksumDisk.Data, 0);
        var badPlan = CardUpdate.Prepare(stream, badChecksumDisk);
        Assert.Single(badPlan.PreservedBootFiles);
        Assert.Equal("setup.ini", badPlan.PreservedBootFiles[0].Name);
        Assert.Equal(setupIni, badPlan.PreservedBootFiles[0].Data);

        // 2. Incomplete LFN sequence (seq 2 | 0x40 without seq 1) -> falls back to SETUP   INI
        var incompleteCard = UpdateImageWithBootFiles(128, 1, 1, ("other.txt", "SETUP   INI"u8.ToArray(), 0x20, setupIni));
        incompleteCard[root] = 0x42;
        var incompleteDisk = new MemoryDisk(incompleteCard.Length);
        incompleteCard.CopyTo(incompleteDisk.Data, 0);
        var incompletePlan = CardUpdate.Prepare(stream, incompleteDisk);
        Assert.Single(incompletePlan.PreservedBootFiles);
        Assert.Equal("setup.ini", incompletePlan.PreservedBootFiles[0].Name);
        Assert.Equal(setupIni, incompletePlan.PreservedBootFiles[0].Data);
    }

    const string R36S = "Game Console R36S V30";
    const string Max2 = "R36MAX2 (1024x768)";

    /// <summary>A second sector listing <paramref name="models"/>, as Gizlet OS images carry it.</summary>
    static byte[] ModelSector(params string[] models)
    {
        var sector = new byte[UpdateModels.Bytes];
        Encoding.ASCII.GetBytes(string.Join('\n', [UpdateModels.Marker, .. models]) + "\n").CopyTo(sector, 0);
        return sector;
    }

    [Fact]
    public void ReadsAndChecksTheUpdateModels()
    {
        Assert.Equal([R36S, Max2], UpdateModels.Parse(ModelSector(R36S, Max2)));
        Assert.Null(UpdateModels.Parse(new byte[512]));
        Assert.Null(UpdateModels.Parse("GIZLET-UPDATE-MODELS-2\nX\n"u8));
        var listed = ModelSector(R36S);
        // An image without the list predates it and is not checked; a card with the same list came from such an image.
        Assert.True(UpdateModels.Allows(new byte[512], ModelSector(Max2), null));
        Assert.True(UpdateModels.Allows(listed, listed, null));
        Assert.True(UpdateModels.Allows(listed, new byte[512], R36S));
        Assert.False(UpdateModels.Allows(listed, new byte[512], Max2));
        Assert.False(UpdateModels.Allows(listed, ModelSector(Max2), null));
        Assert.False(UpdateModels.Allows(listed, new byte[512], "game console r36s v30"));
        Assert.False(UpdateModels.Allows(listed, new byte[512], R36S + "\n" + Max2));
    }

    [Fact]
    public void PicksOnlyTheImageForTheCardsBoard()
    {
        var both = new Dictionary<string, IReadOnlyList<string>?> { ["gameconsole/r36s"] = [R36S], ["gameconsole/r36max2"] = [Max2] };
        Assert.Equal("gameconsole/r36max2", UpdateModels.Pick(both, Max2, null));
        Assert.Equal("gameconsole/r36max2", UpdateModels.Pick(both, Max2, "gameconsole/r36s"));
        Assert.Empty(UpdateModels.Choices(both, Max2));
        // Only the R36S image downloaded: an R36MAX2 card gets nothing, never the other board's image.
        var r36s = new Dictionary<string, IReadOnlyList<string>?> { ["gameconsole/r36s"] = [R36S] };
        Assert.Null(UpdateModels.Pick(r36s, Max2, null));
        Assert.Null(UpdateModels.Pick(r36s, Max2, "gameconsole/r36s"));
        Assert.Empty(UpdateModels.Choices(r36s, Max2));
        // A card that has not reported its model: only a board chosen for it.
        Assert.Null(UpdateModels.Pick(both, null, null));
        Assert.Equal(["gameconsole/r36max2", "gameconsole/r36s"], UpdateModels.Choices(both, null));
        Assert.Equal("gameconsole/r36s", UpdateModels.Pick(both, null, "gameconsole/r36s"));
        Assert.Null(UpdateModels.Pick(both, null, "gameconsole/other"));
        // One image for both boards.
        var one = new Dictionary<string, IReadOnlyList<string>?> { ["gameconsole/r36s"] = [R36S, Max2] };
        Assert.Equal("gameconsole/r36s", UpdateModels.Pick(one, Max2, null));
        // Images without a list cannot be matched: chosen, never guessed by name.
        var old = new Dictionary<string, IReadOnlyList<string>?> { ["gameconsole/r36s"] = null, ["gameconsole/r36max2"] = [Max2] };
        Assert.Null(UpdateModels.Pick(old, R36S, null));
        Assert.Equal(["gameconsole/r36s"], UpdateModels.Choices(old, R36S));
        Assert.Equal("gameconsole/r36s", UpdateModels.Pick(old, R36S, "gameconsole/r36s"));
        Assert.Null(UpdateModels.Pick(old, R36S, "gameconsole/r36max2"));
        Assert.Null(UpdateModels.Pick(new Dictionary<string, IReadOnlyList<string>?>(), R36S, null));
    }

    [Fact]
    public void AllowsKeepDataUpdateRegardlessOfUpdateModelsSector()
    {
        var image = UpdateImage();
        ModelSector(R36S).CopyTo(image, UpdateModels.Offset);
        var disk = new MemoryDisk(5 << 20);
        UpdateImage().CopyTo(disk.Data, 0);
        ModelSector(Max2).CopyTo(disk.Data, UpdateModels.Offset);
        using var stream = new MemoryStream(image);
        var plan = CardUpdate.Prepare(stream, disk);
        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);
        Assert.True(disk.Data.AsSpan(UpdateModels.Offset, UpdateModels.Bytes).SequenceEqual(ModelSector(R36S)));
    }

    [Fact]
    public void GrowsPartitionThreeToTheCard()
    {
        var mbr = CardLayout.GrowPartition(Image().AsSpan(0, 512), 64L << 30);
        Assert.Equal(2048u, BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(478 + 8)));
        Assert.Equal((uint)((64L << 30) / 512 - 2048), BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(478 + 12)));
        var huge = CardLayout.GrowPartition(Image().AsSpan(0, 512), 4L << 40);
        Assert.Equal(uint.MaxValue - 2048u, BinaryPrimitives.ReadUInt32LittleEndian(huge.AsSpan(478 + 12)));
        var bad = Image();
        bad[478 + 4] = 0x0C;
        Assert.Equal(GizletError.ImageBadLayout, Assert.Throws<GizletException>(() => CardLayout.GrowPartition(bad.AsSpan(0, 512), 64L << 30)).Error);
    }

    [Fact]
    public void WritesAndReadsBackTheWholeImage()
    {
        var image = Image();
        var disk = new MemoryDisk(8 << 20);
        using var stream = new MemoryStream(image);
        var plan = CardWriter.Prepare(stream, image.Length, Sha(image), disk.Length);
        Assert.Empty(plan.Blocks);
        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);
        Assert.True(disk.Data.AsSpan(512, image.Length - 512).SequenceEqual(image.AsSpan(512)));
        Assert.Equal((uint)((8 << 20) / 512 - 2048), BinaryPrimitives.ReadUInt32LittleEndian(disk.Data.AsSpan(478 + 12)));
    }

    [Fact]
    public void ReadBackFindsABadWrite()
    {
        var image = Image();
        var disk = new MemoryDisk(8 << 20) { CorruptAt = 1_500_000 };
        using var stream = new MemoryStream(image);
        var plan = CardWriter.Prepare(stream, image.Length, Sha(image), disk.Length);
        CardWriter.Write(plan, stream, disk);
        var ex = Assert.Throws<GizletException>(() => CardWriter.Verify(plan, stream, disk));
        Assert.Equal(GizletError.DiskVerifyFailed, ex.Error);
        Assert.Equal(1_500_000L, ex.Offset);
    }

    [Fact]
    public void ReadBackChecksGrownBlocksInAscendingOffsetOrder()
    {
        var image = Image();
        var disk = new MemoryDisk(16 << 20);
        using var stream = new MemoryStream(image);
        var basePlan = CardWriter.Prepare(stream, image.Length, Sha(image), disk.Length);
        var low = 10L << 20;
        var high = 14L << 20;
        var data = Enumerable.Repeat((byte)0xA5, 4096).ToArray();
        // Put the higher offset first in the plan to confirm Verify sorts ascending.
        var plan = basePlan with { Blocks = [new CardLayout.Block(high, data), new CardLayout.Block(low, data)] };
        CardWriter.Write(plan, stream, disk);
        // Corrupt both grown blocks; Verify must report the lower offset first.
        disk.Data[high] ^= 0xFF;
        disk.Data[low] ^= 0xFF;
        var ex = Assert.Throws<GizletException>(() => CardWriter.Verify(plan, stream, disk));
        Assert.Equal(GizletError.DiskVerifyFailed, ex.Error);
        Assert.Equal(low, ex.Offset);
    }

    [Fact]
    public void RefusesAChangedOrOversizedImage()
    {
        var image = Image();
        using var stream = new MemoryStream(image);
        Assert.Equal(GizletError.ImageBadChecksum, Assert.Throws<GizletException>(() => CardWriter.Prepare(stream, image.Length, new string('0', 64), 8 << 20)).Error);
        Assert.Equal(GizletError.ImageBadChecksum, Assert.Throws<GizletException>(() => CardWriter.Prepare(stream, image.Length + 1, Sha(image), 8 << 20)).Error);
        Assert.Equal(GizletError.ImageTooLarge, Assert.Throws<GizletException>(() => CardWriter.Prepare(stream, image.Length, Sha(image), 1 << 20)).Error);
    }

    [Fact]
    public void OverlaysChangesInsideAChunk()
    {
        var chunk = new byte[8192];
        var blocks = new[] { new CardLayout.Block(4096, Enumerable.Repeat((byte)7, 4096).ToArray()) };
        CardLayout.Overlay(chunk, 4096 + 1024, Enumerable.Repeat((byte)1, 512).ToArray(), blocks);
        Assert.All(chunk.AsSpan(0, 3072).ToArray(), b => Assert.Equal(7, b));
        Assert.All(chunk.AsSpan(3072).ToArray(), b => Assert.Equal(0, b));
    }

    static DiskInfo Card(Action<DiskVolume>? _ = null) => new()
    {
        Number = 3,
        DevicePath = @"\\?\usbstor#disk&ven_generic&prod_sd_card#123#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}",
        Size = 32_000_000_000,
        Bus = DiskBus.Usb,
        RemovableMedia = true,
        Vendor = "Generic",
        Product = "SD Card",
        Serial = "123",
        MediaChangeCount = 4,
        ArrivedAt = 134_000_000_000_000_000,
        Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{1}\", MountPoint = @"E:\", Label = "BOOT", FileSystem = "FAT32", Serial = 0xABCD }],
    };

    [Fact]
    public void OnlyRemovableReadersMayBeWritten()
    {
        Assert.Null(DiskRules.Refusal(Card()));
        Assert.Null(DiskRules.RefusalReason(Card()));
        // Built-in PCIe SD/TF card readers (Realtek, BayHub/O2Micro, Genesys) report BusTypeScsi with RemovableMedia=true.
        var pcieReader = Card() with { Bus = DiskBus.Scsi, DevicePath = @"\\?\scsi#disk&ven_realtek&prod_pcie_cardreader#1" };
        Assert.Null(DiskRules.Refusal(pcieReader));
        Assert.Null(DiskRules.RefusalReason(pcieReader));
        Assert.Equal(DiskVisibility.Eligible, DiskRules.Visibility(pcieReader));

        // Fixed disks on any bus (including Scsi, Usb, Nvme, Sata) are never writable.
        Assert.Equal(DiskRefusalReason.FixedDisk, DiskRules.RefusalReason(pcieReader with { RemovableMedia = false }));
        Assert.Equal(DiskRefusalReason.FixedDisk, DiskRules.RefusalReason(Card() with { RemovableMedia = false }));
        Assert.Equal(DiskRefusalReason.HoldsSystem, DiskRules.RefusalReason(Card() with { HoldsSystem = true }));
        Assert.Equal(DiskRefusalReason.UnsupportedBus, DiskRules.RefusalReason(Card() with { Bus = DiskBus.Other }));
        Assert.Equal(DiskRefusalReason.UnsupportedBus, DiskRules.RefusalReason(Card() with { Bus = DiskBus.Nvme }));
        Assert.Equal(DiskRefusalReason.UnsupportedBus, DiskRules.RefusalReason(Card() with { Bus = DiskBus.Sata }));
        Assert.Equal(DiskRefusalReason.UnsupportedBus, DiskRules.RefusalReason(Card() with { Bus = DiskBus.Raid }));
        Assert.Equal(DiskRefusalReason.UnsupportedBus, DiskRules.RefusalReason(Card() with { Bus = DiskBus.FileBackedVirtual }));
        // Empty reader slots report NoMedia even when MediaChangeCount is also unavailable.
        Assert.Equal(DiskRefusalReason.NoMedia, DiskRules.RefusalReason(Card() with { Size = 0, MediaChangeCount = null }));
        Assert.Equal(DiskRefusalReason.SmallerThanImage, DiskRules.RefusalReason(Card(), imageBytes: 64_000_000_000));
        // Without a media change count or arrival time a card swap or reconnect could not be noticed.
        Assert.Equal(DiskRefusalReason.NoMediaChangeCount, DiskRules.RefusalReason(Card() with { MediaChangeCount = null }));
        Assert.Equal(DiskRefusalReason.NoArrivalTime, DiskRules.RefusalReason(Card() with { ArrivedAt = null }));
        Assert.Equal(DiskRefusalReason.UnsupportedSectorSize, DiskRules.RefusalReason(Card() with { BytesPerSector = 2048 }));
        Assert.NotNull(DiskRules.Refusal(Card() with { HoldsSystem = true }));
        Assert.Contains("NVMe", DiskRules.Refusal(Card() with { Bus = DiskBus.Nvme }), StringComparison.Ordinal);
    }

    [Fact]
    public void PartitionsDisksIntoEligibleSkippedAndHiddenWithoutNoise()
    {
        var systemNvme = Card() with { Number = 0, Bus = DiskBus.Nvme, RemovableMedia = false, HoldsSystem = true, Size = 1_000_000_000_000 };
        var internalSata = Card() with { Number = 1, Bus = DiskBus.Sata, RemovableMedia = false, Size = 2_000_000_000_000, Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{d}\", MountPoint = @"D:\", Label = "Data", FileSystem = "NTFS" }] };
        var vmFixedScsi = Card() with { Number = 2, Bus = DiskBus.Scsi, RemovableMedia = false, Size = 128_000_000_000, Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{v}\", MountPoint = @"V:\", Label = "VM", FileSystem = "NTFS" }] };
        var emptySlot = Card() with { Number = 3, Bus = DiskBus.Scsi, RemovableMedia = true, Size = 0, MediaChangeCount = null, Volumes = [] };
        var pcieEligible = Card() with { Number = 4, Bus = DiskBus.Scsi, RemovableMedia = true, Size = 64_000_000_000, Vendor = "Realtek", Product = "PCIE CardReader" };
        var usbEligible = Card() with { Number = 5, Bus = DiskBus.Usb, RemovableMedia = true, Size = 32_000_000_000, Vendor = "SanDisk", Product = "Reader" };
        var usbBackupHdd = Card() with { Number = 6, Bus = DiskBus.Usb, RemovableMedia = false, Size = 4_000_000_000_000, Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{h}\", MountPoint = @"H:\", Label = "Backup", FileSystem = "NTFS" }] };
        var fixedGizletUsb = Card() with { Number = 7, Bus = DiskBus.Usb, RemovableMedia = false, Size = 32_000_000_000, Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{g}\", MountPoint = @"G:\", Label = DiskInfo.GizletBootLabel, FileSystem = "FAT" }] };
        var noChangeCount = Card() with { Number = 8, Bus = DiskBus.Usb, RemovableMedia = true, MediaChangeCount = null, Size = 32_000_000_000, Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{f}\", MountPoint = @"F:\", Label = "ROMS", FileSystem = "FAT32" }] };
        var raidRemovable = Card() with { Number = 9, Bus = DiskBus.Raid, RemovableMedia = true, Size = 64_000_000_000, Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{r}\", MountPoint = @"R:\", Label = "SD", FileSystem = "exFAT" }] };

        var scan = DiskRules.Partition([systemNvme, internalSata, vmFixedScsi, emptySlot, pcieEligible, usbEligible, usbBackupHdd, fixedGizletUsb, noChangeCount, raidRemovable]);

        // Eligible: sorted smallest first (32 GB USB, then 64 GB PCIe/SCSI).
        Assert.Equal([5, 4], scan.Eligible.Select(d => d.Number).ToArray());

        // Skipped: Gizlet OS card first, then stock card, then removable unsupported bus, then USB fixed HDD.
        Assert.Equal([7, 8, 9, 6], scan.Skipped.Select(s => s.Disk.Number).ToArray());
        Assert.Equal(DiskRefusalReason.FixedDisk, scan.Skipped[0].Reason);
        Assert.Equal(DiskRefusalReason.NoMediaChangeCount, scan.Skipped[1].Reason);
        Assert.Equal(DiskRefusalReason.UnsupportedBus, scan.Skipped[2].Reason);
        Assert.Equal(DiskRefusalReason.FixedDisk, scan.Skipped[3].Reason);

        // Read-only Boot Logs allowed for Gizlet card, stock card, and <=256 GB exFAT card; NOT for 4 TB NTFS backup drive or system disks.
        Assert.True(scan.Skipped[0].CanInspectBootLogs);
        Assert.True(scan.Skipped[1].CanInspectBootLogs);
        Assert.True(scan.Skipped[2].CanInspectBootLogs);
        Assert.False(scan.Skipped[3].CanInspectBootLogs);
        Assert.False(DiskRules.CanInspectBootLogsReadOnly(systemNvme));
        Assert.False(DiskRules.CanInspectBootLogsReadOnly(emptySlot));

        // Hidden counts: 1 system (NVMe), 2 internal fixed (SATA + VM SCSI), 1 empty slot.
        Assert.Equal(1, scan.HiddenSystemCount);
        Assert.Equal(2, scan.HiddenInternalCount);
        Assert.Equal(1, scan.HiddenEmptyCount);

        // Auto-expand: false when eligible cards exist; false when only a >256 GB USB fixed HDD is skipped; true when a plausible TF card is skipped with no eligible cards.
        Assert.False(DiskRules.ShouldAutoExpandSkipped(scan.Eligible.Count, scan.Skipped));
        Assert.False(DiskRules.ShouldAutoExpandSkipped(0, [scan.Skipped[3]]));
        Assert.True(DiskRules.ShouldAutoExpandSkipped(0, [scan.Skipped[0]]));
        Assert.True(DiskRules.ShouldAutoExpandSkipped(0, [scan.Skipped[2]]));

        // Diagnostic summary is deterministic and omits arbitrary user volume labels like "Backup" or "Data".
        var diag = DiskRules.FormatScanDiagnostic(scan);
        Assert.Contains("2 eligible", diag, StringComparison.Ordinal);
        Assert.Contains("4 skipped", diag, StringComparison.Ordinal);
        Assert.Contains("bus=Scsi", diag, StringComparison.Ordinal);
        Assert.Contains("reason=FixedDisk", diag, StringComparison.Ordinal);
        Assert.Contains("gizlet_boot=True", diag, StringComparison.Ordinal);
        Assert.DoesNotContain("Backup", diag, StringComparison.Ordinal);
        Assert.DoesNotContain("Data", diag, StringComparison.Ordinal);
        Assert.Equal(diag, DiskRules.FormatScanDiagnostic(scan));
    }

    [Fact]
    public void AReinsertedOrSwappedCardIsAnotherDisk()
    {
        var chosen = DiskIdentity.Of(Card());
        Assert.True(chosen.SameAs(DiskIdentity.Of(Card())));
        Assert.False(chosen.SameAs(DiskIdentity.Of(Card() with { MediaChangeCount = 5 })));
        // The whole reader unplugged and plugged in again, its counter reset to the same value.
        Assert.False(chosen.SameAs(DiskIdentity.Of(Card() with { ArrivedAt = 134_000_000_000_000_001 })));
        Assert.False(chosen.SameAs(DiskIdentity.Of(Card() with { Number = 4 })));
        Assert.False(chosen.SameAs(DiskIdentity.Of(Card() with { Size = 64_000_000_000 })));
        Assert.False(chosen.SameAs(DiskIdentity.Of(Card() with { Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{2}\", Serial = 1 }] })));
    }

    [Fact]
    public void RequestsRoundTripAndAreChecked()
    {
        var request = new FlashRequest
        {
            Disk = DiskIdentity.Of(Card()),
            ImagePath = @"C:\Users\me\AppData\Local\Gizlet\device\images\v0.4.4\card.img",
            ImageSize = 486_539_264,
            ImageSha256 = new string('a', 64),
            Pipe = "gizlet-flash-0123456789abcdef",
            Language = "zh-CN",
        };
        var decoded = FlashRequest.Decode(request.Encode());
        Assert.True(FlashRequest.Decode((request with { Schema = 2, KeepData = true }).Encode()).KeepData);
        Assert.Throws<FormatException>(() => FlashRequest.Decode((request with { KeepData = true }).Encode()));
        Assert.Throws<FormatException>(() => FlashRequest.Decode((request with { Schema = 2 }).Encode()));
        Assert.True(decoded.Disk.SameAs(request.Disk));
        Assert.Equal(request with { Disk = decoded.Disk }, decoded);
        Assert.Throws<FormatException>(() => FlashRequest.Decode((request with { Pipe = "other" }).Encode()));
        Assert.Throws<FormatException>(() => FlashRequest.Decode((request with { ImageSha256 = "x" }).Encode()));
        var line = new FlashEvent { Stage = FlashStage.Failed, Error = GizletError.DiskVerifyFailed, Detail = "x", Offset = 17_397_972_992L }.ToLine();
        Assert.DoesNotContain('\n', line);
        var parsedEvent = FlashEvent.FromLine(line);
        Assert.Equal(GizletError.DiskVerifyFailed, parsedEvent?.Error);
        Assert.Equal(17_397_972_992L, parsedEvent?.Offset);
        var relayed = Gizlet.Core.Card.CardRelay.Error(7, Gizlet.Core.Card.CardToolException.Write, "block at 17397972992 differs", GizletError.DiskVerifyFailed, 17_397_972_992L);
        var node = System.Text.Json.Nodes.JsonNode.Parse(relayed)?["error"];
        var cardEx = Gizlet.Core.Card.CardToolException.From(node);
        Assert.Equal(Gizlet.Core.Card.CardToolException.Write, cardEx.Code);
        Assert.Equal(GizletError.DiskVerifyFailed, cardEx.Gizlet);
        Assert.Equal(17_397_972_992L, cardEx.Offset);
        var verifyNode = System.Text.Json.Nodes.JsonNode.Parse(Gizlet.Core.Card.CardRelay.Error(8, Gizlet.Core.Card.CardToolException.Verify, "mismatch", offset: 17_397_972_992L))?["error"];
        var verifyEx = Gizlet.Core.Card.CardToolException.From(verifyNode);
        Assert.Equal(Gizlet.Core.Card.CardToolException.Verify, verifyEx.Code);
        Assert.Equal(17_397_972_992L, verifyEx.Offset);

        // Optional board_selection round-trips and rejects invalid filenames.
        var withBoard = FlashRequest.Decode((request with { BoardSelection = "g80c.dtb" }).Encode());
        Assert.Equal("g80c.dtb", withBoard.BoardSelection);
        Assert.Throws<FormatException>(() => FlashRequest.Decode((request with { BoardSelection = "../evil.dtb" }).Encode()));

        // Built-in PCIe/SCSI card reader BusType round-trips through FlashRequest and CardHelperRequest.
        var scsiDisk = DiskIdentity.Of(Card() with { Bus = DiskBus.Scsi });
        var scsiFlash = FlashRequest.Decode((request with { Disk = scsiDisk }).Encode());
        Assert.Equal(DiskBus.Scsi, scsiFlash.Disk.Bus);
        Assert.True(scsiFlash.Disk.SameAs(scsiDisk));
        var scsiCardReq = Gizlet.Core.Card.CardHelperRequest.Decode(
            new Gizlet.Core.Card.CardHelperRequest { Disk = scsiDisk, Pipe = "gizlet-card-0123456789abcdef" }.Encode());
        Assert.Equal(DiskBus.Scsi, scsiCardReq.Disk.Bus);
    }

    static byte[] UpdateImageWithDtbs(string? selection = "auto\n", string? boardsJson = null, string? legacyForceFlag = null, uint diskSignature = CardUpdate.Rk3326DiskSignature)
    {
        var image = UpdateImage(diskSignature);
        const int bootOffset = 64 * 512;
        image[bootOffset + 13] = 1; // 1 sector (512B) per cluster
        const int fat1 = bootOffset + 512;
        const int root = bootOffset + 1536;
        const int dataStart = bootOffset + 2048;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1), 0xFFF8);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + 2), 0xFFFF);

        void WriteLfn(string name, ReadOnlySpan<byte> short83, byte attr, int cluster, int size, ref int offset)
        {
            var chunks = (name.Length + 12) / 13;
            byte sum = 0;
            foreach (var b in short83) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
            ReadOnlySpan<int> nameOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
            for (var seq = chunks; seq >= 1; seq--)
            {
                image[offset] = (byte)(seq | (seq == chunks ? 0x40 : 0));
                image[offset + 11] = 0x0F;
                image[offset + 13] = sum;
                var startChar = (seq - 1) * 13;
                for (var idx = 0; idx < 13; idx++)
                {
                    var pos = startChar + idx;
                    ushort code = pos < name.Length ? name[pos] : pos == name.Length ? (ushort)0 : (ushort)0xFFFF;
                    BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset + nameOffsets[idx]), code);
                }
                offset += 32;
            }
            short83.CopyTo(image.AsSpan(offset, 11));
            image[offset + 11] = attr;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset + 26), (ushort)cluster);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset + 28), (uint)size);
            offset += 32;
        }

        var rootPos = root;
        if (selection is not null || boardsJson is not null)
        {
            "DTBS       "u8.CopyTo(image.AsSpan(rootPos, 11));
            image[rootPos + 11] = 0x10;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(rootPos + 26), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + 2 * 2), 0xFFFF);
            rootPos += 32;

            var dtbsPos = dataStart;
            var nextCluster = 3;
            if (selection is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(selection);
                WriteLfn("selection.txt", "SELECT~1TXT"u8, 0x20, nextCluster, bytes.Length, ref dtbsPos);
                BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + nextCluster * 2), 0xFFFF);
                bytes.CopyTo(image, dataStart + (nextCluster - 2) * 512);
                nextCluster++;
            }
            if (boardsJson is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(boardsJson);
                WriteLfn("boards.json", "BOARDS~1JSO"u8, 0x20, nextCluster, bytes.Length, ref dtbsPos);
                BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat1 + nextCluster * 2), 0xFFFF);
                bytes.CopyTo(image, dataStart + (nextCluster - 2) * 512);
                nextCluster++;
            }
        }
        if (legacyForceFlag is not null)
        {
            WriteLfn(legacyForceFlag, "FORCE-~1   "u8, 0x20, 0, 0, ref rootPos);
        }
        return image;
    }

    [Fact]
    public void ParsesBoardSelectionMatchingUBootRules()
    {
        Assert.True(Gizlet.Core.Card.BoardSelection.TryParse("auto\n", out var s1));
        Assert.Equal("auto", s1);
        Assert.True(Gizlet.Core.Card.BoardSelection.TryParse("\uFEFF# comment\r\n  AUTO \r\n", out var s2));
        Assert.Equal("auto", s2);
        Assert.True(Gizlet.Core.Card.BoardSelection.TryParse("G80C.DTB\r\n", out var s3));
        Assert.Equal("g80c.dtb", s3);
        Assert.False(Gizlet.Core.Card.BoardSelection.TryParse("../evil.dtb", out _));
        Assert.False(Gizlet.Core.Card.BoardSelection.TryParse("sub/g80c.dtb", out _));
        Assert.False(Gizlet.Core.Card.BoardSelection.TryParse("g80c.txt", out _));
        Assert.False(Gizlet.Core.Card.BoardSelection.TryParse(".hidden.dtb", out _));
        Assert.False(Gizlet.Core.Card.BoardSelection.TryParse("a..b.dtb", out _));
    }

    [Fact]
    public void ReadsDtbsCatalogAndPatchesSelectionOnEraseAndUpdate()
    {
        var catalogJson = """{"schema_version":1,"default_dtb":"r36s-v30.dtb","boards":[{"id":"r36-g80ca","dtb":"g80c.dtb","name":"R36S Clone (G80C)","hint":{"en":"G80CA"},"root":"PARTUUID=36335030-02"}]}""";
        var image = UpdateImageWithDtbs("auto\n", catalogJson);
        using (var probe = new MemoryStream(image))
        {
            var catalog = Fat16Boot.ReadBoardCatalog(probe);
            Assert.NotNull(catalog);
            Assert.Single(catalog.Boards);
            Assert.Equal("g80c.dtb", catalog.Boards[0].Dtb);
        }

        // Erase & write with manual selection patches selection.txt and verifies cleanly.
        var eraseDisk = new MemoryDisk(5 << 20);
        using (var imgStream = new MemoryStream(image))
        {
            var plan = CardWriter.Prepare(imgStream, image.Length, Sha(image), eraseDisk.Length, boardSelection: "g80c.dtb");
            Assert.NotNull(plan.SelectionPatch);
            CardWriter.Write(plan, imgStream, eraseDisk);
            CardWriter.Verify(plan, imgStream, eraseDisk);
        }
        var writtenSel = Fat16Boot.ReadFile(eraseDisk, 64 * 512, 128 * 512, "dtbs/selection.txt");
        Assert.Equal("g80c.dtb\n", Encoding.UTF8.GetString(writtenSel!));

        // Keep-data update preserves existing dtbs/selection.txt from card.
        var newImage = UpdateImageWithDtbs("auto\n", catalogJson);
        using (var newStream = new MemoryStream(newImage))
        {
            var plan = CardUpdate.Prepare(newStream, eraseDisk);
            CardWriter.Write(plan, newStream, eraseDisk);
            CardWriter.Verify(plan, newStream, eraseDisk);
        }
        var preservedSel = Fat16Boot.ReadFile(eraseDisk, 64 * 512, 128 * 512, "dtbs/selection.txt");
        Assert.Equal("g80c.dtb\n", Encoding.UTF8.GetString(preservedSel!));

        // Keep-data update migrates legacy force-r36s-v20 from an older card.
        var legacyCard = new MemoryDisk(5 << 20);
        UpdateImageWithDtbs(selection: null, boardsJson: null, legacyForceFlag: "force-r36s-v20").CopyTo(legacyCard.Data, 0);
        using (var newStream = new MemoryStream(newImage))
        {
            var plan = CardUpdate.Prepare(newStream, legacyCard);
            CardWriter.Write(plan, newStream, legacyCard);
            CardWriter.Verify(plan, newStream, legacyCard);
        }
        var migratedSel = Fat16Boot.ReadFile(legacyCard, 64 * 512, 128 * 512, "dtbs/selection.txt");
        Assert.Equal("r36s-v20.dtb\n", Encoding.UTF8.GetString(migratedSel!));

        // Older image without dtbs/selection.txt skips patching cleanly.
        var oldImage = UpdateImageWithDtbs(selection: null, boardsJson: null);
        using (var oldStream = new MemoryStream(oldImage))
        {
            var plan = CardUpdate.Prepare(oldStream, eraseDisk);
            Assert.Null(plan.SelectionPatch);
            CardWriter.Write(plan, oldStream, eraseDisk);
            CardWriter.Verify(plan, oldStream, eraseDisk);
        }
    }

    [Fact]
    public void SupportsMultiSoCAndCrossSoCKeepDataUpdates()
    {
        foreach (var signature in new[]
        {
            CardUpdate.Rk3326DiskSignature,
            CardUpdate.Rk3566DiskSignature,
            CardUpdate.H700DiskSignature,
            CardUpdate.H700Lpddr3DiskSignature,
            CardUpdate.A133DiskSignature,
            0x12345678u,
        })
        {
            var image = UpdateImage(signature);
            Assert.Equal(DataOffset, CardUpdate.DataOffset(image, image.Length));

            var disk = new MemoryDisk(5 << 20);
            image.CopyTo(disk.Data, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(disk.Data.AsSpan(490), 6144);
            disk.Data.AsSpan(DataOffset + 2048).Fill(0xcd);
            var saved = disk.Data.AsSpan(DataOffset).ToArray();
            image[32768 + 4096] = 0x57;

            using var stream = new MemoryStream(image);
            var plan = CardUpdate.Prepare(stream, disk);
            CardWriter.Write(plan, stream, disk);
            CardWriter.Verify(plan, stream, disk);
            Assert.Equal(0x57, disk.Data[32768 + 4096]);
            Assert.True(disk.Data.AsSpan(DataOffset).SequenceEqual(saved));
        }

        // Zero MBR disk signature is still rejected.
        var zeroSig = UpdateImage(0);
        Assert.Equal(GizletError.CardUpdateIncompatible, Assert.Throws<GizletException>(() => CardUpdate.DataOffset(zeroSig, zeroSig.Length)).Error);

        // Cross-SoC keep-data update (A133 card -> RK3326 image) preserves GIZLETDATA and keeps target image's default selection.txt.
        var a133Card = new MemoryDisk(5 << 20);
        UpdateImageWithDtbs("sun50i-a133-trimui-brick.dtb\n", diskSignature: CardUpdate.A133DiskSignature).CopyTo(a133Card.Data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(a133Card.Data.AsSpan(490), 6144);
        a133Card.Data.AsSpan(DataOffset + 2048).Fill(0xef);
        var savedA133Data = a133Card.Data.AsSpan(DataOffset).ToArray();
        var rk3326Image = UpdateImageWithDtbs("auto\n", diskSignature: CardUpdate.Rk3326DiskSignature);
        using (var rkStream = new MemoryStream(rk3326Image))
        {
            var plan = CardUpdate.Prepare(rkStream, a133Card);
            Assert.Null(plan.SelectionPatch);
            CardWriter.Write(plan, rkStream, a133Card);
            CardWriter.Verify(plan, rkStream, a133Card);
        }
        Assert.Equal(CardUpdate.Rk3326DiskSignature, BinaryPrimitives.ReadUInt32LittleEndian(a133Card.Data.AsSpan(440)));
        Assert.Equal(6144u, BinaryPrimitives.ReadUInt32LittleEndian(a133Card.Data.AsSpan(490)));
        Assert.True(a133Card.Data.AsSpan(DataOffset).SequenceEqual(savedA133Data));
        Assert.Equal("auto\n", Encoding.UTF8.GetString(Fat16Boot.ReadFile(a133Card, 64 * 512, 128 * 512, "dtbs/selection.txt")!));

        // Cross-SoC keep-data update with explicit boardSelection (RK3326 card -> H700 image + RG40XX H DTB).
        var h700Catalog = """{"schema_version":1,"default_dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","supports_auto":false,"boards":[{"id":"rg40xx-h","dtb":"sun50i-h700-anbernic-rg40xx-h.dtb","name":"Anbernic RG40XX H"}]}""";
        var h700Image = UpdateImageWithDtbs("sun50i-h700-anbernic-rg35xx-plus.dtb\n", h700Catalog, diskSignature: CardUpdate.H700DiskSignature);
        using (var h700Stream = new MemoryStream(h700Image))
        {
            var plan = CardUpdate.Prepare(h700Stream, a133Card, boardSelection: "sun50i-h700-anbernic-rg40xx-h.dtb");
            Assert.NotNull(plan.SelectionPatch);
            CardWriter.Write(plan, h700Stream, a133Card);
            CardWriter.Verify(plan, h700Stream, a133Card);
        }
        Assert.Equal(CardUpdate.H700DiskSignature, BinaryPrimitives.ReadUInt32LittleEndian(a133Card.Data.AsSpan(440)));
        Assert.True(a133Card.Data.AsSpan(DataOffset).SequenceEqual(savedA133Data));
        Assert.Equal("sun50i-h700-anbernic-rg40xx-h.dtb\n", Encoding.UTF8.GetString(Fat16Boot.ReadFile(a133Card, 64 * 512, 128 * 512, "dtbs/selection.txt")!));

        // Switching between H700 LPDDR4 (0x48373030) and H700 LPDDR3 (0x48373033) without an explicit
        // boardSelection updates the MBR disk signature while preserving dtbs/selection.txt and data.
        Assert.Equal(OsImages.Rk3566, CardUpdate.BoardForDiskSignature(CardUpdate.Rk3566DiskSignature));
        Assert.Equal(OsImages.H700, CardUpdate.BoardForDiskSignature(CardUpdate.H700DiskSignature));
        Assert.Equal(OsImages.H700Lpddr3, CardUpdate.BoardForDiskSignature(CardUpdate.H700Lpddr3DiskSignature));
        Assert.True(CardUpdate.SharesStartBoards(CardUpdate.H700DiskSignature, CardUpdate.H700Lpddr3DiskSignature));
        Assert.False(CardUpdate.SharesStartBoards(CardUpdate.H700DiskSignature, CardUpdate.A133DiskSignature));

        var h700Lpddr4Card = new MemoryDisk(5 << 20);
        UpdateImageWithDtbs("sun50i-h700-anbernic-rg35xx-pro.dtb\n", diskSignature: CardUpdate.H700DiskSignature).CopyTo(h700Lpddr4Card.Data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h700Lpddr4Card.Data.AsSpan(490), 6144);
        h700Lpddr4Card.Data.AsSpan(DataOffset + 2048).Fill(0x55);
        var savedH700Data = h700Lpddr4Card.Data.AsSpan(DataOffset).ToArray();
        var h700Lpddr3Image = UpdateImageWithDtbs("sun50i-h700-anbernic-rg35xx-plus.dtb\n", diskSignature: CardUpdate.H700Lpddr3DiskSignature);
        using (var lpddr3Stream = new MemoryStream(h700Lpddr3Image))
        {
            var plan = CardUpdate.Prepare(lpddr3Stream, h700Lpddr4Card);
            Assert.NotNull(plan.SelectionPatch);
            CardWriter.Write(plan, lpddr3Stream, h700Lpddr4Card);
            CardWriter.Verify(plan, lpddr3Stream, h700Lpddr4Card);
        }
        Assert.Equal(CardUpdate.H700Lpddr3DiskSignature, BinaryPrimitives.ReadUInt32LittleEndian(h700Lpddr4Card.Data.AsSpan(440)));
        Assert.True(h700Lpddr4Card.Data.AsSpan(DataOffset).SequenceEqual(savedH700Data));
        Assert.Equal("sun50i-h700-anbernic-rg35xx-pro.dtb\n", Encoding.UTF8.GetString(Fat16Boot.ReadFile(h700Lpddr4Card, 64 * 512, 128 * 512, "dtbs/selection.txt")!));

        // Fat16Boot reads catalogs on non-RK3326 and future Gizlet OS signatures too.
        var catalogJson = """{"schema_version":1,"default_dtb":"sun50i-a133-trimui-brick.dtb","supports_auto":false,"boards":[{"id":"trimui-brick","dtb":"sun50i-a133-trimui-brick.dtb","name":"Trimui Brick","root":"PARTUUID=41313333-02"}]}""";
        var a133WithDtbs = UpdateImageWithDtbs("sun50i-a133-trimui-brick.dtb\n", catalogJson, diskSignature: CardUpdate.A133DiskSignature);
        using var a133Probe = new MemoryStream(a133WithDtbs);
        var catalog = Fat16Boot.ReadBoardCatalog(a133Probe);
        Assert.NotNull(catalog);
        Assert.False(catalog.SupportsAuto);
        Assert.Single(catalog.Boards);
    }

    [Fact]
    public void VolumeLockPolicyRecoversWhenPoliteRetrySucceeds()
    {
        var lockCalls = 0;
        var dismountCalls = 0;
        var offlineCalls = 0;
        var sleeps = 0;
        var outcome = VolumeLockPolicy.Acquire(
            lockVolume: () => ++lockCalls < 3 ? VolumeLockPolicy.ErrorAccessDenied : 0,
            dismountVolume: () => { dismountCalls++; return 0; },
            offlineVolume: () => { offlineCalls++; return 0; },
            sleep: _ => sleeps++,
            politeAttempts: 4,
            retryAfterDismountAttempts: 2);
        Assert.True(outcome.Acquired);
        Assert.True(outcome.Locked);
        Assert.True(outcome.Dismounted);
        Assert.False(outcome.Offlined);
        Assert.Equal(3, lockCalls);
        Assert.Equal(1, dismountCalls);
        Assert.Equal(0, offlineCalls);
        Assert.Equal(2, sleeps);
    }

    [Fact]
    public void VolumeLockPolicyEscalatesToForcedDismountThenRelocks()
    {
        var lockCalls = 0;
        var dismountCalls = 0;
        var dismounted = false;
        var outcome = VolumeLockPolicy.Acquire(
            lockVolume: () =>
            {
                lockCalls++;
                return dismounted ? 0 : VolumeLockPolicy.ErrorAccessDenied;
            },
            dismountVolume: () =>
            {
                dismountCalls++;
                dismounted = true;
                return 0;
            },
            offlineVolume: () => 0,
            sleep: _ => { },
            politeAttempts: 3,
            retryAfterDismountAttempts: 2);
        Assert.True(outcome.Acquired);
        Assert.True(outcome.Locked);
        Assert.True(outcome.Dismounted);
        Assert.False(outcome.Offlined);
        Assert.Equal(4, lockCalls);
        Assert.Equal(2, dismountCalls);
    }

    [Fact]
    public void VolumeLockPolicyKeepsDismountedAndOfflinedWhenRelockStaysBusy()
    {
        var offlineCalls = 0;
        var outcome = VolumeLockPolicy.Acquire(
            lockVolume: () => VolumeLockPolicy.ErrorSharingViolation,
            dismountVolume: () => 0,
            offlineVolume: () => { offlineCalls++; return 0; },
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 2);
        Assert.True(outcome.Acquired);
        Assert.False(outcome.Locked);
        Assert.True(outcome.Dismounted);
        Assert.True(outcome.Offlined);
        Assert.Equal(1, offlineCalls);

        // If both relock and offline fail after forced dismount, refuse raw writes so Windows cannot remount mid-write.
        var refused = VolumeLockPolicy.Acquire(
            lockVolume: () => VolumeLockPolicy.ErrorSharingViolation,
            dismountVolume: () => 0,
            offlineVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 2);
        Assert.False(refused.Acquired);
        Assert.False(refused.Locked);
        Assert.True(refused.Dismounted);
        Assert.False(refused.Offlined);
        Assert.Equal(VolumeLockPolicy.ErrorSharingViolation, refused.LastError);
        Assert.Equal("lock", refused.Stage);
    }

    [Fact]
    public void VolumeLockPolicyAcceptsUnmountedRawOrLinuxVolumes()
    {
        foreach (var err in new[]
        {
            VolumeLockPolicy.ErrorInvalidFunction,
            VolumeLockPolicy.ErrorNotReady,
            VolumeLockPolicy.ErrorNotSupported,
            VolumeLockPolicy.ErrorUnrecognizedVolume,
        })
        {
            var outcome = VolumeLockPolicy.Acquire(
                lockVolume: () => err,
                dismountVolume: () => VolumeLockPolicy.ErrorUnrecognizedVolume,
                offlineVolume: () => VolumeLockPolicy.ErrorAccessDenied,
                sleep: _ => { },
                politeAttempts: 3);
            Assert.True(outcome.Acquired);
            Assert.False(outcome.Locked);
            Assert.False(outcome.Dismounted);
        }
    }

    [Fact]
    public void VolumeLockPolicyFallsBackToOfflineWhenDismountFailsAndRefusesIfAllFail()
    {
        var offlined = VolumeLockPolicy.Acquire(
            lockVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            dismountVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            offlineVolume: () => 0,
            sleep: _ => { },
            politeAttempts: 2);
        Assert.True(offlined.Acquired);
        Assert.False(offlined.Locked);
        Assert.False(offlined.Dismounted);
        Assert.True(offlined.Offlined);

        var refused = VolumeLockPolicy.Acquire(
            lockVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            dismountVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            offlineVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            sleep: _ => { },
            politeAttempts: 2);
        Assert.False(refused.Acquired);
        Assert.Equal(VolumeLockPolicy.ErrorAccessDenied, refused.LastError);
        Assert.Equal("dismount", refused.Stage);

        // Non-busy hardware failure stops immediately without forcing dismount.
        var dismountCalled = false;
        var hardwareErr = VolumeLockPolicy.Acquire(
            lockVolume: () => 1117,
            dismountVolume: () => { dismountCalled = true; return 0; },
            offlineVolume: () => 0,
            sleep: _ => { },
            politeAttempts: 4);
        Assert.False(hardwareErr.Acquired);
        Assert.False(dismountCalled);
        Assert.Equal(1117, hardwareErr.LastError);
    }

    [Fact]
    public void CardWatchdogToleratesBriefTransientErrorsButTripsImmediatelyOnMediaChangeOrLoss()
    {
        var watchdog = new Gizlet.Core.Card.CardWatchdog(expectedMediaChangeCount: 5, expectedArrivedAt: 1000L, maxTransientFailures: 3);
        Assert.True(watchdog.Observe(5, 0, 1000L));
        // Two transient bus timeouts while arrival time is unchanged do not abort the write, and a healthy reading resets the streak.
        Assert.True(watchdog.Observe(null, 121, 1000L));
        Assert.True(watchdog.Observe(null, 170, 1000L));
        Assert.True(watchdog.Observe(5, 0, 1000L));
        // Three consecutive transient failures trip.
        Assert.True(watchdog.Observe(null, 121, 1000L));
        Assert.True(watchdog.Observe(null, 121, 1000L));
        Assert.False(watchdog.Observe(null, 121, 1000L));

        // Definite media loss, media change count change, or arrival time change trips immediately.
        Assert.False(new Gizlet.Core.Card.CardWatchdog(5, 1000L).Observe(6, 0, 1000L));
        Assert.False(new Gizlet.Core.Card.CardWatchdog(5, 1000L).Observe(5, 0, 1001L));
        Assert.False(new Gizlet.Core.Card.CardWatchdog(5, 1000L).Observe(5, 0, null));
        Assert.False(new Gizlet.Core.Card.CardWatchdog(5, 1000L).Observe(null, Gizlet.Core.Card.CardWatchdog.ErrorNoMediaInDrive, 1000L));
        Assert.False(new Gizlet.Core.Card.CardWatchdog(5, 1000L).Observe(null, Gizlet.Core.Card.CardWatchdog.ErrorMediaChanged, 1000L));
        Assert.False(new Gizlet.Core.Card.CardWatchdog(5, 1000L).Observe(null, Gizlet.Core.Card.CardWatchdog.ErrorNotReady, 1000L));
    }

    [Fact]
    public void VolumeLockPolicyReopensDeadHandleAfterForcedDismountAndRelocks()
    {
        // Models Windows fastfat.sys: an unlocked FSCTL_DISMOUNT_VOLUME leaves handle #1 bound to
        // VcbNotMounted, so subsequent lock/offline calls on handle #1 fail with ERROR_NOT_READY (21)
        // until a fresh handle (#2) is opened.
        var handleGeneration = 1;
        var currentHandleDead = false;
        var dismountedOnce = false;
        var reopenCalls = 0;

        var outcome = VolumeLockPolicy.Acquire(
            lockVolume: () =>
            {
                if (currentHandleDead) return VolumeLockPolicy.ErrorNotReady;
                return handleGeneration == 1 ? VolumeLockPolicy.ErrorAccessDenied : 0;
            },
            dismountVolume: () =>
            {
                if (currentHandleDead) return VolumeLockPolicy.ErrorNotReady;
                if (handleGeneration == 1)
                {
                    dismountedOnce = true;
                    currentHandleDead = true;
                }
                return 0;
            },
            offlineVolume: () => currentHandleDead ? VolumeLockPolicy.ErrorNotReady : VolumeLockPolicy.ErrorInvalidFunction,
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 3,
            reopenHandle: () =>
            {
                reopenCalls++;
                handleGeneration++;
                currentHandleDead = false;
                return 0;
            });

        Assert.True(dismountedOnce);
        Assert.Equal(1, reopenCalls);
        Assert.True(outcome.Acquired);
        Assert.True(outcome.Locked);
        Assert.True(outcome.Dismounted);
        Assert.False(outcome.Offlined);
        Assert.Equal("locked+dismounted(lock)", outcome.FormatSummary());
    }

    [Fact]
    public void VolumeLockPolicyNeverReturnsUnlockedOnlineAfterBusyDismount()
    {
        // Regression test for #226: after Phase 1 saw busy errors and Phase 2 forced dismount,
        // an ErrorNotReady / ErrorUnrecognizedVolume from retry lock must NOT be treated as an
        // acquired unlocked/online volume; it must either offline or refuse raw writes.
        var refused = VolumeLockPolicy.Acquire(
            lockVolume: () => VolumeLockPolicy.ErrorAccessDenied,
            dismountVolume: () => 0,
            offlineVolume: () => VolumeLockPolicy.ErrorInvalidFunction,
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 2,
            reopenHandle: () => 0);
        Assert.False(refused.Acquired);
        Assert.False(refused.Locked);
        Assert.False(refused.Offlined);

        var dismounted = false;
        var refusedNotReady = VolumeLockPolicy.Acquire(
            lockVolume: () => dismounted ? VolumeLockPolicy.ErrorNotReady : VolumeLockPolicy.ErrorAccessDenied,
            dismountVolume: () =>
            {
                dismounted = true;
                return 0;
            },
            offlineVolume: () => VolumeLockPolicy.ErrorNotSupported,
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 2,
            reopenHandle: () => 0);
        Assert.False(refusedNotReady.Acquired);
        Assert.False(refusedNotReady.Locked);
        Assert.False(refusedNotReady.Offlined);
        Assert.Equal(VolumeLockPolicy.ErrorNotReady, refusedNotReady.LastError);

        // If Phase 2 retry lock hits ErrorNotReady but offline succeeds on the fresh handle, allow raw write.
        dismounted = false;
        var offlined = VolumeLockPolicy.Acquire(
            lockVolume: () => dismounted ? VolumeLockPolicy.ErrorNotReady : VolumeLockPolicy.ErrorAccessDenied,
            dismountVolume: () =>
            {
                dismounted = true;
                return 0;
            },
            offlineVolume: () => 0,
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 2,
            reopenHandle: () => 0);
        Assert.True(offlined.Acquired);
        Assert.False(offlined.Locked);
        Assert.True(offlined.Dismounted);
        Assert.True(offlined.Offlined);

        // If Phase 1 attempt 0 sees busy and attempt 1 suddenly returns ErrorNotReady, escalate instead of accepting unlocked.
        var politeCall = 0;
        var escalated = VolumeLockPolicy.Acquire(
            lockVolume: () => ++politeCall == 1 ? VolumeLockPolicy.ErrorAccessDenied : VolumeLockPolicy.ErrorNotReady,
            dismountVolume: () => VolumeLockPolicy.ErrorNotReady,
            offlineVolume: () => VolumeLockPolicy.ErrorNotSupported,
            sleep: _ => { },
            politeAttempts: 3,
            retryAfterDismountAttempts: 2,
            reopenHandle: () => 0);
        Assert.False(escalated.Acquired);

        // If Phase 1 attempt 0 returns ErrorNotReady, dismount succeeds, reopen succeeds (potentially
        // remounting the volume), and both relock and offline fail, refuse raw writes instead of failing open.
        var reopened = false;
        var initialDismountRefused = VolumeLockPolicy.Acquire(
            lockVolume: () => reopened ? VolumeLockPolicy.ErrorAccessDenied : VolumeLockPolicy.ErrorNotReady,
            dismountVolume: () => 0,
            offlineVolume: () => VolumeLockPolicy.ErrorInvalidFunction,
            sleep: _ => { },
            politeAttempts: 3,
            reopenHandle: () =>
            {
                reopened = true;
                return 0;
            });
        Assert.False(initialDismountRefused.Acquired);
        Assert.False(initialDismountRefused.Locked);
        Assert.True(initialDismountRefused.Dismounted);
        Assert.False(initialDismountRefused.Offlined);
        Assert.Equal(VolumeLockPolicy.ErrorAccessDenied, initialDismountRefused.LastError);
        Assert.Equal("relock", initialDismountRefused.Stage);
    }

    [Fact]
    public void VolumeLockPolicyRetriesDismountAndReopenWhenRelockRacesBusy()
    {
        var handleGen = 1;
        var dismounts = 0;
        var reopens = 0;
        var outcome = VolumeLockPolicy.Acquire(
            lockVolume: () => handleGen >= 3 ? 0 : VolumeLockPolicy.ErrorSharingViolation,
            dismountVolume: () =>
            {
                dismounts++;
                return 0;
            },
            offlineVolume: () => VolumeLockPolicy.ErrorNotSupported,
            sleep: _ => { },
            politeAttempts: 2,
            retryAfterDismountAttempts: 3,
            reopenHandle: () =>
            {
                reopens++;
                handleGen++;
                return 0;
            });
        Assert.True(outcome.Acquired);
        Assert.True(outcome.Locked);
        Assert.True(outcome.Dismounted);
        Assert.Equal(2, reopens);
        Assert.Equal(3, dismounts); // initial forced dismount + retry dismount + final dismount-under-lock

        var logLine = new FlashEvent { Stage = FlashStage.Log, Detail = "locks=[GIZLETBOOT=locked+dismounted(lock)]" }.ToLine();
        var parsed = FlashEvent.FromLine(logLine);
        Assert.Equal(FlashStage.Log, parsed?.Stage);
        Assert.Equal("locks=[GIZLETBOOT=locked+dismounted(lock)]", parsed?.Detail);
    }

    [Fact]
    public async Task LocalImagePathRejectsUncWslNetworkDrivesAndSymlinks()
    {
        foreach (var nonLocal in new[]
        {
            "",
            "   ",
            "relative/card.img",
            @"\\wsl$\Ubuntu\home\dev\gizlet-os-rk3566.img",
            @"\\wsl.localhost\Ubuntu\home\dev\gizlet-os-rk3566.img",
            @"\\server\share\card.img",
            "//server/share/card.img",
        })
        {
            Assert.Equal(GizletError.ImageNotLocal, Assert.Throws<GizletException>(() => LocalImagePath.Validate(nonLocal)).Error);
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "gizlet-localimg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var regular = Path.Combine(tempDir, "card.img");
            File.WriteAllBytes(regular, [1, 2, 3, 4]);

            // Regular local file succeeds.
            LocalImagePath.Validate(regular);

            // Mapped network drive fails with ImageNotLocal.
            Assert.Equal(GizletError.ImageNotLocal, Assert.Throws<GizletException>(() => LocalImagePath.Validate(regular, isNetworkDrive: _ => true)).Error);

            // Missing file and directory fail with ImageNotRegularFile.
            Assert.Equal(GizletError.ImageNotRegularFile, Assert.Throws<GizletException>(() => LocalImagePath.Validate(Path.Combine(tempDir, "missing.img"))).Error);
            Assert.Equal(GizletError.ImageNotRegularFile, Assert.Throws<GizletException>(() => LocalImagePath.Validate(tempDir)).Error);

            // Symbolic link fails with ImageNotRegularFile (when OS permits symlink creation).
            var symlink = Path.Combine(tempDir, "card-link.img");
            var createdLink = false;
            try
            {
                File.CreateSymbolicLink(symlink, regular);
                createdLink = true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
            }
            if (createdLink)
            {
                Assert.Equal(GizletError.ImageNotRegularFile, Assert.Throws<GizletException>(() => LocalImagePath.Validate(symlink)).Error);
            }

            // OsImages.LocalAsync fails fast before hashing/UAC on UNC paths and symlinks, while regular files succeed.
            using var http = new HttpClient();
            var images = new OsImages(http, Gizlet.Core.Signing.SshPublicKey.Parse(OsImages.ReleaseKey), tempDir);
            var wslEx = await Assert.ThrowsAsync<GizletException>(() => images.LocalAsync(@"\\wsl$\Ubuntu\out\gizlet-os-rk3566.img"));
            Assert.Equal(GizletError.ImageNotLocal, wslEx.Error);
            if (createdLink)
            {
                var linkEx = await Assert.ThrowsAsync<GizletException>(() => images.LocalAsync(symlink));
                Assert.Equal(GizletError.ImageNotRegularFile, linkEx.Error);
            }
            var ok = await images.LocalAsync(regular);
            Assert.Equal(4, ok.Size);
            Assert.False(ok.Official);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DiskConfirmationIgnoresWhitespaceCaseAndFullWidthDigits()
    {
        Assert.True(DiskConfirmation.Matches("磁盘2", "磁盘 2"));
        Assert.True(DiskConfirmation.Matches("磁盘 2", "磁盘 2"));
        Assert.True(DiskConfirmation.Matches("  磁盘  2  ", "磁盘 2"));
        Assert.True(DiskConfirmation.Matches("磁盘\u30002", "磁盘 2"));
        Assert.True(DiskConfirmation.Matches("磁盘２", "磁盘 2"));
        Assert.True(DiskConfirmation.Matches("磁盘\u3000２", "磁盘 2"));
        Assert.True(DiskConfirmation.Matches("磁碟2", "磁碟 2"));
        Assert.True(DiskConfirmation.Matches("disk2", "Disk 2"));
        Assert.True(DiskConfirmation.Matches("DISK  2", "Disk 2"));
        Assert.True(DiskConfirmation.Matches("ｄｉｓｋ２", "Disk 2"));
        Assert.True(DiskConfirmation.Matches("ディスク2", "ディスク 2"));
        Assert.True(DiskConfirmation.Matches("ディスク２", "ディスク 2"));

        Assert.False(DiskConfirmation.Matches(null, "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("", "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("   ", "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("2", "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("磁盘", "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("磁盘 3", "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("磁盘 12", "磁盘 2"));
        Assert.False(DiskConfirmation.Matches("Disk 3", "Disk 2"));
    }

    static byte[] SizedImage(int imageBytes)
    {
        var image = new byte[imageBytes];
        RandomNumberGenerator.Fill(image.AsSpan(512));
        image.AsSpan(0, 512).Clear();
        image[510] = 0x55;
        image[511] = 0xAA;
        image[478 + 4] = 0x83;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(478 + 8), 2048);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(478 + 12), (uint)((imageBytes - (1 << 20)) / 512));
        return image;
    }

    static byte[] SizedUpdateImage(int dataOffsetBytes, uint diskSignature = CardUpdate.Rk3326DiskSignature)
    {
        var image = new byte[dataOffsetBytes + (1 << 20)];
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(440), diskSignature);
        var dataStartSector = (uint)(dataOffsetBytes / 512);
        foreach (var (entry, type, start, count) in new (int, byte, uint, uint)[]
        {
            (446, 0x0e, 64, 128),
            (462, 0x83, 192, dataStartSector - 192),
            (478, 0x83, dataStartSector, 2048),
        })
        {
            image[entry + 4] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 8), start);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 12), count);
        }
        image[510] = 0x55;
        image[511] = 0xaa;
        var boot = image.AsSpan(64 * 512);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[11..], 512);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[14..], 1);
        boot[16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[17..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[22..], 1);
        Convert.FromHexString("53ef").CopyTo(image, dataOffsetBytes + 1024 + 56);
        Convert.FromHexString("cef58f4fa7a340ac9cb3bd8d89aab65f").CopyTo(image, dataOffsetBytes + 1024 + 104);
        return image;
    }

    sealed class RecordingProgress(List<(long Done, long Total)> reports) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value) => reports.Add(value);
    }

    [Fact]
    public void FullEraseClearsHeadBlockFirstAlignsAllWritesAndCommitsMbrAfterFlush()
    {
        var image = SizedImage(6 << 20); // > 4 MiB chunk to verify 4 MiB realignment
        var disk = new MemoryDisk(10 << 20);
        // Pre-populate disk with a stale MBR + GPT header junk to confirm ClearHeadFirst zeroes [0..4096).
        disk.Data.AsSpan(0, 4096).Fill(0xCC);
        disk.Data[510] = 0x55;
        disk.Data[511] = 0xAA;
        "EFI PART"u8.CopyTo(disk.Data.AsSpan(512));

        using var stream = new MemoryStream(image);
        var basePlan = CardWriter.Prepare(stream, image.Length, Sha(image), disk.Length);
        Assert.True(basePlan.ClearHeadFirst);
        var extraBlock = new CardLayout.Block(8L << 20, Enumerable.Repeat((byte)0x5A, 4096).ToArray());
        var plan = basePlan with { Blocks = [extraBlock] };

        var reports = new List<(long Done, long Total)>();
        var headZeroDuringBody = new List<bool>();
        disk.OnWrite = (offset, _) =>
        {
            if (offset != 0)
            {
                headZeroDuringBody.Add(!disk.Data.AsSpan(0, 4096).ContainsAnyExcept((byte)0));
                Assert.All(reports, r => Assert.True(r.Done < plan.TotalBytes));
            }
        };

        CardWriter.Write(plan, stream, disk, new RecordingProgress(reports));
        CardWriter.Verify(plan, stream, disk);

        // Every write is 4 KiB aligned; Write #0 clears [0..4096), Write #1 aligns [4096..4 MiB), Write #2 starts at 4 MiB.
        Assert.All(disk.WriteLog, w =>
        {
            Assert.Equal(0L, w.Offset % 4096);
            Assert.Equal(0, w.Length % 4096);
        });
        Assert.Equal((0L, 4096), disk.WriteLog[0]);
        Assert.Equal((4096L, (4 << 20) - 4096), disk.WriteLog[1]);
        Assert.Equal((4L << 20, 2 << 20), disk.WriteLog[2]);
        Assert.Equal((8L << 20, 4096), disk.WriteLog[3]);
        Assert.Equal((0L, 4096), disk.WriteLog[^1]);
        Assert.Equal(0, disk.LastWrite);

        // Exact flush discipline: clear head -> Flush -> body/blocks -> Flush -> commit head -> Flush.
        Assert.Equal(
            ["W:0:4096", "F", $"W:4096:{(4 << 20) - 4096}", $"W:{4 << 20}:{2 << 20}", $"W:{8 << 20}:4096", "F", "W:0:4096", "F"],
            disk.Operations);
        Assert.NotEmpty(headZeroDuringBody);
        Assert.All(headZeroDuringBody, Assert.True);

        // Progress is monotonic and reaches TotalBytes only on final commit.
        Assert.NotEmpty(reports);
        for (var i = 1; i < reports.Count; i++)
        {
            Assert.True(reports[i].Done >= reports[i - 1].Done);
            Assert.Equal(plan.TotalBytes, reports[i].Total);
        }
        Assert.True(reports[^2].Done < plan.TotalBytes);
        Assert.Equal((plan.TotalBytes, plan.TotalBytes), reports[^1]);
    }

    [Fact]
    public void FullEraseSupports4096ByteLogicalSectors()
    {
        var image = SizedImage(6 << 20);
        var disk = new MemoryDisk(8 << 20, sectorSize: 4096);
        disk.Data.AsSpan(0, 4096).Fill(0xEE);

        using var stream = new MemoryStream(image);
        var plan = CardWriter.Prepare(stream, image.Length, Sha(image), disk.Length);
        CardWriter.Write(plan, stream, disk);
        CardWriter.Verify(plan, stream, disk);

        Assert.Equal(0, disk.LastWrite);
        Assert.Equal((0L, 4096), disk.WriteLog[0]);
        Assert.Equal((4096L, (4 << 20) - 4096), disk.WriteLog[1]);
        Assert.Equal((4L << 20, 2 << 20), disk.WriteLog[2]);
        Assert.Equal((0L, 4096), disk.WriteLog[^1]);
        Assert.True(disk.Data.AsSpan(512, image.Length - 512).SequenceEqual(image.AsSpan(512)));
    }

    [Fact]
    public void KeepDataUpdateAlignsAllWritesTo4KiBAndCommitsMbrAndUpdateModelsAtomically()
    {
        const int sixMiB = 6 << 20;
        var cardImage = SizedUpdateImage(sixMiB);
        ModelSector(Max2).CopyTo(cardImage, UpdateModels.Offset);
        var disk = new MemoryDisk(12 << 20);
        cardImage.CopyTo(disk.Data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(disk.Data.AsSpan(490), 8192);
        var originalHead = disk.Data.AsSpan(0, 4096).ToArray();

        var newImage = SizedUpdateImage(sixMiB);
        ModelSector(R36S).CopyTo(newImage, UpdateModels.Offset);
        newImage[64 * 512 + 128] = 0x77;

        using var stream = new MemoryStream(newImage);
        var plan = CardUpdate.Prepare(stream, disk);
        Assert.False(plan.ClearHeadFirst);

        var reports = new List<(long Done, long Total)>();
        var headUnchangedDuringBody = new List<bool>();
        disk.OnWrite = (offset, _) =>
        {
            if (offset != 0)
            {
                headUnchangedDuringBody.Add(disk.Data.AsSpan(0, 4096).SequenceEqual(originalHead));
                Assert.All(reports, r => Assert.True(r.Done < plan.TotalBytes));
            }
        };

        CardWriter.Write(plan, stream, disk, new RecordingProgress(reports));
        CardWriter.Verify(plan, stream, disk);

        Assert.Equal(
            [$"W:4096:{(4 << 20) - 4096}", $"W:{4 << 20}:{2 << 20}", "F", "W:0:4096", "F"],
            disk.Operations);
        Assert.NotEmpty(headUnchangedDuringBody);
        Assert.All(headUnchangedDuringBody, Assert.True);
        Assert.Equal(8192u, BinaryPrimitives.ReadUInt32LittleEndian(disk.Data.AsSpan(490)));
        Assert.True(disk.Data.AsSpan(UpdateModels.Offset, UpdateModels.Bytes).SequenceEqual(ModelSector(R36S)));
        Assert.True(reports[^2].Done < plan.TotalBytes);
        Assert.Equal((plan.TotalBytes, plan.TotalBytes), reports[^1]);
    }

    [Fact]
    public void CancelledEraseLeavesHeadZeroedWhileCancelledUpdatePreservesExistingMbr()
    {
        // Full erase cancelled mid-body leaves [0..4096) zeroed (never half-written with an active MBR).
        {
            var image = SizedImage(6 << 20);
            var disk = new MemoryDisk(8 << 20);
            image.AsSpan(0, 4096).CopyTo(disk.Data);
            using var stream = new MemoryStream(image);
            var plan = CardWriter.Prepare(stream, image.Length, Sha(image), disk.Length);
            using var cts = new CancellationTokenSource();
            disk.OnWrite = (offset, _) =>
            {
                if (offset == 4096) cts.Cancel();
            };
            Assert.Throws<OperationCanceledException>(() => CardWriter.Write(plan, stream, disk, cancellationToken: cts.Token));
            Assert.False(disk.Data.AsSpan(0, 4096).ContainsAnyExcept((byte)0));
        }

        // Keep-data update cancelled mid-body preserves the card's existing MBR intact for recovery.
        {
            const int sixMiB = 6 << 20;
            var cardImage = SizedUpdateImage(sixMiB);
            var disk = new MemoryDisk(12 << 20);
            cardImage.CopyTo(disk.Data, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(disk.Data.AsSpan(490), 9216);
            var originalHead = disk.Data.AsSpan(0, 4096).ToArray();

            var newImage = SizedUpdateImage(sixMiB, CardUpdate.Rk3566DiskSignature);
            using var stream = new MemoryStream(newImage);
            var plan = CardUpdate.Prepare(stream, disk);
            using var cts = new CancellationTokenSource();
            disk.OnWrite = (offset, _) =>
            {
                if (offset == 4096) cts.Cancel();
            };
            Assert.Throws<OperationCanceledException>(() => CardWriter.Write(plan, stream, disk, cancellationToken: cts.Token));
            Assert.Equal(originalHead, disk.Data.AsSpan(0, 4096).ToArray());
        }
    }
}
