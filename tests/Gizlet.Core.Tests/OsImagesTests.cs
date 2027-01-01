using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Flash;
using Gizlet.Core.Signing;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Gizlet.Core.Tests;

/// <summary>Official images are pinned to the active site and its permitted download endpoint.</summary>
public class OsImagesTests
{
    sealed class Server(Func<Uri, HttpResponseMessage?> answer, bool refuseRanges = false, Action<HttpRequestMessage>? redirect = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            redirect?.Invoke(request);
            if (refuseRanges && request.Headers.Range is not null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { RequestMessage = request });
            var response = answer(uri) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    static HttpResponseMessage Ok(byte[] body, Uri? servedFrom = null) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(body),
        RequestMessage = servedFrom is null ? null : new HttpRequestMessage(HttpMethod.Get, servedFrom),
    };

    static OsImages Images(string manifestHost, Uri? redirectManifestTo = null)
    {
        var api = new Uri("https://gizlet.io/api/");
        var latest = $$"""{"tag":"v0.4.4","manifest_url":"https://{{manifestHost}}/assets/releases/v0.4.4/manifest.json","signature_url":"https://{{manifestHost}}/assets/releases/v0.4.4/manifest.json.sig"}""";
        var server = new Server(uri => uri.AbsolutePath switch
        {
            "/api/v1/os/releases/latest" => Ok(Encoding.UTF8.GetBytes(latest)),
            "/assets/releases/v0.4.4/manifest.json" => Ok(Fixtures.Bytes("os-v0.4.4-manifest.json"), redirectManifestTo),
            "/assets/releases/v0.4.4/manifest.json.sig" => Ok(Fixtures.Bytes("os-v0.4.4-manifest.json.sig")),
            _ => null,
        });
        return new OsImages(new HttpClient(server), SshPublicKey.Parse(OsImages.ReleaseKey), Path.GetTempPath(), api);
    }

    [Fact]
    public async Task FindsTheSignedLatestRelease()
    {
        var release = await Images("gizlet.io").LatestAsync();
        Assert.Equal("v0.4.4", release.Tag);
        Assert.Equal("https://gizlet.io/assets/releases/v0.4.4/boards/gameconsole/r36s/gizlet-os-r36s.img.gz", release.Image.ToString());
    }

    [Fact]
    public async Task RefusesASignedManifestFromAnotherHost()
    {
        var error = await Assert.ThrowsAsync<GizletException>(() => Images("evil.example").LatestAsync());
        Assert.Equal(GizletError.SignatureInvalid, error.Error);
    }

    [Fact]
    public async Task RefusesARedirectAwayFromTheServer()
    {
        var error = await Assert.ThrowsAsync<GizletException>(() =>
            Images("gizlet.io", new Uri("https://evil.example/assets/releases/v0.4.4/manifest.json")).LatestAsync());
        Assert.Equal(GizletError.SignatureInvalid, error.Error);
    }

    /// <summary>A release that signs its image's digest, served by a stub Gizlet server.</summary>
    static OsImages Signed(string directory, string sums, byte[]? image = null, bool refuseRanges = false,
        string origin = "https://gizlet.io", Action<HttpRequestMessage>? redirect = null)
    {
        var server = new Server(uri => uri.AbsolutePath switch
        {
            "/api/v1/os/releases/latest" => Ok(Encoding.UTF8.GetBytes("""{"tag":"v9.9.9","manifest_url":"https://gizlet.io/assets/releases/v9.9.9/manifest.json","signature_url":"https://gizlet.io/assets/releases/v9.9.9/manifest.json.sig"}""")),
            "/assets/releases/v9.9.9/manifest.json" => Ok(Fixtures.Bytes("os-v9.9.9-manifest.json")),
            "/assets/releases/v9.9.9/manifest.json.sig" => Ok(Fixtures.Bytes("os-v9.9.9-manifest.json.sig")),
            "/assets/releases/v9.9.9/boards/gameconsole/r36s/SHA256SUMS" => Ok(Encoding.ASCII.GetBytes(sums)),
            "/assets/releases/v9.9.9/boards/gameconsole/r36s/gizlet-os-r36s.img.gz" => Ok(image ?? Fixtures.Bytes("os-v9.9.9-image.img.gz")),
            _ => null,
        }, refuseRanges, redirect);
        return new OsImages(new HttpClient(server), SshPublicKey.Parse(Fixtures.Text("test-os-key.pub")), directory, new Uri($"{origin}/api/"));
    }

    static string Sums(byte[] image) => $"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(image))}  gizlet-os-r36s.img.gz\n";

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "?token=1797242700-rand-0-0123456789abcdef")]
    [InlineData(false, "?t=1797242700&sign=AbC_123+x/y%3D")]
    [InlineData(true, "?token=1797242700-rand-0-0123456789abcdef")]
    public async Task OnlyGizletCcReleaseFilesOptInToCdnDeliveryAndKeepTheirSignedChecks(bool corrupt, string query)
    {
        using var temp = new TempDirectory();
        var image = Fixtures.Bytes("os-v9.9.9-image.img.gz").ToArray();
        var sums = Sums(image);
        if (corrupt) image[^5] ^= 1;
        var files = new List<string>();
        var images = Signed(temp.Path, sums, image, origin: "https://gizlet.cc", redirect: request =>
        {
            var url = request.RequestUri!;
            Assert.Equal("gizlet.cc", url.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            if (url.AbsolutePath == "/api/v1/os/releases/latest")
            {
                Assert.False(request.Headers.Contains("X-Gizlet-Download-Redirect"));
                return;
            }
            Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Gizlet-Download-Redirect")));
            files.Add(url.Segments[^1]);
            request.RequestUri = new Uri($"https://dl.gizway.com:443{url.AbsolutePath}{query}");
        });
        var release = await images.LatestAsync();
        Assert.Equal("gizlet.cc", release.Image.Host);
        if (corrupt)
        {
            var error = await Assert.ThrowsAsync<GizletException>(() => images.DownloadAsync(release));
            Assert.Equal(GizletError.ImageBadChecksum, error.Error);
        }
        else
        {
            Assert.True((await images.DownloadAsync(release)).Official);
        }
        Assert.Equal(["manifest.json", "manifest.json.sig", "SHA256SUMS", "gizlet-os-r36s.img.gz"], files);
    }

    [Theory]
    [InlineData("https://gizlet.io", "https://dl.gizway.com")]
    [InlineData("https://gizlet.cc:8443", "https://dl.gizway.com")]
    [InlineData("https://mirror.example", "https://dl.gizway.com")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com.example")]
    [InlineData("https://gizlet.cc", "http://dl.gizway.com")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com:8443")]
    [InlineData("https://gizlet.cc", "https://user@dl.gizway.com")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", "?")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", "?token=abc?extra")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", "?token=abc#fragment")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", "?token=abc def")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", "?token=%ZZ")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", "#fragment")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", ".other")]
    [InlineData("https://gizlet.cc", "https://dl.gizway.com", ".other?token=1")]
    public async Task RefusesUnexpectedCdnOriginsAndPathChanges(string origin, string target, string suffix = "")
    {
        using var temp = new TempDirectory();
        var images = Signed(temp.Path, "", origin: origin, redirect: request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.StartsWith("/assets/", StringComparison.Ordinal)) return;
            Assert.Equal(origin == "https://gizlet.cc", request.Headers.Contains("X-Gizlet-Download-Redirect"));
            request.RequestUri = new Uri($"{target}{path}{suffix}");
        });
        var error = await Assert.ThrowsAsync<GizletException>(() => images.LatestAsync());
        Assert.Equal(GizletError.SignatureInvalid, error.Error);
    }

    [Fact]
    public async Task RefusesOversizedCdnQueryString()
    {
        using var temp = new TempDirectory();
        var oversized = "?token=" + new string('a', 2049);
        var images = Signed(temp.Path, "", origin: "https://gizlet.cc", redirect: request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.StartsWith("/assets/", StringComparison.Ordinal)) return;
            request.RequestUri = new Uri($"https://dl.gizway.com{path}{oversized}");
        });
        var error = await Assert.ThrowsAsync<GizletException>(() => images.LatestAsync());
        Assert.Equal(GizletError.SignatureInvalid, error.Error);
    }

    [Fact]
    public async Task RestoresVerifiedImagesForEachHandheldOffline()
    {
        using var temp = new TempDirectory();
        var images = Signed(temp.Path, Sums(Fixtures.Bytes("os-v9.9.9-image.img.gz")));
        var release = await images.LatestAsync();
        var first = await images.DownloadAsync(release);
        var other = await images.DownloadAsync(release with { Board = "vendor/other" });
        var offline = new OsImages(new HttpClient(new Server(_ => throw new InvalidOperationException("offline"))), SshPublicKey.Parse(OsImages.ReleaseKey), temp.Path);
        Assert.Equal(first, offline.CachedImages()[OsImages.R36S]);
        Assert.Equal(other, offline.CachedImages()["vendor/other"]);
        var partial = Path.Combine(temp.Path, "v10.0.0");
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "card.img.partial"), "incomplete");
        Assert.Equal(first, offline.CachedImages()[OsImages.R36S]);
    }

    [Fact]
    public async Task DeletesCachedBoardWithoutTouchingOtherBoardsOrLocalFolder()
    {
        using var temp = new TempDirectory();
        var images = Signed(temp.Path, Sums(Fixtures.Bytes("os-v9.9.9-image.img.gz")));
        var release = await images.LatestAsync();
        await images.DownloadAsync(release);
        var other = await images.DownloadAsync(release with { Board = "vendor/other" });
        var localFolder = Path.Combine(temp.Path, "local");
        Directory.CreateDirectory(localFolder);
        var localMarker = Path.Combine(localFolder, "card.img");
        File.WriteAllText(localMarker, "keep");

        images.DeleteCached(OsImages.R36S);
        Assert.False(images.CachedImages().ContainsKey(OsImages.R36S));
        Assert.Equal(other, images.CachedImages()["vendor/other"]);
        Assert.True(File.Exists(localMarker));

        images.DeleteCached("vendor/other");
        Assert.False(images.CachedImages().ContainsKey("vendor/other"));
        Assert.True(File.Exists(localMarker));

        // DeleteCachedTag removes an incomplete partial tag folder without touching other tags.
        await images.DownloadAsync(release);
        var partialTag = Path.Combine(temp.Path, "v10.0.0");
        Directory.CreateDirectory(partialTag);
        File.WriteAllText(Path.Combine(partialTag, "gizlet-os-r36s.img.gz.partial"), "partial");
        images.DeleteCachedTag(OsImages.R36S, "v10.0.0");
        Assert.False(Directory.Exists(partialTag));
        Assert.True(images.CachedImages().ContainsKey(OsImages.R36S));
        Assert.True(File.Exists(localMarker));
    }

    [Fact]
    public async Task DownloadsAnImageMatchingItsSignedDigest()
    {
        using var temp = new TempDirectory();
        var images = Signed(temp.Path, Sums(Fixtures.Bytes("os-v9.9.9-image.img.gz")));
        var release = await images.LatestAsync();
        Assert.Equal(Fixtures.Bytes("os-v9.9.9-image.img.gz").Length, release.ImageBytes);
        var image = await images.DownloadAsync(release);
        Assert.True(image.Official);
        Assert.Equal(16 * 4096, image.Size);
    }

    [Fact]
    public async Task RefusesChecksumsThatContradictTheSignedDigest()
    {
        using var temp = new TempDirectory();
        var forged = Fixtures.Bytes("os-v9.9.9-image.img.gz").ToArray();
        forged[^5] ^= 1;
        var images = Signed(temp.Path, Sums(forged), forged);
        var release = await images.LatestAsync();
        var error = await Assert.ThrowsAsync<GizletException>(() => images.DownloadAsync(release));
        Assert.Equal(GizletError.ImageBadChecksum, error.Error);

        // The right SHA256SUMS does not let another image through either.
        using var again = new TempDirectory();
        images = Signed(again.Path, Sums(Fixtures.Bytes("os-v9.9.9-image.img.gz")), forged);
        error = await Assert.ThrowsAsync<GizletException>(() => images.DownloadAsync(release));
        Assert.Equal(GizletError.ImageBadChecksum, error.Error);
    }

    [Fact]
    public async Task StartsAgainWhenAPartialDownloadIsAlreadyComplete()
    {
        using var temp = new TempDirectory();
        var image = Fixtures.Bytes("os-v9.9.9-image.img.gz");
        var ranges = new List<long?>();
        var images = Signed(temp.Path, Sums(image), refuseRanges: true, origin: "https://gizlet.cc", redirect: request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.EndsWith(".img.gz", StringComparison.Ordinal)) return;
            Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Gizlet-Download-Redirect")));
            ranges.Add(request.Headers.Range?.Ranges.Single().From);
            request.RequestUri = new Uri($"https://dl.gizway.com{path}?token=1797242700-rand-0-deadbeef");
        });
        var release = await images.LatestAsync();
        // Cut short after the last byte, before the rename: asking for the rest answers 416.
        Directory.CreateDirectory(Path.Combine(temp.Path, "v9.9.9"));
        File.WriteAllBytes(Path.Combine(temp.Path, "v9.9.9", "gizlet-os-r36s.img.gz.partial"), image);
        var card = await images.DownloadAsync(release);
        Assert.Equal(16 * 4096, card.Size);
        Assert.Equal([image.LongLength, null], ranges);
    }

    [Fact]
    public async Task AcceptsCanonicalGizletIoManifestUrlsAndFetchesFromActiveMirror()
    {
        var mirrors = MirrorTable.Parse("cn: gizlet.cc")!;
        var cnSite = GizletSite.Resolve(new SitePreferences { Region = "cn" }, mirrors, null);
        var seenHosts = new List<string>();
        var server = new Server(uri =>
        {
            seenHosts.Add($"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}");
            return uri.AbsolutePath switch
            {
                "/api/v1/os/releases/latest" => Ok(Encoding.UTF8.GetBytes("""{"tag":"v0.4.4","manifest_url":"https://gizlet.io/assets/releases/v0.4.4/manifest.json","signature_url":"https://gizlet.io/assets/releases/v0.4.4/manifest.json.sig"}""")),
                "/assets/releases/v0.4.4/manifest.json" => Ok(Fixtures.Bytes("os-v0.4.4-manifest.json")),
                "/assets/releases/v0.4.4/manifest.json.sig" => Ok(Fixtures.Bytes("os-v0.4.4-manifest.json.sig")),
                _ => null,
            };
        });
        var images = new OsImages(new HttpClient(server), SshPublicKey.Parse(OsImages.ReleaseKey), Path.GetTempPath(), cnSite);
        var release = await images.LatestAsync();
        Assert.Equal("v0.4.4", release.Tag);
        Assert.Equal("https://gizlet.cc/assets/releases/v0.4.4/boards/gameconsole/r36s/gizlet-os-r36s.img.gz", release.Image.ToString());
        Assert.Equal("https://gizlet.cc/assets/releases/v0.4.4/boards/gameconsole/r36s/SHA256SUMS", release.Checksums.ToString());
        Assert.Equal([
            "https://gizlet.cc/api/v1/os/releases/latest",
            "https://gizlet.cc/assets/releases/v0.4.4/manifest.json",
            "https://gizlet.cc/assets/releases/v0.4.4/manifest.json.sig",
        ], seenHosts);
    }

    [Fact]
    public async Task AllowsHttpOnlyWhenMatchingAnHttpGizletMirrorOverride()
    {
        using var temp = new TempDirectory();
        var imageBytes = Fixtures.Bytes("os-v9.9.9-image.img.gz");
        var sums = Sums(imageBytes);
        var localHttp = GizletSite.Resolve(new SitePreferences(), MirrorTable.Empty, null, "http://127.0.0.1:8080");
        var seen = new List<string>();
        var server = new Server(uri =>
        {
            seen.Add(uri.ToString());
            return uri.AbsolutePath switch
            {
                "/api/v1/os/releases/latest" => Ok(Encoding.UTF8.GetBytes("""{"tag":"v9.9.9","manifest_url":"https://gizlet.io/assets/releases/v9.9.9/manifest.json","signature_url":"http://127.0.0.1:8080/assets/releases/v9.9.9/manifest.json.sig"}""")),
                "/assets/releases/v9.9.9/manifest.json" => Ok(Fixtures.Bytes("os-v9.9.9-manifest.json")),
                "/assets/releases/v9.9.9/manifest.json.sig" => Ok(Fixtures.Bytes("os-v9.9.9-manifest.json.sig")),
                "/assets/releases/v9.9.9/boards/gameconsole/r36s/SHA256SUMS" => Ok(Encoding.ASCII.GetBytes(sums)),
                "/assets/releases/v9.9.9/boards/gameconsole/r36s/gizlet-os-r36s.img.gz" => Ok(imageBytes),
                _ => null,
            };
        });
        var images = new OsImages(new HttpClient(server), SshPublicKey.Parse(Fixtures.Text("test-os-key.pub")), temp.Path, localHttp);
        var release = await images.LatestAsync();
        Assert.Equal("http://127.0.0.1:8080/assets/releases/v9.9.9/boards/gameconsole/r36s/gizlet-os-r36s.img.gz", release.Image.ToString());
        var card = await images.DownloadAsync(release);
        Assert.True(card.Official);
        Assert.All(seen, url => Assert.StartsWith("http://127.0.0.1:8080/", url, StringComparison.Ordinal));

        // Plain HTTP on a different port or without an http:// GIZLET_MIRROR override is refused.
        var badPortServer = new Server(uri => uri.AbsolutePath switch
        {
            "/api/v1/os/releases/latest" => Ok(Encoding.UTF8.GetBytes("""{"tag":"v9.9.9","manifest_url":"http://127.0.0.1:9999/assets/releases/v9.9.9/manifest.json","signature_url":"http://127.0.0.1:8080/assets/releases/v9.9.9/manifest.json.sig"}""")),
            _ => null,
        });
        var badPortImages = new OsImages(new HttpClient(badPortServer), SshPublicKey.Parse(Fixtures.Text("test-os-key.pub")), temp.Path, localHttp);
        Assert.Equal(GizletError.SignatureInvalid, (await Assert.ThrowsAsync<GizletException>(() => badPortImages.LatestAsync())).Error);

        var nonOverrideHttp = new OsImages(new HttpClient(server), SshPublicKey.Parse(Fixtures.Text("test-os-key.pub")), temp.Path, new Uri("http://127.0.0.1:8080/api/"));
        Assert.Equal(GizletError.SignatureInvalid, (await Assert.ThrowsAsync<GizletException>(() => nonOverrideHttp.LatestAsync())).Error);
    }

    sealed class TestSshSigner
    {
        readonly Ed25519PrivateKeyParameters privateKey;
        readonly byte[] publicBlob;

        public TestSshSigner()
        {
            var generator = new Ed25519KeyPairGenerator();
            generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            var pair = generator.GenerateKeyPair();
            privateKey = (Ed25519PrivateKeyParameters)pair.Private;
            var pubBytes = ((Ed25519PublicKeyParameters)pair.Public).GetEncoded();
            using var ms = new MemoryStream();
            WriteSshString(ms, "ssh-ed25519"u8);
            WriteSshString(ms, pubBytes);
            publicBlob = ms.ToArray();
            PublicKey = SshPublicKey.Parse("ssh-ed25519 " + Convert.ToBase64String(publicBlob));
        }

        public SshPublicKey PublicKey { get; }

        public string Sign(byte[] message, string ns = OsImages.Namespace)
        {
            var hash = SHA512.HashData(message);
            using var toSign = new MemoryStream();
            toSign.Write("SSHSIG"u8);
            WriteSshString(toSign, Encoding.ASCII.GetBytes(ns));
            WriteSshString(toSign, []);
            WriteSshString(toSign, "sha512"u8);
            WriteSshString(toSign, hash);
            var payload = toSign.ToArray();

            var signer = new Ed25519Signer();
            signer.Init(true, privateKey);
            signer.BlockUpdate(payload, 0, payload.Length);
            var rawSig = signer.GenerateSignature();

            using var sigBlob = new MemoryStream();
            WriteSshString(sigBlob, "ssh-ed25519"u8);
            WriteSshString(sigBlob, rawSig);

            using var outer = new MemoryStream();
            outer.Write("SSHSIG"u8);
            Span<byte> version = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(version, 1);
            outer.Write(version);
            WriteSshString(outer, publicBlob);
            WriteSshString(outer, Encoding.ASCII.GetBytes(ns));
            WriteSshString(outer, []);
            WriteSshString(outer, "sha512"u8);
            WriteSshString(outer, sigBlob.ToArray());

            return $"-----BEGIN SSH SIGNATURE-----\n{Convert.ToBase64String(outer.ToArray())}\n-----END SSH SIGNATURE-----\n";
        }

        static void WriteSshString(Stream stream, ReadOnlySpan<byte> value)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)value.Length);
            stream.Write(len);
            stream.Write(value);
        }
    }

    static byte[] BuildManifest(
        string tag,
        string? channel,
        byte[]? imageBytes,
        bool includeBoards = true,
        bool emptyBoards = false,
        byte[]? runtimeBytes = null,
        byte[]? launcherBytes = null,
        string vendor = "rockchip",
        string model = "rk3326")
    {
        var channelJson = channel is null ? "" : $"\"channel\":\"{channel}\",";
        var boardsJson = "";
        if (includeBoards)
        {
            if (emptyBoards)
            {
                boardsJson = "\"boards\":{},";
            }
            else
            {
                var img = imageBytes ?? Fixtures.Bytes("os-v9.9.9-image.img.gz");
                var sha = Convert.ToHexStringLower(SHA256.HashData(img));
                boardsJson = $$"""
                    "boards":{"{{vendor}}":{"{{model}}":{"image":{"path":"soc/{{vendor}}/{{model}}/gizlet-os-{{model}}.img.gz","checksum":"soc/{{vendor}}/{{model}}/SHA256SUMS","sha256":"{{sha}}","bytes":{{img.Length}} } } } },
                    """;
            }
        }
        var otaJson = "";
        if (runtimeBytes is not null && launcherBytes is not null)
        {
            var rtSha = Convert.ToHexStringLower(SHA256.HashData(runtimeBytes));
            var lnSha = Convert.ToHexStringLower(SHA256.HashData(launcherBytes));
            otaJson = $$"""
                ,"ota":{"runtime":{"path":"runtime/gizlet-runtime-1.sqfs","sha256":"{{rtSha}}","bytes":{{runtimeBytes.Length}} },"launcher":{"path":"launcher/gizlet-launcher.gizlet","sha256":"{{lnSha}}","bytes":{{launcherBytes.Length}} } }
                """;
        }
        var json = $$"""{"schema_version":1,"tag":"{{tag}}",{{channelJson}}{{boardsJson}}"commit":"deadbeef"{{otaJson}}}""";
        return Encoding.UTF8.GetBytes(json);
    }

    [Theory]
    [InlineData("v0.43.6", true, true)]
    [InlineData("v1.0.0", true, true)]
    [InlineData("v0.0.0", true, true)]
    [InlineData("v0.43.6-dev.0", false, true)]
    [InlineData("v0.43.6-dev.2", false, true)]
    [InlineData("v0.43.6-dev.10", false, true)]
    [InlineData("v0.43.6-dev.01", false, false)]
    [InlineData("v0.43.6-rc.1", false, false)]
    [InlineData("v0.43.6-dev.", false, false)]
    [InlineData("v01.2.3", false, false)]
    [InlineData("0.43.6", false, false)]
    [InlineData("v0.43.6+build", false, false)]
    public void ValidatesStableTagAndOsTagSeparately(string tag, bool validStable, bool validOs)
    {
        Assert.Equal(validStable, OsImages.IsValidStableTag(tag));
        Assert.Equal(validOs, OsImages.IsValidOsTag(tag));
    }

    [Fact]
    public void OrdersDevAndStableOsTagsBySemVer()
    {
        string[] tags = ["v0.43.6", "v0.43.6-dev.2", "v0.43.7-dev.1", "v0.43.6-dev.10", "v0.43.5"];
        Array.Sort(tags, GizletVersion.Compare);
        Assert.Equal(["v0.43.5", "v0.43.6-dev.2", "v0.43.6-dev.10", "v0.43.6", "v0.43.7-dev.1"], tags);
    }

    [Fact]
    public void ParseImagesAndFeedEnforceStrictChannelValidationAndLegacyDevGracefulEmptyBoards()
    {
        var signer = new TestSshSigner();
        var images = new OsImages(new HttpClient(), signer.PublicKey, Path.GetTempPath());

        // 1. Stable accepts vX.Y.Z without channel or with channel=stable, rejects -dev.N and channel=dev.
        var stableNoCh = BuildManifest("v0.43.6", null, null);
        var stableAt = new Uri("https://gizlet.io/assets/releases/v0.43.6/manifest.json");
        var parsedStable = images.ParseImages(stableNoCh, signer.Sign(stableNoCh), stableAt);
        Assert.Equal("v0.43.6", parsedStable[OsImages.Rk3326].Tag);
        Assert.Equal(ReleaseChannel.Stable, parsedStable[OsImages.Rk3326].Channel);

        var stableExplicit = BuildManifest("v0.43.6", "stable", null);
        Assert.Equal("v0.43.6", images.ParseImages(stableExplicit, signer.Sign(stableExplicit), stableAt, ReleaseChannel.Stable)[OsImages.Rk3326].Tag);

        var devManifest = BuildManifest("v0.43.6-dev.10", "dev", null);
        var devAt = new Uri("https://gizlet.io/assets/releases/v0.43.6-dev.10/manifest.json");
        Assert.Equal(GizletError.SignatureInvalid,
            Assert.Throws<GizletException>(() => images.ParseImages(devManifest, signer.Sign(devManifest), devAt, ReleaseChannel.Stable)).Error);

        var stableTagClaimingDev = BuildManifest("v0.43.6", "dev", null);
        Assert.Equal(GizletError.SignatureInvalid,
            Assert.Throws<GizletException>(() => images.ParseImages(stableTagClaimingDev, signer.Sign(stableTagClaimingDev), stableAt, ReleaseChannel.Stable)).Error);

        // 2. Dev accepts vX.Y.Z-dev.N with channel=dev, and accepts vX.Y.Z with channel absent or "stable" (right after stable ships).
        var parsedDev = images.ParseImages(devManifest, signer.Sign(devManifest), devAt, ReleaseChannel.Dev);
        Assert.Equal("v0.43.6-dev.10", parsedDev[OsImages.Rk3326].Tag);
        Assert.Equal(ReleaseChannel.Dev, parsedDev[OsImages.Rk3326].Channel);

        var devEqualStable = images.ParseImages(stableNoCh, signer.Sign(stableNoCh), stableAt, ReleaseChannel.Dev);
        Assert.Equal("v0.43.6", devEqualStable[OsImages.Rk3326].Tag);
        Assert.Equal(ReleaseChannel.Dev, devEqualStable[OsImages.Rk3326].Channel);

        var devEqualStableExplicit = images.ParseImages(stableExplicit, signer.Sign(stableExplicit), stableAt, ReleaseChannel.Dev);
        Assert.Equal("v0.43.6", devEqualStableExplicit[OsImages.Rk3326].Tag);

        // Dev rejects -dev.N without channel=dev, rejects vX.Y.Z with channel=dev, and rejects unknown channels.
        var devTagMissingCh = BuildManifest("v0.43.6-dev.10", null, null);
        Assert.Equal(GizletError.SignatureInvalid,
            Assert.Throws<GizletException>(() => images.ParseImages(devTagMissingCh, signer.Sign(devTagMissingCh), devAt, ReleaseChannel.Dev)).Error);

        var devTagStableCh = BuildManifest("v0.43.6-dev.10", "stable", null);
        Assert.Equal(GizletError.SignatureInvalid,
            Assert.Throws<GizletException>(() => images.ParseImages(devTagStableCh, signer.Sign(devTagStableCh), devAt, ReleaseChannel.Dev)).Error);

        Assert.Equal(GizletError.SignatureInvalid,
            Assert.Throws<GizletException>(() => images.ParseImages(stableTagClaimingDev, signer.Sign(stableTagClaimingDev), stableAt, ReleaseChannel.Dev)).Error);

        var unknownChannel = BuildManifest("v0.43.6-dev.10", "nightly", null);
        Assert.Equal(GizletError.SignatureInvalid,
            Assert.Throws<GizletException>(() => images.ParseImages(unknownChannel, signer.Sign(unknownChannel), devAt, ReleaseChannel.Dev)).Error);

        // 3. Legacy dev manifest without boards returns empty Images while still exposing verified OTA system metadata.
        var rt = "runtime-bytes"u8.ToArray();
        var ln = "launcher-bytes"u8.ToArray();
        var legacyDev = BuildManifest("v0.43.6-dev.3", "dev", null, includeBoards: false, runtimeBytes: rt, launcherBytes: ln);
        var legacyAt = new Uri("https://gizlet.io/assets/releases/v0.43.6-dev.3/manifest.json");
        var feed = images.ParseFeed(legacyDev, signer.Sign(legacyDev), legacyAt, ReleaseChannel.Dev);
        Assert.Empty(feed.Images);
        Assert.NotNull(feed.System);
        Assert.Equal("v0.43.6-dev.3", feed.System!.Tag);
        Assert.Equal(ReleaseChannel.Dev, feed.System.Channel);
        Assert.Equal(2, feed.System.Files.Count);

        var emptyBoardsDev = BuildManifest("v0.43.6-dev.3", "dev", null, includeBoards: true, emptyBoards: true, runtimeBytes: rt, launcherBytes: ln);
        Assert.Empty(images.ParseFeed(emptyBoardsDev, signer.Sign(emptyBoardsDev), legacyAt, ReleaseChannel.Dev).Images);

        // Stable still requires boards.
        var stableMissingBoards = BuildManifest("v0.43.6", "stable", null, includeBoards: false);
        Assert.Equal(GizletError.ImageBadLayout,
            Assert.Throws<GizletException>(() => images.ParseFeed(stableMissingBoards, signer.Sign(stableMissingBoards), stableAt, ReleaseChannel.Stable)).Error);
    }

    [Fact]
    public async Task DevChannelFetchesQueryEndpointAcceptsCdnRedirectIsolatesCacheAndPrunesOlderTags()
    {
        using var temp = new TempDirectory();
        var signer = new TestSshSigner();
        var imgBytes = Fixtures.Bytes("os-v9.9.9-image.img.gz");
        var imgSha = Convert.ToHexStringLower(SHA256.HashData(imgBytes));
        var sumsText = $"{imgSha}  gizlet-os-rk3326.img.gz\n";
        var rtBytes = "runtime-dev"u8.ToArray();
        var lnBytes = "launcher-dev"u8.ToArray();

        var activeStableTag = "v0.43.5";
        var activeDevTag = "v0.43.6-dev.2";
        var manifests = new Dictionary<string, (byte[] Body, string Sig)>();
        void Register(string tag, string? channel)
        {
            var body = BuildManifest(tag, channel, imgBytes, runtimeBytes: rtBytes, launcherBytes: lnBytes);
            manifests[tag] = (body, signer.Sign(body));
        }
        Register("v0.43.5", "stable");
        Register("v0.43.6-dev.2", "dev");
        Register("v0.43.6-dev.10", "dev");
        Register("v0.43.6", "stable");

        var seenQueries = new List<string>();
        var server = new Server(uri =>
        {
            if (uri.AbsolutePath == "/api/v1/os/releases/latest")
            {
                seenQueries.Add(uri.PathAndQuery);
                var tag = uri.Query == "?channel=dev" ? activeDevTag : activeStableTag;
                var json = $$"""{"tag":"{{tag}}","manifest_url":"https://gizlet.io/assets/releases/{{tag}}/manifest.json","signature_url":"https://gizlet.io/assets/releases/{{tag}}/manifest.json.sig"}""";
                return Ok(Encoding.UTF8.GetBytes(json));
            }
            foreach (var (tag, pair) in manifests)
            {
                if (uri.AbsolutePath == $"/assets/releases/{tag}/manifest.json") return Ok(pair.Body);
                if (uri.AbsolutePath == $"/assets/releases/{tag}/manifest.json.sig") return Ok(Encoding.UTF8.GetBytes(pair.Sig));
                if (uri.AbsolutePath == $"/assets/releases/{tag}/soc/rockchip/rk3326/SHA256SUMS") return Ok(Encoding.ASCII.GetBytes(sumsText));
                if (uri.AbsolutePath == $"/assets/releases/{tag}/soc/rockchip/rk3326/gizlet-os-rk3326.img.gz") return Ok(imgBytes);
                if (uri.AbsolutePath == $"/assets/releases/{tag}/runtime/gizlet-runtime-1.sqfs") return Ok(rtBytes);
                if (uri.AbsolutePath == $"/assets/releases/{tag}/launcher/gizlet-launcher.gizlet") return Ok(lnBytes);
            }
            return null;
        }, redirect: request =>
        {
            var url = request.RequestUri!;
            if (url.Host == "gizlet.cc" && url.AbsolutePath.StartsWith("/assets/releases/", StringComparison.Ordinal))
            {
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Gizlet-Download-Redirect")));
                request.RequestUri = new Uri($"https://dl.gizway.com{url.AbsolutePath}?token=dev-ok");
            }
        });

        var images = new OsImages(new HttpClient(server), signer.PublicKey, temp.Path, new Uri("https://gizlet.cc/api/"));

        // 1. Download Stable v0.43.5 -> stored in legacy boards/id-rockchip+rk3326/v0.43.5/.
        var stableRelease = (await images.LatestImagesAsync(ReleaseChannel.Stable))[OsImages.Rk3326];
        var stableCard = await images.DownloadAsync(stableRelease);
        Assert.Equal(ReleaseChannel.Stable, stableCard.Channel);
        Assert.Contains(Path.Combine("boards", "id-rockchip+rk3326", "v0.43.5"), stableCard.Path, StringComparison.Ordinal);

        // 2. Download Dev v0.43.6-dev.2 -> stored in isolated channels/dev/id-rockchip+rk3326/v0.43.6-dev.2/.
        var dev2Release = (await images.LatestImagesAsync(ReleaseChannel.Dev))[OsImages.Rk3326];
        var dev2Card = await images.DownloadAsync(dev2Release);
        Assert.Equal(ReleaseChannel.Dev, dev2Card.Channel);
        Assert.Contains(Path.Combine("channels", "dev", "id-rockchip+rk3326", "v0.43.6-dev.2"), dev2Card.Path, StringComparison.Ordinal);
        Assert.NotNull(images.CachedSystem(OsImages.Rk3326, ReleaseChannel.Dev, "v0.43.6-dev.2"));
        Assert.Null(images.CachedSystem(OsImages.Rk3326, ReleaseChannel.Stable, "v0.43.6-dev.2"));

        // Legacy CachedImages() sees ONLY Stable (never Dev); CachedImagesAll() sees both.
        Assert.Equal("v0.43.5", Assert.Single(images.CachedImages()).Value.Tag);
        Assert.Equal("v0.43.6-dev.2", Assert.Single(images.CachedImages(ReleaseChannel.Dev)).Value.Tag);
        Assert.Equal(2, images.CachedImagesAll().Count);

        // 3. Download Dev v0.43.6-dev.10 while protecting v0.43.6-dev.2 (pending card update):
        // old protected tag is preserved on disk while CachedImages(Dev) picks v0.43.6-dev.10.
        activeDevTag = "v0.43.6-dev.10";
        var dev10Release = (await images.LatestImagesAsync(ReleaseChannel.Dev))[OsImages.Rk3326];
        await images.DownloadAsync(dev10Release, progress: null, isTagProtected: tag => tag == "v0.43.6-dev.2");
        var devBoardDir = Path.Combine(temp.Path, "channels", "dev", "id-rockchip+rk3326");
        Assert.True(Directory.Exists(Path.Combine(devBoardDir, "v0.43.6-dev.2")));
        Assert.True(Directory.Exists(Path.Combine(devBoardDir, "v0.43.6-dev.10")));
        Assert.Equal("v0.43.6-dev.10", images.CachedImages(ReleaseChannel.Dev)[OsImages.Rk3326].Tag);

        // 4. Download Dev v0.43.6 (right after stable release) with no protected tag:
        // both older dev tags are pruned automatically, while Stable cache stays untouched.
        activeDevTag = "v0.43.6";
        var devStableRelease = (await images.LatestImagesAsync(ReleaseChannel.Dev))[OsImages.Rk3326];
        await images.DownloadAsync(devStableRelease);
        Assert.False(Directory.Exists(Path.Combine(devBoardDir, "v0.43.6-dev.2")));
        Assert.False(Directory.Exists(Path.Combine(devBoardDir, "v0.43.6-dev.10")));
        Assert.True(Directory.Exists(Path.Combine(devBoardDir, "v0.43.6")));
        Assert.Equal("v0.43.6", images.CachedImages(ReleaseChannel.Dev)[OsImages.Rk3326].Tag);
        Assert.Equal("v0.43.5", images.CachedImages(ReleaseChannel.Stable)[OsImages.Rk3326].Tag);

        // 5. Deleting Dev cache never affects Stable cache, and DeleteCachedTag validates channel tags.
        images.DeleteCached(OsImages.Rk3326, ReleaseChannel.Dev);
        Assert.Empty(images.CachedImages(ReleaseChannel.Dev));
        Assert.Equal("v0.43.5", images.CachedImages(ReleaseChannel.Stable)[OsImages.Rk3326].Tag);
        Assert.Throws<GizletException>(() => images.DeleteCachedTag(OsImages.Rk3326, ReleaseChannel.Stable, "v0.43.6-dev.10"));

        Assert.Contains("/api/v1/os/releases/latest", seenQueries);
        Assert.Contains("/api/v1/os/releases/latest?channel=dev", seenQueries);
    }
}
