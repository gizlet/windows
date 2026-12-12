using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gizlet.Core.Packages;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Tests;

/// <summary>Zero-copy ZIP version patcher: deflate/stored, data descriptors, Unix modes, CRLF CHECKSUMS, 2,000-file coalescing, and no-op fast path.</summary>
public class PatchedZipTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static byte[] ReadAllChunked(PatchedZip patched, int chunkSize)
    {
        using var ms = new MemoryStream((int)patched.Size);
        long offset = 0;
        while (offset < patched.Size)
        {
            var take = (int)Math.Min(chunkSize, patched.Size - offset);
            var chunk = patched.ReadRange(offset, take);
            Assert.Equal(take, chunk.Length);
            ms.Write(chunk);
            offset += chunk.Length;
        }
        return ms.ToArray();
    }

    static uint Crc32(byte[] data)
    {
        var crc = 0xFFFF_FFFFU;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320U : crc >> 1;
        }
        return ~crc;
    }

    static byte[] DeflateRaw(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    static byte[] BuildCustomZip(params (string Name, byte[] Data, uint UnixMode, bool Deflate, bool DataDescriptor)[] items)
    {
        using var outStream = new MemoryStream();
        using var cdStream = new MemoryStream();

        static void U16(Stream s, ushort v)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
            s.Write(buf);
        }

        static void U32(Stream s, uint v)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
            s.Write(buf);
        }

        foreach (var (name, body, mode, useDeflate, useDd) in items)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var crc = Crc32(body);
            var comp = useDeflate ? DeflateRaw(body) : body;
            var method = (ushort)(useDeflate ? 8 : 0);
            var flags = (ushort)(useDd ? 0x0808 : 0x0800);
            var offset = (uint)outStream.Length;

            U32(outStream, 0x0403_4B50U);
            U16(outStream, 20);
            U16(outStream, flags);
            U16(outStream, method);
            U16(outStream, 0x1234);
            U16(outStream, 0x5678);
            U32(outStream, useDd ? 0U : crc);
            U32(outStream, useDd ? 0U : (uint)comp.Length);
            U32(outStream, useDd ? 0U : (uint)body.Length);
            U16(outStream, (ushort)nameBytes.Length);
            U16(outStream, 0);
            outStream.Write(nameBytes);
            outStream.Write(comp);
            if (useDd)
            {
                U32(outStream, 0x0807_4B50U);
                U32(outStream, crc);
                U32(outStream, (uint)comp.Length);
                U32(outStream, (uint)body.Length);
            }

            U32(cdStream, 0x0201_4B50U);
            U16(cdStream, 0x031E);
            U16(cdStream, 20);
            U16(cdStream, flags);
            U16(cdStream, method);
            U16(cdStream, 0x1234);
            U16(cdStream, 0x5678);
            U32(cdStream, crc);
            U32(cdStream, (uint)comp.Length);
            U32(cdStream, (uint)body.Length);
            U16(cdStream, (ushort)nameBytes.Length);
            U16(cdStream, 0);
            U16(cdStream, 0);
            U16(cdStream, 0);
            U16(cdStream, 0);
            U32(cdStream, mode << 16);
            U32(cdStream, offset);
            cdStream.Write(nameBytes);
        }

        var cdOffset = (uint)outStream.Length;
        var cdBytes = cdStream.ToArray();
        outStream.Write(cdBytes);
        U32(outStream, 0x0605_4B50U);
        U16(outStream, 0);
        U16(outStream, 0);
        U16(outStream, (ushort)items.Length);
        U16(outStream, (ushort)items.Length);
        U32(outStream, (uint)cdBytes.Length);
        U32(outStream, cdOffset);
        U16(outStream, 0);
        return outStream.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PatchesStoredAndDeflatedArchivesPreservingPermissionsAndNonAscii(bool useDeflate)
    {
        using var temp = new TempDirectory();
        var manifest = """{"schema":2,"kind":"app","id":"io.gizlet.snail","name":"火箭蜗牛 🚀","version":"0.1.0","runtime":1,"target":"aarch64-unknown-linux-gnu","tier":"lite","entry":"bin/game"}""";
        var manifestBytes = Encoding.UTF8.GetBytes(manifest);
        var binBytes = "#!/bin/sh\necho hi\n"u8.ToArray();
        var payload = Enumerable.Repeat((byte)0xAB, 4096).ToArray();
        var sums = $"{Convert.ToHexStringLower(SHA256.HashData(manifestBytes))}  manifest.json\n"
            + $"{Convert.ToHexStringLower(SHA256.HashData(binBytes))}  bin/game\n"
            + $"{Convert.ToHexStringLower(SHA256.HashData(payload))}  assets/data.bin\n";
        var raw = BuildCustomZip(
            ("manifest.json", manifestBytes, 0x81A4, useDeflate, false),
            ("bin/game", binBytes, 0x81ED, useDeflate, useDeflate),
            ("assets/data.bin", payload, 0x81A4, useDeflate, false),
            ("CHECKSUMS", Encoding.UTF8.GetBytes(sums), 0x81A4, useDeflate, false));
        var src = temp.Combine("src.gzl");
        await File.WriteAllBytesAsync(src, raw, Ct);

        var patched = PatchedZip.Open(src, "0.2.0-dev.5");
        Assert.True(patched.Patched);
        var bytes = ReadAllChunked(patched, 137);
        Assert.Equal(patched.Size, bytes.Length);
        Assert.Equal(patched.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));

        // Also verify async streaming matches byte-for-byte.
        using var streamed = new MemoryStream();
        long reported = 0;
        await patched.WriteRangeAsync(0, patched.Size, streamed, new Callback<long>(n => reported += n), Ct);
        Assert.Equal(patched.Size, reported);
        Assert.Equal(bytes, streamed.ToArray());

        var outPath = temp.Combine("out.gzl");
        await File.WriteAllBytesAsync(outPath, bytes, Ct);
        var parsedManifest = PackageReader.ReadManifest(outPath);
        Assert.Equal("0.2.0-dev.5", parsedManifest.Version);
        Assert.Equal("火箭蜗牛 🚀", parsedManifest.Name);

        using var archive = ZipFile.OpenRead(outPath);
        var gameEntry = archive.GetEntry("bin/game")!;
        Assert.Equal(unchecked((int)(0x81EDU << 16)), gameEntry.ExternalAttributes);
        using (var gs = gameEntry.Open())
        using (var gms = new MemoryStream())
        {
            await gs.CopyToAsync(gms, Ct);
            Assert.Equal(binBytes, gms.ToArray());
        }

        byte[] outManifestBytes;
        using (var ms = archive.GetEntry("manifest.json")!.Open())
        using (var mem = new MemoryStream())
        {
            await ms.CopyToAsync(mem, Ct);
            outManifestBytes = mem.ToArray();
        }
        using var doc = JsonDocument.Parse(outManifestBytes);
        Assert.Equal("0.2.0-dev.5", doc.RootElement.GetProperty("version").GetString());

        string outSums;
        using (var cs = archive.GetEntry("CHECKSUMS")!.Open())
        using (var sr = new StreamReader(cs, Encoding.UTF8))
        {
            outSums = await sr.ReadToEndAsync(Ct);
        }
        Assert.Contains($"{Convert.ToHexStringLower(SHA256.HashData(outManifestBytes))}  manifest.json\n", outSums, StringComparison.Ordinal);
        Assert.Contains($"{Convert.ToHexStringLower(SHA256.HashData(binBytes))}  bin/game\n", outSums, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoOpFastPathWhenVersionAlreadyMatches()
    {
        using var temp = new TempDirectory();
        var raw = new TestPackage { Id = "io.gizlet.noop", Version = "0.3.0-dev.12" }.Build();
        var src = temp.Combine("noop.gzl");
        await File.WriteAllBytesAsync(src, raw, Ct);

        var patched = PatchedZip.Open(src, "0.3.0-dev.12");
        Assert.False(patched.Patched);
        Assert.Equal(raw.Length, patched.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(raw)), patched.Sha256);
        Assert.Single(patched.Segments);
        Assert.Equal(raw, ReadAllChunked(patched, 111));
    }

    [Fact]
    public async Task CoalescesTwoThousandEntriesIntoMinimalSegments()
    {
        using var temp = new TempDirectory();
        var manifestBytes = Encoding.UTF8.GetBytes("""{"schema":2,"kind":"app","id":"io.gizlet.many","name":"Many","version":"0.1.0","runtime":1,"target":"aarch64-unknown-linux-gnu","tier":"lite","entry":"bin/game"}""");
        var binBytes = "#!/bin/sh\n"u8.ToArray();
        var entries = new List<(string, byte[], uint, bool, bool)>(2003)
        {
            ("manifest.json", manifestBytes, 0x81A4, false, false),
            ("bin/game", binBytes, 0x81ED, false, false),
        };
        var sums = new StringBuilder();
        sums.Append(Convert.ToHexStringLower(SHA256.HashData(manifestBytes))).Append("  manifest.json\n");
        sums.Append(Convert.ToHexStringLower(SHA256.HashData(binBytes))).Append("  bin/game\n");
        for (var i = 0; i < 2000; i++)
        {
            var data = Encoding.UTF8.GetBytes($"item-{i}");
            var name = $"assets/f{i}.txt";
            entries.Add((name, data, 0x81A4, false, false));
            sums.Append(Convert.ToHexStringLower(SHA256.HashData(data))).Append("  ").Append(name).Append('\n');
        }
        entries.Add(("CHECKSUMS", Encoding.UTF8.GetBytes(sums.ToString()), 0x81A4, false, false));

        var src = temp.Combine("many.gzl");
        await File.WriteAllBytesAsync(src, BuildCustomZip([.. entries]), Ct);

        var patched = PatchedZip.Open(src, "0.1.0-dev.2");
        Assert.True(patched.Patched);
        Assert.True(patched.Segments.Count <= 4, $"expected <= 4 segments, got {patched.Segments.Count}");
        var bytes = ReadAllChunked(patched, 65_536);
        Assert.Equal(patched.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));

        var outPath = temp.Combine("many-out.gzl");
        await File.WriteAllBytesAsync(outPath, bytes, Ct);
        Assert.Equal("0.1.0-dev.2", PackageReader.ReadManifest(outPath).Version);
        using var archive = ZipFile.OpenRead(outPath);
        Assert.Equal(2003, archive.Entries.Count);
    }

    [Fact]
    public async Task RewritesCrlfChecksumsCleanly()
    {
        using var temp = new TempDirectory();
        var manifestBytes = Encoding.UTF8.GetBytes("""{"schema":2,"kind":"app","id":"io.gizlet.crlf","name":"CRLF","version":"0.1.0","runtime":1,"target":"x86_64-pc-windows-msvc","tier":"full","entry":"bin/test.exe"}""");
        var binBytes = TestPackage.Pe(WindowsTarget.MachineAmd64);
        var crlfSums = $"{Convert.ToHexStringLower(SHA256.HashData(manifestBytes))}  manifest.json\r\n"
            + $"{Convert.ToHexStringLower(SHA256.HashData(binBytes))}  bin/test.exe\r\n";
        var src = temp.Combine("crlf.gzl");
        await File.WriteAllBytesAsync(src, BuildCustomZip(
            ("manifest.json", manifestBytes, 0x81A4, false, false),
            ("bin/test.exe", binBytes, 0x81A4, false, false),
            ("CHECKSUMS", Encoding.UTF8.GetBytes(crlfSums), 0x81A4, false, false)), Ct);

        var patched = PatchedZip.Open(src, "0.1.0-dev.8");
        var outPath = temp.Combine("crlf-out.gzl");
        await File.WriteAllBytesAsync(outPath, ReadAllChunked(patched, 128), Ct);
        using var archive = ZipFile.OpenRead(outPath);
        byte[] newManifest;
        using (var ms = archive.GetEntry("manifest.json")!.Open())
        using (var mem = new MemoryStream())
        {
            await ms.CopyToAsync(mem, Ct);
            newManifest = mem.ToArray();
        }
        using var cs = archive.GetEntry("CHECKSUMS")!.Open();
        using var sr = new StreamReader(cs, Encoding.UTF8);
        var outSums = await sr.ReadToEndAsync(Ct);
        Assert.Equal(
            $"{Convert.ToHexStringLower(SHA256.HashData(newManifest))}  manifest.json\r\n"
            + $"{Convert.ToHexStringLower(SHA256.HashData(binBytes))}  bin/test.exe\r\n",
            outSums);
    }
}
