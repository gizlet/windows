using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Gizlet.Core.Flash;

/// <summary>
/// Deterministic, pure-C# exFAT formatter implementing the Microsoft exFAT File System
/// Specification (revision 1.00). Emits 4 KiB-aligned <see cref="CardLayout.WriteExtent"/> spans
/// (using zero-filled streaming extents for FAT tails and empty clusters) so fresh
/// <c>storage-v2</c> cards get a clean, verifiable <c>GIZLETDATA</c> partition with <c>apps/</c>
/// and <c>shared/</c> directly on raw disk streams without external formatting tools or Windows
/// volume mount races.
/// </summary>
public static class ExFatFormat
{
    public const string DefaultLabel = "GIZLETDATA";
    public const uint CanonicalUpcaseChecksum = 0xE619D30Du;
    public const int CanonicalUpcaseBytes = 5836;

    /// <summary>
    /// Canonical <c>shared/launcher/README.md</c> written into fresh <c>GIZLETDATA</c> volumes
    /// (must stay under 4,096 bytes so it always fits in a single exFAT cluster).
    /// </summary>
    public static readonly byte[] LauncherReadmeUtf8 = System.Text.Encoding.UTF8.GetBytes(
        """
        # Gizlet Launcher Custom Audio / 质子 OS 启动器自定义音乐与音效

        Place your own audio files in this folder (`GIZLETDATA/shared/launcher/`) to customize the Gizlet OS Launcher's background music (BGM) and UI sound effects (SFX).

        把自己的音频文件放到这个目录（`GIZLETDATA/shared/launcher/`）即可自定义质子 OS 启动器的背景音乐（BGM）与界面音效（SFX）。

        > This `README.md` is created and updated automatically by Gizlet OS. Your other files in this folder are never modified or removed.
        > 本 `README.md` 会在刷机或系统更新后自动创建并更新，目录中你的其他文件不会被修改或删除。

        ## Directory Layout / 目录结构

        ```text
        shared/launcher/
          README.md          (managed by Gizlet OS / 系统自动维护)
          bgm.mp3            (optional single BGM: .mp3, .ogg, or .wav / 单曲背景音乐)
          bgm/               (optional playlist folder; plays in alphabetical order / 多曲循环目录)
            01-shop.mp3
            02-plaza.ogg
          sfx/               (optional UI sound overrides: .wav, .ogg, or .mp3 / 界面音效目录)
            move.wav
            confirm.wav
            back.wav
            open.wav
            close.wav
            on.wav
            off.wav
            edge.wav
            tab.wav
            volume.wav
            launch.wav
        ```

        ## Background Music (BGM) / 背景音乐

        - **Single track / 单曲循环**: Put `bgm.mp3`, `bgm.ogg`, or `bgm.wav` directly in `shared/launcher/` (priority: `.mp3` > `.ogg` > `.wav`).
        - **Playlist / 多曲轮播**: Put `.mp3`, `.ogg`, or `.wav` files in `shared/launcher/bgm/` (used when no root `bgm.*` file is present; played in alphabetical order, up to 64 tracks).
        - **Limit / 限制**: Max 24 MB per file. Unreadable files are skipped; if none can play, the built-in BGM plays instead.

        ## UI Sound Effects (SFX) / 界面音效

        Place matching files in `shared/launcher/sfx/` (or directly in `shared/launcher/`). Priority per cue: `.wav` > `.ogg` > `.mp3`.

        | File / 文件名 | Trigger / 触发场景 |
        | --- | --- |
        | `move` | Move focus / 移动焦点 |
        | `confirm` | Confirm (`A`) / 确认（A 键） |
        | `back` | Go back (`B`) / 返回（B 键） |
        | `open` | Open drawer or menu / 打开抽屉或菜单 |
        | `close` | Close drawer or menu / 关闭抽屉或菜单 |
        | `on` | Toggle on / 开关打开 |
        | `off` | Toggle off / 开关关闭 |
        | `edge` | Hit list edge / 到达列表边缘 |
        | `tab` | Switch tab (`L1` / `R1`) / 切换标签页（L1 / R1） |
        | `volume` | Volume feedback / 音量调节反馈 |
        | `launch` | Launch app or game / 启动游戏或应用 |

        - **Limits / 限制**: Max 1 MB and 3 seconds per file. `.wav` gives the lowest latency.
        - **Formats / 支持格式**: `.wav`, `.ogg`, `.mp3` (case-insensitive; `.flac` and `.m4a` are not supported).
        - **Reset / 恢复默认**: Delete any custom file and restart the launcher (or open and close an app) to restore the built-in sound.

        Full guide / 完整教程: https://gizlet.io/blog/custom-launcher-audio

        """.Replace("\r\n", "\n"));

    const int SectorSize = 512;
    const int BytesPerSectorShift = 9;
    const int BlockAlign = 4096;
    const int SectorsPerBlock = BlockAlign / SectorSize;
    const uint FatOffsetDefault = 24;
    const uint FatMedia = 0xFFFFFFF8u;
    const uint FatEndOfChain = 0xFFFFFFFFu;
    const uint MaxClusterCount = 0xFFFFFFF5u;

    /// <summary>Computed exFAT volume geometry and system cluster assignments.</summary>
    public sealed record Parameters(
        long PartitionOffsetSectors,
        long VolumeLengthSectors,
        int SectorSizeShift,
        int SectorsPerClusterShift,
        uint FatOffsetSectors,
        uint FatLengthSectors,
        uint ClusterHeapOffsetSectors,
        uint ClusterCount,
        uint BitmapFirstCluster,
        long BitmapBytes,
        uint BitmapClusters,
        uint UpcaseFirstCluster,
        uint UpcaseChecksum,
        int UpcaseBytes,
        uint UpcaseClusters,
        uint RootCluster,
        uint AppsCluster,
        uint SharedCluster,
        uint LauncherCluster,
        uint LauncherReadmeCluster,
        uint UsedClusters,
        uint VolumeSerial)
    {
        public int SectorsPerCluster => 1 << SectorsPerClusterShift;
        public int ClusterBytes => SectorsPerCluster * SectorSize;
        public long TotalDataBytes => (long)ClusterCount * ClusterBytes;
        public long FreeDataBytes => (long)(ClusterCount - UsedClusters) * ClusterBytes;
        public long PartitionStartBytes => PartitionOffsetSectors * SectorSize;
        public long ClusterOffsetBytes(uint cluster) =>
            PartitionStartBytes + (ClusterHeapOffsetSectors + (long)(cluster - 2) * SectorsPerCluster) * SectorSize;
    }

    /// <summary>Computes the exFAT geometry and cluster layout for a partition.</summary>
    public static Parameters Plan(long partitionOffsetSectors, long volumeLengthSectors, uint? volumeSerial = null)
    {
        if (partitionOffsetSectors < 0 || partitionOffsetSectors % SectorsPerBlock != 0)
            throw new ArgumentOutOfRangeException(nameof(partitionOffsetSectors), "Partition offset must be 4 KiB (8-sector) aligned.");
        if (volumeLengthSectors < 2048)
            throw new ArgumentOutOfRangeException(nameof(volumeLengthSectors), "exFAT volume must be at least 1 MiB.");

        var volumeBytes = volumeLengthSectors * SectorSize;
        var spcShift = volumeBytes <= (256L << 20) ? 3
            : volumeBytes <= (32L << 30) ? 6
            : volumeBytes <= (256L << 30) ? 8
            : 9;
        var spc = 1L << spcShift;
        var clusterBytes = (int)(spc * SectorSize);
        var heapAlign = Math.Max((long)SectorsPerBlock, spc);

        long fatOffset = FatOffsetDefault;
        long estClusters = (volumeLengthSectors - fatOffset) / spc;
        long fatSectors = AlignUp(((estClusters + 2) * 4 + SectorSize - 1) / SectorSize, SectorsPerBlock);
        long heapOffset = AlignUp(fatOffset + fatSectors, heapAlign);
        if (heapOffset >= volumeLengthSectors)
            throw new ArgumentOutOfRangeException(nameof(volumeLengthSectors), "Partition is too small for exFAT metadata.");

        long clusterCount = (volumeLengthSectors - heapOffset) / spc;
        if (clusterCount > MaxClusterCount) clusterCount = MaxClusterCount;
        // Tighten FAT length to the actual cluster count (guaranteed <= previous fatSectors).
        fatSectors = AlignUp(((clusterCount + 2) * 4 + SectorSize - 1) / SectorSize, SectorsPerBlock);

        var bitmapBytes = (clusterCount + 7) / 8;
        var bitmapClusters = (bitmapBytes + clusterBytes - 1) / clusterBytes;
        var upcaseBytes = CanonicalUpcase.Length;
        var upcaseClusters = (upcaseBytes + clusterBytes - 1) / clusterBytes;
        var usedClusters = bitmapClusters + upcaseClusters + 5; // bitmap + upcase + root + apps + shared + shared/launcher + README.md

        if (clusterCount < Math.Max(16, usedClusters))
            throw new ArgumentOutOfRangeException(nameof(volumeLengthSectors), "Partition has too few clusters for exFAT.");

        var bitmapFirst = 2u;
        var upcaseFirst = (uint)(bitmapFirst + bitmapClusters);
        var rootCluster = (uint)(upcaseFirst + upcaseClusters);
        var appsCluster = rootCluster + 1;
        var sharedCluster = appsCluster + 1;
        var launcherCluster = sharedCluster + 1;
        var launcherReadmeCluster = launcherCluster + 1;
        var serial = volumeSerial ?? RandomSerial();

        return new Parameters(
            partitionOffsetSectors,
            volumeLengthSectors,
            BytesPerSectorShift,
            spcShift,
            (uint)fatOffset,
            (uint)fatSectors,
            (uint)heapOffset,
            (uint)clusterCount,
            bitmapFirst,
            bitmapBytes,
            (uint)bitmapClusters,
            upcaseFirst,
            CanonicalUpcaseChecksum,
            upcaseBytes,
            (uint)upcaseClusters,
            rootCluster,
            appsCluster,
            sharedCluster,
            launcherCluster,
            launcherReadmeCluster,
            (uint)usedClusters,
            serial);
    }

    /// <summary>
    /// Builds all 4 KiB-aligned, strictly ascending <see cref="CardLayout.WriteExtent"/> spans
    /// required to format the partition as exFAT with volume label <paramref name="label"/> and
    /// empty <c>apps/</c> and <c>shared/</c> root subdirectories.
    /// </summary>
    public static IReadOnlyList<CardLayout.WriteExtent> FormatExtents(
        long partitionOffsetSectors,
        long volumeLengthSectors,
        string label = DefaultLabel,
        uint? volumeSerial = null,
        DateTimeOffset? timestamp = null) =>
        FormatExtents(Plan(partitionOffsetSectors, volumeLengthSectors, volumeSerial), label, timestamp);

    /// <summary>
    /// Builds all 4 KiB-aligned, strictly ascending <see cref="CardLayout.WriteExtent"/> spans
    /// from precomputed <see cref="Parameters"/>.
    /// </summary>
    public static IReadOnlyList<CardLayout.WriteExtent> FormatExtents(
        Parameters p,
        string label = DefaultLabel,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (label is null || label.Length > 11)
            throw new ArgumentOutOfRangeException(nameof(label), "exFAT volume label must be 0 to 11 UTF-16 characters.");

        var now = timestamp ?? DateTimeOffset.UtcNow;
        var extents = new List<CardLayout.WriteExtent>(12);

        // 1. Main Boot Region (sectors 0..11) + Backup Boot Region (sectors 12..23) = 12 KiB.
        var bootRegions = new byte[24 * SectorSize];
        WriteMainBootRegion(bootRegions.AsSpan(0, 12 * SectorSize), p);
        bootRegions.AsSpan(0, 12 * SectorSize).CopyTo(bootRegions.AsSpan(12 * SectorSize, 12 * SectorSize));
        extents.Add(new CardLayout.WriteExtent(p.PartitionStartBytes, bootRegions.Length, bootRegions));

        // 2. FAT Region (starting at FatOffsetSectors, length FatLengthSectors * 512).
        var fatStartBytes = p.PartitionStartBytes + (long)p.FatOffsetSectors * SectorSize;
        var fatTotalBytes = (long)p.FatLengthSectors * SectorSize;
        var fatHeadBytes = (int)Math.Min(fatTotalBytes, AlignUp((p.LauncherReadmeCluster + 1L) * 4L, BlockAlign));
        var fatHead = new byte[fatHeadBytes];
        WriteFatEntry(fatHead, 0, FatMedia);
        WriteFatEntry(fatHead, 1, FatEndOfChain);
        WriteFatChain(fatHead, p.BitmapFirstCluster, p.BitmapClusters);
        WriteFatChain(fatHead, p.UpcaseFirstCluster, p.UpcaseClusters);
        WriteFatEntry(fatHead, p.RootCluster, FatEndOfChain);
        WriteFatEntry(fatHead, p.AppsCluster, FatEndOfChain);
        WriteFatEntry(fatHead, p.SharedCluster, FatEndOfChain);
        WriteFatEntry(fatHead, p.LauncherCluster, FatEndOfChain);
        WriteFatEntry(fatHead, p.LauncherReadmeCluster, FatEndOfChain);
        extents.Add(new CardLayout.WriteExtent(fatStartBytes, fatHead.Length, fatHead));
        if (fatTotalBytes > fatHead.Length)
            extents.Add(new CardLayout.WriteExtent(fatStartBytes + fatHead.Length, fatTotalBytes - fatHead.Length));

        // 3. Allocation Bitmap clusters.
        var bitmapOffset = p.ClusterOffsetBytes(p.BitmapFirstCluster);
        var bitmapAllocBytes = (long)p.BitmapClusters * p.ClusterBytes;
        var bitmapHeadBytes = (int)Math.Min(bitmapAllocBytes, AlignUp((p.UsedClusters + 7L) / 8L, BlockAlign));
        var bitmapHead = new byte[bitmapHeadBytes];
        for (uint i = 0; i < p.UsedClusters; i++)
            bitmapHead[i >> 3] |= (byte)(1 << (int)(i & 7));
        extents.Add(new CardLayout.WriteExtent(bitmapOffset, bitmapHead.Length, bitmapHead));
        if (bitmapAllocBytes > bitmapHead.Length)
            extents.Add(new CardLayout.WriteExtent(bitmapOffset + bitmapHead.Length, bitmapAllocBytes - bitmapHead.Length));

        // 4. Up-case Table clusters.
        var upcaseOffset = p.ClusterOffsetBytes(p.UpcaseFirstCluster);
        var upcaseAllocBytes = (long)p.UpcaseClusters * p.ClusterBytes;
        var upcaseHeadBytes = (int)Math.Min(upcaseAllocBytes, AlignUp(CanonicalUpcase.Length, BlockAlign));
        var upcaseHead = new byte[upcaseHeadBytes];
        CanonicalUpcase.CopyTo(upcaseHead, 0);
        extents.Add(new CardLayout.WriteExtent(upcaseOffset, upcaseHead.Length, upcaseHead));
        if (upcaseAllocBytes > upcaseHead.Length)
            extents.Add(new CardLayout.WriteExtent(upcaseOffset + upcaseHead.Length, upcaseAllocBytes - upcaseHead.Length));

        // 5. Root Directory cluster (Volume Label, Allocation Bitmap, Up-case Table, apps/, shared/).
        var rootOffset = p.ClusterOffsetBytes(p.RootCluster);
        var rootHead = new byte[BlockAlign];
        WriteVolumeLabelEntry(rootHead.AsSpan(0, 32), label);
        WriteBitmapEntry(rootHead.AsSpan(32, 32), p.BitmapFirstCluster, (ulong)p.BitmapBytes);
        WriteUpcaseEntry(rootHead.AsSpan(64, 32), p.UpcaseChecksum, p.UpcaseFirstCluster, (ulong)p.UpcaseBytes);
        WriteDirectoryEntrySet(rootHead.AsSpan(96, 96), "apps", p.AppsCluster, (ulong)p.ClusterBytes, now);
        WriteDirectoryEntrySet(rootHead.AsSpan(192, 96), "shared", p.SharedCluster, (ulong)p.ClusterBytes, now);
        extents.Add(new CardLayout.WriteExtent(rootOffset, rootHead.Length, rootHead));
        if (p.ClusterBytes > rootHead.Length)
            extents.Add(new CardLayout.WriteExtent(rootOffset + rootHead.Length, p.ClusterBytes - rootHead.Length));

        // 6. Empty apps/ cluster, plus shared/ -> launcher/ -> README.md.
        if (LauncherReadmeUtf8.Length > BlockAlign || LauncherReadmeUtf8.Length > p.ClusterBytes)
            throw new InvalidOperationException("Launcher README exceeds single 4 KiB exFAT cluster.");
        var appsOffset = p.ClusterOffsetBytes(p.AppsCluster);
        extents.Add(new CardLayout.WriteExtent(appsOffset, p.ClusterBytes));

        var sharedOffset = p.ClusterOffsetBytes(p.SharedCluster);
        var sharedHead = new byte[BlockAlign];
        WriteDirectoryEntrySet(sharedHead.AsSpan(0, 96), "launcher", p.LauncherCluster, (ulong)p.ClusterBytes, now);
        extents.Add(new CardLayout.WriteExtent(sharedOffset, sharedHead.Length, sharedHead));
        if (p.ClusterBytes > sharedHead.Length)
            extents.Add(new CardLayout.WriteExtent(sharedOffset + sharedHead.Length, p.ClusterBytes - sharedHead.Length));

        var launcherOffset = p.ClusterOffsetBytes(p.LauncherCluster);
        var launcherHead = new byte[BlockAlign];
        WriteFileEntrySet(launcherHead.AsSpan(0, 96), "README.md", p.LauncherReadmeCluster, (ulong)LauncherReadmeUtf8.Length, now);
        extents.Add(new CardLayout.WriteExtent(launcherOffset, launcherHead.Length, launcherHead));
        if (p.ClusterBytes > launcherHead.Length)
            extents.Add(new CardLayout.WriteExtent(launcherOffset + launcherHead.Length, p.ClusterBytes - launcherHead.Length));

        var readmeOffset = p.ClusterOffsetBytes(p.LauncherReadmeCluster);
        var readmeHead = new byte[BlockAlign];
        LauncherReadmeUtf8.CopyTo(readmeHead, 0);
        extents.Add(new CardLayout.WriteExtent(readmeOffset, readmeHead.Length, readmeHead));
        if (p.ClusterBytes > readmeHead.Length)
            extents.Add(new CardLayout.WriteExtent(readmeOffset + readmeHead.Length, p.ClusterBytes - readmeHead.Length));

        return extents;
    }

    /// <summary>Returns a copy of the canonical 5,836-byte compressed Microsoft exFAT Up-case Table.</summary>
    public static byte[] BuildUpcaseTable() => (byte[])CanonicalUpcase.Clone();

    /// <summary>
    /// Computes the exFAT 32-bit rotate-right-by-1 checksum (used for both the Main/Backup Boot
    /// Region checksum and the Up-case Table checksum).
    /// </summary>
    public static uint Checksum32(ReadOnlySpan<byte> data, bool skipBootVolatile = false)
    {
        uint sum = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (skipBootVolatile && i is 106 or 107 or 112) continue;
            sum = ((sum & 1) != 0 ? 0x80000000u : 0u) + (sum >> 1) + data[i];
        }
        return sum;
    }

    /// <summary>Computes the exFAT 16-bit Up-cased UTF-16LE filename hash (Spec §7.6.4).</summary>
    public static ushort NameHash(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        ushort hash = 0;
        foreach (var ch in name)
        {
            var upper = UpcaseLookup[ch];
            var lo = (byte)(upper & 0xFF);
            var hi = (byte)(upper >> 8);
            hash = (ushort)((((hash & 1) != 0 ? 0x8000 : 0) + (hash >> 1) + lo) & 0xFFFF);
            hash = (ushort)((((hash & 1) != 0 ? 0x8000 : 0) + (hash >> 1) + hi) & 0xFFFF);
        }
        return hash;
    }

    /// <summary>Computes the exFAT 16-bit Directory Entry Set checksum (Spec §7.4.3, skipping bytes 2..3).</summary>
    public static ushort EntrySetChecksum(ReadOnlySpan<byte> entrySet)
    {
        ushort sum = 0;
        for (var i = 0; i < entrySet.Length; i++)
        {
            if (i is 2 or 3) continue;
            sum = (ushort)((((sum & 1) != 0 ? 0x8000 : 0) + (sum >> 1) + entrySet[i]) & 0xFFFF);
        }
        return sum;
    }

    static void WriteMainBootRegion(Span<byte> region, Parameters p)
    {
        // Sector 0: Boot Sector.
        var boot = region[..SectorSize];
        boot[0] = 0xEB;
        boot[1] = 0x76;
        boot[2] = 0x90;
        "EXFAT   "u8.CopyTo(boot[3..11]);
        BinaryPrimitives.WriteUInt64LittleEndian(boot[64..], (ulong)p.PartitionOffsetSectors);
        BinaryPrimitives.WriteUInt64LittleEndian(boot[72..], (ulong)p.VolumeLengthSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[80..], p.FatOffsetSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[84..], p.FatLengthSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[88..], p.ClusterHeapOffsetSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[92..], p.ClusterCount);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[96..], p.RootCluster);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[100..], p.VolumeSerial);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[104..], 0x0100); // Revision 1.00
        BinaryPrimitives.WriteUInt16LittleEndian(boot[106..], 0x0000); // VolumeFlags (clean)
        boot[108] = (byte)p.SectorSizeShift;
        boot[109] = (byte)p.SectorsPerClusterShift;
        boot[110] = 1; // NumberOfFats
        boot[111] = 0x80; // DriveSelect
        boot[112] = (byte)Math.Clamp((long)p.UsedClusters * 100 / p.ClusterCount, 0, 100); // PercentInUse
        boot[510] = 0x55;
        boot[511] = 0xAA;

        // Sectors 1..8: Extended Boot Sectors (each ends with 0x00, 0x00, 0x55, 0xAA).
        for (var s = 1; s <= 8; s++)
        {
            var ext = region.Slice(s * SectorSize, SectorSize);
            ext[510] = 0x55;
            ext[511] = 0xAA;
        }

        // Sectors 9..10: OEM Parameters + Reserved Sector (all zero).
        // Sector 11: Boot Checksum (128 copies of u32 LE checksum over sectors 0..10).
        var checksum = Checksum32(region[..(11 * SectorSize)], skipBootVolatile: true);
        var checksumSector = region.Slice(11 * SectorSize, SectorSize);
        for (var offset = 0; offset < SectorSize; offset += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(checksumSector[offset..], checksum);
    }

    static void WriteFatEntry(byte[] fat, uint cluster, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan((int)(cluster * 4)), value);

    static void WriteFatChain(byte[] fat, uint firstCluster, uint count)
    {
        for (uint i = 0; i < count; i++)
        {
            var value = i + 1 < count ? firstCluster + i + 1 : FatEndOfChain;
            WriteFatEntry(fat, firstCluster + i, value);
        }
    }

    static void WriteVolumeLabelEntry(Span<byte> entry, string label)
    {
        entry[0] = 0x83;
        entry[1] = (byte)label.Length;
        for (var i = 0; i < label.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(entry[(2 + i * 2)..], label[i]);
    }

    static void WriteBitmapEntry(Span<byte> entry, uint firstCluster, ulong dataLength)
    {
        entry[0] = 0x81;
        entry[1] = 0x00; // First allocation bitmap
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], firstCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[24..], dataLength);
    }

    static void WriteUpcaseEntry(Span<byte> entry, uint checksum, uint firstCluster, ulong dataLength)
    {
        entry[0] = 0x82;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], checksum);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], firstCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[24..], dataLength);
    }

    static void WriteDirectoryEntrySet(Span<byte> set, string name, uint firstCluster, ulong clusterBytes, DateTimeOffset timestamp) =>
        WriteEntrySet(set, name, fileAttributes: 0x0010, firstCluster, clusterBytes, timestamp);

    static void WriteFileEntrySet(Span<byte> set, string name, uint firstCluster, ulong dataLength, DateTimeOffset timestamp) =>
        WriteEntrySet(set, name, fileAttributes: 0x0020, firstCluster, dataLength, timestamp);

    static void WriteEntrySet(Span<byte> set, string name, ushort fileAttributes, uint firstCluster, ulong dataLength, DateTimeOffset timestamp)
    {
        // Supports single File Name entry (up to 15 UTF-16 code units).
        if (name.Length is 0 or > 15)
            throw new ArgumentOutOfRangeException(nameof(name));

        var dosTime = ToDosTimestamp(timestamp, out var tenMs);

        // Entry 0: File Directory Entry (0x85).
        var file = set[..32];
        file[0] = 0x85;
        file[1] = 2; // SecondaryCount: Stream Extension + 1 File Name entry
        BinaryPrimitives.WriteUInt16LittleEndian(file[4..], fileAttributes);
        BinaryPrimitives.WriteUInt32LittleEndian(file[8..], dosTime);  // CreateTimestamp
        BinaryPrimitives.WriteUInt32LittleEndian(file[12..], dosTime); // LastModifiedTimestamp
        BinaryPrimitives.WriteUInt32LittleEndian(file[16..], dosTime); // LastAccessedTimestamp
        file[20] = tenMs; // Create10msIncrement
        file[21] = tenMs; // LastModified10msIncrement
        file[22] = 0x80;  // CreateUtcOffset (UTC+0, valid)
        file[23] = 0x80;  // LastModifiedUtcOffset
        file[24] = 0x80;  // LastAccessedUtcOffset

        // Entry 1: Stream Extension Directory Entry (0xC0).
        var stream = set.Slice(32, 32);
        stream[0] = 0xC0;
        stream[1] = 0x01; // GeneralSecondaryFlags: AllocationPossible = 1, NoFatChain = 0 (FAT chain valid)
        stream[3] = (byte)name.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(stream[4..], NameHash(name));
        BinaryPrimitives.WriteUInt64LittleEndian(stream[8..], dataLength);  // ValidDataLength
        BinaryPrimitives.WriteUInt32LittleEndian(stream[20..], firstCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(stream[24..], dataLength); // DataLength

        // Entry 2: File Name Directory Entry (0xC1).
        var fileName = set.Slice(64, 32);
        fileName[0] = 0xC1;
        fileName[1] = 0x00;
        for (var i = 0; i < name.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(fileName[(2 + i * 2)..], name[i]);

        // SetChecksum over all 96 bytes skipping offsets 2..3.
        BinaryPrimitives.WriteUInt16LittleEndian(file[2..], EntrySetChecksum(set));
    }

    static uint ToDosTimestamp(DateTimeOffset timestamp, out byte tenMs)
    {
        var utc = timestamp.UtcDateTime;
        var year = Math.Clamp(utc.Year - 1980, 0, 127);
        tenMs = (byte)((utc.Second % 2) * 100 + utc.Millisecond / 10);
        return (uint)((year << 25)
            | (utc.Month << 21)
            | (utc.Day << 16)
            | (utc.Hour << 11)
            | (utc.Minute << 5)
            | (utc.Second / 2));
    }

    static uint RandomSerial()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (serial != 0) return serial;
        }
    }

    static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    // Canonical Microsoft exFAT compressed Up-case Table (Spec §7.2, 5,836 bytes, checksum 0xE619D30D).
    static readonly (int Start, int Count)[] UpcaseSkips =
    [
        (0x0587, 0x17F6),
        (0x2185, 0x034B),
        (0x24EA, 0x0746),
        (0x2D26, 0xD21B),
    ];

    static readonly (int Start, int End, int Step, int Delta)[] UpcaseDeltaRuns =
    [
        (0x0061, 0x007A, 1, -32), (0x00E0, 0x00F6, 1, -32), (0x00F8, 0x00FE, 1, -32), (0x00FF, 0x00FF, 1, 121),
        (0x0101, 0x012F, 2, -1), (0x0133, 0x0137, 2, -1), (0x013A, 0x0148, 2, -1), (0x014B, 0x0177, 2, -1),
        (0x017A, 0x017E, 2, -1), (0x0180, 0x0180, 1, 195), (0x0183, 0x0185, 2, -1), (0x0188, 0x0188, 1, -1),
        (0x018C, 0x018C, 1, -1), (0x0192, 0x0192, 1, -1), (0x0195, 0x0195, 1, 97), (0x0199, 0x0199, 1, -1),
        (0x019A, 0x019A, 1, 163), (0x019E, 0x019E, 1, 130), (0x01A1, 0x01A5, 2, -1), (0x01A8, 0x01A8, 1, -1),
        (0x01AD, 0x01AD, 1, -1), (0x01B0, 0x01B0, 1, -1), (0x01B4, 0x01B6, 2, -1), (0x01B9, 0x01B9, 1, -1),
        (0x01BD, 0x01BD, 1, -1), (0x01BF, 0x01BF, 1, 56), (0x01C6, 0x01C6, 1, -2), (0x01C9, 0x01C9, 1, -2),
        (0x01CC, 0x01CC, 1, -2), (0x01CE, 0x01DC, 2, -1), (0x01DD, 0x01DD, 1, -79), (0x01DF, 0x01EF, 2, -1),
        (0x01F3, 0x01F3, 1, -2), (0x01F5, 0x01F5, 1, -1), (0x01F9, 0x021F, 2, -1), (0x0223, 0x0233, 2, -1),
        (0x023A, 0x023A, 1, 10795), (0x023C, 0x023C, 1, -1), (0x023E, 0x023E, 1, 10792), (0x0242, 0x0242, 1, -1),
        (0x0247, 0x024F, 2, -1), (0x0253, 0x0253, 1, -210), (0x0254, 0x0254, 1, -206), (0x0256, 0x0257, 1, -205),
        (0x0259, 0x0259, 1, -202), (0x025B, 0x025B, 1, -203), (0x0260, 0x0260, 1, -205), (0x0263, 0x0263, 1, -207),
        (0x0268, 0x0268, 1, -209), (0x0269, 0x0269, 1, -211), (0x026B, 0x026B, 1, 10743), (0x026F, 0x026F, 1, -211),
        (0x0272, 0x0272, 1, -213), (0x0275, 0x0275, 1, -214), (0x027D, 0x027D, 1, 10727), (0x0280, 0x0280, 1, -218),
        (0x0283, 0x0283, 1, -218), (0x0288, 0x0288, 1, -218), (0x0289, 0x0289, 1, -69), (0x028A, 0x028B, 1, -217),
        (0x028C, 0x028C, 1, -71), (0x0292, 0x0292, 1, -219), (0x037B, 0x037D, 1, 130), (0x03AC, 0x03AC, 1, -38),
        (0x03AD, 0x03AF, 1, -37), (0x03B1, 0x03C1, 1, -32), (0x03C2, 0x03C2, 1, -31), (0x03C3, 0x03CB, 1, -32),
        (0x03CC, 0x03CC, 1, -64), (0x03CD, 0x03CE, 1, -63), (0x03D9, 0x03EF, 2, -1), (0x03F2, 0x03F2, 1, 7),
        (0x03F8, 0x03F8, 1, -1), (0x03FB, 0x03FB, 1, -1), (0x0430, 0x044F, 1, -32), (0x0450, 0x045F, 1, -80),
        (0x0461, 0x0481, 2, -1), (0x048B, 0x04BF, 2, -1), (0x04C2, 0x04CE, 2, -1), (0x04CF, 0x04CF, 1, -15),
        (0x04D1, 0x0513, 2, -1), (0x0561, 0x0586, 1, -48), (0x1D7D, 0x1D7D, 1, 3814), (0x1E01, 0x1E95, 2, -1),
        (0x1EA1, 0x1EF9, 2, -1), (0x1F00, 0x1F07, 1, 8), (0x1F10, 0x1F15, 1, 8), (0x1F20, 0x1F27, 1, 8),
        (0x1F30, 0x1F37, 1, 8), (0x1F40, 0x1F45, 1, 8), (0x1F51, 0x1F57, 2, 8), (0x1F60, 0x1F67, 1, 8),
        (0x1F70, 0x1F71, 1, 74), (0x1F72, 0x1F75, 1, 86), (0x1F76, 0x1F77, 1, 100), (0x1F78, 0x1F79, 1, 128),
        (0x1F7A, 0x1F7B, 1, 112), (0x1F7C, 0x1F7D, 1, 126), (0x1F80, 0x1F87, 1, 8), (0x1F90, 0x1F97, 1, 8),
        (0x1FA0, 0x1FA7, 1, 8), (0x1FB0, 0x1FB1, 1, 8), (0x1FB3, 0x1FB3, 1, 9), (0x1FCC, 0x1FCC, 1, -9),
        (0x1FD0, 0x1FD1, 1, 8), (0x1FE0, 0x1FE1, 1, 8), (0x1FE5, 0x1FE5, 1, 7), (0x1FFC, 0x1FFC, 1, -9),
        (0x214E, 0x214E, 1, -28), (0x2170, 0x217F, 1, -16), (0x2184, 0x2184, 1, -1), (0x24D0, 0x24E9, 1, -26),
        (0x2C30, 0x2C5E, 1, -48), (0x2C61, 0x2C61, 1, -1), (0x2C68, 0x2C6C, 2, -1), (0x2C76, 0x2C76, 1, -1),
        (0x2C81, 0x2CE3, 2, -1), (0x2D00, 0x2D25, 1, -7264), (0xFF41, 0xFF5A, 1, -32),
    ];

    static readonly ushort[] UpcaseLookup = BuildUpcaseLookup();
    static readonly byte[] CanonicalUpcase = BuildCanonicalUpcaseBytes(UpcaseLookup);

    static ushort[] BuildUpcaseLookup()
    {
        var map = new ushort[65536];
        for (var i = 0; i < map.Length; i++) map[i] = (ushort)i;
        foreach (var (start, end, step, delta) in UpcaseDeltaRuns)
        {
            for (var cp = start; cp <= end; cp += step)
                map[cp] = (ushort)(cp + delta);
        }
        return map;
    }

    static byte[] BuildCanonicalUpcaseBytes(ushort[] map)
    {
        var bytes = new byte[CanonicalUpcaseBytes];
        var pos = 0;
        var skipIdx = 0;
        for (var cp = 0; cp < 65536;)
        {
            if (skipIdx < UpcaseSkips.Length && cp == UpcaseSkips[skipIdx].Start)
            {
                var count = UpcaseSkips[skipIdx++].Count;
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pos), 0xFFFF);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pos + 2), (ushort)count);
                pos += 4;
                cp += count;
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pos), map[cp]);
                pos += 2;
                cp++;
            }
        }
        if (pos != CanonicalUpcaseBytes || Checksum32(bytes) != CanonicalUpcaseChecksum)
            throw new InvalidOperationException("Internal error: canonical exFAT Up-case table mismatch.");
        return bytes;
    }
}
