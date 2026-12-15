using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Gizlet.Core.Lan;

/// <summary>Reads the LAN key at an address: what certificate its handheld server shows.</summary>
public interface IHandheldProbe
{
    /// <summary>The key shown at <paramref name="address"/>'s HTTPS port; null when nothing answered there.</summary>
    Task<string?> KeyAtAsync(IPAddress address, CancellationToken cancellationToken);
}

/// <summary>
/// Opens a TLS connection to port 443 and reads the key of the certificate shown, then closes it: the
/// certificate is refused, so nothing is ever sent after the handshake.
/// </summary>
public sealed class TlsProbe(TimeSpan timeout) : IHandheldProbe
{
    public async Task<string?> KeyAtAsync(IPAddress address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        using var tcp = new TcpClient(address.AddressFamily);
        string? seen = null;
        try
        {
            await tcp.ConnectAsync(address, HandheldClient.Port, limit.Token).ConfigureAwait(false);
            await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = address.ToString(),
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    LanKey.Check(certificate, "", out seen);
                    return false;
                },
            };
            try
            {
                await tls.AuthenticateAsClientAsync(options, limit.Token).ConfigureAwait(false);
            }
            catch (AuthenticationException)
            {
            }
            return seen;
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return seen;
        }
    }
}

/// <summary>What looking for the account's handhelds found.</summary>
/// <param name="Presence">Each handheld looked for, by device id.</param>
/// <param name="Others">Handhelds on this network that are not the account's: only counted, never named.</param>
public sealed record FoundHandhelds(IReadOnlyDictionary<string, HandheldPresence> Presence, int Others)
{
    public static FoundHandhelds None { get; } = new(new Dictionary<string, HandheldPresence>(), 0);
}

/// <summary>
/// Finds the account's handhelds on this PC's networks: each where it last said it was, and wherever
/// mDNS finds a <c>_gizlet._tcp</c> service whose TXT <c>k</c> names its key, both read over TLS.
/// A handheld is found only where its own key answers; another key that is not one of the account's
/// handhelds, answering where only it could be, is a mismatch, and its address is not used. Another of
/// the account's handhelds at an old address of this one is just not this one.
/// </summary>
public sealed class HandheldFinder(IHandheldProbe probe, Func<CancellationToken, Task<IReadOnlyList<MdnsService>>>? browse)
{
    public Task<FoundHandhelds> FindAsync(IReadOnlyList<AccountDevice> devices, IEnumerable<IPAddress>? extra = null, CancellationToken cancellationToken = default) =>
        FindAsync(devices, extra, preferred: null, fallback: null, cancellationToken);

    public Task<FoundHandhelds> FindAsync(IReadOnlyList<AccountDevice> devices, IEnumerable<IPAddress>? extra,
        IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>? preferred, CancellationToken cancellationToken = default) =>
        FindAsync(devices, extra, preferred, fallback: null, cancellationToken);

    public async Task<FoundHandhelds> FindAsync(IReadOnlyList<AccountDevice> devices, IEnumerable<IPAddress>? extra,
        IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>? preferred,
        IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>? fallback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var mine = devices.Where(d => d.IsHandheld && d.ValidLan is not null).ToList();
        var keys = mine.Select(d => d.ValidLan!.Key).ToHashSet(StringComparer.Ordinal);
        var wanted = mine.Where(d => d.ValidLan!.Access).ToList();
        var typed = (extra ?? []).Distinct().ToList();
        var probes = new ConcurrentDictionary<IPAddress, Lazy<Task<string?>>>();
        Task<string?> Probe(IPAddress address) => probes.GetOrAdd(address, a => new Lazy<Task<string?>>(() => SafeProbe(a, cancellationToken))).Value;

        var browsing = Browse(cancellationToken);
        var own = wanted.ToDictionary(d => d.Id, d =>
        {
            var list = new List<IPAddress>();
            if (preferred is not null && preferred.TryGetValue(d.Id, out var first))
            {
                foreach (var address in first)
                {
                    if (!list.Contains(address)) list.Add(address);
                }
            }
            foreach (var address in d.ValidLan!.Reachable())
            {
                if (!list.Contains(address)) list.Add(address);
            }
            return list;
        });
        foreach (var address in own.Values.SelectMany(a => a).Concat(typed)) _ = Probe(address);

        var services = await browsing.ConfigureAwait(false);
        foreach (var service in services)
        {
            var k = service["k"];
            foreach (var device in wanted.Where(d => LanKey.HasPrefix(d.ValidLan!.Key, k)))
            {
                foreach (var address in service.Addresses.Where(a => !own[device.Id].Contains(a)))
                {
                    own[device.Id].Add(address);
                    _ = Probe(address);
                }
            }
        }
        var others = services.Where(s => !keys.Any(key => LanKey.HasPrefix(key, s["k"])))
            .Select(s => s.Instance).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        if (fallback is not null)
        {
            foreach (var device in wanted)
            {
                if (fallback.TryGetValue(device.Id, out var extraAddrs))
                {
                    foreach (var address in extraAddrs.Where(a => !own[device.Id].Contains(a)))
                    {
                        own[device.Id].Add(address);
                        _ = Probe(address);
                    }
                }
            }
        }

        var presence = new Dictionary<string, HandheldPresence>(StringComparer.Ordinal);
        foreach (var device in wanted)
        {
            var key = device.ValidLan!.Key;
            HandheldPresence found = HandheldPresence.Absent;
            foreach (var address in own[device.Id].Concat(typed))
            {
                var shown = await Probe(address).ConfigureAwait(false);
                if (shown == key)
                {
                    found = new HandheldPresence(PresenceKind.Found, address);
                    break;
                }
                // Only where this handheld itself said it is, or advertised as it: a typed address may be anyone's.
                if (shown is not null && !keys.Contains(shown) && found.Kind == PresenceKind.Absent && own[device.Id].Contains(address))
                {
                    found = new HandheldPresence(PresenceKind.Mismatch, address, shown);
                }
            }
            presence[device.Id] = found;
        }
        return new FoundHandhelds(presence, others);
    }

    async Task<IReadOnlyList<MdnsService>> Browse(CancellationToken cancellationToken)
    {
        if (browse is null) return [];
        try
        {
            return await browse(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    async Task<string?> SafeProbe(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            return await probe.KeyAtAsync(address, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
