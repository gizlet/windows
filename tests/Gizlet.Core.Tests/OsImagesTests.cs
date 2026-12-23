using System.Net;
using System.Text;
using Gizlet.Core.Flash;
using Gizlet.Core.Signing;
using Gizlet.Core.Sites;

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
}
