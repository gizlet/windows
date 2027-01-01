using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Lan;

/// <summary>Stage of uploading and applying a package or system update on a handheld.</summary>
public enum HandheldInstallStage
{
    Uploading,
    Installing,
}

/// <summary>A request to a handheld that failed: its status and <c>code</c>, or <c>network</c> when nothing answered.</summary>
public class HandheldException(int status, string code, string? message = null, Exception? inner = null)
    : Exception(message is { Length: > 0 } ? message : code, inner)
{
    public const string Network = "network";
    public const string Unauthorized = "unauthorized";
    public const string Exists = "exists";

    /// <summary>This PC closed its connection to the handheld while the request waited or ran.</summary>
    public const string Closed = "closed";

    public int Status { get; } = status;
    public string Code { get; } = code;
    public bool IsUnauthorized => Status == 401;
}

/// <summary>
/// What answered at the handheld's address showed another key than the one gizlet.io recorded for it:
/// nothing was sent to it.
/// </summary>
public sealed class HandheldIdentityException(string expected, string presented)
    : HandheldException(0, "identity", $"the handheld showed the key {presented}, not {expected}")
{
    public string Expected { get; } = expected;
    public string Presented { get; } = presented;
}

/// <summary>Accepts a TLS certificate only when its key is the handheld's, and remembers the key shown otherwise.</summary>
public sealed class LanPin(string expected)
{
    public string Expected { get; } = expected;

    /// <summary>The key a certificate showed that was not <see cref="Expected"/>; null until one did.</summary>
    public string? Presented { get; private set; }

    public bool Accept(X509Certificate? certificate)
    {
        if (LanKey.Check(certificate, Expected, out var presented)) return true;
        Presented = presented ?? "";
        return false;
    }

    /// <summary>Options for a TLS connection to the handheld: its key decides, not a certificate authority or a name.</summary>
    public SslClientAuthenticationOptions Options() => new()
    {
        RemoteCertificateValidationCallback = (_, certificate, _, _) => Accept(certificate),
        EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
    };
}

/// <summary>
/// A handheld's own server on this network (gizlet/os <c>gizlet remote serve</c>): HTTPS on port 443
/// with the certificate whose key gizlet.io recorded for it, and nothing else. Its session comes
/// from a ticket: the handheld gives a nonce, gizlet.io signs a ticket for it naming this handheld,
/// and the handheld trades the ticket for a session; a session that ends (401) is got again once.
/// The account's own gizlet.io token is never sent here.
/// </summary>
public sealed partial class HandheldClient : IDisposable
{
    public const int Port = 443;

    /// <summary>The largest piece of an upload the handheld takes at once.</summary>
    public const int Chunk = 8 << 20;

    /// <summary>Which uploads are this client's: the handheld finds an upload again by it.</summary>
    public const string ClientHeader = "X-Gizlet-Client";

    static readonly TimeSpan Short = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    /// <summary>How long a download may get nothing before it is given up: set lower by tests.</summary>
    internal TimeSpan Idle { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How many rounds an upload may go without the handheld taking more of it.</summary>
    const int MaxStalls = 20;

    readonly HttpClient http;
    readonly LanPin? pin;
    readonly Func<string, CancellationToken, Task<string>>? tickets;
    readonly SemaphoreSlim signing = new(1, 1);

    /// <summary>
    /// Installs, uninstalls and Store origin records on this handheld, one at a time: the handheld's
    /// installer rewrites <c>origins.json</c> as well, and a record is read, changed and written back whole.
    /// </summary>
    readonly SemaphoreSlim changing = new(1, 1);

    /// <summary>
    /// Ends with the client: every request, and every wait for <see cref="signing"/> or <see cref="changing"/>,
    /// stops then with <see cref="HandheldException.Closed"/>. The semaphores are never disposed, so an
    /// operation that ends after it still releases what it holds.
    /// </summary>
    readonly CancellationTokenSource lifetime = new();
    readonly string client = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString("x", CultureInfo.InvariantCulture);

    /// <param name="tickets">Asks gizlet.io for a ticket for the handheld's nonce; without it, the client uses <see cref="Token"/> as it is.</param>
    public HandheldClient(IPAddress address, string key, Func<string, CancellationToken, Task<string>>? tickets = null)
        : this(OriginOf(address), new LanPin(key), tickets)
    {
    }

    HandheldClient(Uri origin, LanPin pin, Func<string, CancellationToken, Task<string>>? tickets)
        : this(origin, pin.Expected, new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            SslOptions = pin.Options(),
        }, tickets)
    {
        this.pin = pin;
    }

    /// <summary>A client over <paramref name="handler"/>, for tests and the demo handhelds; it checks no certificate itself.</summary>
    /// <param name="disposeHandler">Whether closing the client disposes <paramref name="handler"/>, which other clients may share.</param>
    public HandheldClient(Uri origin, string key, HttpMessageHandler handler, Func<string, CancellationToken, Task<string>>? tickets = null, bool disposeHandler = true)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(handler);
        Origin = origin;
        Key = key;
        this.tickets = tickets;
        http = new HttpClient(handler, disposeHandler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary><c>https://ADDRESS/</c>, an IPv6 address in brackets.</summary>
    public static Uri OriginOf(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        return new Uri($"https://{host}/");
    }

    public Uri Origin { get; }
    public string Key { get; }

    /// <summary>The session the handheld gave, sent as <c>Authorization: Bearer</c>.</summary>
    public string? Token { get; set; }

    /// <summary>Closes the connection: whatever is waiting or running ends with <see cref="HandheldException.Closed"/>.</summary>
    public void Dispose()
    {
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        http.Dispose();
    }

    static HandheldException ClosedError(Exception? inner = null) => new(0, HandheldException.Closed, "this PC closed its connection to the handheld", inner);

    /// <summary>Waits for <paramref name="semaphore"/>, giving up with <see cref="HandheldException.Closed"/> once the client is closed.</summary>
    async Task EnterAsync(SemaphoreSlim semaphore, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            await semaphore.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw ClosedError(e);
        }
    }

    // --- The session --------------------------------------------------------------------------

    /// <summary><c>GET /lan/v1/challenge</c>: a nonce the handheld takes once, for a little while.</summary>
    public async Task<string> ChallengeAsync(CancellationToken cancellationToken = default)
    {
        var answer = await JsonAsync<Challenge>(HttpMethod.Get, "lan/v1/challenge", null, cancellationToken, authorize: false).ConfigureAwait(false);
        return answer.Nonce is { } nonce && NonceShape().IsMatch(nonce) ? nonce : throw new HandheldException(200, "bad_answer", "the handheld gave no nonce");
    }

    /// <summary><c>POST /lan/v1/session</c>: a ticket from gizlet.io traded for a session.</summary>
    public async Task<LanSession> SessionAsync(string ticket, CancellationToken cancellationToken = default)
    {
        var answer = await JsonAsync<SessionAnswer>(HttpMethod.Post, "lan/v1/session", () => Json(new { ticket }), cancellationToken, authorize: false).ConfigureAwait(false);
        if (answer.Token is not { Length: > 0 } token) throw new HandheldException(200, "bad_answer", "the handheld gave no session");
        return new LanSession(token, TimeSpan.FromSeconds(Math.Max(answer.ExpiresIn ?? 0, 0)));
    }

    /// <summary>Gets a session: a nonce from the handheld, a ticket for it from gizlet.io, and the session for that.</summary>
    public async Task SignInAsync(CancellationToken cancellationToken = default)
    {
        if (tickets is null) throw new InvalidOperationException("no way to get a ticket");
        var before = Token;
        await EnterAsync(signing, cancellationToken).ConfigureAwait(false);
        try
        {
            // Another request got a new session meanwhile.
            if (Token is not null && Token != before) return;
            var nonce = await ChallengeAsync(cancellationToken).ConfigureAwait(false);
            var ticket = await tickets(nonce, cancellationToken).ConfigureAwait(false);
            Token = (await SessionAsync(ticket, cancellationToken).ConfigureAwait(false)).Token;
        }
        finally
        {
            signing.Release();
        }
    }

    /// <summary>
    /// Closes the connection and ends this PC's session on the handheld: everything running or waiting its
    /// turn ends at once with <see cref="HandheldException.Closed"/> (and no new session is got), then
    /// <c>DELETE /lan/v1/session</c> is sent, best effort, for at most <paramref name="revoke"/> (5 s).
    /// </summary>
    public async Task CloseAsync(TimeSpan? revoke = null)
    {
        if (lifetime.IsCancellationRequested) return;
        var session = Token;
        lifetime.Cancel();
        Token = null;
        try
        {
            if (session is null) return;
            using var limit = new CancellationTokenSource(revoke ?? TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(Origin, "lan/v1/session"));
            request.Headers.TryAddWithoutValidation(ClientHeader, client);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
            using var response = await http.SendAsync(request, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
        }
        finally
        {
            http.Dispose();
        }
    }

    // --- The handheld ----------------------------------------------------------------------------

    public Task<HandheldInfo> InfoAsync(CancellationToken cancellationToken = default) =>
        JsonAsync<HandheldInfo>(HttpMethod.Get, "api/info", null, cancellationToken);

    public Task<HandheldPrograms> ProgramsAsync(CancellationToken cancellationToken = default) =>
        JsonAsync<HandheldPrograms>(HttpMethod.Get, "api/apps", null, cancellationToken);

    public Task<HandheldFolder> ListAsync(string path, CancellationToken cancellationToken = default) =>
        JsonAsync<HandheldFolder>(HttpMethod.Get, $"api/list?path={Uri.EscapeDataString(path)}", null, cancellationToken);

    public Task MkdirAsync(string path, CancellationToken cancellationToken = default) =>
        JsonAsync<JsonElement>(HttpMethod.Post, "api/mkdir", () => Json(new { path }), cancellationToken);

    /// <summary>
    /// Ensures POSIX directory <paramref name="remotePath"/> and any missing parent segments exist on the handheld.
    /// Segments already present in <paramref name="knownDirs"/> are skipped; when <c>POST /api/mkdir</c> returns
    /// <c>409 exists</c>, verifies via <see cref="ListAsync"/> that the path is a directory and rethrows if a file occupies it.
    /// </summary>
    public async Task EnsureDirectoryAsync(string remotePath, ISet<string>? knownDirs = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remotePath);
        var normalized = "/" + remotePath.Trim('/');
        if (normalized == "/")
        {
            knownDirs?.Add("/");
            return;
        }
        if (knownDirs?.Contains(normalized) == true) return;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var segment in segments)
        {
            current = current.Length == 0 ? "/" + segment : $"{current}/{segment}";
            if (knownDirs?.Contains(current) == true) continue;
            try
            {
                await MkdirAsync(current, cancellationToken).ConfigureAwait(false);
                knownDirs?.Add(current);
            }
            catch (HandheldException e) when (e.Status == 409 && e.Code == HandheldException.Exists)
            {
                try
                {
                    await ListAsync(current, cancellationToken).ConfigureAwait(false);
                    knownDirs?.Add(current);
                }
                catch (HandheldException listError) when (listError.Code != HandheldException.Network
                    && listError.Code != HandheldException.Closed
                    && !listError.IsUnauthorized)
                {
                    throw e;
                }
            }
        }
    }

    public async Task<int> DeleteAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        (await JsonAsync<Deleted>(HttpMethod.Post, "api/delete", () => Json(new { paths }), cancellationToken).ConfigureAwait(false)).Count;

    /// <summary>Installs a <c>.gzl</c> already on the handheld; the handheld deletes it when it was uploaded only for this.</summary>
    public Task<HandheldInstalled> InstallAsync(string path, CancellationToken cancellationToken = default) =>
        JsonAsync<HandheldInstalled>(HttpMethod.Post, "api/install", () => Json(new { path }), cancellationToken, Long);

    /// <summary>
    /// Installs a package already on the handheld as <see cref="InstallAsync(string, CancellationToken)"/> does, and
    /// asks the handheld to record <paramref name="origin"/> as where it came from, over any earlier record.
    /// A handheld that does answers <see cref="HandheldInstalled.OriginRecorded"/>; one from before installs it
    /// as a file and does not.
    /// </summary>
    public Task<HandheldInstalled> InstallAsync(string path, HandheldOrigin origin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        return JsonAsync<HandheldInstalled>(HttpMethod.Post, "api/install",
            () => Json(new JsonObject { ["path"] = path, ["origin"] = HandheldOrigins.Record(origin) }), cancellationToken, Long);
    }

    /// <summary>A companion file (such as a Schema 4 <c>.gzla</c> asset pack) uploaded alongside a <c>.gzl</c> under <see cref="RemoteName"/>.</summary>
    public sealed record CompanionUpload(string LocalPath, string RemoteName);

    /// <summary>
    /// Resolves canonical sibling <c>&lt;id&gt;-assets-&lt;name&gt;.gzla</c> companion uploads for a local
    /// <c>.gzl</c> file; returns an empty list for non-split packages, skips <c>download = false</c>
    /// slots, includes optional hosted packs if present, and throws <see cref="GizletError.PackageMissingAsset"/>
    /// if a required hosted companion is missing.
    /// </summary>
    public static IReadOnlyList<CompanionUpload> ResolveSiblingCompanions(string packagePath)
    {
        (string Id, IReadOnlyList<Packages.ManifestAsset> Assets)? declared;
        try
        {
            declared = Card.HandheldPackage.ReadSplitDeclaration(packagePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw LocalTransferException.From(LocalTransferStage.Open, packagePath, e);
        }
        if (declared is not { } split) return [];
        var folder = Path.GetDirectoryName(Path.GetFullPath(packagePath)) ?? "";
        var uploads = new List<CompanionUpload>(split.Assets.Count);
        foreach (var asset in split.Assets)
        {
            if (!asset.Download) continue;
            var fileName = Packages.PackageManifest.AssetFileName(split.Id, asset.Name);
            var full = Path.Combine(folder, fileName);
            if (!File.Exists(full))
            {
                if (asset.Required) throw new GizletException(GizletError.PackageMissingAsset, fileName);
                continue;
            }
            uploads.Add(new CompanionUpload(full, fileName));
        }
        return uploads;
    }

    /// <summary>
    /// Builds canonical <c>&lt;id&gt;-assets-&lt;name&gt;.gzla</c> companion uploads for a cached handheld
    /// package whose <c>.gzla</c> blobs are stored by content hash in <see cref="Card.HandheldCache"/>.
    /// </summary>
    public static IReadOnlyList<CompanionUpload> CompanionsFor(Card.CachedPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Assets is not { Count: > 0 }) return [];
        var uploads = new List<CompanionUpload>(package.Assets.Count);
        foreach (var asset in package.Assets)
        {
            var remoteName = Packages.PackageManifest.AssetFileName(package.Id, asset.Name);
            if (!File.Exists(asset.Path))
                throw new GizletException(GizletError.PackageMissingAsset, remoteName);
            uploads.Add(new CompanionUpload(asset.Path, remoteName));
        }
        return uploads;
    }

    /// <summary>Copies a <c>.gzl</c> from this PC into a folder of its own under <paramref name="uploads"/> and installs it.</summary>
    public Task<HandheldInstalled> InstallFileAsync(string file, string uploads, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        InstallFileAsync(file, uploads, companionFiles: null, progress, stage: null, cancellationToken);

    /// <summary>Copies a <c>.gzl</c> and any companion <c>.gzla</c> packs into a folder of their own under <paramref name="uploads"/> and installs them.</summary>
    public Task<HandheldInstalled> InstallFileAsync(string file, string uploads, IReadOnlyList<CompanionUpload>? companionFiles,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        InstallFileAsync(file, uploads, companionFiles, progress, stage: null, cancellationToken);

    /// <summary>Copies a <c>.gzl</c> and any companion <c>.gzla</c> packs into a folder of their own under <paramref name="uploads"/> and installs them, reporting stage changes.</summary>
    public async Task<HandheldInstalled> InstallFileAsync(string file, string uploads, IReadOnlyList<CompanionUpload>? companionFiles,
        IProgress<long>? progress, IProgress<HandheldInstallStage>? stage, CancellationToken cancellationToken = default)
    {
        await EnterAsync(changing, cancellationToken).ConfigureAwait(false);
        try
        {
            return await UploadAndInstallAsync(file, uploads, null, companionFiles, progress, stage, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            changing.Release();
        }
    }

    /// <summary>
    /// Installs a Store package as <see cref="InstallFileAsync"/> does, and has where it came from recorded in
    /// <c>&lt;device&gt;/store/origins.json</c>, over any earlier record, when the handheld installed
    /// <paramref name="id"/>. It replaces whatever the handheld has installed with that ID, from another
    /// repository or a file too, and the handheld keeps every profile's saves. The handheld records the origin
    /// with the install; one from before that installs it as a file, so the record is written here afterwards.
    /// A record that cannot be written leaves the install as it is, <see cref="HandheldInstalled.OriginRecorded"/> false.
    /// </summary>
    /// <param name="device">The handheld's <c>device</c> place, such as <c>/data/device</c>.</param>
    public Task<HandheldInstalled> InstallStoreFileAsync(string file, string uploads, string device, string id, HandheldOrigin origin,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        InstallStoreFileAsync(file, uploads, device, id, origin, companionFiles: null, progress, stage: null, cancellationToken);

    public Task<HandheldInstalled> InstallStoreFileAsync(string file, string uploads, string device, string id, HandheldOrigin origin,
        IReadOnlyList<CompanionUpload>? companionFiles, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        InstallStoreFileAsync(file, uploads, device, id, origin, companionFiles, progress, stage: null, cancellationToken);

    public async Task<HandheldInstalled> InstallStoreFileAsync(string file, string uploads, string device, string id, HandheldOrigin origin,
        IReadOnlyList<CompanionUpload>? companionFiles, IProgress<long>? progress, IProgress<HandheldInstallStage>? stage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        await EnterAsync(changing, cancellationToken).ConfigureAwait(false);
        try
        {
            var installed = await UploadAndInstallAsync(file, uploads, origin, companionFiles, progress, stage, cancellationToken).ConfigureAwait(false);
            if (installed.OriginRecorded || installed.Id != id) return installed;
            try
            {
                await RecordOriginAsync(device, id, origin, cancellationToken).ConfigureAwait(false);
                return installed with { OriginRecorded = true };
            }
            catch (HandheldException)
            {
                return installed;
            }
        }
        finally
        {
            changing.Release();
        }
    }

    async Task<HandheldInstalled> UploadAndInstallAsync(string file, string uploads, HandheldOrigin? origin,
        IReadOnlyList<CompanionUpload>? companionFiles, IProgress<long>? progress, IProgress<HandheldInstallStage>? stage, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(file);
        if (!HandheldPaths.IsName(name) || !name.EndsWith(".gzl", StringComparison.OrdinalIgnoreCase)) name = "package.gzl";
        var remoteDir = HandheldPaths.Join(uploads, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        var uploadedCompanions = new List<string>();
        try
        {
            stage?.Report(HandheldInstallStage.Uploading);
            if (companionFiles is { Count: > 0 })
            {
                foreach (var companion in companionFiles)
                {
                    if (!HandheldPaths.IsName(companion.RemoteName))
                        throw new ArgumentException($"Invalid companion file name: {companion.RemoteName}", nameof(companionFiles));
                    var remoteCompanion = HandheldPaths.Join(remoteDir, companion.RemoteName);
                    uploadedCompanions.Add(await UploadAsync(companion.LocalPath, remoteCompanion, replace: false, progress, cancellationToken).ConfigureAwait(false));
                }
            }
            var remote = HandheldPaths.Join(remoteDir, name);
            var at = await UploadAsync(file, remote, replace: false, progress, cancellationToken).ConfigureAwait(false);
            stage?.Report(HandheldInstallStage.Installing);
            return origin is null
                ? await InstallAsync(at, cancellationToken).ConfigureAwait(false)
                : await InstallAsync(at, origin, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (uploadedCompanions.Count > 0)
            {
                try
                {
                    await DeleteAsync(uploadedCompanions, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HandheldException or IOException or OperationCanceledException)
                {
                }
            }
        }
    }

    /// <summary>The handheld's <c>origins.json</c>; empty when it has none yet.</summary>
    async Task<byte[]> ReadOriginsAsync(string device, CancellationToken cancellationToken)
    {
        try
        {
            using var file = new MemoryStream();
            await DownloadAsync(HandheldPaths.Join(device, HandheldOrigins.File), file, cancellationToken: cancellationToken).ConfigureAwait(false);
            return file.ToArray();
        }
        catch (HandheldException e) when (e.Status == 404)
        {
            return [];
        }
    }

    /// <summary>
    /// Sets one record of the handheld's <c>origins.json</c>, written back whole. The handheld has no way to
    /// change one record or to write only over what was read, and other PCs and the handheld's own Store
    /// write the file too: the file is written only when it is still as it was read just before, and read
    /// again after, until the record is there (a few times at most). Records written one after another all
    /// stay. Two PCs writing at the same moment can still lose one: a copy read before the other's write
    /// can land after that write was checked. Gizlet OS 0.6.4 and later record the origin with the install,
    /// under its installer's lock, and never get here.
    /// </summary>
    async Task RecordOriginAsync(string device, string id, HandheldOrigin origin, CancellationToken cancellationToken)
    {
        var path = HandheldPaths.Join(device, HandheldOrigins.File);
        for (var attempt = 0; attempt < MaxOriginWrites; attempt++)
        {
            var before = await ReadOriginsAsync(device, cancellationToken).ConfigureAwait(false);
            if (HandheldOrigins.Has(before, id, origin)) return;
            var written = HandheldOrigins.With(before, id, origin);
            // Changed since it was read: what was read may be missing a record written meanwhile.
            if (!(await ReadOriginsAsync(device, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(before)) continue;
            using (var source = new MemoryStream(written, writable: false))
            {
                await UploadAsync(source, written.Length, path, replace: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            // Another writer's file may have replaced this one right after: then it is written again.
            if (HandheldOrigins.Has(await ReadOriginsAsync(device, cancellationToken).ConfigureAwait(false), id, origin)) return;
        }
        throw new HandheldException(409, "origins_busy", "the handheld's Store records kept changing while this one was written");
    }

    /// <summary>How many times a Store record is tried before giving up.</summary>
    const int MaxOriginWrites = 6;

    public async Task UninstallAsync(string id, CancellationToken cancellationToken = default)
    {
        await EnterAsync(changing, cancellationToken).ConfigureAwait(false);
        try
        {
            await JsonAsync<JsonElement>(HttpMethod.Post, $"api/apps/{Uri.EscapeDataString(id)}/uninstall", () => Json(new { }), cancellationToken, Long).ConfigureAwait(false);
        }
        finally
        {
            changing.Release();
        }
    }

    public Task StartAsync(string id, CancellationToken cancellationToken = default) =>
        JsonAsync<JsonElement>(HttpMethod.Post, $"api/apps/{Uri.EscapeDataString(id)}/start", () => Json(new { }), cancellationToken);

    /// <summary>
    /// Applies a file already on the handheld to its system: a runtime image (<c>runtime</c>, <c>.sqfs</c>) or
    /// a signed Launcher bundle (<c>launcher</c>, <c>.gizlet</c>). What the handheld said comes back.
    /// </summary>
    public async Task<string> UpdateSystemAsync(string what, string path, CancellationToken cancellationToken = default)
    {
        if (what is not ("runtime" or "launcher")) throw new ArgumentException($"not runtime or launcher: {what}", nameof(what));
        var answer = await JsonAsync<SystemOutput>(HttpMethod.Post, $"api/system/{what}", () => Json(new { path }), cancellationToken, Long).ConfigureAwait(false);
        return answer.Output ?? "";
    }

    /// <summary>Copies a runtime image or Launcher bundle from this PC to the handheld and applies it.</summary>
    public Task<string> UpdateSystemFromFileAsync(string what, string file, string uploads, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        UpdateSystemFromFileAsync(what, file, uploads, progress, stage: null, cancellationToken);

    /// <summary>Copies a runtime image or Launcher bundle from this PC to the handheld and applies it, reporting stage changes.</summary>
    public async Task<string> UpdateSystemFromFileAsync(string what, string file, string uploads, IProgress<long>? progress,
        IProgress<HandheldInstallStage>? stage, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(file);
        if (!HandheldPaths.IsName(name)) name = what == "runtime" ? "runtime.sqfs" : "launcher.gizlet";
        var remote = HandheldPaths.Join(HandheldPaths.Join(uploads, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))), name);
        stage?.Report(HandheldInstallStage.Uploading);
        var at = await UploadAsync(file, remote, replace: false, progress, cancellationToken).ConfigureAwait(false);
        stage?.Report(HandheldInstallStage.Installing);
        return await UpdateSystemAsync(what, at, cancellationToken).ConfigureAwait(false);
    }

    public Task RestartLauncherAsync(CancellationToken cancellationToken = default) =>
        JsonAsync<JsonElement>(HttpMethod.Post, "api/system/restart-launcher", () => Json(new { }), cancellationToken);

    public Task RebootAsync(CancellationToken cancellationToken = default) =>
        JsonAsync<JsonElement>(HttpMethod.Post, "api/system/reboot", () => Json(new { }), cancellationToken);

    /// <summary>The last <paramref name="lines"/> lines of this boot's log (all units, <c>session</c>, or one unit), as text.</summary>
    public async Task<string> LogsAsync(int lines = HandheldLogs.DefaultLines, string? unit = null, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, HandheldLogs.QueryString(unit, lines), null, Long, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies a file of the handheld into <paramref name="destination"/>.</summary>
    public Task DownloadAsync(string path, Stream destination, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        CopyAsync($"api/file?path={Uri.EscapeDataString(path)}", destination, progress, cancellationToken);

    /// <summary>Copies a folder or file of the handheld, as a zip archive, into <paramref name="destination"/>.</summary>
    public Task ZipAsync(string path, Stream destination, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        CopyAsync($"api/zip?p={Uri.EscapeDataString(path)}", destination, progress, cancellationToken);

    /// <summary>
    /// Copies an answer's body into <paramref name="destination"/>: its headers within the usual time, then
    /// as long as data keeps coming, given up once nothing has come for <see cref="Idle"/>.
    /// </summary>
    async Task CopyAsync(string request, Stream destination, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var response = await SendAsync(HttpMethod.Get, request, null, Short, cancellationToken, headersOnly: true).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        Stream body;
        try
        {
            idle.CancelAfter(Idle);
            body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (Exception e) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or ObjectDisposedException or HttpRequestException or IOException)
        {
            throw ClosedError(e);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HandheldException(0, HandheldException.Network, "the handheld stopped sending", e);
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            throw new HandheldException(0, HandheldException.Network, e.Message, e);
        }

        await using (body)
        {
            var buffer = new byte[1 << 16];
            while (true)
            {
                int read;
                try
                {
                    idle.CancelAfter(Idle);
                    read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                catch (Exception e) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                    && e is OperationCanceledException or ObjectDisposedException or HttpRequestException or IOException)
                {
                    throw ClosedError(e);
                }
                catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new HandheldException(0, HandheldException.Network, "the handheld stopped sending", e);
                }
                catch (Exception e) when (e is IOException or HttpRequestException)
                {
                    throw new HandheldException(0, HandheldException.Network, e.Message, e);
                }
                if (read == 0) break;
                // Keep local destination write errors distinct from handheld network failures.
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                progress?.Report(read);
            }
        }
    }

    /// <summary>
    /// Copies <paramref name="file"/> to <paramref name="remote"/> on the handheld in pieces of
    /// <see cref="Chunk"/>, going on from where the handheld says it is. Answers the path it was written to.
    /// </summary>
    public async Task<string> UploadAsync(string file, string remote, bool replace, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        FileStream stream;
        long length;
        try
        {
            stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
            try
            {
                length = stream.Length;
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw LocalTransferException.From(LocalTransferStage.Open, file, e);
        }
        await using (stream)
        {
            return await UploadStreamAsync(stream, length, remote, replace, localPath: file, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies <paramref name="size"/> bytes of a seekable <paramref name="stream"/> to <paramref name="remote"/>, as the file form does.</summary>
    public Task<string> UploadAsync(Stream stream, long size, string remote, bool replace, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        UploadStreamAsync(stream, size, remote, replace, localPath: null, progress, cancellationToken);

    async Task<string> UploadStreamAsync(Stream stream, long size, string remote, bool replace, string? localPath, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var start = await JsonAsync<UploadState>(HttpMethod.Post, "api/uploads", () => Json(new { path = remote, size, replace, token }), cancellationToken).ConfigureAwait(false);
        var path = start.Path is { Length: > 0 } p ? p : remote;
        if (start.Done == true)
        {
            progress?.Report(size);
            return path;
        }
        if (start.Id is not { Length: > 0 } id) throw new HandheldException(201, "bad_answer", "the handheld gave the upload no id");
        var finished = false;
        try
        {
            var offset = start.Offset;
            long reported = 0;
            long furthest = offset;
            var stalls = 0;
            var buffer = new byte[Math.Min(Chunk, Math.Max(size, 1))];
            while (true)
            {
                // Only rounds that take nothing more count against it, however large the file.
                if (offset > furthest)
                {
                    furthest = offset;
                    stalls = 0;
                }
                else if (++stalls > MaxStalls)
                {
                    throw new HandheldException(0, "stuck", "the upload made no progress");
                }
                if (offset > reported)
                {
                    progress?.Report(offset - reported);
                    reported = offset;
                }
                if (offset >= size)
                {
                    var state = await JsonAsync<UploadState>(HttpMethod.Get, $"api/uploads/{Uri.EscapeDataString(id)}", null, cancellationToken).ConfigureAwait(false);
                    if (state.Done == true)
                    {
                        finished = true;
                        return path;
                    }
                    if (state.Offset >= size) throw new HandheldException(200, "bad_answer", "the handheld has the whole file but did not finish it");
                    offset = state.Offset;
                    continue;
                }
                var length = (int)Math.Min(Chunk, size - offset);
                try
                {
                    stream.Position = offset;
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw LocalTransferException.From(LocalTransferStage.Read, localPath ?? "", e);
                }
                var chunkStart = offset;
                UploadState answer;
                try
                {
                    answer = await JsonAsync<UploadState>(HttpMethod.Put, $"api/uploads/{Uri.EscapeDataString(id)}", () =>
                    {
                        var attemptOffset = chunkStart;
                        var content = new ChunkProgressContent(buffer, 0, length, progress is null ? null : step =>
                        {
                            attemptOffset += step;
                            var clamped = Math.Min(attemptOffset, size);
                            if (clamped > reported)
                            {
                                progress.Report(clamped - reported);
                                reported = clamped;
                            }
                        });
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        content.Headers.ContentRange = new ContentRangeHeaderValue(chunkStart, chunkStart + length - 1, size);
                        return content;
                    }, cancellationToken, Long).ConfigureAwait(false);
                }
                catch (HandheldException e) when (e.Status == 409 && e is OffsetException moved)
                {
                    offset = moved.Offset;
                    continue;
                }
                offset = answer.Offset;
                if (answer.Done == true)
                {
                    if (size > reported)
                    {
                        progress?.Report(size - reported);
                        reported = size;
                    }
                    finished = true;
                    return path;
                }
            }
        }
        finally
        {
            if (!finished)
            {
                try
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var _ = await SendAsync(HttpMethod.Delete, $"api/uploads/{Uri.EscapeDataString(id)}", null, Short, cancel.Token, retry: false).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HandheldException or OperationCanceledException)
                {
                }
            }
        }
    }

    // --- Requests ----------------------------------------------------------------------------------

    static JsonContent Json(object body) => JsonContent.Create(body, body.GetType(), options: JsonFile.Compact);

    async Task<T> JsonAsync<T>(HttpMethod method, string path, Func<HttpContent>? body, CancellationToken cancellationToken, TimeSpan? timeout = null, bool authorize = true)
    {
        using var response = await SendAsync(method, path, body, timeout ?? Short, cancellationToken, authorize: authorize).ConfigureAwait(false);
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new HandheldException(0, HandheldException.Network, e.Message, e);
        }
        try
        {
            if (string.IsNullOrWhiteSpace(text)) text = "{}";
            return JsonSerializer.Deserialize<T>(text, JsonFile.Options) ?? throw new HandheldException((int)response.StatusCode, "bad_answer", $"empty answer for {path}");
        }
        catch (JsonException e)
        {
            throw new HandheldException((int)response.StatusCode, "bad_answer", $"unreadable answer for {path}: {e.Message}", e);
        }
    }

    /// <summary>
    /// Sends a request, its body made again for each try; a request refused for its session (401)
    /// is sent once more with a new one. Answers a successful response, or throws what failed.
    /// </summary>
    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Func<HttpContent>? body, TimeSpan? timeout, CancellationToken cancellationToken,
        bool authorize = true, bool retry = true, bool headersOnly = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var sent = Token;
            using var request = new HttpRequestMessage(method, new Uri(Origin, path));
            request.Headers.TryAddWithoutValidation(ClientHeader, client);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (authorize && sent is { Length: > 0 }) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sent);
            if (body is not null) request.Content = body();
            using var limit = timeout is { } time ? new CancellationTokenSource(time) : null;
            using var linked = limit is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token, lifetime.Token);
            var token = linked.Token;
            if (lifetime.IsCancellationRequested) throw ClosedError();
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
            }
            catch (Exception e) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                && e is OperationCanceledException or ObjectDisposedException or HttpRequestException or IOException)
            {
                throw ClosedError(e);
            }
            catch (HttpRequestException) when (pin?.Presented is { } presented)
            {
                throw new HandheldIdentityException(pin.Expected, presented.Length > 0 ? presented : "none");
            }
            catch (HttpRequestException e)
            {
                throw new HandheldException(0, HandheldException.Network, e.Message, e);
            }
            catch (IOException e)
            {
                throw new HandheldException(0, HandheldException.Network, e.Message, e);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HandheldException(0, HandheldException.Network, "the handheld did not answer in time", e);
            }
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var failure = await FailureAsync(response, cancellationToken).ConfigureAwait(false);
                // A session that ended (restarted handheld, disconnected on it, expired): get another once.
                if (failure.IsUnauthorized && authorize && retry && attempt == 0 && tickets is not null)
                {
                    if (Token == sent) Token = null;
                    await SignInAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw failure;
            }
        }
    }

    /// <summary>The handheld's <c>{"code", "message"}</c>, else a code from the status.</summary>
    static async Task<HandheldException> FailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        string? code = null, message = null;
        long? offset = null;
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object) root = nested;
                    if (root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                    if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
                    if (root.TryGetProperty("offset", out var o) && o.TryGetInt64(out var at)) offset = at;
                }
            }
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException)
        {
        }
        code ??= response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => HandheldException.Unauthorized,
            HttpStatusCode.NotFound => "not_found",
            HttpStatusCode.Conflict => HandheldException.Exists,
            _ => "failed",
        };
        if (status == 409 && code == "offset" && offset is { } moved) return new OffsetException(moved, message);
        return new HandheldException(status, code, message ?? response.ReasonPhrase);
    }

    /// <summary>The handheld has an upload at another offset than the piece sent.</summary>
    sealed class OffsetException(long offset, string? message) : HandheldException(409, "offset", message)
    {
        public long Offset { get; } = offset;
    }

    /// <summary>
    /// Streams an in-memory chunk buffer in 64 KiB slices so upload progress advances smoothly within
    /// each 8 MiB chunk without altering the wire protocol or hurting throughput.
    /// </summary>
    sealed class ChunkProgressContent(byte[] buffer, int offset, int count, Action<int>? onBytesWritten) : HttpContent
    {
        internal const int Slice = 1 << 16;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var written = 0;
            while (written < count)
            {
                var step = Math.Min(Slice, count - written);
                await stream.WriteAsync(buffer.AsMemory(offset + written, step), cancellationToken).ConfigureAwait(false);
                written += step;
                onBytesWritten?.Invoke(step);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = count;
            return true;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
    private static partial Regex NonceShape();

    sealed record Challenge(string? Nonce);

    sealed record SessionAnswer(string? Token, long? ExpiresIn);

    sealed record Deleted
    {
        [System.Text.Json.Serialization.JsonPropertyName("deleted")]
        public int Count { get; init; }
    }

    sealed record SystemOutput(string? Output);

    sealed record UploadState
    {
        public string? Id { get; init; }
        public string? Path { get; init; }
        public long Offset { get; init; }
        public bool? Done { get; init; }
    }
}
