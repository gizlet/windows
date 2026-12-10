using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary>
/// The hosted publishing API (gizlet/gizlet's docs/hosted-publish.md) on the active site, as the
/// Launcher's publish console uses it: device sign-in with <c>client_id</c> <c>gizlet-desktop</c>,
/// the account, and creating, uploading, releasing and binding hosted gizlets; and the account's
/// handhelds with the tickets that open them over Wi-Fi. Every request says
/// it comes from Windows (<c>X-Gizlet-Client: windows</c>), so builds record it; requests that need
/// the account carry the token as <c>Authorization: Bearer</c>. A token works on gizlet.io and every
/// mirror, so the site may change between requests.
/// </summary>
public sealed class PublishClient
{
    public const string ClientId = "gizlet-desktop";
    public const string ClientHeader = "X-Gizlet-Client";
    public const string ClientName = "windows";
    const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    readonly HttpClient http;
    readonly Uri api;

    public PublishClient(HttpClient http, GizletSite site, string? token = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        Site = site ?? throw new ArgumentNullException(nameof(site));
        api = site.ApiUri;
        Token = token;
    }

    public GizletSite Site { get; }
    public string? Token { get; }

    // --- Device sign-in --------------------------------------------------------------------------

    public Task<DeviceAuthorization> DeviceCodeAsync(CancellationToken cancellationToken = default) =>
        SendAsync<DeviceAuthorization>(HttpMethod.Post, "v1/auth/device/code", new { client_id = ClientId }, cancellationToken, authorize: false);

    /// <summary>
    /// One poll of the device token: the token once the account allowed it, else the error the
    /// flow answered (<see cref="PublishErrors.AuthorizationPending"/>, <see cref="PublishErrors.SlowDown"/>,
    /// <see cref="PublishErrors.AccessDenied"/>, <see cref="PublishErrors.ExpiredToken"/>).
    /// </summary>
    public async Task<(string? Token, string? Error)> DeviceTokenAsync(string deviceCode, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, "v1/auth/device/token", authorize: false);
        request.Content = JsonContent.Create(new { grant_type = DeviceGrant, device_code = deviceCode, client_id = ClientId });
        using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (json is { ValueKind: JsonValueKind.Object } root)
        {
            if (root.TryGetProperty("access_token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 } value)
            {
                return (value, null);
            }
            // RFC 8628 answers {"error": "authorization_pending"}; the API's own errors are {"error": {"code": …}}.
            if (root.TryGetProperty("error", out var error))
            {
                var code = error.ValueKind switch
                {
                    JsonValueKind.String => error.GetString(),
                    JsonValueKind.Object when error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String => c.GetString(),
                    _ => null,
                };
                if (code is { Length: > 0 }) return (null, code);
            }
        }
        throw Failure(response, json);
    }

    public async Task<GizletAccount> MeAsync(CancellationToken cancellationToken = default)
    {
        var me = await SendAsync<MeAnswer>(HttpMethod.Get, "v1/me", null, cancellationToken).ConfigureAwait(false);
        return me.User ?? throw new PublishException(200, PublishErrors.Server, "no user in /me");
    }

    // --- Hosted gizlets ----------------------------------------------------------------------------

    /// <summary>Reads a <c>gizlet.toml</c> on the server, which stores nothing; no account needed.</summary>
    public Task<TomlInspection> InspectAsync(string gizletToml, CancellationToken cancellationToken = default) =>
        SendAsync<TomlInspection>(HttpMethod.Post, "v1/hosted/inspect", new { gizlet_toml = gizletToml }, cancellationToken, authorize: false);

    public async Task<IReadOnlyList<HostedSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync<HostedList>(HttpMethod.Get, "v1/hosted", null, cancellationToken).ConfigureAwait(false)).Gizlets;

    public Task<HostedState> CreateAsync(string slug, string id, string name, string? version, CancellationToken cancellationToken = default) =>
        SendAsync<HostedState>(HttpMethod.Post, "v1/hosted", new { slug, id, name, version }, cancellationToken);

    public Task<HostedState> BuildsAsync(RepoKey key, CancellationToken cancellationToken = default) =>
        SendAsync<HostedState>(HttpMethod.Get, $"{Hosted(key)}/builds", null, cancellationToken);

    public Task<OpenedBuild> OpenBuildAsync(RepoKey key, OpenBuildRequest build, CancellationToken cancellationToken = default) =>
        SendAsync<OpenedBuild>(HttpMethod.Post, $"{Hosted(key)}/builds", build, cancellationToken);

    /// <summary>
    /// Uploads part <paramref name="part"/> (from 1) of a missing blob: <paramref name="length"/> bytes
    /// of <paramref name="path"/> from <paramref name="offset"/>. True once the blob is whole.
    /// </summary>
    public async Task<bool> UploadPartAsync(RepoKey key, string sha256, int part, string path, long offset, long length,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!IsSha256(sha256)) throw new ArgumentException($"not a sha256: {sha256}", nameof(sha256));
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        using var request = Request(HttpMethod.Put, $"{Hosted(key)}/blobs/{sha256}/{part}");
        request.Content = new FilePartContent(path, offset, length, progress);
        using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NoContent) return false;
        if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK) return true;
        throw Failure(response, await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false));
    }

    public Task<SubmittedBuild> SubmitAsync(RepoKey key, int build, CancellationToken cancellationToken = default) =>
        SendAsync<SubmittedBuild>(HttpMethod.Post, $"{Hosted(key)}/builds/{build}/submit", new { }, cancellationToken);

    public Task<StableRelease> PublishStableAsync(RepoKey key, int build, CancellationToken cancellationToken = default) =>
        SendAsync<StableRelease>(HttpMethod.Post, $"{Hosted(key)}/stable", new { build }, cancellationToken);

    public Task<VersionChange> SetVersionAsync(RepoKey key, string version, CancellationToken cancellationToken = default) =>
        SendAsync<VersionChange>(HttpMethod.Put, $"{Hosted(key)}/version", new { version }, cancellationToken);

    public async Task<GithubRepos> GithubReposAsync(string? query = null, CancellationToken cancellationToken = default)
    {
        var path = "v1/me/github/repos";
        if (!string.IsNullOrWhiteSpace(query)) path += $"?q={Uri.EscapeDataString(query.Trim())}";
        return await SendAsync<GithubRepos>(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Binds <paramref name="repo"/> (<c>owner/repo</c>); a session or <c>gizlet-desktop</c> token only.</summary>
    public Task<HostedGithub> BindAsync(RepoKey key, string repo, CancellationToken cancellationToken = default) =>
        SendAsync<HostedGithub>(HttpMethod.Put, $"{Hosted(key)}/github", new { repo }, cancellationToken);

    public Task UnbindAsync(RepoKey key, CancellationToken cancellationToken = default) =>
        SendNoContentAsync(HttpMethod.Delete, $"{Hosted(key)}/github", null, cancellationToken);

    /// <summary>Deletes a hosted gizlet for good; <paramref name="confirm"/> is its slug.</summary>
    public Task DeleteAsync(RepoKey key, string confirm, CancellationToken cancellationToken = default) =>
        SendNoContentAsync(HttpMethod.Delete, Hosted(key), new { confirm }, cancellationToken);

    // --- Handhelds -----------------------------------------------------------------------------------

    /// <summary>The account's signed-in devices (<c>GET /api/v1/me/devices</c>), handhelds with their Wi-Fi access.</summary>
    public async Task<IReadOnlyList<Lan.AccountDevice>> DevicesAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync<DeviceList>(HttpMethod.Get, "v1/me/devices", null, cancellationToken).ConfigureAwait(false)).Devices;

    /// <summary>
    /// A ticket for the handheld <paramref name="deviceId"/> (its session id) to trade for a session:
    /// gizlet.io signs it only for the account's own handheld with Wi-Fi access on, for the nonce the
    /// handheld gave. <paramref name="name"/> is how the handheld lists this PC.
    /// </summary>
    public async Task<string> LanTicketAsync(string deviceId, string nonce, string? name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var answer = await SendAsync<TicketAnswer>(HttpMethod.Post, $"v1/me/devices/{Uri.EscapeDataString(deviceId)}/lan-ticket", new { nonce, name }, cancellationToken).ConfigureAwait(false);
        return answer.Ticket is { Length: > 0 } ticket ? ticket : throw new PublishException(200, PublishErrors.Server, "no ticket in the answer");
    }

    /// <summary>A sha256 as the API writes it: 64 lower-case hex digits.</summary>
    public static bool IsSha256(string? text) => text is { Length: 64 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    // --- Requests ----------------------------------------------------------------------------------

    /// <summary><c>H</c>: <c>v1/gizlets/gizlet.io/{owner}/{slug}</c>.</summary>
    static string Hosted(RepoKey key) =>
        key.IsHosted ? $"v1/gizlets/{key.ApiPath}" : throw new ArgumentException($"{key} is not a hosted gizlet", nameof(key));

    HttpRequestMessage Request(HttpMethod method, string path, bool authorize = true)
    {
        var uri = new Uri(api, path);
        if (!Site.AllowsScheme(uri)) throw new PublishException(0, PublishErrors.Network, $"HTTPS required: {uri}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation(ClientHeader, ClientName);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (authorize && Token is { Length: > 0 } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool authorize = true)
    {
        using var request = Request(method, path, authorize);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonFile.Compact);
        using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Failure(response, json);
        try
        {
            return json is { } value
                ? value.Deserialize<T>(JsonFile.Options) ?? throw new PublishException((int)response.StatusCode, PublishErrors.Server, $"empty answer for {path}")
                : throw new PublishException((int)response.StatusCode, PublishErrors.Server, $"no JSON for {path}");
        }
        catch (JsonException e)
        {
            throw new PublishException((int)response.StatusCode, PublishErrors.Server, $"unreadable answer for {path}: {e.Message}", inner: e);
        }
    }

    async Task SendNoContentAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = Request(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonFile.Compact);
        using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;
        throw Failure(response, await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false));
    }

    async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's own timeout, not the caller cancelling.
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e);
        }
        catch (IOException e)
        {
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e);
        }
        if (response.RequestMessage?.RequestUri is { } final && !Site.AllowsScheme(final))
        {
            response.Dispose();
            throw new PublishException(0, PublishErrors.Network, $"HTTPS required: {final}");
        }
        return response;
    }

    static async Task<JsonElement?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        catch (HttpRequestException e)
        {
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e);
        }
        catch (IOException e)
        {
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e);
        }
    }

    /// <summary>The API's <c>{"error": {"code", "message"}}</c>, else a code from the status.</summary>
    static PublishException Failure(HttpResponseMessage response, JsonElement? json)
    {
        var status = (int)response.StatusCode;
        if (json is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
            {
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return new PublishException(status, code.GetString()!, message, error);
            }
            if (error.ValueKind == JsonValueKind.String) return new PublishException(status, error.GetString()!, null, root);
        }
        var fallback = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => PublishErrors.Unauthorized,
            HttpStatusCode.NotFound => PublishErrors.NotFound,
            _ => PublishErrors.Server,
        };
        return new PublishException(status, fallback, response.ReasonPhrase);
    }

    sealed record MeAnswer
    {
        public GizletAccount? User { get; init; }
    }

    sealed record HostedList
    {
        public List<HostedSummary> Gizlets { get; init; } = [];
    }

    sealed record DeviceList
    {
        public List<Lan.AccountDevice> Devices { get; init; } = [];
    }

    sealed record TicketAnswer(string? Ticket);
}

/// <summary>A range of a file as a request body, read as it is sent, reporting each chunk.</summary>
sealed class FilePartContent : HttpContent
{
    readonly string path;
    readonly long offset;
    readonly long length;
    readonly IProgress<long>? progress;

    public FilePartContent(string path, long offset, long length, IProgress<long>? progress)
    {
        this.path = path;
        this.offset = offset;
        this.length = length;
        this.progress = progress;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        Headers.ContentLength = length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        file.Position = offset;
        var buffer = new byte[1 << 16];
        long left = length;
        while (left > 0)
        {
            var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new IOException($"{path} ended {left} bytes early");
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            left -= read;
            progress?.Report(read);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = this.length;
        return true;
    }
}
