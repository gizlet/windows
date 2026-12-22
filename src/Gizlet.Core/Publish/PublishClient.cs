using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary>
/// The unified publishing API (gizlet/gizlet's docs/hosted-publish.md) on the active site, for both
/// hosted (<c>gizlet.io/*</c>) and GitHub-linked (<c>github.com/*</c>) gizlets: device sign-in with
/// <c>client_id</c> <c>gizlet-desktop</c>, the account, 4-step zero-copy builds with per-build
/// <c>upload_token</c>, synchronous stable pointer switches, hosted GitHub binding, handhelds, and the
/// Virtual LANs (gateways) the account owns, joined or was invited to, managed exactly as the website's
/// <c>/account#gateways</c> manages them. Every request sends <c>X-Gizlet-Client: windows</c>.
/// </summary>
public sealed class PublishClient
{
    public const string ClientId = "gizlet-desktop";
    public const string ClientHeader = "X-Gizlet-Client";
    public const string ClientName = "windows";
    const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
    static readonly TimeSpan PartTimeout = TimeSpan.FromSeconds(120);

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
        throw Failure(response, json, uploadTokenAuth: false);
    }

    public async Task<GizletAccount> MeAsync(CancellationToken cancellationToken = default)
    {
        var me = await SendAsync<MeAnswer>(HttpMethod.Get, "v1/me", null, cancellationToken).ConfigureAwait(false);
        return me.User ?? throw new PublishException(200, PublishErrors.Server, "no user in /me");
    }

    // --- Publishing (hosted & GitHub-linked) -------------------------------------------------------

    /// <summary>Reads a <c>gizlet.toml</c> on the server, which stores nothing; no account needed.</summary>
    public Task<TomlInspection> InspectAsync(string gizletToml, CancellationToken cancellationToken = default) =>
        SendAsync<TomlInspection>(HttpMethod.Post, "v1/hosted/inspect", new { gizlet_toml = gizletToml }, cancellationToken, authorize: false);

    public async Task<IReadOnlyList<HostedSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync<HostedList>(HttpMethod.Get, "v1/hosted", null, cancellationToken).ConfigureAwait(false)).Gizlets;

    /// <summary>
    /// Lists all gizlets this account can manage (both <c>gizlet.io/*</c> and <c>github.com/*</c>)
    /// via <c>GET /api/v1/me/gizlets</c>, falling back to <c>GET /api/v1/hosted</c> when unavailable.
    /// </summary>
    public async Task<IReadOnlyList<HostedSummary>> ListManagedAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var answer = await SendAsync<HostedList>(HttpMethod.Get, "v1/me/gizlets", null, cancellationToken).ConfigureAwait(false);
            return answer.Gizlets.Where(g => g.CanManage).ToList();
        }
        catch (PublishException e) when (e.Status == 404 || e.Code == PublishErrors.Scope)
        {
            return await ListAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<HostedState> CreateAsync(string slug, string id, string name, string? version, CancellationToken cancellationToken = default) =>
        SendAsync<HostedState>(HttpMethod.Post, "v1/hosted", new { slug, id, name, version }, cancellationToken);

    /// <summary>Reads management state from <c>GET H/manage</c> for either <c>gizlet.io/*</c> or <c>github.com/*</c>.</summary>
    public Task<HostedState> ManageAsync(RepoKey key, CancellationToken cancellationToken = default) =>
        SendAsync<HostedState>(HttpMethod.Get, $"{GizletPath(key)}/manage", null, cancellationToken);

    /// <summary>Step 1: Reserves build #N and receives per-build <c>upload_token</c>.</summary>
    public Task<OpenedBuild> OpenBuildAsync(RepoKey key, OpenBuildRequest build, CancellationToken cancellationToken = default) =>
        SendAsync<OpenedBuild>(HttpMethod.Post, $"{GizletPath(key)}/builds", build, cancellationToken);

    /// <summary>Step 2: Registers final zero-copy patched package SHA-256s using <paramref name="uploadToken"/>.</summary>
    public Task<RegisteredPackages> RegisterPackagesAsync(RepoKey key, int build, IReadOnlyList<BuildPackage> packages, string uploadToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentException.ThrowIfNullOrEmpty(uploadToken);
        return SendAsync<RegisteredPackages>(HttpMethod.Put, $"{GizletPath(key)}/builds/{build}/packages",
            new RegisterPackagesRequest { Packages = [.. packages] }, cancellationToken, bearerOverride: uploadToken, uploadTokenAuth: true);
    }

    /// <summary>
    /// Step 3: Uploads part <paramref name="part"/> (from 1) of a missing store file: <paramref name="length"/> bytes
    /// of <paramref name="path"/> from <paramref name="offset"/>, using <paramref name="uploadToken"/> and a 120 s timeout.
    /// </summary>
    public Task<bool> UploadPartAsync(RepoKey key, int build, string sha256, int part, string path, long offset, long length,
        string uploadToken, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        UploadPartContentAsync(key, build, sha256, part, () => new FilePartContent(path, offset, length, progress), uploadToken, cancellationToken);

    /// <summary>
    /// Step 3: Uploads part <paramref name="part"/> (from 1) of a missing zero-copy patched package,
    /// using <paramref name="uploadToken"/> and a 120 s timeout.
    /// </summary>
    public Task<bool> UploadPatchedPartAsync(RepoKey key, int build, string sha256, int part, PatchedZip patched, long offset, long length,
        string uploadToken, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patched);
        return UploadPartContentAsync(key, build, sha256, part, () => new PatchedPartContent(patched, offset, length, progress), uploadToken, cancellationToken);
    }

    async Task<bool> UploadPartContentAsync(RepoKey key, int build, string sha256, int part, Func<HttpContent> createContent, string uploadToken, CancellationToken cancellationToken)
    {
        if (!IsSha256(sha256)) throw new ArgumentException($"not a sha256: {sha256}", nameof(sha256));
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        ArgumentException.ThrowIfNullOrEmpty(uploadToken);
        using var request = Request(HttpMethod.Put, $"{GizletPath(key)}/builds/{build}/blobs/{sha256}/{part}", bearerOverride: uploadToken);
        request.Content = createContent();
        using var partTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        partTimeout.CancelAfter(PartTimeout);
        using var response = await SendRawAsync(request, partTimeout.Token, callerCancellation: cancellationToken, uploadTokenAuth: true).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NoContent) return false;
        if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK) return true;
        throw Failure(response, await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false), uploadTokenAuth: true);
    }

    /// <summary>Step 4: Submits the build using <paramref name="uploadToken"/> (or account token when omitted).</summary>
    public Task<SubmittedBuild> SubmitAsync(RepoKey key, int build, string? uploadToken = null, CancellationToken cancellationToken = default) =>
        SendAsync<SubmittedBuild>(HttpMethod.Post, $"{GizletPath(key)}/builds/{build}/submit", new { }, cancellationToken,
            bearerOverride: string.IsNullOrEmpty(uploadToken) ? null : uploadToken,
            uploadTokenAuth: !string.IsNullOrEmpty(uploadToken));

    /// <summary>Step 5: Synchronously points the <c>stable</c> channel at any ready release (<c>200 OK</c>).</summary>
    public Task<StableRelease> SetStableAsync(RepoKey key, string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        return SendAsync<StableRelease>(HttpMethod.Post, $"{GizletPath(key)}/stable", new { tag }, cancellationToken);
    }

    public async Task<GithubRepos> GithubReposAsync(string? query = null, CancellationToken cancellationToken = default)
    {
        var path = "v1/me/github/repos";
        if (!string.IsNullOrWhiteSpace(query)) path += $"?q={Uri.EscapeDataString(query.Trim())}";
        return await SendAsync<GithubRepos>(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Binds <paramref name="repo"/> (<c>owner/repo</c>); hosted gizlets only.</summary>
    public Task<HostedGithub> BindAsync(RepoKey key, string repo, CancellationToken cancellationToken = default) =>
        SendAsync<HostedGithub>(HttpMethod.Put, $"{HostedOnly(key)}/github", new { repo }, cancellationToken);

    public Task UnbindAsync(RepoKey key, CancellationToken cancellationToken = default) =>
        SendNoContentAsync(HttpMethod.Delete, $"{HostedOnly(key)}/github", null, cancellationToken);

    /// <summary>Deletes a hosted gizlet for good; <paramref name="confirm"/> is its slug.</summary>
    public Task DeleteAsync(RepoKey key, string confirm, CancellationToken cancellationToken = default) =>
        SendNoContentAsync(HttpMethod.Delete, HostedOnly(key), new { confirm }, cancellationToken);

    // --- Gizlet ID short links ---------------------------------------------------------------------

    /// <summary>Checks whether <paramref name="id"/> is available as a Gizlet ID via <c>GET /api/v1/links/{id}</c>.</summary>
    public async Task<GizletLinkAvailability> CheckLinkAsync(string id, string? currentRepo = null, CancellationToken cancellationToken = default)
    {
        var normalized = GizletLinkValidation.Normalize(id);
        if (normalized.Length == 0) return new(GizletLinkStatus.Invalid);
        using var request = Request(HttpMethod.Get, $"v1/links/{Uri.EscapeDataString(normalized)}", authorize: false);
        using var response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && json is { } okValue)
        {
            var info = okValue.Deserialize<GizletLinkInfo>(JsonFile.Options);
            if (currentRepo is { Length: > 0 } && string.Equals(info?.Repo, currentRepo, StringComparison.OrdinalIgnoreCase))
            {
                return new(GizletLinkStatus.OwnedByCurrent, info?.Repo, info?.Url);
            }
            return new(GizletLinkStatus.Taken, info?.Repo, info?.Url);
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var available = true;
            if (json is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object
                && err.TryGetProperty("available", out var avail) && avail.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                available = avail.GetBoolean();
            }
            return new(available ? GizletLinkStatus.Available : GizletLinkStatus.Taken);
        }
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var err = Failure(response, json, uploadTokenAuth: false);
            return err.Code switch
            {
                PublishErrors.Reserved => new(GizletLinkStatus.Reserved, Message: err.Detail),
                PublishErrors.TooShort => new(GizletLinkStatus.TooShort, Message: err.Detail),
                _ => new(GizletLinkStatus.Invalid, Message: err.Detail),
            };
        }
        throw Failure(response, json, uploadTokenAuth: false);
    }

    /// <summary>Assigns or updates a custom Gizlet ID via <c>PUT /api/v1/me/gizlets/{repo}/link</c>.</summary>
    public Task<GizletLinkInfo> SetLinkAsync(RepoKey key, string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var normalized = GizletLinkValidation.Normalize(id);
        return SendAsync<GizletLinkInfo>(HttpMethod.Put, $"v1/me/gizlets/{key.ApiPath}/link", new { id = normalized }, cancellationToken);
    }

    /// <summary>Removes the custom Gizlet ID via <c>DELETE /api/v1/me/gizlets/{repo}/link</c>.</summary>
    public Task RemoveLinkAsync(RepoKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return SendNoContentAsync(HttpMethod.Delete, $"v1/me/gizlets/{key.ApiPath}/link", null, cancellationToken);
    }

    // --- Handhelds -----------------------------------------------------------------------------------

    /// <summary>The account's signed-in devices (<c>GET /api/v1/me/devices</c>), handhelds with their Wi-Fi access.</summary>
    public async Task<IReadOnlyList<Lan.AccountDevice>> DevicesAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync<DeviceList>(HttpMethod.Get, "v1/me/devices", null, cancellationToken).ConfigureAwait(false)).Devices;

    public async Task<string> LanTicketAsync(string deviceId, string nonce, string? name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var answer = await SendAsync<TicketAnswer>(HttpMethod.Post, $"v1/me/devices/{Uri.EscapeDataString(deviceId)}/lan-ticket", new { nonce, name }, cancellationToken).ConfigureAwait(false);
        return answer.Ticket is { Length: > 0 } ticket ? ticket : throw new PublishException(200, PublishErrors.Server, "no ticket in the answer");
    }

    /// <summary>Signs out one of the account's devices (<c>DELETE /api/v1/me/devices/{id}</c>); its session ends at once.</summary>
    public Task RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        return SendNoContentAsync(HttpMethod.Delete, $"v1/me/devices/{Uri.EscapeDataString(deviceId)}", null, cancellationToken);
    }

    // --- Virtual LANs (gateways) -----------------------------------------------------------------------

    /// <summary>The account's LANs, the invites it has and the requests to join it sent (<c>GET /api/v1/me/gateways</c>).</summary>
    public Task<MyGateways> GatewaysAsync(CancellationToken cancellationToken = default) =>
        SendAsync<MyGateways>(HttpMethod.Get, "v1/me/gateways", null, cancellationToken);

    /// <summary>A new LAN this account owns; <see cref="GatewayErrors.BadName"/>, <see cref="GatewayErrors.TooManyGateways"/>.</summary>
    public Task<GatewaySummary> CreateGatewayAsync(string name, CancellationToken cancellationToken = default) =>
        SendAsync<GatewaySummary>(HttpMethod.Post, "v1/gateways", new { name }, cancellationToken);

    /// <summary>Asks to join the LAN with this join code, or joins it at once when invited already.</summary>
    public Task<GatewayJoin> ApplyToGatewayAsync(string joinCode, CancellationToken cancellationToken = default) =>
        SendAsync<GatewayJoin>(HttpMethod.Post, "v1/gateways/apply", new { join_code = joinCode }, cancellationToken);

    /// <summary>Renames a LAN, changes how many devices it takes, opens or closes requests to join, or resets its join code.</summary>
    public Task<GatewaySummary> UpdateGatewayAsync(string id, GatewayChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SendAsync<GatewaySummary>(HttpMethod.Patch, GatewayPath(id), change, cancellationToken);
    }

    public Task DeleteGatewayAsync(string id, CancellationToken cancellationToken = default) =>
        SendNoContentAsync(HttpMethod.Delete, GatewayPath(id), null, cancellationToken);

    /// <summary>Everyone in a LAN or on the way in or out; for its admins.</summary>
    public Task<GatewayMembers> GatewayMembersAsync(string id, CancellationToken cancellationToken = default) =>
        SendAsync<GatewayMembers>(HttpMethod.Get, $"{GatewayPath(id)}/members", null, cancellationToken);

    /// <summary>Invites an account by its handle (with or without <c>@</c>).</summary>
    public Task<GatewayInvited> InviteToGatewayAsync(string id, string handle, CancellationToken cancellationToken = default) =>
        SendAsync<GatewayInvited>(HttpMethod.Post, $"{GatewayPath(id)}/invite", new { handle }, cancellationToken);

    /// <summary>An admin approves a request to join; an invited account approving itself accepts the invite.</summary>
    public Task ApproveGatewayMemberAsync(string id, string userId, CancellationToken cancellationToken = default) =>
        SendNoContentAsync(HttpMethod.Post, $"{GatewayPath(id)}/members/{MemberSegment(userId)}/approve", new { }, cancellationToken);

    /// <summary>
    /// An admin removes a member (kept as kicked), rejects a request or cancels an invite; an account removing
    /// itself declines an invite, withdraws its request or leaves.
    /// </summary>
    public Task<GatewayRemoval> RemoveGatewayMemberAsync(string id, string userId, CancellationToken cancellationToken = default) =>
        SendAsync<GatewayRemoval>(HttpMethod.Delete, $"{GatewayPath(id)}/members/{MemberSegment(userId)}", null, cancellationToken);

    /// <summary>
    /// <see cref="RemoveGatewayMemberAsync(string, string, CancellationToken)"/>, only while the membership still has
    /// <paramref name="status"/>, which gizlet.io checks with the removal itself: otherwise it removes nobody and
    /// answers <see cref="GatewayErrors.StatusChanged"/>. An invite accepted or a request approved meanwhile is not
    /// turned into removing a member.
    /// </summary>
    public Task<GatewayRemoval> RemoveGatewayMemberAsync(string id, string userId, string status, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(status);
        return SendAsync<GatewayRemoval>(HttpMethod.Delete, $"{GatewayPath(id)}/members/{MemberSegment(userId)}?status={Uri.EscapeDataString(status)}", null,
            cancellationToken);
    }

    static string GatewayPath(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return $"v1/gateways/{Uri.EscapeDataString(id)}";
    }

    static string MemberSegment(string userId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        return Uri.EscapeDataString(userId);
    }

    /// <summary>A sha256 as the API writes it: 64 lower-case hex digits.</summary>
    public static bool IsSha256(string? text) => text is { Length: 64 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    // --- Requests ----------------------------------------------------------------------------------

    static string GizletPath(RepoKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return $"v1/gizlets/{key.ApiPath}";
    }

    static string HostedOnly(RepoKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.IsHosted ? $"v1/gizlets/{key.ApiPath}" : throw new ArgumentException($"{key} is not a hosted gizlet", nameof(key));
    }

    HttpRequestMessage Request(HttpMethod method, string path, bool authorize = true, string? bearerOverride = null)
    {
        var uri = new Uri(api, path);
        if (!Site.AllowsScheme(uri)) throw new PublishException(0, PublishErrors.Network, $"HTTPS required: {uri}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation(ClientHeader, ClientName);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var auth = bearerOverride ?? (authorize ? Token : null);
        if (auth is { Length: > 0 }) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
        return request;
    }

    async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken,
        bool authorize = true, string? bearerOverride = null, bool uploadTokenAuth = false)
    {
        using var request = Request(method, path, authorize, bearerOverride);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonFile.Compact);
        using var response = await SendRawAsync(request, cancellationToken, uploadTokenAuth: uploadTokenAuth).ConfigureAwait(false);
        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Failure(response, json, uploadTokenAuth);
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
        throw Failure(response, await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false), uploadTokenAuth: false);
    }

    async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken requestCancellation,
        CancellationToken? callerCancellation = null, bool uploadTokenAuth = false)
    {
        var caller = callerCancellation ?? requestCancellation;
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, requestCancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e, uploadTokenAuth: uploadTokenAuth);
        }
        catch (OperationCanceledException e) when (!caller.IsCancellationRequested)
        {
            // HttpClient timeout or per-part 120 s timeout, not the caller cancelling.
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e, uploadTokenAuth: uploadTokenAuth);
        }
        catch (IOException e)
        {
            throw new PublishException(0, PublishErrors.Network, e.Message, inner: e, uploadTokenAuth: uploadTokenAuth);
        }
        if (response.RequestMessage?.RequestUri is { } final && !Site.AllowsScheme(final))
        {
            response.Dispose();
            throw new PublishException(0, PublishErrors.Network, $"HTTPS required: {final}", uploadTokenAuth: uploadTokenAuth);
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
    static PublishException Failure(HttpResponseMessage response, JsonElement? json, bool uploadTokenAuth)
    {
        var status = (int)response.StatusCode;
        if (json is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
            {
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return new PublishException(status, code.GetString()!, message, error, uploadTokenAuth: uploadTokenAuth);
            }
            if (error.ValueKind == JsonValueKind.String) return new PublishException(status, error.GetString()!, null, root, uploadTokenAuth: uploadTokenAuth);
        }
        var fallback = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => PublishErrors.Unauthorized,
            HttpStatusCode.NotFound => PublishErrors.NotFound,
            _ => PublishErrors.Server,
        };
        return new PublishException(status, fallback, response.ReasonPhrase, uploadTokenAuth: uploadTokenAuth);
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

/// <summary>A range of a zero-copy <see cref="PatchedZip"/> as a request body, streamed as it is sent.</summary>
sealed class PatchedPartContent : HttpContent
{
    readonly PatchedZip patched;
    readonly long offset;
    readonly long length;
    readonly IProgress<long>? progress;

    public PatchedPartContent(PatchedZip patched, long offset, long length, IProgress<long>? progress)
    {
        this.patched = patched;
        this.offset = offset;
        this.length = length;
        this.progress = progress;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        Headers.ContentLength = length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        patched.WriteRangeAsync(offset, length, stream, progress, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        length = this.length;
        return true;
    }
}
