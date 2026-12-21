using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Tests;

/// <summary>Builds <c>.gzl</c> packages for tests.</summary>
sealed class TestPackage
{
    public int Schema { get; set; } = 2;
    public string Id { get; set; } = "io.gizlet.test";
    public string Version { get; set; } = "1.0.0";
    public string Target { get; set; } = "x86_64-pc-windows-msvc";
    public string Kind { get; set; } = "app";
    public string Tier { get; set; } = "full";
    public string? Entry { get; set; } = "bin/test.exe";
    public string? Rootfs { get; set; }
    public string? Runner { get; set; }
    public IReadOnlyList<string>? Runtimes { get; set; }
    public string? Payload { get; set; }
    public IReadOnlyList<string>? Args { get; set; }
    public IReadOnlyList<string>? MountNames { get; set; }
    public string? Platform { get; set; }
    public IReadOnlyList<string>? Permissions { get; set; }
    public IReadOnlyList<ManifestAsset>? Assets { get; set; }
    public ushort Machine { get; set; } = WindowsTarget.MachineAmd64;
    public Dictionary<string, byte[]> Files { get; } = [];
    public List<string> Directories { get; } = [];
    public List<string> Unlisted { get; } = [];
    public Dictionary<string, string> WrongChecksums { get; } = [];
    public bool OmitChecksums { get; set; }
    public Dictionary<string, int> UnixModes { get; } = [];

    public static byte[] Pe(ushort machine, ushort characteristics = 0x0022)
    {
        var image = new byte[512];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), machine);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x80 + 22), characteristics);
        return image;
    }

    public string Manifest()
    {
        var obj = new System.Text.Json.Nodes.JsonObject
        {
            ["schema"] = Schema,
            ["kind"] = Kind,
            ["id"] = Id,
            ["name"] = "Test",
            ["names"] = new System.Text.Json.Nodes.JsonObject { ["zh-CN"] = "测试" },
            ["version"] = Version,
            ["runtime"] = 1,
            ["target"] = Target,
            ["tier"] = Tier,
            ["icon"] = "icon.png",
        };
        if (Entry is not null) obj["entry"] = Entry;
        if (Rootfs is not null) obj["rootfs"] = Rootfs;
        if (Runner is not null) obj["runner"] = Runner;
        if (Runtimes is not null) obj["runtimes"] = new System.Text.Json.Nodes.JsonArray(Runtimes.Select(r => (System.Text.Json.Nodes.JsonNode)r).ToArray());
        if (Payload is not null) obj["payload"] = Payload;
        if (Args is not null) obj["args"] = new System.Text.Json.Nodes.JsonArray(Args.Select(a => (System.Text.Json.Nodes.JsonNode)a).ToArray());
        if (MountNames is not null) obj["mount_names"] = new System.Text.Json.Nodes.JsonArray(MountNames.Select(m => (System.Text.Json.Nodes.JsonNode)m).ToArray());
        if (Platform is not null) obj["platform"] = Platform;
        if (Permissions is not null) obj["permissions"] = new System.Text.Json.Nodes.JsonArray(Permissions.Select(p => (System.Text.Json.Nodes.JsonNode)p).ToArray());
        if (Assets is not null)
        {
            obj["assets"] = new System.Text.Json.Nodes.JsonArray(Assets.Select(a => (System.Text.Json.Nodes.JsonNode)a.ToJsonObject(schema5: Schema >= 5)).ToArray());
        }
        return obj.ToJsonString();
    }

    public byte[] Build()
    {
        var files = new Dictionary<string, byte[]>(Files);
        files.TryAdd("manifest.json", Encoding.UTF8.GetBytes(Manifest()));
        if (Entry is { Length: > 0 } entry) files.TryAdd(entry, Pe(Machine));
        if (Rootfs is { Length: > 0 } rootfs) files.TryAdd(rootfs, [0x68, 0x73, 0x71, 0x73]);
        if (Payload is { Length: > 0 } payload) files.TryAdd(payload, [0x68, 0x73, 0x71, 0x73]);
        files.TryAdd("icon.png", [0x89, (byte)'P', (byte)'N', (byte)'G']);
        var checksums = new StringBuilder();
        foreach (var (path, data) in files)
        {
            if (Unlisted.Contains(path)) continue;
            var hash = WrongChecksums.TryGetValue(path, out var wrong) ? wrong : Convert.ToHexStringLower(SHA256.HashData(data));
            checksums.Append(hash).Append("  ").Append(path).Append('\n');
        }
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var dir in Directories)
            {
                var entryName = dir.EndsWith('/') ? dir : dir + "/";
                zip.CreateEntry(entryName);
            }
            foreach (var (path, data) in files) Add(zip, path, data);
            if (!OmitChecksums) Add(zip, "CHECKSUMS", Encoding.UTF8.GetBytes(checksums.ToString()));
        }
        return output.ToArray();
    }

    void Add(ZipArchive zip, string path, byte[] data)
    {
        var entry = zip.CreateEntry(path);
        if (UnixModes.TryGetValue(path, out var mode)) entry.ExternalAttributes = mode << 16;
        using var stream = entry.Open();
        stream.Write(data);
    }

    public string WriteTo(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Id}-{Version}-{Guid.NewGuid():N}.gzl");
        File.WriteAllBytes(path, Build());
        return path;
    }
}

/// <summary>Builds Schema 1 <c>.gzla</c> shared asset packs for tests.</summary>
sealed class TestAssetPack
{
    public int Schema { get; set; } = 1;
    public string Id { get; set; } = "io.gizlet.test";
    public string Name { get; set; } = "data";
    public string? Mount { get; set; } = "assets";
    public bool OmitMount { get; set; }
    public Dictionary<string, string>? ExtraMeta { get; set; }
    public Dictionary<string, byte[]> Files { get; } = [];
    public List<string> Directories { get; } = [];
    public bool OmitChecksums { get; set; }
    public bool OmitAssetJson { get; set; }
    public List<string> Unlisted { get; } = [];
    public Dictionary<string, string> WrongChecksums { get; } = [];
    public Dictionary<string, int> UnixModes { get; } = [];

    public byte[] Build()
    {
        var files = new Dictionary<string, byte[]>(Files);
        if (!OmitAssetJson)
        {
            var meta = new System.Text.Json.Nodes.JsonObject
            {
                ["schema"] = Schema,
                ["id"] = Id,
                ["name"] = Name,
            };
            if (!OmitMount && Mount is not null) meta["mount"] = Mount;
            if (ExtraMeta is not null)
            {
                foreach (var (k, v) in ExtraMeta) meta[k] = v;
            }
            files.TryAdd("asset.json", Encoding.UTF8.GetBytes(meta.ToJsonString()));
        }
        var checksums = new StringBuilder();
        foreach (var (path, data) in files)
        {
            if (Unlisted.Contains(path)) continue;
            var hash = WrongChecksums.TryGetValue(path, out var wrong) ? wrong : Convert.ToHexStringLower(SHA256.HashData(data));
            checksums.Append(hash).Append("  ").Append(path).Append('\n');
        }
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var dir in Directories)
            {
                var entryName = dir.EndsWith('/') ? dir : dir + "/";
                zip.CreateEntry(entryName);
            }
            foreach (var (path, data) in files)
            {
                var entry = zip.CreateEntry(path);
                if (UnixModes.TryGetValue(path, out var mode)) entry.ExternalAttributes = mode << 16;
                using var stream = entry.Open();
                stream.Write(data);
            }
            if (!OmitChecksums)
            {
                var sumsEntry = zip.CreateEntry("CHECKSUMS");
                using var stream = sumsEntry.Open();
                stream.Write(Encoding.UTF8.GetBytes(checksums.ToString()));
            }
        }
        return output.ToArray();
    }

    public (string Path, ManifestAsset Declared) WriteTo(string directory, string? fileName = null)
    {
        Directory.CreateDirectory(directory);
        var bytes = Build();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = System.IO.Path.Combine(directory, fileName ?? PackageManifest.AssetFileName(Id, Name));
        File.WriteAllBytes(path, bytes);
        return (path, new ManifestAsset(Name, OmitMount ? "" : (Mount ?? ""), bytes.Length, sha));
    }
}

sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gizlet-tests-" + Guid.NewGuid().ToString("N"));

    public TempDirectory() => Directory.CreateDirectory(Path);

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            PackageReader.SafeDeleteDirectory(Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static class Fixtures
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    public static string Text(string name) => File.ReadAllText(Path(name));
    public static byte[] Bytes(string name) => File.ReadAllBytes(Path(name));
}
