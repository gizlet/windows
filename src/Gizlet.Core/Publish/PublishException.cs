using System.Net;
using System.Text.Json;

namespace Gizlet.Core.Publish;

/// <summary>
/// The error codes of the hosted publishing API (gizlet/gizlet's docs/hosted-publish.md), and the
/// ones this client adds for what never reached it.
/// </summary>
public static class PublishErrors
{
    // Device sign-in.
    public const string AuthorizationPending = "authorization_pending";
    public const string SlowDown = "slow_down";
    public const string AccessDenied = "access_denied";
    public const string ExpiredToken = "expired_token";

    // Creating a hosted gizlet.
    public const string BadSlug = "bad_slug";
    public const string BadId = "bad_id";
    public const string BadVersion = "bad_version";
    public const string Unverified = "unverified";
    public const string Exists = "exists";
    public const string IdTaken = "id_taken";
    public const string TooManyGizlets = "too_many_gizlets";

    // Opening, uploading and submitting a build.
    public const string BadToml = "bad_toml";
    public const string IdMismatch = "id_mismatch";
    public const string HostedMismatch = "hosted_mismatch";
    public const string MissingPackage = "missing_package";
    public const string ExtraPackage = "extra_package";
    public const string MissingAsset = "missing_asset";
    public const string ExtraAsset = "extra_asset";
    public const string MissingFile = "missing_file";
    public const string ExtraFile = "extra_file";
    public const string BadFile = "bad_file";
    public const string TooManyBuilds = "too_many_builds";
    public const string Scope = "scope";
    public const string NotOwner = "not_owner";
    public const string NotBound = "not_bound";
    public const string BadPart = "bad_part";
    public const string UnknownBlob = "unknown_blob";
    public const string Incomplete = "incomplete";
    public const string BuildExpired = "build_expired";
    public const string PackagesNotRegistered = "packages_not_registered";
    public const string PackagesAlreadyRegistered = "packages_already_registered";

    // Stable releases.
    public const string NotPromotable = "not_promotable";
    public const string NotReady = "not_ready";
    public const string SourceNotMirrored = "source_not_mirrored";
    public const string Infected = "infected";
    public const string RepeatInfringer = "repeat_infringer";
    public const string BadRequest = "bad_request";
    public const string StableInProgress = "stable_in_progress";
    public const string VersionNotHigher = "version_not_higher";

    // Binding a GitHub repository, deleting.
    public const string BrowserRequired = "browser_required";
    public const string GithubNotLinked = "github_not_linked";
    public const string GithubRelink = "github_relink";
    public const string Forbidden = "forbidden";
    public const string AppNotInstalled = "app_not_installed";
    public const string NotFound = "not_found";
    public const string RepoTaken = "repo_taken";

    // Gizlet ID short links.
    public const string Taken = "taken";
    public const string Reserved = "reserved";
    public const string TooShort = "too_short";
    public const string BadLink = "bad_link";

    // What this client says when the API did not.
    /// <summary>The site could not be reached, or the request timed out.</summary>
    public const string Network = "network";

    /// <summary>The token is no longer accepted: sign in again.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>A 5xx, or an answer this client cannot read.</summary>
    public const string Server = "server";

    /// <summary>A build or stable release still checking when the client stopped waiting.</summary>
    public const string CheckTimeout = "check_timeout";

    /// <summary>A file being uploaded changed or went away on this PC: scan the folder again.</summary>
    public const string SourceChanged = "source_changed";
}

/// <summary>
/// An error from the hosted publishing API (<c>{"error": {"code", "message"}}</c>), or the request
/// never answered (<see cref="PublishErrors.Network"/>).
/// </summary>
public sealed class PublishException : Exception
{
    public PublishException(int status, string code, string? message = null, JsonElement? body = null, Exception? inner = null, bool uploadTokenAuth = false)
        : base($"{code}{(status > 0 ? $" ({status})" : "")}: {message}", inner)
    {
        Status = status;
        Code = code;
        Detail = message;
        UploadTokenAuth = uploadTokenAuth;
        if (body is { ValueKind: JsonValueKind.Object } error)
        {
            if (error.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.Array)
            {
                Missing = missing.EnumerateArray().Select(m => m.ValueKind switch
                {
                    JsonValueKind.String => m.GetString(),
                    JsonValueKind.Object when m.TryGetProperty("sha256", out var sha) => sha.GetString(),
                    _ => null,
                }).OfType<string>().ToList();
            }
            if (error.TryGetProperty("install_url", out var install) && install.ValueKind == JsonValueKind.String
                && Uri.TryCreate(install.GetString(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
            {
                InstallUrl = url;
            }
        }
    }

    /// <summary>The HTTP status, 0 when nothing answered.</summary>
    public int Status { get; }

    /// <summary>One of <see cref="PublishErrors"/>, or a code this client does not know.</summary>
    public string Code { get; }

    /// <summary>The API's own message, in English.</summary>
    public string? Detail { get; }

    /// <summary>True when the request authenticated with a per-build <c>upload_token</c> rather than the user's account token.</summary>
    public bool UploadTokenAuth { get; }

    /// <summary>The sha256 of each blob still missing, for <see cref="PublishErrors.Incomplete"/>.</summary>
    public IReadOnlyList<string> Missing { get; } = [];

    /// <summary>Where to install the Gizlet GitHub App, for <see cref="PublishErrors.AppNotInstalled"/>.</summary>
    public Uri? InstallUrl { get; }

    /// <summary>
    /// The request never reached the server: the name, the connection or its TLS could not be set
    /// up. Sending it again cannot do what it asked for twice.
    /// </summary>
    public bool Unsent => InnerException is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
    };

    /// <summary>The server refused the request without doing it: a rate limit that is not the daily build quota.</summary>
    public bool Refused => Status == (int)HttpStatusCode.TooManyRequests && Code != PublishErrors.TooManyBuilds;

    /// <summary>Whether trying the same request again later may work: nothing answered, or the server failed.</summary>
    public bool Transient =>
        Code is PublishErrors.Network or PublishErrors.Server
        || Status >= 500
        || Status == (int)HttpStatusCode.RequestTimeout
        || Status == 425
        || (Status == (int)HttpStatusCode.TooManyRequests && Code != PublishErrors.TooManyBuilds);
}
