using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gizlet.Core.Signing;
using Gizlet.Core.Sites;

namespace Gizlet.Core.Flash;

/// <summary>An unpacked card image ready to write, with the size and SHA-256 the helper checks again.</summary>
public sealed record CardImage(string Path, long Size, string Sha256, bool Official, string? Tag);

/// <summary>
/// The R36S image of a Gizlet OS release. Releases from gizlet/os#58 on sign the image's own
/// SHA-256 and size; earlier ones only name its <c>SHA256SUMS</c>.
/// </summary>
public sealed record OsRelease(string Tag, Uri Image, Uri Checksums, string? ImageSha256 = null, long? ImageBytes = null, string Board = OsImages.R36S);

/// <summary>
/// Gizlet OS releases, found with <c>GET /api/v1/os/releases/latest</c> and served from
/// <c>&lt;site&gt;/assets/releases/</c>. A release's <c>manifest.json</c> is trusted only
/// with a valid <c>manifest.json.sig</c>, made with the Gizlet OS release key under the
/// <c>gizlet-launcher</c> namespace, as the handheld Launcher checks it; its image is then checked
/// against the release's <c>SHA256SUMS</c>.
/// </summary>
public sealed partial class OsImages
{
    /// <summary>gizlet/os's <c>rootfs/usr/lib/gizlet/launcher/allowed_signers</c>.</summary>
    public const string ReleaseKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIC6BHYSIBbKjF/rNLby8IwmqBpqpQDST9maXBVfmBVzf";
    public const string Namespace = "gizlet-launcher";
    public const long MaxImageBytes = 8L << 30;
    public const string R36S = "gameconsole/r36s";

    readonly HttpClient http;
    readonly SshPublicKey trusted;
    readonly string directory;
    readonly GizletSite site;
    readonly Uri api;

    public OsImages(HttpClient http, SshPublicKey trusted, string directory, GizletSite site)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.trusted = trusted ?? throw new ArgumentNullException(nameof(trusted));
        this.directory = directory ?? throw new ArgumentNullException(nameof(directory));
        this.site = site ?? throw new ArgumentNullException(nameof(site));
        api = site.ApiUri;
    }

    public OsImages(HttpClient http, SshPublicKey trusted, string directory, Uri? api = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.trusted = trusted ?? throw new ArgumentNullException(nameof(trusted));
        this.directory = directory ?? throw new ArgumentNullException(nameof(directory));
        if (api is null)
        {
            site = GizletSite.OfficialDefault;
            this.api = Store.StoreClient.DefaultApi;
        }
        else
        {
            site = new GizletSite(new Uri(GizletSite.FormatOrigin(api)), MirrorTable.Empty, isOverride: false);
            this.api = api;
        }
    }

    public GizletSite Site => site;

    [GeneratedRegex(@"^v(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2}$")]
    private static partial Regex Tag();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)*$")]
    private static partial Regex RelativePath();

    [GeneratedRegex(@"\A[a-z0-9_-]{1,64}/[a-z0-9_-]{1,64}\z")]
    private static partial Regex BoardId();

    public async Task<OsRelease> LatestAsync(CancellationToken cancellationToken = default) =>
        (await LatestImagesAsync(cancellationToken).ConfigureAwait(false))[R36S];

    public async Task<IReadOnlyDictionary<string, OsRelease>> LatestImagesAsync(CancellationToken cancellationToken = default)
    {
        var latestUri = new Uri(api, "v1/os/releases/latest");
        if (!site.AllowsScheme(latestUri))
        {
            throw new GizletException(GizletError.SignatureInvalid, $"HTTPS required: {latestUri}");
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, latestUri);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is { } final && !site.AllowsScheme(final))
        {
            throw new GizletException(GizletError.SignatureInvalid, $"HTTPS required: {final}");
        }
        response.EnsureSuccessStatusCode();
        var latest = await response.Content.ReadFromJsonAsync<Latest>(JsonFile.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new GizletException(GizletError.ImageBadLayout, "no release");
        if (latest is not { Tag: { } tag, ManifestUrl: { } manifestUrl, SignatureUrl: { } signatureUrl }
            || !Tag().IsMatch(tag)
            || !IsPinnedInput(manifestUrl, tag, "manifest.json") || !IsPinnedInput(signatureUrl, tag, "manifest.json.sig"))
        {
            throw new GizletException(GizletError.SignatureInvalid, "the latest release has no signed manifest on the Gizlet server");
        }
        var fetchManifestUrl = OnCurrentSite(manifestUrl);
        var fetchSignatureUrl = OnCurrentSite(signatureUrl);
        var manifest = await GetBytesAsync(fetchManifestUrl, cancellationToken).ConfigureAwait(false);
        var signature = System.Text.Encoding.UTF8.GetString(await GetBytesAsync(fetchSignatureUrl, cancellationToken).ConfigureAwait(false));
        return ParseImages(manifest, signature, fetchManifestUrl);
    }

    /// <summary>
    /// Accepts manifest/signature URLs from <c>/api/v1/os/releases/latest</c> on either the current
    /// site origin or canonical <c>https://gizlet.io</c>, under <c>/assets/releases/TAG/FILE</c>.
    /// </summary>
    bool IsPinnedInput(Uri url, string tag, string file)
    {
        if (!url.IsAbsoluteUri || !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
        {
            return false;
        }
        if (url.AbsolutePath != $"/assets/releases/{tag}/{file}" || url.AbsolutePath.Contains("/../", StringComparison.Ordinal))
        {
            return false;
        }
        var onCurrentSite = site.AllowsScheme(url) && site.IsSameOrigin(url);
        var onCanonical = url.Scheme == Uri.UriSchemeHttps
            && string.Equals(url.Host, MirrorTable.DefaultHost, StringComparison.OrdinalIgnoreCase)
            && url.IsDefaultPort;
        return onCurrentSite || onCanonical;
    }

    Uri OnCurrentSite(Uri url) => new($"{site.OriginText}{url.AbsolutePath}");

    /// <summary>The current site's own origin, over HTTPS (or an exact <c>http://</c> <c>GIZLET_MIRROR</c>), under <c>/assets/releases/TAG/</c>.</summary>
    bool Pinned(Uri url, string tag, string? file = null) =>
        site.AllowsScheme(url) && site.IsSameOrigin(url)
        && string.IsNullOrEmpty(url.UserInfo)
        && url.AbsolutePath.StartsWith($"/assets/releases/{tag}/", StringComparison.Ordinal)
        && (file is null || url.AbsolutePath == $"/assets/releases/{tag}/{file}")
        && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment)
        && !url.AbsolutePath.Contains("/../", StringComparison.Ordinal);

    void CheckFinal(HttpResponseMessage response, string tag)
    {
        if (response.RequestMessage?.RequestUri is not { } final || !Pinned(final, tag))
        {
            throw new GizletException(GizletError.SignatureInvalid, $"redirected away from the Gizlet server: {response.RequestMessage?.RequestUri}");
        }
    }

    async Task<byte[]> GetBytesAsync(Uri url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var tag = url.AbsolutePath.Split('/')[3];
        CheckFinal(response, tag);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    sealed record Latest
    {
        public string? Tag { get; init; }
        public Uri? ManifestUrl { get; init; }
        public Uri? SignatureUrl { get; init; }
    }

    internal OsRelease Parse(byte[] manifest, string signature, Uri at) => ParseImages(manifest, signature, at)[R36S];

    Dictionary<string, OsRelease> ParseImages(byte[] manifest, string signature, Uri at)
    {
        if (!SshSignature.Verify(manifest, signature, trusted, Namespace)) throw new GizletException(GizletError.SignatureInvalid, at.ToString());
        using var document = JsonDocument.Parse(manifest);
        var root = document.RootElement;
        if (!root.TryGetProperty("schema_version", out var schema) || schema.GetInt32() != 1) throw new GizletException(GizletError.ImageBadLayout, "release manifest schema");
        var tag = root.GetProperty("tag").GetString() ?? "";
        if (!Tag().IsMatch(tag) || !at.AbsolutePath.EndsWith($"/releases/{tag}/manifest.json", StringComparison.Ordinal))
        {
            throw new GizletException(GizletError.SignatureInvalid, $"tag {tag} at {at}");
        }
        var releases = new Dictionary<string, OsRelease>();
        foreach (var vendor in root.GetProperty("boards").EnumerateObject())
        foreach (var model in vendor.Value.EnumerateObject())
        {
            var board = $"{vendor.Name}/{model.Name}";
            if (BoardId().IsMatch(board) && model.Value.TryGetProperty("image", out var image))
                releases.Add(board, ParseImage(tag, at, image, board));
        }
        return releases;
    }

    static OsRelease ParseImage(string tag, Uri at, JsonElement image, string board)
    {
        var imagePath = image.GetProperty("path").GetString() ?? "";
        var checksumPath = image.GetProperty("checksum").GetString() ?? "";
        if (!RelativePath().IsMatch(imagePath) || !RelativePath().IsMatch(checksumPath) || imagePath.Contains("..", StringComparison.Ordinal) || checksumPath.Contains("..", StringComparison.Ordinal))
        {
            throw new GizletException(GizletError.ImageBadLayout, "release paths");
        }
        string? digest = null;
        long? bytes = null;
        if (image.TryGetProperty("sha256", out var sha))
        {
            digest = sha.GetString();
            if (digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit)) throw new GizletException(GizletError.ImageBadLayout, "image sha256");
            digest = digest.ToLowerInvariant();
            if (!image.TryGetProperty("bytes", out var size) || !size.TryGetInt64(out var b) || b <= 0) throw new GizletException(GizletError.ImageBadLayout, "image bytes");
            bytes = b;
        }
        return new OsRelease(tag, new Uri(at, imagePath), new Uri(at, checksumPath), digest, bytes, board);
    }

    string BoardFolder(string board)
    {
        if (!BoardId().IsMatch(board)) throw new GizletException(GizletError.ImageBadLayout, "invalid board");
        return board == R36S ? directory : Path.Combine(directory, "boards", "id-" + board.Replace("/", "+", StringComparison.Ordinal));
    }

    public IReadOnlyDictionary<string, CardImage> CachedImages()
    {
        var images = new Dictionary<string, CardImage>();
        var boards = new List<string> { R36S };
        var folders = Path.Combine(directory, "boards");
        if (Directory.Exists(folders))
            boards.AddRange(Directory.GetDirectories(folders, "id-*").Select(folder => Path.GetFileName(folder)[3..].Replace('+', '/')).Where(board => BoardId().IsMatch(board)));
        foreach (var board in boards)
        {
            var folder = BoardFolder(board);
            if (!Directory.Exists(folder)) continue;
            var tags = Directory.GetDirectories(folder, "v*").Select(Path.GetFileName).OfType<string>().Where(tag => Tag().IsMatch(tag));
            foreach (var tag in tags.OrderByDescending(tag => Version.Parse(tag[1..])))
            {
                var raw = Path.Combine(folder, tag, "card.img");
                if (ReadCached(raw, tag) is not { } image) continue;
                images[board] = image;
                break;
            }
        }
        return images;
    }

    static CardImage? ReadCached(string raw, string tag, string? expected = null)
    {
        try
        {
            if (File.ReadAllText(raw + ".sha256").Split(' ') is [var hash, var bytes, var source]
                && hash.Length == 64 && hash.All(Uri.IsHexDigit) && source.Length == 64 && source.All(Uri.IsHexDigit)
                && (expected is null || expected == source) && long.TryParse(bytes, out var size) && size is > 0 and <= MaxImageBytes
                && new FileInfo(raw).Length == size)
                return new CardImage(raw, size, hash, true, tag);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Downloads, checks and unpacks a release's image, reusing an earlier download.</summary>
    public async Task<CardImage> DownloadAsync(OsRelease release, IProgress<(string Stage, double Fraction)>? progress = null, CancellationToken cancellationToken = default)
    {
        var file = release.Image.Segments[^1];
        if (!Pinned(release.Image, release.Tag) || !Pinned(release.Checksums, release.Tag)) throw new GizletException(GizletError.SignatureInvalid, "release files outside the Gizlet server");
        var sums = System.Text.Encoding.UTF8.GetString(await GetBytesAsync(release.Checksums, cancellationToken).ConfigureAwait(false));
        var expected = ChecksumFor(sums, file) ?? throw new GizletException(GizletError.ImageBadChecksum, $"SHA256SUMS does not list {file}");
        // The signed digest, when the release has one, decides; SHA256SUMS must agree with it.
        if (release.ImageSha256 is { } signed && signed != expected) throw new GizletException(GizletError.ImageBadChecksum, "SHA256SUMS differs from the signed manifest");
        if (!Tag().IsMatch(release.Tag)) throw new GizletException(GizletError.ImageBadLayout, "invalid release tag");
        var folder = Path.Combine(BoardFolder(release.Board), release.Tag);
        Directory.CreateDirectory(folder);
        var raw = Path.Combine(folder, "card.img");
        var rawSum = raw + ".sha256";
        var packed = Path.Combine(folder, file);
        if (ReadCached(raw, release.Tag, expected) is { } cached) return cached;
        await DownloadFileAsync(release.Image, packed, release.Tag, p => progress?.Report(("download", p)), cancellationToken).ConfigureAwait(false);
        string actual;
        await using (var check = File.OpenRead(packed))
        {
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, cancellationToken).ConfigureAwait(false));
        }
        if (actual != expected || (release.ImageBytes is { } signedBytes && new FileInfo(packed).Length != signedBytes))
        {
            File.Delete(packed);
            throw new GizletException(GizletError.ImageBadChecksum, file);
        }
        var image = await UnpackAsync(packed, raw, p => progress?.Report(("unpack", p)), cancellationToken).ConfigureAwait(false);
        File.WriteAllText(rawSum + ".tmp", $"{image.Sha256} {image.Size} {expected}");
        File.Move(rawSum + ".tmp", rawSum, overwrite: true);
        File.Delete(packed);
        return image with { Official = true, Tag = release.Tag };
    }

    /// <summary>A local <c>.img</c>, hashed where it is, or an <c>.img.gz</c>, unpacked into the cache.</summary>
    public async Task<CardImage> LocalAsync(string path, IProgress<(string Stage, double Fraction)>? progress = null, CancellationToken cancellationToken = default)
    {
        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var folder = Path.Combine(directory, "local");
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);
            return await UnpackAsync(path, Path.Combine(folder, "card.img"), p => progress?.Report(("unpack", p)), cancellationToken).ConfigureAwait(false);
        }
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > MaxImageBytes) throw new GizletException(GizletError.ImageTooLarge, $"{file.Length} bytes");
        var hash = await HashAsync(file, file.Length, p => progress?.Report(("check", p)), cancellationToken).ConfigureAwait(false);
        return new CardImage(Path.GetFullPath(path), file.Length, hash, false, null);
    }

    internal static string? ChecksumFor(string sums, string file)
    {
        foreach (var line in sums.Split('\n'))
        {
            var match = Regex.Match(line.TrimEnd('\r'), @"^([0-9a-f]{64}) +\*?(.+?)\s*$");
            if (match.Success && match.Groups[2].Value == file) return match.Groups[1].Value;
        }
        return null;
    }

    async Task DownloadFileAsync(Uri url, string path, string tag, Action<double> progress, CancellationToken cancellationToken)
    {
        var partial = path + ".partial";
        var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        var response = await SendAsync(url, have, cancellationToken).ConfigureAwait(false);
        // A partial download cut short after its last byte asks for nothing more: start again.
        if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable && have > 0)
        {
            response.Dispose();
            File.Delete(partial);
            have = 0;
            response = await SendAsync(url, 0, cancellationToken).ConfigureAwait(false);
        }
        using var answer = response;
        response.EnsureSuccessStatusCode();
        CheckFinal(response, tag);
        var append = have > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (!append) have = 0;
        var total = have + (response.Content.Headers.ContentLength ?? 0);
        if (total > MaxImageBytes) throw new GizletException(GizletError.ImageTooLarge, $"{total} bytes");
        await using (var output = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
        await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                have += read;
                if (have > MaxImageBytes) throw new GizletException(GizletError.ImageTooLarge, $"{have} bytes");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                if (total > 0) progress((double)have / total);
            }
        }
        File.Move(partial, path, overwrite: true);
    }

    async Task<HttpResponseMessage> SendAsync(Uri url, long from, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    static async Task<CardImage> UnpackAsync(string packed, string raw, Action<double> progress, CancellationToken cancellationToken)
    {
        var temporary = raw + ".partial";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        try
        {
            await using (var input = new FileStream(packed, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await gzip.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > MaxImageBytes) throw new GizletException(GizletError.ImageTooLarge, $"over {MaxImageBytes} bytes unpacked");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress((double)input.Position / input.Length);
                }
            }
            File.Move(temporary, raw, overwrite: true);
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.ImageBadLayout, $"not a gzip file: {e.Message}", e);
        }
        finally
        {
            File.Delete(temporary);
        }
        return new CardImage(raw, size, Convert.ToHexStringLower(hash.GetHashAndReset()), false, null);
    }

    static async Task<string> HashAsync(Stream stream, long total, Action<double> progress, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            done += read;
            if (total > 0) progress((double)done / total);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
