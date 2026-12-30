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
public sealed record OsRelease(string Tag, Uri Image, Uri Checksums, string? ImageSha256 = null, long? ImageBytes = null, string Board = OsImages.R36S)
{
    /// <summary>The release's <c>manifest.json</c> as signed, and its signature: what a card's system update carries.</summary>
    public byte[]? Manifest { get; init; }
    public string? Signature { get; init; }
}

/// <summary>A file of a release's over-the-air update (<c>ota.runtime</c>, <c>ota.launcher</c>), as its signed manifest names it.</summary>
public sealed record OtaFile(string Path, string Sha256, long Bytes);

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
    public const string R36 = "gameconsole/r36";
    public const string Rk3326 = "rockchip/rk3326";
    public const string Rk3566 = "rockchip/rk3566";
    public const string H700 = "allwinner/h700";
    public const string H700Lpddr3 = "allwinner/h700-lpddr3";
    public const string A133 = "allwinner/a133";

    /// <summary>
    /// Canonical SoC board identifier, collapsing legacy RK3326 board aliases.
    /// <see cref="H700"/> (LPDDR4) and <see cref="H700Lpddr3"/> (LPDDR3) stay distinct because their
    /// 8 KiB SPL bootloaders are incompatible.
    /// </summary>
    public static string CanonicalBoard(string board)
    {
        ArgumentNullException.ThrowIfNull(board);
        return board is R36 or R36S ? Rk3326 : board;
    }

    /// <summary>
    /// SoC DTB family whose <c>dtbs/</c> Start board files are interchangeable (<see cref="H700"/> and
    /// <see cref="H700Lpddr3"/> share the same kernel and DTBs while keeping distinct canonical OS images).
    /// </summary>
    public static string DtbFamily(string board)
    {
        var canonical = CanonicalBoard(board);
        return canonical == H700Lpddr3 ? H700 : canonical;
    }

    /// <summary>Whether two OS boards share the same <c>dtbs/</c> Start board family.</summary>
    public static bool SharesStartBoards(string? left, string? right) =>
        left is not null && right is not null
        && string.Equals(DtbFamily(left), DtbFamily(right), StringComparison.Ordinal);

    /// <summary>Whether two OS boards are incompatible memory variants of the same SoC family (e.g. H700 LPDDR4 vs LPDDR3).</summary>
    public static bool IsMemoryVariantMismatch(string? cardBoard, string? targetBoard) =>
        cardBoard is not null && targetBoard is not null
        && !string.Equals(CanonicalBoard(cardBoard), CanonicalBoard(targetBoard), StringComparison.Ordinal)
        && SharesStartBoards(cardBoard, targetBoard);

    /// <summary>Board identifiers compatible with <paramref name="board"/>, preferred name first.</summary>
    public static IReadOnlyList<string> CompatibleBoards(string board)
    {
        ArgumentNullException.ThrowIfNull(board);
        return CanonicalBoard(board) == Rk3326
            ? [Rk3326, R36, R36S]
            : [board];
    }

    /// <summary>Orders boards with the primary RK3326 family first, then by ordinal identifier.</summary>
    public static IReadOnlyList<string> SortBoards(IEnumerable<string> boards)
    {
        ArgumentNullException.ThrowIfNull(boards);
        return boards.OrderBy(BoardRank).ThenBy(b => b, StringComparer.Ordinal).ToList();
    }

    static int BoardRank(string board) => board switch
    {
        Rk3326 => 0,
        R36 => 1,
        R36S => 2,
        _ => 3,
    };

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
        var manifest = await GetBytesAsync(fetchManifestUrl, tag, cancellationToken).ConfigureAwait(false);
        var signature = System.Text.Encoding.UTF8.GetString(await GetBytesAsync(fetchSignatureUrl, tag, cancellationToken).ConfigureAwait(false));
        return ParseImages(manifest, signature, fetchManifestUrl);
    }

    /// <summary>Fetches and verifies a specific release tag's signed manifest for <paramref name="board"/>.</summary>
    public async Task<OsRelease> ReleaseAsync(string tag, string board, CancellationToken cancellationToken = default)
    {
        if (!Tag().IsMatch(tag) || !BoardId().IsMatch(board))
        {
            throw new GizletException(GizletError.ImageBadLayout, "invalid release tag or board");
        }
        var manifestUrl = new Uri($"{site.OriginText}/assets/releases/{tag}/manifest.json");
        var signatureUrl = new Uri($"{site.OriginText}/assets/releases/{tag}/manifest.json.sig");
        if (!Pinned(manifestUrl, tag) || !Pinned(signatureUrl, tag))
        {
            throw new GizletException(GizletError.SignatureInvalid, $"HTTPS required: {manifestUrl}");
        }
        var manifest = await GetBytesAsync(manifestUrl, tag, cancellationToken).ConfigureAwait(false);
        var signature = System.Text.Encoding.UTF8.GetString(await GetBytesAsync(signatureUrl, tag, cancellationToken).ConfigureAwait(false));
        var images = ParseImages(manifest, signature, manifestUrl);
        return images.TryGetValue(board, out var release)
            ? release
            : throw new GizletException(GizletError.ImageBadLayout, $"release {tag} has no image for {board}");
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
    bool Pinned(Uri url, string tag) =>
        site.AllowsScheme(url) && site.IsSameOrigin(url)
        && string.IsNullOrEmpty(url.UserInfo)
        && url.AbsolutePath.StartsWith($"/assets/releases/{tag}/", StringComparison.Ordinal)
        && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment)
        && !url.AbsolutePath.Contains("/../", StringComparison.Ordinal);

    static bool OnReleaseHost(Uri url, string host, bool allowQuery = false) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort
        && string.Equals(url.Host, host, StringComparison.OrdinalIgnoreCase)
        && url.AbsolutePath.StartsWith("/assets/releases/", StringComparison.Ordinal)
        && url.UserInfo.Length == 0 && url.Fragment.Length == 0
        && !url.OriginalString.Contains('#')
        && (allowQuery
            ? IsOptionalSafeSignedQuery(url)
            : url.Query.Length == 0 && !url.OriginalString.Contains('?'));

    static bool IsOptionalSafeSignedQuery(Uri url)
    {
        var raw = url.OriginalString;
        var q = raw.IndexOf('?');
        if (q < 0) return url.Query.Length == 0;
        var query = raw[(q + 1)..];
        if (query.Length == 0 || query.Length > 2048) return false;
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (c == '%')
            {
                if (i + 2 >= query.Length || !char.IsAsciiHexDigit(query[i + 1]) || !char.IsAsciiHexDigit(query[i + 2]))
                {
                    return false;
                }
                i += 2;
                continue;
            }
            if (!(char.IsAsciiLetterOrDigit(c) || "-_.~=&+/:,".Contains(c)))
            {
                return false;
            }
        }
        return true;
    }

    // Only versioned release GETs opt in. Keep discovery on the active site.
    static HttpRequestMessage ReleaseRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (OnReleaseHost(url, "gizlet.cc")) request.Headers.Add("X-Gizlet-Download-Redirect", "1");
        return request;
    }

    void CheckFinal(HttpResponseMessage response, Uri requested, string tag)
    {
        // HttpClient may change RequestMessage.RequestUri while following redirects.
        // Check against the original pinned URI, never a host supplied by the manifest.
        var final = response.RequestMessage?.RequestUri;
        if (final is not null && Pinned(final, tag)) return;
        if (final is not null && OnReleaseHost(requested, "gizlet.cc") && OnReleaseHost(final, "dl.gizway.com", allowQuery: true)
            && final.AbsolutePath == requested.AbsolutePath) return;

        throw new GizletException(GizletError.SignatureInvalid, $"unexpected redirect for {requested}");
    }

    async Task<byte[]> GetBytesAsync(Uri url, string tag, CancellationToken cancellationToken)
    {
        using var request = ReleaseRequest(url);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        CheckFinal(response, url, tag);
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
                releases.Add(board, ParseImage(tag, at, image, board) with { Manifest = manifest, Signature = signature });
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

    /// <summary>
    /// Removes all cached release folders (image, checksum, partial downloads, and system bundle)
    /// for <paramref name="board"/> without touching <c>boards/</c>, <c>local/</c>, or other boards.
    /// </summary>
    public void DeleteCached(string board)
    {
        var folder = BoardFolder(board);
        if (!Directory.Exists(folder)) return;
        foreach (var entry in Directory.GetDirectories(folder, "v*"))
        {
            var name = Path.GetFileName(entry);
            if (!Tag().IsMatch(name)) continue;
            Directory.Delete(entry, recursive: true);
        }
        if (board != R36S)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Removes a single release tag folder (including incomplete <c>.partial</c> files) for
    /// <paramref name="board"/> without affecting other cached tags, <c>boards/</c>, or <c>local/</c>.
    /// </summary>
    public void DeleteCachedTag(string board, string tag)
    {
        if (!Tag().IsMatch(tag)) throw new GizletException(GizletError.ImageBadLayout, "invalid release tag");
        var folder = Path.Combine(BoardFolder(board), tag);
        if (!Directory.Exists(folder)) return;
        Directory.Delete(folder, recursive: true);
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
        var sums = System.Text.Encoding.UTF8.GetString(await GetBytesAsync(release.Checksums, release.Tag, cancellationToken).ConfigureAwait(false));
        var expected = ChecksumFor(sums, file) ?? throw new GizletException(GizletError.ImageBadChecksum, $"SHA256SUMS does not list {file}");
        // The signed digest, when the release has one, decides; SHA256SUMS must agree with it.
        if (release.ImageSha256 is { } signed && signed != expected) throw new GizletException(GizletError.ImageBadChecksum, "SHA256SUMS differs from the signed manifest");
        if (!Tag().IsMatch(release.Tag)) throw new GizletException(GizletError.ImageBadLayout, "invalid release tag");
        var folder = Path.Combine(BoardFolder(release.Board), release.Tag);
        Directory.CreateDirectory(folder);
        var raw = Path.Combine(folder, "card.img");
        var rawSum = raw + ".sha256";
        var packed = Path.Combine(folder, file);
        if (ReadCached(raw, release.Tag, expected) is { } cached)
        {
            await DownloadSystemAsync(release, progress, cancellationToken).ConfigureAwait(false);
            return cached;
        }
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
        // The same release's runtime and Launcher, for updating a card's system offline.
        await DownloadSystemAsync(release, progress, cancellationToken).ConfigureAwait(false);
        return image with { Official = true, Tag = release.Tag };
    }

    /// <summary>
    /// The runtime and Launcher files of a release's over-the-air update, from its signed manifest;
    /// none for a release without one.
    /// </summary>
    public static IReadOnlyList<OtaFile> OtaFiles(byte[] manifest)
    {
        using var document = JsonDocument.Parse(manifest);
        if (!document.RootElement.TryGetProperty("ota", out var ota) || ota.ValueKind != JsonValueKind.Object) return [];
        var files = new List<OtaFile>();
        foreach (var part in new[] { "runtime", "launcher" })
        {
            if (!ota.TryGetProperty(part, out var file) || file.ValueKind != JsonValueKind.Object) return [];
            var path = file.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            var sha = file.TryGetProperty("sha256", out var s) ? s.GetString() ?? "" : "";
            if (!RelativePath().IsMatch(path) || path.Contains("..", StringComparison.Ordinal) || sha.Length != 64 || !sha.All(Uri.IsHexDigit)
                || !file.TryGetProperty("bytes", out var b) || !b.TryGetInt64(out var bytes) || bytes <= 0)
            {
                throw new GizletException(GizletError.ImageBadLayout, $"ota.{part}");
            }
            files.Add(new OtaFile(path, sha.ToLowerInvariant(), bytes));
        }
        return files;
    }

    /// <summary>
    /// The folder holding a release's system update for a card, laid out as
    /// <c>&lt;site&gt;/assets/releases/&lt;tag&gt;/</c> (<c>manifest.json</c>, <c>manifest.json.sig</c>
    /// and the files of <see cref="OtaFiles"/>), when it was downloaded whole; null otherwise.
    /// </summary>
    public string? CachedSystem(string board, string tag)
    {
        if (!Tag().IsMatch(tag)) return null;
        var folder = Path.Combine(BoardFolder(board), tag, "system");
        try
        {
            var manifest = Path.Combine(folder, "manifest.json");
            if (!File.Exists(Path.Combine(folder, ".complete")) || !File.Exists(manifest) || !File.Exists(manifest + ".sig")) return null;
            var bytes = File.ReadAllBytes(manifest);
            if (!SshSignature.Verify(bytes, File.ReadAllText(manifest + ".sig"), trusted, Namespace)) return null;
            var files = OtaFiles(bytes);
            if (files.Count == 0) return null;
            foreach (var file in files)
            {
                var path = Path.Combine(folder, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path) || new FileInfo(path).Length != file.Bytes) return null;
            }
            return folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or GizletException)
        {
            return null;
        }
    }

    /// <summary>The bytes of a downloaded system update folder.</summary>
    public static long FolderBytes(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith('.')).Sum(f => new FileInfo(f).Length);

    /// <summary>
    /// Downloads a release's system update for cards: its signed manifest and signature, and the
    /// runtime and Launcher files it names, each checked against the manifest's size and SHA-256.
    /// Null for a release without one.
    /// </summary>
    public async Task<string?> DownloadSystemAsync(OsRelease release, IProgress<(string Stage, double Fraction)>? progress = null, CancellationToken cancellationToken = default)
    {
        if (release.Manifest is not { } manifest || release.Signature is not { } signature) return null;
        if (!SshSignature.Verify(manifest, signature, trusted, Namespace)) throw new GizletException(GizletError.SignatureInvalid, release.Tag);
        var files = OtaFiles(manifest);
        if (files.Count == 0) return null;
        if (CachedSystem(release.Board, release.Tag) is { } cached) return cached;
        var folder = Path.Combine(BoardFolder(release.Board), release.Tag, "system");
        Directory.CreateDirectory(folder);
        File.Delete(Path.Combine(folder, ".complete"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "manifest.json"), manifest, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest.json.sig"), signature, cancellationToken).ConfigureAwait(false);
        var total = files.Sum(f => f.Bytes);
        long done = 0;
        foreach (var file in files)
        {
            var url = new Uri($"{site.OriginText}/assets/releases/{release.Tag}/{file.Path}");
            if (!Pinned(url, release.Tag)) throw new GizletException(GizletError.SignatureInvalid, url.ToString());
            var path = Path.Combine(folder, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length == file.Bytes && await Sha256Async(path, cancellationToken).ConfigureAwait(false) == file.Sha256)
            {
                done += file.Bytes;
                continue;
            }
            var before = done;
            await DownloadFileAsync(url, path, release.Tag, p => progress?.Report(("system", (before + p * file.Bytes) / total)), cancellationToken).ConfigureAwait(false);
            if (new FileInfo(path).Length != file.Bytes || await Sha256Async(path, cancellationToken).ConfigureAwait(false) != file.Sha256)
            {
                File.Delete(path);
                throw new GizletException(GizletError.ImageBadChecksum, file.Path);
            }
            done += file.Bytes;
        }
        await File.WriteAllTextAsync(Path.Combine(folder, ".complete"), release.Tag, cancellationToken).ConfigureAwait(false);
        return folder;
    }

    static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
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
        LocalImagePath.Validate(path);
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
        CheckFinal(response, url, tag);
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
        using var request = ReleaseRequest(url);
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
