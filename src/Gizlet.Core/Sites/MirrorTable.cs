using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Sites;

/// <summary>
/// The official region-to-mirror mapping published in the <c>sites.gizlet.io</c> TXT record and
/// cached on disk under <c>device/settings/mirrors.txt</c>.
/// </summary>
public sealed class MirrorTable
{
    public const string DefaultHost = "gizlet.io";
    public const string TxtHost = "sites.gizlet.io";
    public const int MaxFileBytes = 32_768;
    public static readonly TimeSpan FreshTtl = TimeSpan.FromHours(1);
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);
    public static readonly IReadOnlyList<Uri> Resolvers =
    [
        new Uri("https://223.5.5.5/resolve?name=sites.gizlet.io&type=TXT"),
        new Uri("https://1.1.1.1/dns-query?name=sites.gizlet.io&type=TXT"),
    ];

    public static readonly MirrorTable Empty = new(discovered: false, text: "", domains: new Dictionary<string, string>(StringComparer.Ordinal));

    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    static readonly char[] EntrySeparators = [',', ';', '\n'];

    readonly Dictionary<string, string> domains;

    MirrorTable(bool discovered, string text, Dictionary<string, string> domains)
    {
        Discovered = discovered;
        Text = text;
        this.domains = domains;
    }

    public bool Discovered { get; }
    public string Text { get; }
    public IReadOnlyDictionary<string, string> Domains => domains;

    /// <summary>
    /// Validates a mirror domain name as in gizlet/os <c>sites.rs</c>. Empty input returns <c>""</c>;
    /// invalid input returns <c>null</c>.
    /// </summary>
    public static string? MirrorDomain(string? input)
    {
        if (input is null) return null;
        var domain = input.Trim().ToLowerInvariant();
        if (domain.Length == 0) return "";
        if (domain.Length > 253 || !domain.Contains('.', StringComparison.Ordinal)) return null;
        var labels = domain.Split('.');
        if (!labels[^1].Any(char.IsAsciiLetter)) return null;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')
                || !label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
            {
                return null;
            }
        }
        return domain;
    }

    /// <summary>A valid non-empty mirror domain, normalized to lowercase, or <c>null</c>.</summary>
    public static string? SavedDomain(string? input) =>
        MirrorDomain(input) is { Length: > 0 } host ? host : null;

    /// <summary>Parses TXT table text (<c>code: domain</c> entries separated by comma, semicolon or newline).</summary>
    public static MirrorTable? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split(EntrySeparators))
        {
            var entry = raw.Trim();
            if (entry.Length == 0) continue;
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0) return null;
            var code = entry[..colon].Trim().ToLowerInvariant();
            if (code.Length != 2 || !code.All(char.IsAsciiLetterLower)) return null;
            var domain = MirrorDomain(entry[(colon + 1)..]);
            if (domain is null || !map.TryAdd(code, domain)) return null;
        }
        return new MirrorTable(discovered: true, text: text, domains: map);
    }

    /// <summary>Parses a DoH JSON response (<c>application/dns-json</c>) for <c>sites.gizlet.io</c> TXT.</summary>
    public static MirrorTable? ParseDnsJson(string json)
    {
        DnsResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<DnsResponse>(json);
        }
        catch (JsonException)
        {
            return null;
        }
        if (response is not { Status: 0, Truncated: false } || response.Answers is null) return null;
        string? record = null;
        foreach (var answer in response.Answers)
        {
            if (answer.Type != 16 || answer.Name is null || answer.Data is null) continue;
            if (!string.Equals(answer.Name.TrimEnd('.'), TxtHost, StringComparison.OrdinalIgnoreCase)) continue;
            if (record is not null) return null;
            record = answer.Data;
        }
        if (record is null) return null;

        string table;
        if (record.StartsWith('"'))
        {
            var builder = new StringBuilder();
            var remaining = record.AsSpan();
            while (remaining.Length > 0 && remaining[0] == '"')
            {
                remaining = remaining[1..];
                var close = remaining.IndexOf('"');
                if (close < 0) return null;
                builder.Append(remaining[..close]);
                remaining = remaining[(close + 1)..].TrimStart();
            }
            if (!remaining.IsEmpty) return null;
            table = builder.ToString();
        }
        else
        {
            table = record;
        }
        return Parse(table);
    }

    public string Host(string? region) =>
        region is not null && domains.TryGetValue(region.ToLowerInvariant(), out var host) && host.Length > 0
            ? host
            : DefaultHost;

    public bool IsOfficial(string? host) =>
        string.Equals(host, DefaultHost, StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrEmpty(host) && domains.Values.Any(domain => string.Equals(domain, host, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Official hosts with <c>gizlet.io</c> first, followed by sorted unique mirrors.</summary>
    public IReadOnlyList<string> Hosts()
    {
        var hosts = domains.Values
            .Where(host => host.Length > 0 && !string.Equals(host, DefaultHost, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        hosts.Insert(0, DefaultHost);
        return hosts;
    }

    /// <summary>Reads the cached <c>mirrors.txt</c>, ignoring missing, oversized (&gt;32 KiB) or invalid files.</summary>
    public static (MirrorTable Table, bool Fresh)? Read(string path, DateTimeOffset now)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > MaxFileBytes) return null;
            var modified = File.GetLastWriteTimeUtc(path);
            var age = now - new DateTimeOffset(modified, TimeSpan.Zero);
            var fresh = age >= TimeSpan.Zero && age < FreshTtl;
            var buffer = new byte[MaxFileBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > MaxFileBytes) return null;
            var text = StrictUtf8.GetString(buffer, 0, total);
            return Parse(text) is { } table ? (table, fresh) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }

    public static MirrorTable ReadCached(string path) => Read(path, DateTimeOffset.UtcNow)?.Table ?? Empty;

    public static void WriteCache(string path, MirrorTable table, DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        JsonFile.WriteText(path, table.Text);
        if (timestamp is { } modified) File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
    }

    /// <summary>Races the IP-literal DoH resolvers in parallel and returns the first valid TXT mirror table.</summary>
    public static async Task<MirrorTable?> DiscoverAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (Resolvers.Count == 0) return null;

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = Resolvers
            .Select(resolver => FetchResolverAsync(http, resolver, raceCts.Token))
            .ToList();

        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            var table = await finished.ConfigureAwait(false);
            if (table is not null)
            {
                await raceCts.CancelAsync().ConfigureAwait(false);
                foreach (var pending in tasks)
                {
                    _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                return table;
            }
        }
        return null;
    }

    static async Task<MirrorTable?> FetchResolverAsync(HttpClient http, Uri resolver, CancellationToken cancellationToken)
    {
        var json = await SiteHttp.GetLimitedStringAsync(http, resolver, "application/dns-json", MaxFileBytes, LookupTimeout, cancellationToken)
            .ConfigureAwait(false);
        return json is not null ? ParseDnsJson(json) : null;
    }

    sealed class DnsResponse
    {
        [JsonPropertyName("Status")]
        public int? Status { get; init; }

        [JsonPropertyName("TC")]
        public bool Truncated { get; init; }

        [JsonPropertyName("Answer")]
        public List<DnsAnswer>? Answers { get; init; }
    }

    sealed class DnsAnswer
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("type")]
        public int Type { get; init; }

        [JsonPropertyName("data")]
        public string? Data { get; init; }
    }
}

internal static class SiteHttp
{
    internal static async Task<string?> GetLimitedStringAsync(
        HttpClient http,
        Uri uri,
        string accept,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[maxBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeoutCts.Token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            if (total > maxBytes) return null;
            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            return null;
        }
    }
}
