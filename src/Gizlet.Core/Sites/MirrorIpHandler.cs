using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Gizlet.Core.Sites;

/// <summary>
/// Tracks official mirror hosts that temporarily fell back from direct IP HTTPS (no SNI)
/// to normal domain HTTPS, with a short in-memory TTL.
/// </summary>
public static class MirrorIpFallback
{
    public static readonly TimeSpan DefaultFallbackDuration = TimeSpan.FromMinutes(10);

    static readonly ConcurrentDictionary<string, DateTimeOffset> FallbackUntil =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <c>true</c> only for official mirror hostnames (such as <c>gizlet.cc</c>).
    /// Never matches the canonical origin (<c>gizlet.io</c>), download CDN (<c>dl.gizway.com</c>),
    /// or literal IP addresses.
    /// </summary>
    public static bool IsOfficialMirrorHost(string? host, MirrorTable? mirrors = null)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(normalized, out _)) return false;
        if (normalized == MirrorTable.DefaultHost || normalized == "dl.gizway.com") return false;
        if (normalized == "gizlet.cc") return true;
        return mirrors is not null && mirrors.IsOfficial(normalized);
    }

    public static bool IsFallenBack(string host, DateTimeOffset? now = null)
    {
        if (!FallbackUntil.TryGetValue(host, out var until)) return false;
        if ((now ?? DateTimeOffset.UtcNow) < until) return true;
        FallbackUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(host, until));
        return false;
    }

    public static void RecordFallback(string host, TimeSpan? duration = null, DateTimeOffset? now = null)
    {
        var until = (now ?? DateTimeOffset.UtcNow) + (duration ?? DefaultFallbackDuration);
        FallbackUntil[host] = until;
    }

    public static void ClearCache() => FallbackUntil.Clear();
}

/// <summary>
/// Routes safe, unauthenticated (<c>GET</c>/<c>HEAD</c>, no <c>Authorization</c>) requests to official
/// mirror hosts (e.g. <c>gizlet.cc</c>) over direct IPv4 HTTPS without SNI or a custom <c>Host</c>
/// header. The TLS handshake requires both standard OS trust / IP SAN validation for the resolved IP
/// and a matching <c>DNS</c> SAN for the logical mirror hostname (preventing DNS-spoofed IP certs from
/// impersonating the mirror).
/// Automatically falls back to the domain name (caching the fallback for 10 minutes) on IPv6-only
/// resolution, TLS/connection/timeout errors, 4xx/5xx responses, or redirects back to the logical
/// mirror host. Bypasses IP rewriting when a system HTTP/SOCKS proxy is active for the URL.
/// </summary>
public sealed class MirrorIpHandler : DelegatingHandler
{
    public static readonly TimeSpan DefaultIpAttemptTimeout = TimeSpan.FromSeconds(10);

    readonly Func<MirrorTable>? mirrors;
    readonly Func<string, CancellationToken, Task<IPAddress[]>> resolver;
    readonly Func<Uri, bool> hasProxy;
    readonly Func<DateTimeOffset> clock;
    readonly TimeSpan fallbackDuration;
    readonly TimeSpan ipAttemptTimeout;
    readonly Func<string, HttpMessageHandler>? directIpHandlerFactory;
    readonly ConcurrentDictionary<string, HttpMessageInvoker> ipInvokers = new(StringComparer.OrdinalIgnoreCase);

    public MirrorIpHandler(
        HttpMessageHandler innerHandler,
        Func<MirrorTable>? mirrors = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        Func<Uri, bool>? hasProxy = null,
        TimeSpan? fallbackDuration = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? ipAttemptTimeout = null,
        Func<string, HttpMessageHandler>? directIpHandlerFactory = null)
        : base(innerHandler)
    {
        this.mirrors = mirrors;
        this.resolver = resolver ?? ResolveIPv4Async;
        this.hasProxy = hasProxy ?? HasSystemProxy;
        this.fallbackDuration = fallbackDuration ?? MirrorIpFallback.DefaultFallbackDuration;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.ipAttemptTimeout = ipAttemptTimeout ?? DefaultIpAttemptTimeout;
        this.directIpHandlerFactory = directIpHandlerFactory;
    }

    /// <summary>
    /// Creates a connection-bound TLS validation callback for a specific logical mirror hostname.
    /// Binding the hostname per <see cref="SocketsHttpHandler"/> avoids <see cref="AsyncLocal{T}"/>
    /// loss when <see cref="SocketsHttpHandler"/> suppresses execution-context flow for pooled
    /// connections. Direct-IP handshakes (or unknown target hosts) fail closed unless the certificate
    /// also contains a matching <c>DNS</c> SAN; redirected hostname hops (such as
    /// <c>dl.gizway.com</c>) use standard hostname validation.
    /// </summary>
    public static RemoteCertificateValidationCallback CreateCertificateValidationCallback(string logicalHost) =>
        (sender, certificate, _, sslPolicyErrors) =>
        {
            string? targetHost = sender is SslStream ssl ? ssl.TargetHostName : null;
            string? requiredDns = RequiredDnsForTarget(targetHost, logicalHost);
            return ValidateCertificate(certificate, sslPolicyErrors, requiredDns);
        };

    public static string? RequiredDnsForTarget(string? targetHost, string logicalHost)
    {
        // Fail closed when targetHost is missing or is an IP literal; only relax for a real hostname
        // such as a redirected CDN hop (dl.gizway.com) that SslStream already verified via SslPolicyErrors.
        if (string.IsNullOrWhiteSpace(targetHost) || IPAddress.TryParse(targetHost, out _))
        {
            return logicalHost;
        }
        return null;
    }

    public static bool ValidateCertificate(
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors,
        string? expectedDnsName)
    {
        if (sslPolicyErrors != SslPolicyErrors.None || certificate is null) return false;
        if (string.IsNullOrEmpty(expectedDnsName)) return true;

        var cert2 = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        foreach (var san in cert2.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            foreach (var dns in san.EnumerateDnsNames())
            {
                if (string.Equals(dns, expectedDnsName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    static Task<IPAddress[]> ResolveIPv4Async(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken);

    static bool HasSystemProxy(Uri uri)
    {
        try
        {
            var proxy = HttpClient.DefaultProxy.GetProxy(uri);
            return proxy is not null && !Uri.Equals(proxy, uri);
        }
        catch
        {
            return false;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var originalUri = request.RequestUri;
        if (originalUri is null || !IsEligible(request, originalUri))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var logicalHost = originalUri.Host.ToLowerInvariant();
        if (hasProxy(originalUri) || MirrorIpFallback.IsFallenBack(logicalHost, clock()))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await resolver(logicalHost, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var ipv4 = addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork);
        if (ipv4 is null)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var ipUri = BuildIpUri(originalUri, ipv4);
        using var ipRequest = CloneRequest(request, ipUri);
        HttpResponseMessage response;
        using var ipTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ipTimeoutCts.CancelAfter(ipAttemptTimeout);
        try
        {
            if (directIpHandlerFactory is not null)
            {
                var invoker = ipInvokers.GetOrAdd(
                    logicalHost,
                    host => new HttpMessageInvoker(directIpHandlerFactory(host), disposeHandler: true));
                response = await invoker.SendAsync(ipRequest, ipTimeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                response = await base.SendAsync(ipRequest, ipTimeoutCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            return await RetryDomainAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or AuthenticationException)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            return await RetryDomainAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is not null && IsSameHttpsOrigin(finalUri, logicalHost))
        {
            // Legacy server redirected bare-IP traffic back to https://<domain>/...;
            // cache fallback so subsequent requests go straight to the domain, and retry
            // with original headers if the redirect produced an error status.
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            if ((int)response.StatusCode is >= 400 and <= 599)
            {
                response.Dispose();
                return await RetryDomainAsync(request, cancellationToken).ConfigureAwait(false);
            }
            return response;
        }

        if ((int)response.StatusCode is >= 400 and <= 599)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            response.Dispose();
            return await RetryDomainAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (finalUri is not null && IsSameHttpsOrigin(finalUri, ipv4.ToString()) && response.RequestMessage is not null)
        {
            response.RequestMessage.RequestUri = RestoreLogicalUri(finalUri, originalUri);
        }
        return response;
    }

    bool IsEligible(HttpRequestMessage request, Uri uri)
    {
        // Only safe, unauthenticated GET/HEAD requests use direct IP HTTPS:
        // - never replay non-idempotent mutations (POST/PUT/PATCH/DELETE)
        // - never expose bearer tokens or trigger stripped-Authorization 401s on redirects
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head) return false;
        if (request.Headers.Authorization is not null) return false;
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        return MirrorIpFallback.IsOfficialMirrorHost(uri.Host, mirrors?.Invoke());
    }

    static bool IsSameHttpsOrigin(Uri uri, string host) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);

    static Uri BuildIpUri(Uri original, IPAddress ipv4)
    {
        var builder = new UriBuilder(original)
        {
            Scheme = Uri.UriSchemeHttps,
            Host = ipv4.ToString(),
            Port = 443,
        };
        return builder.Uri;
    }

    static Uri RestoreLogicalUri(Uri ipUri, Uri original)
    {
        var builder = new UriBuilder(ipUri)
        {
            Scheme = original.Scheme,
            Host = original.Host,
            Port = original.Port,
        };
        return builder.Uri;
    }

    static HttpRequestMessage CloneRequest(HttpRequestMessage source, Uri targetUri)
    {
        var clone = new HttpRequestMessage(source.Method, targetUri)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy,
        };
        foreach (var header in source.Headers)
        {
            if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        foreach (var option in source.Options)
        {
            clone.Options.TryAdd(option.Key, option.Value);
        }
        return clone;
    }

    async Task<HttpResponseMessage> RetryDomainAsync(HttpRequestMessage original, CancellationToken cancellationToken)
    {
        using var retry = CloneRequest(original, original.RequestUri!);
        return await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var invoker in ipInvokers.Values)
            {
                invoker.Dispose();
            }
            ipInvokers.Clear();
        }
        base.Dispose(disposing);
    }
}
