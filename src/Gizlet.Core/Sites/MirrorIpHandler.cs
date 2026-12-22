using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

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
/// Routes requests to official mirror hosts (e.g. <c>gizlet.cc</c>) over direct IPv4 HTTPS
/// without SNI or a custom <c>Host</c> header, verifying the IP SAN certificate via the OS trust store.
/// Automatically falls back to the domain name (and caches the fallback for 10 minutes) on IPv6-only
/// resolution, TLS/connection failures, 4xx/5xx responses, or redirects back to the logical mirror host.
/// Bypasses IP rewriting whenever a system HTTP/SOCKS proxy is active for the URL.
/// </summary>
public sealed class MirrorIpHandler : DelegatingHandler
{
    readonly Func<MirrorTable>? mirrors;
    readonly Func<string, CancellationToken, Task<IPAddress[]>> resolver;
    readonly Func<Uri, bool> hasProxy;
    readonly Func<DateTimeOffset> clock;
    readonly TimeSpan fallbackDuration;

    public MirrorIpHandler(
        HttpMessageHandler innerHandler,
        Func<MirrorTable>? mirrors = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        Func<Uri, bool>? hasProxy = null,
        TimeSpan? fallbackDuration = null,
        Func<DateTimeOffset>? clock = null)
        : base(innerHandler)
    {
        this.mirrors = mirrors;
        this.resolver = resolver ?? ResolveIPv4Async;
        this.hasProxy = hasProxy ?? HasSystemProxy;
        this.fallbackDuration = fallbackDuration ?? MirrorIpFallback.DefaultFallbackDuration;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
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
        if (originalUri is null || !IsEligible(originalUri))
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

        var contentBytes = await SnapshotContentAsync(request.Content, cancellationToken).ConfigureAwait(false);
        if (request.Content is not null && contentBytes is null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var ipUri = BuildIpUri(originalUri, ipv4);
        using var ipRequest = CloneRequest(request, ipUri, contentBytes);
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(ipRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            return await RetryDomainAsync(request, contentBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or AuthenticationException)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            return await RetryDomainAsync(request, contentBytes, cancellationToken).ConfigureAwait(false);
        }

        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is not null && IsSameHttpsOrigin(finalUri, logicalHost))
        {
            // A legacy server redirected bare-IP traffic back to https://<domain>/...;
            // cache the fallback so future requests skip the extra round trip.
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            return response;
        }

        if ((int)response.StatusCode is >= 400 and <= 599)
        {
            MirrorIpFallback.RecordFallback(logicalHost, fallbackDuration, clock());
            response.Dispose();
            return await RetryDomainAsync(request, contentBytes, cancellationToken).ConfigureAwait(false);
        }

        if (finalUri is not null && IsSameHttpsOrigin(finalUri, ipv4.ToString()) && response.RequestMessage is not null)
        {
            response.RequestMessage.RequestUri = RestoreLogicalUri(finalUri, originalUri);
        }
        return response;
    }

    bool IsEligible(Uri uri)
    {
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

    static async Task<byte[]?> SnapshotContentAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null) return null;
        if (content.Headers.ContentLength is > 64 * 1024 * 1024) return null;
        // Avoid consuming arbitrary non-seekable streams before knowing whether fallback is needed.
        if (content is not (ByteArrayContent or ReadOnlyMemoryContent or System.Net.Http.Json.JsonContent))
        {
            if (content.Headers.ContentLength is null or > 1 * 1024 * 1024) return null;
        }
        return await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    static HttpRequestMessage CloneRequest(HttpRequestMessage source, Uri targetUri, byte[]? contentBytes)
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
        if (source.Content is not null && contentBytes is not null)
        {
            var body = new ByteArrayContent(contentBytes);
            foreach (var header in source.Content.Headers)
            {
                body.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            clone.Content = body;
        }
        foreach (var option in source.Options)
        {
            clone.Options.TryAdd(option.Key, option.Value);
        }
        return clone;
    }

    async Task<HttpResponseMessage> RetryDomainAsync(HttpRequestMessage original, byte[]? contentBytes, CancellationToken cancellationToken)
    {
        using var retry = CloneRequest(original, original.RequestUri!, contentBytes);
        return await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
    }
}
