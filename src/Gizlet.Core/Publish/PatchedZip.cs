using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gizlet.Core.Publish;

/// <summary>
/// Zero-copy client-side ZIP version patcher for <c>.gzl</c> packages.
/// Reads only EOCD, Central Directory, <c>manifest.json</c> and <c>CHECKSUMS</c>. When
/// <c>manifest.json</c>'s <c>version</c> differs from <c>targetVersion</c>, builds a small tail
/// buffer with stored replacements for <c>manifest.json</c> and <c>CHECKSUMS</c>, a rebuilt
/// Central Directory and EOCD, while referencing all unchanged entries as coalesced byte ranges of
/// the original file on disk (preserving compressed payloads, data descriptors, Unix permissions
/// and timestamps byte-for-byte). Thread-safe for concurrent part uploads.
/// </summary>
public sealed class PatchedZip
{
    public readonly record struct Segment(bool IsFile, long Offset, long Length);

    const uint EocdSig = 0x0605_4B50U;
    const uint CentralSig = 0x0201_4B50U;
    const uint LocalSig = 0x0403_4B50U;
    const int MaxMetaBytes = 4 << 20;
    const int MaxEntries = 20_000;
    const int MaxCdBytes = 8 << 20;

    static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static readonly uint[] Crc32Table = BuildCrc32Table();

    readonly byte[] tail;

    PatchedZip(string sourcePath, long size, string sha256, bool patched, string targetVersion, Segment[] segments, byte[] tail)
    {
        SourcePath = sourcePath;
        Size = size;
        Sha256 = sha256;
        Patched = patched;
        TargetVersion = targetVersion;
        Segments = segments;
        this.tail = tail;
    }

    public string SourcePath { get; }
    public long Size { get; }
    public string Sha256 { get; }
    public bool Patched { get; }
    public string TargetVersion { get; }
    public IReadOnlyList<Segment> Segments { get; }

    sealed class RawEntry
    {
        public required int OriginalIndex { get; init; }
        public required string Name { get; init; }
        public required byte[] Record { get; init; }
        public required ushort MadeBy { get; init; }
        public required ushort Flags { get; init; }
        public required ushort Method { get; init; }
        public required ushort Time { get; init; }
        public required ushort Date { get; init; }
        public required uint Crc { get; init; }
        public required uint Compressed { get; init; }
        public required uint Uncompressed { get; init; }
        public required uint External { get; init; }
        public required uint Offset { get; init; }
    }

    /// <summary>
    /// Reads and validates root <c>asset.json</c> (Schema 1) from a <c>.gzla</c> archive directly via
    /// its EOCD and Central Directory without unpacking payload entries.
    /// </summary>
    public static Packages.AssetPackMeta ReadAssetMeta(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var fileName = Path.GetFileName(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        var (entries, dirOffset, _) = ParseDirectory(file, fileName);
        RawEntry? metaEntry = null;
        foreach (var e in entries)
        {
            if (string.Equals(e.Name, "asset.json", StringComparison.Ordinal))
            {
                if (metaEntry is not null) throw new InvalidDataException($"{fileName}: has duplicate asset.json");
                metaEntry = e;
            }
        }
        if (metaEntry is null) throw new InvalidDataException($"{fileName}: has no asset.json");
        var metaBytes = ReadEntryBytes(file, metaEntry, dirOffset, fileName);
        try
        {
            return Packages.AssetPackMeta.Parse(metaBytes);
        }
        catch (GizletException e)
        {
            throw new InvalidDataException($"{fileName}: {e.Detail}", e);
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/>, stamps <paramref name="targetVersion"/> (and, when
    /// <paramref name="resolvedAssets"/> is non-empty, <c>schema = 4</c>, default <c>kind = "app"</c>,
    /// and <c>assets</c>) into <c>manifest.json</c> and <c>CHECKSUMS</c> if needed, and computes the
    /// final SHA-256 by streaming the virtual segment list without copying the archive.
    /// </summary>
    public static PatchedZip Open(string path, string targetVersion, IReadOnlyList<Packages.ManifestAsset>? resolvedAssets = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(targetVersion);
        var fileName = Path.GetFileName(path);

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        var fileSize = file.Length;
        var (entries, dirOffset, cdLength) = ParseDirectory(file, fileName);

        RawEntry? manifestEntry = null;
        RawEntry? checksumsEntry = null;
        foreach (var e in entries)
        {
            if (string.Equals(e.Name, "manifest.json", StringComparison.Ordinal))
            {
                if (manifestEntry is not null) throw new InvalidDataException($"{fileName}: has duplicate manifest.json");
                manifestEntry = e;
            }
            else if (string.Equals(e.Name, "CHECKSUMS", StringComparison.Ordinal))
            {
                if (checksumsEntry is not null) throw new InvalidDataException($"{fileName}: has duplicate CHECKSUMS");
                checksumsEntry = e;
            }
        }
        if (manifestEntry is null) throw new InvalidDataException($"{fileName}: has no manifest.json");
        if (checksumsEntry is null) throw new InvalidDataException($"{fileName}: has no CHECKSUMS");

        var manifestBytes = ReadEntryBytes(file, manifestEntry, dirOffset, fileName);
        JsonObject manifestObj;
        try
        {
            manifestObj = JsonNode.Parse(manifestBytes)?.AsObject()
                ?? throw new InvalidDataException($"{fileName}: manifest.json is not a JSON object");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException($"{fileName}: manifest.json is invalid JSON: {e.Message}", e);
        }

        var hasResolvedAssets = resolvedAssets is { Count: > 0 };
        if (hasResolvedAssets)
        {
            var existingKind = manifestObj["kind"]?.GetValueKind() == JsonValueKind.String
                ? manifestObj["kind"]!.GetValue<string>()
                : null;
            if (string.Equals(existingKind, "runtime", StringComparison.Ordinal))
                throw new InvalidDataException($"{fileName}: runtime packages cannot declare schema 4 assets");
        }

        var currentVersion = manifestObj["version"]?.GetValueKind() == JsonValueKind.String
            ? manifestObj["version"]!.GetValue<string>()
            : null;
        var assetsUpToDate = !hasResolvedAssets || AssetsAlreadyMatch(manifestObj, resolvedAssets!);
        if (string.Equals(currentVersion, targetVersion, StringComparison.Ordinal) && assetsUpToDate)
        {
            var noopSegments = new[] { new Segment(true, 0, fileSize) };
            var noopSha = ComputeSha256(file, noopSegments, []);
            return new PatchedZip(path, fileSize, noopSha, false, targetVersion, noopSegments, []);
        }

        manifestObj["version"] = targetVersion;
        if (hasResolvedAssets)
        {
            manifestObj["schema"] = 4;
            var existingKind = manifestObj["kind"]?.GetValueKind() == JsonValueKind.String
                ? manifestObj["kind"]!.GetValue<string>()
                : null;
            if (string.IsNullOrEmpty(existingKind)) manifestObj["kind"] = "app";
            manifestObj["assets"] = new JsonArray(resolvedAssets!.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name,
                ["mount"] = a.Mount,
                ["sha256"] = a.Sha256.ToLowerInvariant(),
                ["size"] = a.Size,
            }).ToArray());
        }
        var newManifestBytes = Encoding.UTF8.GetBytes(manifestObj.ToJsonString(ManifestJsonOptions) + "\n");
        var newManifestSha = Convert.ToHexStringLower(SHA256.HashData(newManifestBytes));

        var checksumsBytes = ReadEntryBytes(file, checksumsEntry, dirOffset, fileName);
        var checksumsText = Encoding.UTF8.GetString(checksumsBytes);
        var newChecksumsBytes = RewriteChecksums(checksumsText, newManifestSha, fileName);

        // Sort entries by local-header offset to compute exact raw byte spans (including any data descriptors).
        var byOffset = entries.OrderBy(e => e.Offset).ToList();
        var segments = new List<Segment>();
        var newOffsets = new Dictionary<int, uint>(entries.Count);
        long cursor = 0;

        for (var i = 0; i < byOffset.Count; i++)
        {
            var entry = byOffset[i];
            long start = entry.Offset;
            long end = i + 1 < byOffset.Count ? byOffset[i + 1].Offset : dirOffset;
            if (start >= dirOffset || end <= start)
            {
                throw new InvalidDataException($"{fileName}: has overlapping or out-of-order ZIP entries");
            }
            if (ReferenceEquals(entry, manifestEntry) || ReferenceEquals(entry, checksumsEntry))
            {
                continue;
            }
            if (cursor > uint.MaxValue) throw new InvalidDataException($"{fileName}: patched archive exceeds 4 GiB ZIP32 limit");
            newOffsets[entry.OriginalIndex] = (uint)cursor;
            var spanLen = end - start;
            if (segments.Count > 0 && segments[^1].IsFile && segments[^1].Offset + segments[^1].Length == start)
            {
                var prev = segments[^1];
                segments[^1] = prev with { Length = prev.Length + spanLen };
            }
            else
            {
                segments.Add(new Segment(true, start, spanLen));
            }
            cursor += spanLen;
        }

        using var tailStream = new MemoryStream(newManifestBytes.Length + newChecksumsBytes.Length + cdLength + 256);

        if (cursor > uint.MaxValue) throw new InvalidDataException($"{fileName}: patched archive exceeds 4 GiB ZIP32 limit");
        var manifestNewOffset = (uint)cursor;
        var manifestCd = WriteStoredLocalAndBuildCd(tailStream, "manifest.json", newManifestBytes, manifestEntry, manifestNewOffset);
        cursor += tailStream.Length;

        if (cursor > uint.MaxValue) throw new InvalidDataException($"{fileName}: patched archive exceeds 4 GiB ZIP32 limit");
        var checksumsNewOffset = (uint)cursor;
        var beforeChecksums = tailStream.Length;
        var checksumsCd = WriteStoredLocalAndBuildCd(tailStream, "CHECKSUMS", newChecksumsBytes, checksumsEntry, checksumsNewOffset);
        cursor += tailStream.Length - beforeChecksums;

        if (cursor > uint.MaxValue) throw new InvalidDataException($"{fileName}: patched archive exceeds 4 GiB ZIP32 limit");
        var newCdOffset = (uint)cursor;
        var cdStart = tailStream.Length;

        foreach (var entry in entries)
        {
            if (ReferenceEquals(entry, manifestEntry))
            {
                tailStream.Write(manifestCd);
            }
            else if (ReferenceEquals(entry, checksumsEntry))
            {
                tailStream.Write(checksumsCd);
            }
            else
            {
                var patchedRec = (byte[])entry.Record.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(patchedRec.AsSpan(42, 4), newOffsets[entry.OriginalIndex]);
                tailStream.Write(patchedRec);
            }
        }

        var newCdSize = tailStream.Length - cdStart;
        if (newCdSize > uint.MaxValue) throw new InvalidDataException($"{fileName}: central directory exceeds ZIP32 limit");

        Span<byte> newEocd = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(newEocd.Slice(0, 4), EocdSig);
        BinaryPrimitives.WriteUInt16LittleEndian(newEocd.Slice(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(newEocd.Slice(6, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(newEocd.Slice(8, 2), (ushort)entries.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(newEocd.Slice(10, 2), (ushort)entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(newEocd.Slice(12, 4), (uint)newCdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(newEocd.Slice(16, 4), newCdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(newEocd.Slice(20, 2), 0);
        tailStream.Write(newEocd);

        var tailBytes = tailStream.ToArray();
        segments.Add(new Segment(false, 0, tailBytes.Length));
        var finalSize = segments.Sum(s => s.Length);
        var segmentArray = segments.ToArray();
        var sha = ComputeSha256(file, segmentArray, tailBytes);
        return new PatchedZip(path, finalSize, sha, true, targetVersion, segmentArray, tailBytes);
    }

    /// <summary>Reads <paramref name="length"/> bytes starting at <paramref name="offset"/> into a new buffer.</summary>
    public byte[] ReadRange(long offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset + length > Size) throw new ArgumentOutOfRangeException(nameof(length), "range exceeds patched archive size");
        var result = new byte[length];
        if (length == 0) return result;

        FileStream? file = null;
        try
        {
            long pos = 0;
            var remaining = length;
            var cursor = offset;
            var destOffset = 0;
            foreach (var seg in Segments)
            {
                if (remaining == 0) break;
                var segEnd = pos + seg.Length;
                if (cursor >= segEnd)
                {
                    pos = segEnd;
                    continue;
                }
                var inSegOffset = cursor - pos;
                var take = (int)Math.Min(remaining, seg.Length - inSegOffset);
                if (seg.IsFile)
                {
                    file ??= new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
                    file.Position = seg.Offset + inSegOffset;
                    file.ReadExactly(result, destOffset, take);
                }
                else
                {
                    Buffer.BlockCopy(tail, (int)(seg.Offset + inSegOffset), result, destOffset, take);
                }
                destOffset += take;
                cursor += take;
                remaining -= take;
                pos = segEnd;
            }
            if (remaining != 0) throw new IOException($"{SourcePath}: virtual archive ended {remaining} bytes early");
            return result;
        }
        finally
        {
            file?.Dispose();
        }
    }

    /// <summary>Streams <paramref name="length"/> bytes from <paramref name="offset"/> to <paramref name="destination"/>.</summary>
    public async Task WriteRangeAsync(long offset, long length, Stream destination, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset + length > Size) throw new ArgumentOutOfRangeException(nameof(length), "range exceeds patched archive size");
        if (length == 0) return;

        FileStream? file = null;
        byte[]? buffer = null;
        try
        {
            long pos = 0;
            long remaining = length;
            var cursor = offset;
            foreach (var seg in Segments)
            {
                if (remaining == 0) break;
                var segEnd = pos + seg.Length;
                if (cursor >= segEnd)
                {
                    pos = segEnd;
                    continue;
                }
                var inSegOffset = cursor - pos;
                var take = Math.Min(remaining, seg.Length - inSegOffset);
                if (seg.IsFile)
                {
                    file ??= new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    buffer ??= new byte[1 << 16];
                    file.Position = seg.Offset + inSegOffset;
                    var left = take;
                    while (left > 0)
                    {
                        var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
                        if (read == 0) throw new IOException($"{SourcePath} ended {left} bytes early");
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        left -= read;
                        progress?.Report(read);
                    }
                }
                else
                {
                    var tailOffset = (int)(seg.Offset + inSegOffset);
                    var left = (int)take;
                    while (left > 0)
                    {
                        var chunk = Math.Min(left, 1 << 16);
                        await destination.WriteAsync(tail.AsMemory(tailOffset, chunk), cancellationToken).ConfigureAwait(false);
                        tailOffset += chunk;
                        left -= chunk;
                        progress?.Report(chunk);
                    }
                }
                cursor += take;
                remaining -= take;
                pos = segEnd;
            }
            if (remaining != 0) throw new IOException($"{SourcePath}: virtual archive ended {remaining} bytes early");
        }
        finally
        {
            if (file is not null) await file.DisposeAsync().ConfigureAwait(false);
        }
    }

    static (List<RawEntry> Entries, uint DirOffset, int CdLength) ParseDirectory(FileStream file, string fileName)
    {
        var fileSize = file.Length;
        if (fileSize < 22) throw new InvalidDataException($"{fileName}: not a ZIP archive");

        var tailLen = (int)Math.Min(fileSize, 65_557);
        var tailSlice = new byte[tailLen];
        file.Position = fileSize - tailLen;
        file.ReadExactly(tailSlice);

        var eocdPos = -1;
        for (var i = tailLen - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tailSlice.AsSpan(i, 4)) == EocdSig
                && i + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tailSlice.AsSpan(i + 20, 2)) == tailLen)
            {
                eocdPos = i;
                break;
            }
        }
        if (eocdPos < 0) throw new InvalidDataException($"{fileName}: not a ZIP archive");

        var eocd = tailSlice.AsSpan(eocdPos);
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(eocd.Slice(4, 2));
        var cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd.Slice(6, 2));
        var countDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd.Slice(8, 2));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(eocd.Slice(10, 2));
        var dirSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd.Slice(12, 4));
        var dirOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd.Slice(16, 4));

        if (disk != 0 || cdDisk != 0 || countDisk != count)
            throw new InvalidDataException($"{fileName}: spans several disks");
        if (count == 0xFFFF || dirSize == 0xFFFF_FFFFU || dirOffset == 0xFFFF_FFFFU)
            throw new InvalidDataException($"{fileName}: uses ZIP64, which is not supported");
        var eocdAbs = fileSize - tailLen + eocdPos;
        if (count > MaxEntries) throw new InvalidDataException($"{fileName}: has more than {MaxEntries} files");
        if (dirSize > MaxCdBytes || (long)dirOffset + dirSize > eocdAbs)
            throw new InvalidDataException($"{fileName}: has a damaged central directory");

        var cd = new byte[dirSize];
        file.Position = dirOffset;
        file.ReadExactly(cd);

        var entries = new List<RawEntry>(count);
        var pos = 0;
        for (var i = 0; i < count; i++)
        {
            if (pos + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos, 4)) != CentralSig)
                throw new InvalidDataException($"{fileName}: has a damaged central directory");
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28, 2));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30, 2));
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32, 2));
            var recLen = 46 + nameLen + extraLen + commentLen;
            if (pos + recLen > cd.Length) throw new InvalidDataException($"{fileName}: has a damaged central directory");

            var name = Encoding.UTF8.GetString(cd, pos + 46, nameLen);
            var rec = new byte[recLen];
            Buffer.BlockCopy(cd, pos, rec, 0, recLen);
            entries.Add(new RawEntry
            {
                OriginalIndex = i,
                Name = name,
                Record = rec,
                MadeBy = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 4, 2)),
                Flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 8, 2)),
                Method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 10, 2)),
                Time = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 12, 2)),
                Date = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 14, 2)),
                Crc = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 16, 4)),
                Compressed = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 20, 4)),
                Uncompressed = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 24, 4)),
                External = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 38, 4)),
                Offset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 42, 4)),
            });
            pos += recLen;
        }
        if (pos != cd.Length) throw new InvalidDataException($"{fileName}: has trailing bytes in central directory");
        return (entries, dirOffset, cd.Length);
    }

    static bool AssetsAlreadyMatch(JsonObject manifestObj, IReadOnlyList<Packages.ManifestAsset> expected)
    {
        if (manifestObj["schema"] is not JsonValue sv || !sv.TryGetValue<int>(out var schema) || schema != 4)
            return false;
        if (manifestObj["kind"]?.GetValueKind() != JsonValueKind.String || string.IsNullOrEmpty(manifestObj["kind"]!.GetValue<string>()))
            return false;
        if (manifestObj["assets"] is not JsonArray arr || arr.Count != expected.Count)
            return false;
        for (var i = 0; i < expected.Count; i++)
        {
            if (arr[i] is not JsonObject obj) return false;
            var exp = expected[i];
            var name = obj["name"]?.GetValueKind() == JsonValueKind.String ? obj["name"]!.GetValue<string>() : null;
            var mount = obj["mount"]?.GetValueKind() == JsonValueKind.String ? obj["mount"]!.GetValue<string>() : null;
            var sha = obj["sha256"]?.GetValueKind() == JsonValueKind.String ? obj["sha256"]!.GetValue<string>() : null;
            if (obj["size"] is not JsonValue szVal || !szVal.TryGetValue<long>(out var size)) return false;
            if (!string.Equals(name, exp.Name, StringComparison.Ordinal)
                || !string.Equals(mount, exp.Mount, StringComparison.Ordinal)
                || !string.Equals(sha, exp.Sha256.ToLowerInvariant(), StringComparison.Ordinal)
                || size != exp.Size)
            {
                return false;
            }
        }
        return true;
    }

    static byte[] ReadEntryBytes(FileStream file, RawEntry entry, long dirOffset, string fileName)
    {
        if (entry.Uncompressed > MaxMetaBytes || entry.Compressed > MaxMetaBytes)
        {
            throw new InvalidDataException($"{fileName}: {entry.Name} exceeds {MaxMetaBytes} bytes");
        }
        if (entry.Offset + 30L > dirOffset) throw new InvalidDataException($"{fileName}: damaged local header for {entry.Name}");
        Span<byte> local = stackalloc byte[30];
        file.Position = entry.Offset;
        file.ReadExactly(local);
        if (BinaryPrimitives.ReadUInt32LittleEndian(local.Slice(0, 4)) != LocalSig)
        {
            throw new InvalidDataException($"{fileName}: damaged local header for {entry.Name}");
        }
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(local.Slice(26, 2));
        var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(local.Slice(28, 2));
        var dataStart = (long)entry.Offset + 30 + nameLen + extraLen;
        if (dataStart + entry.Compressed > dirOffset)
        {
            throw new InvalidDataException($"{fileName}: {entry.Name} payload overflows central directory");
        }
        var raw = new byte[entry.Compressed];
        file.Position = dataStart;
        file.ReadExactly(raw);

        byte[] decoded;
        if (entry.Method == 0)
        {
            decoded = raw;
        }
        else if (entry.Method == 8)
        {
            using var input = new MemoryStream(raw, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream((int)entry.Uncompressed);
            var chunk = new byte[16_384];
            int read;
            while ((read = deflate.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (output.Length + read > MaxMetaBytes)
                {
                    throw new InvalidDataException($"{fileName}: {entry.Name} expands beyond {MaxMetaBytes} bytes");
                }
                output.Write(chunk, 0, read);
            }
            decoded = output.ToArray();
        }
        else
        {
            throw new InvalidDataException($"{fileName}: compresses {entry.Name} with unsupported method {entry.Method}");
        }

        if (decoded.Length != entry.Uncompressed || Crc32(decoded) != entry.Crc)
        {
            throw new InvalidDataException($"{fileName}: has a damaged {entry.Name}");
        }
        return decoded;
    }

    static byte[] RewriteChecksums(string text, string manifestSha256, string fileName)
    {
        var lines = text.Split('\n');
        var replaced = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var hasCr = line.EndsWith('\r');
            var body = hasCr ? line[..^1] : line;
            if (body.Length == 64 + 2 + "manifest.json".Length
                && IsHex(body.AsSpan(0, 64))
                && (body.AsSpan(64, 2).SequenceEqual("  ") || body.AsSpan(64, 2).SequenceEqual(" *"))
                && body.AsSpan(66).SequenceEqual("manifest.json"))
            {
                replaced++;
                lines[i] = $"{manifestSha256}{body[64..66]}manifest.json{(hasCr ? "\r" : "")}";
            }
        }
        if (replaced != 1)
        {
            throw new InvalidDataException($"{fileName}: CHECKSUMS must contain exactly one manifest.json entry");
        }
        return Encoding.UTF8.GetBytes(string.Join('\n', lines));
    }

    static bool IsHex(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
        {
            if (!(char.IsAsciiDigit(c) || c is >= 'a' and <= 'f' || c is >= 'A' and <= 'F')) return false;
        }
        return true;
    }

    static byte[] WriteStoredLocalAndBuildCd(Stream localOut, string name, byte[] data, RawEntry template, uint localOffset)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var crc = Crc32(data);
        var size = (uint)data.Length;
        const ushort flags = 0x0800; // UTF-8 filename, no data descriptor

        Span<byte> local = stackalloc byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(local.Slice(0, 4), LocalSig);
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(4, 2), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(6, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(8, 2), 0); // stored
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(10, 2), template.Time);
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(12, 2), template.Date);
        BinaryPrimitives.WriteUInt32LittleEndian(local.Slice(14, 4), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(local.Slice(18, 4), size);
        BinaryPrimitives.WriteUInt32LittleEndian(local.Slice(22, 4), size);
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(26, 2), (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(local.Slice(28, 2), 0);
        localOut.Write(local);
        localOut.Write(nameBytes);
        localOut.Write(data);

        var cd = new byte[46 + nameBytes.Length];
        var span = cd.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), CentralSig);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), template.MadeBy);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6, 2), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(10, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(12, 2), template.Time);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(14, 2), template.Date);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), size);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), size);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28, 2), (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(30, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(36, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(38, 4), template.External);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(42, 4), localOffset);
        nameBytes.CopyTo(span.Slice(46));
        return cd;
    }

    static string ComputeSha256(FileStream file, IReadOnlyList<Segment> segments, byte[] tailBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        foreach (var seg in segments)
        {
            if (seg.IsFile)
            {
                file.Position = seg.Offset;
                var left = seg.Length;
                while (left > 0)
                {
                    var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (read == 0) throw new EndOfStreamException("source file ended early while hashing");
                    hash.AppendData(buffer, 0, read);
                    left -= read;
                }
            }
            else
            {
                hash.AppendData(tailBytes, (int)seg.Offset, (int)seg.Length);
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB8_8320U : c >> 1;
            table[i] = c;
        }
        return table;
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFU;
        foreach (var b in data) crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
