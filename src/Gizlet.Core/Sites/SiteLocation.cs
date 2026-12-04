using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Sites;

public sealed record PublicAddress(string? Ip, string? Region)
{
    public static readonly PublicAddress Empty = new(null, null);

    public bool IsComplete => Ip is not null && Region is not null;

    internal int CompletenessScore => (Ip is not null ? 2 : 0) + (Region is not null ? 1 : 0);
}

/// <summary>
/// Cached public IP region lookup under <c>device/settings/site-location.json</c>.
/// Complete answers hold for 1 hour; incomplete answers retry after 30 seconds.
/// </summary>
public sealed record SiteLocation
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    public static readonly TimeSpan RetryAge = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);
    public static readonly Uri IpipUri = new("https://myip.ipip.net/json");
    public static readonly Uri MyIpUri = new("https://api.myip.la/en?json");

    public string? Ip { get; init; }
    public string? Region { get; init; }
    public bool Complete { get; init; }
    public DateTimeOffset CheckedAt { get; init; }

    public bool IsFresh(DateTimeOffset now)
    {
        var age = now - CheckedAt;
        return age >= TimeSpan.Zero && age < (Complete ? MaxAge : RetryAge);
    }

    public static SiteLocation? Read(string path)
    {
        var raw = JsonFile.Read<SiteLocation>(path);
        if (raw is null) return null;
        var ip = ParseIp(raw.Ip);
        var region = NormalizeRegionCode(raw.Region);
        return raw with
        {
            Ip = ip,
            Region = region,
            Complete = raw.Complete && ip is not null && region is not null,
        };
    }

    public static void Write(string path, SiteLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        JsonFile.Write(path, location);
    }

    public static string? ParseIp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.Any(char.IsWhiteSpace)) return null;
        if (!trimmed.Contains('.', StringComparison.Ordinal) && !trimmed.Contains(':', StringComparison.Ordinal)) return null;
        if (!IPAddress.TryParse(trimmed, out var ip)) return null;
        if (ip.AddressFamily == AddressFamily.InterNetwork && trimmed.Count(character => character == '.') != 3) return null;
        return ip.ToString();
    }

    public static string? NormalizeRegionCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var trimmed = code.Trim();
        return trimmed.Length == 2 && trimmed.All(char.IsAsciiLetter) ? trimmed.ToLowerInvariant() : null;
    }

    public static PublicAddress? ParseIpipJson(string json)
    {
        IpipResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<IpipResponse>(json);
        }
        catch (JsonException)
        {
            return null;
        }
        if (response is not { Ret: "ok", Data: { } data }) return null;
        return new PublicAddress(ParseIp(data.Ip), SiteRegions.FromIpipLocation(data.Location));
    }

    public static PublicAddress? ParseMyIpJson(string json)
    {
        MyIpResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<MyIpResponse>(json);
        }
        catch (JsonException)
        {
            return null;
        }
        if (response is null) return null;
        return new PublicAddress(ParseIp(response.Ip), NormalizeRegionCode(response.Location?.CountryCode));
    }

    /// <summary>
    /// Races IPIP.NET and MyIP.LA in parallel: returns the first complete result (valid IP + 2-letter
    /// region code) immediately, or falls back to a partial result if the other lookup fails.
    /// </summary>
    public static Task<PublicAddress> LookupAddressAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        return RaceAddressesAsync(
            async ct =>
            {
                var json = await SiteHttp.GetLimitedStringAsync(http, IpipUri, "application/json", MirrorTable.MaxFileBytes, LookupTimeout, ct).ConfigureAwait(false);
                return json is null ? null : ParseIpipJson(json);
            },
            async ct =>
            {
                var json = await SiteHttp.GetLimitedStringAsync(http, MyIpUri, "application/json", MirrorTable.MaxFileBytes, LookupTimeout, ct).ConfigureAwait(false);
                return json is null ? null : ParseMyIpJson(json);
            },
            cancellationToken);
    }

    public static async Task<PublicAddress> RaceAddressesAsync(
        Func<CancellationToken, Task<PublicAddress?>> ipip,
        Func<CancellationToken, Task<PublicAddress?>> myip,
        CancellationToken cancellationToken = default)
    {
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var first = SafeLookupAsync(ipip, raceCts.Token);
        var second = SafeLookupAsync(myip, raceCts.Token);

        var done = await Task.WhenAny(first, second).ConfigureAwait(false);
        var other = ReferenceEquals(done, first) ? second : first;
        var winner = await done.ConfigureAwait(false);
        if (winner is { IsComplete: true })
        {
            await raceCts.CancelAsync().ConfigureAwait(false);
            _ = other.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return winner;
        }

        var secondResult = await other.ConfigureAwait(false);
        if (secondResult is { IsComplete: true }) return secondResult;

        var fallback = PublicAddress.Empty;
        if (winner is not null && winner.CompletenessScore > fallback.CompletenessScore) fallback = winner;
        if (secondResult is not null && secondResult.CompletenessScore > fallback.CompletenessScore) fallback = secondResult;
        return fallback;
    }

    static async Task<PublicAddress?> SafeLookupAsync(Func<CancellationToken, Task<PublicAddress?>> lookup, CancellationToken cancellationToken)
    {
        try
        {
            return await lookup(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return null;
        }
    }

    sealed class IpipResponse
    {
        [JsonPropertyName("ret")]
        public string? Ret { get; init; }

        [JsonPropertyName("data")]
        public IpipData? Data { get; init; }
    }

    sealed class IpipData
    {
        [JsonPropertyName("ip")]
        public string? Ip { get; init; }

        [JsonPropertyName("location")]
        public List<string>? Location { get; init; }
    }

    sealed class MyIpResponse
    {
        [JsonPropertyName("ip")]
        public string? Ip { get; init; }

        [JsonPropertyName("location")]
        public MyIpLocation? Location { get; init; }
    }

    sealed class MyIpLocation
    {
        [JsonPropertyName("country_code")]
        public string? CountryCode { get; init; }
    }
}
