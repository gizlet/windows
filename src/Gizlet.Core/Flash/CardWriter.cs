using System.Security.Cryptography;

namespace Gizlet.Core.Flash;

/// <summary>A disk opened for raw sector access.</summary>
public interface IBlockDevice
{
    long Length { get; }
    int SectorSize { get; }
    /// <summary>Writes whole sectors at a sector-aligned offset.</summary>
    void Write(long offset, ReadOnlySpan<byte> data);
    /// <summary>Reads whole sectors at a sector-aligned offset, from the media rather than a cache.</summary>
    void Read(long offset, Span<byte> data);
    void Flush();
}

/// <summary>What will be written over the card: the image with its grown MBR, optional board selection patch, ext4 grow blocks, and optional exFAT p4 extents.</summary>
public sealed record CardPlan(long ImageBytes, byte[] Mbr, IReadOnlyList<CardLayout.Block> Blocks)
{
    /// <summary>Zeroes the deferred head block before writing the body (true for full-card erases; false for keep-data updates so the existing MBR survives an interrupted write).</summary>
    public bool ClearHeadFirst { get; init; }
    public Fat16SelectionPatch? SelectionPatch { get; init; }
    public IReadOnlyList<PreservedBootFile> PreservedBootFiles { get; init; } = [];
    public IReadOnlyList<CardLayout.WriteExtent> Extents { get; init; } = [];
    /// <summary>Free data bytes on the freshly formatted exFAT partition 4 (<c>GIZLETDATA</c>), or <see langword="null"/> when no partition 4 was formatted.</summary>
    public long? UserDataFreeBytes { get; init; }
    /// <summary>Total data bytes on the freshly formatted exFAT partition 4 (<c>GIZLETDATA</c>), or <see langword="null"/> when no partition 4 was formatted.</summary>
    public long? UserDataTotalBytes { get; init; }
    public long TotalBytes => ImageBytes + Blocks.Count(b => b.Offset >= ImageBytes) * 4096L + Extents.Sum(e => e.Length);
}

/// <summary>Writes an R36S image over a whole card and reads it all back.</summary>
public static class CardWriter
{
    const int Chunk = 4 << 20;
    const int HeadBlockBytes = 4096;

    /// <summary>
    /// Checks the image against its expected size and SHA-256, reading the stream the write will use,
    /// and plans the write for a card of <paramref name="diskBytes"/>. Legacy images (without
    /// <c>storage-v2</c> in <c>p1/features</c>) grow partition 3 across the whole disk;
    /// <c>storage-v2</c> images grow partition 3 to <see cref="CardLayout.TargetP3MiB"/> and create
    /// and format partition 4 as exFAT <c>GIZLETDATA</c> with <c>apps/</c> and <c>shared/</c>
    /// when at least 512 MiB remains.
    /// </summary>
    public static CardPlan Prepare(Stream image, long expectedSize, string expectedSha256, long diskBytes, IProgress<(long Done, long Total)>? progress = null, string? boardSelection = null, CancellationToken cancellationToken = default)
    {
        CheckImage(image, expectedSize, expectedSha256, diskBytes, progress, cancellationToken);
        var mbr = new byte[512];
        image.Position = 0;
        image.ReadExactly(mbr);
        var storageV2 = Card.BootInfo.ImageFeatures(image).Contains(Card.BootInfo.StorageV2);
        CardLayout.MbrPartition? userData = null;
        var grown = storageV2
            ? CardLayout.GrowPartitionV2(mbr, diskBytes, out userData)
            : CardLayout.GrowPartition(mbr, diskBytes);
        var head = new byte[8192];
        var start = CardLayout.DataStart(grown);
        IReadOnlyList<CardLayout.Block> blocks = [];
        if (start + head.Length <= image.Length)
        {
            image.Position = start;
            image.ReadExactly(head);
            blocks = CardLayout.GrowFilesystem(grown, head);
        }
        var p3Limit = userData is { } p4Limit ? p4Limit.StartBytes : diskBytes;
        if (blocks.Any(b => b.Offset % 4096 != 0 || b.Offset + 4096 > p3Limit))
            throw new GizletException(GizletError.ImageBadLayout, "grow block outside the card");
        ExFatFormat.Parameters? exFatParams = null;
        IReadOnlyList<CardLayout.WriteExtent> extents = [];
        if (userData is { } p4)
        {
            exFatParams = ExFatFormat.Plan(p4.StartSector, p4.SectorCount);
            extents = ExFatFormat.FormatExtents(exFatParams);
        }
        if (extents.Any(e => e.Offset < image.Length || e.Offset % 4096 != 0 || e.Length <= 0 || e.Length % 4096 != 0
            || e.Offset + e.Length > diskBytes || (e.Data is not null && e.Data.Length != e.Length)))
        {
            throw new GizletException(GizletError.ImageBadLayout, "exFAT extent outside the card");
        }
        Fat16SelectionPatch? selectionPatch = null;
        if (!string.IsNullOrEmpty(boardSelection))
        {
            selectionPatch = Fat16Boot.TryCreateSelectionPatch(image, boardSelection);
        }
        return new CardPlan(image.Length, grown, blocks)
        {
            ClearHeadFirst = true,
            SelectionPatch = selectionPatch,
            Extents = extents,
            UserDataFreeBytes = exFatParams?.FreeDataBytes,
            UserDataTotalBytes = exFatParams?.TotalDataBytes,
        };
    }

    public static void CheckImage(Stream image, long expectedSize, string expectedSha256, long diskBytes, IProgress<(long Done, long Total)>? progress, CancellationToken cancellationToken)
    {
        if (image.Length != expectedSize) throw new GizletException(GizletError.ImageBadChecksum, $"{image.Length} bytes, expected {expectedSize}");
        if (image.Length > diskBytes) throw new GizletException(GizletError.ImageTooLarge, $"{image.Length} bytes on a {diskBytes}-byte card");
        image.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = image.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            done += read;
            progress?.Report((done, image.Length));
        }
        if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new GizletException(GizletError.ImageBadChecksum, "SHA-256");
        }
    }

    public static void Write(CardPlan plan, Stream image, IBlockDevice device, IProgress<(long Done, long Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var headSpan = PadLength(Math.Max(HeadBlockBytes, Math.Max(device.SectorSize, plan.Mbr.Length)), device.SectorSize);
        var headLength = (int)Math.Min(plan.ImageBytes, headSpan);
        var headPadded = PadLength(headLength, device.SectorSize);
        var head = new byte[headPadded];
        image.Position = 0;
        image.ReadExactly(head, 0, headLength);
        CardLayout.Overlay(head.AsSpan(0, headLength), 0, plan.Mbr, []);
        plan.SelectionPatch?.Apply(head.AsSpan(0, headPadded), 0);

        cancellationToken.ThrowIfCancellationRequested();
        if (plan.ClearHeadFirst)
        {
            device.Write(0, new byte[headPadded]);
            device.Flush();
        }

        var buffer = new byte[Chunk];
        long offset = headLength;
        while (offset < plan.ImageBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var limit = offset < Chunk ? Chunk - offset : Chunk;
            var length = Fill(image, buffer, Math.Min(plan.ImageBytes - offset, limit));
            var padded = Pad(buffer, length, device.SectorSize);
            plan.SelectionPatch?.Apply(buffer.AsSpan(0, padded), offset);
            device.Write(offset, buffer.AsSpan(0, padded));
            offset += length;
            progress?.Report((offset - headLength, plan.TotalBytes));
        }
        var done = plan.ImageBytes - headLength;
        foreach (var block in plan.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            device.Write(block.Offset, block.Data);
            if (block.Offset >= plan.ImageBytes) progress?.Report((done += 4096, plan.TotalBytes));
        }
        foreach (var extent in plan.Extents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (extent.Data is { } data)
            {
                for (var pos = 0; pos < data.Length;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var len = Math.Min(Chunk, data.Length - pos);
                    device.Write(extent.Offset + pos, data.AsSpan(pos, len));
                    pos += len;
                    progress?.Report((done += len, plan.TotalBytes));
                }
            }
            else
            {
                var zeroLen = (int)Math.Min(Chunk, extent.Length);
                Array.Clear(buffer, 0, zeroLen);
                for (long pos = 0; pos < extent.Length;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var len = (int)Math.Min(zeroLen, extent.Length - pos);
                    device.Write(extent.Offset + pos, buffer.AsSpan(0, len));
                    pos += len;
                    progress?.Report((done += len, plan.TotalBytes));
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        device.Flush();
        device.Write(0, head);
        device.Flush();
        progress?.Report((plan.TotalBytes, plan.TotalBytes));
    }

    /// <summary>Reads the card back and compares every written byte with the plan.</summary>
    public static void Verify(CardPlan plan, Stream image, IBlockDevice device, IProgress<(long Done, long Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var expected = new byte[Chunk];
        var actual = new byte[Chunk];
        long offset = 0;
        image.Position = 0;
        while (offset < plan.ImageBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Fill(image, expected, plan.ImageBytes - offset);
            CardLayout.Overlay(expected.AsSpan(0, length), offset, plan.Mbr, plan.Blocks);
            var padded = Pad(expected, length, device.SectorSize);
            plan.SelectionPatch?.Apply(expected.AsSpan(0, padded), offset);
            device.Read(offset, actual.AsSpan(0, padded));
            if (!actual.AsSpan(0, padded).SequenceEqual(expected.AsSpan(0, padded)))
            {
                var mismatch = FirstDifference(actual.AsSpan(0, padded), expected.AsSpan(0, padded));
                throw new GizletException(GizletError.DiskVerifyFailed, $"bytes {offset} to {offset + padded} differ") { Offset = offset + mismatch };
            }
            offset += length;
            progress?.Report((offset, plan.TotalBytes));
        }
        var done = plan.ImageBytes;
        var block = new byte[4096];
        // Verify in ascending offset order (keeping the last write per offset) so fake-capacity cards report their real cutoff first.
        var lastByOffset = new SortedDictionary<long, byte[]>();
        foreach (var written in plan.Blocks)
        {
            if (written.Offset >= plan.ImageBytes) lastByOffset[written.Offset] = written.Data;
        }
        foreach (var (blockOffset, expectedBlock) in lastByOffset)
        {
            cancellationToken.ThrowIfCancellationRequested();
            device.Read(blockOffset, block);
            if (!block.AsSpan().SequenceEqual(expectedBlock))
            {
                throw new GizletException(GizletError.DiskVerifyFailed, $"block at {blockOffset} differs") { Offset = blockOffset };
            }
            progress?.Report((done += 4096, plan.TotalBytes));
        }
        foreach (var extent in plan.Extents.OrderBy(e => e.Offset))
        {
            for (long pos = 0; pos < extent.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var len = (int)Math.Min(Chunk, extent.Length - pos);
                device.Read(extent.Offset + pos, actual.AsSpan(0, len));
                if (extent.Data is { } data)
                {
                    var expectedSlice = data.AsSpan((int)pos, len);
                    if (!actual.AsSpan(0, len).SequenceEqual(expectedSlice))
                    {
                        var mismatch = FirstDifference(actual.AsSpan(0, len), expectedSlice);
                        throw new GizletException(GizletError.DiskVerifyFailed, $"extent at {extent.Offset + pos} differs") { Offset = extent.Offset + pos + mismatch };
                    }
                }
                else
                {
                    var mismatch = actual.AsSpan(0, len).IndexOfAnyExcept((byte)0);
                    if (mismatch >= 0)
                    {
                        throw new GizletException(GizletError.DiskVerifyFailed, $"extent at {extent.Offset + pos} differs") { Offset = extent.Offset + pos + mismatch };
                    }
                }
                pos += len;
                progress?.Report((done += len, plan.TotalBytes));
            }
        }
    }

    static int FirstDifference(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected[i]) return i;
        }
        return 0;
    }

    static int Fill(Stream image, byte[] buffer, long remaining)
    {
        var want = (int)Math.Min(buffer.Length, remaining);
        image.ReadExactly(buffer, 0, want);
        return want;
    }

    static int PadLength(int length, int sectorSize) => (length + sectorSize - 1) / sectorSize * sectorSize;

    static int Pad(byte[] buffer, int length, int sectorSize)
    {
        var padded = PadLength(length, sectorSize);
        if (padded > length) Array.Clear(buffer, length, padded - length);
        return padded;
    }
}
