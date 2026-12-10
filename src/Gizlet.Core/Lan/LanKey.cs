using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Gizlet.Core.Lan;

/// <summary>
/// A handheld's LAN key: the lower-case hex SHA-256 of its certificate's SubjectPublicKeyInfo, which
/// the handheld reports to gizlet.io when it signs in. Its certificate is self-signed, so this key is
/// the only thing a connection to it is trusted by: no certificate authority, name or date counts.
/// </summary>
public static class LanKey
{
    /// <summary>The length of TXT <c>k</c> in its mDNS service: the key's first 16 hex digits.</summary>
    public const int PrefixLength = 16;

    /// <summary>64 lower-case hex digits.</summary>
    public static bool IsKey(string? text) => text is { Length: 64 } && text.All(IsLowerHex);

    static bool IsLowerHex(char c) => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f';

    /// <summary>The key of a certificate.</summary>
    public static string Of(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (certificate is X509Certificate2 full) return OfPublicKey(full.PublicKey);
        using var loaded = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return OfPublicKey(loaded.PublicKey);
    }

    static string OfPublicKey(PublicKey key) => OfSpki(key.ExportSubjectPublicKeyInfo());

    /// <summary>The key of a DER SubjectPublicKeyInfo.</summary>
    public static string OfSpki(ReadOnlySpan<byte> spki) => Convert.ToHexStringLower(SHA256.HashData(spki));

    /// <summary>
    /// Whether <paramref name="certificate"/> is the handheld's: its key is <paramref name="expected"/>.
    /// <paramref name="presented"/> is the key it has, when there is a certificate at all.
    /// </summary>
    public static bool Check(X509Certificate? certificate, string expected, out string? presented)
    {
        presented = null;
        if (certificate is null) return false;
        try
        {
            presented = Of(certificate);
        }
        catch (CryptographicException)
        {
            return false;
        }
        return IsKey(expected) && string.Equals(presented, expected, StringComparison.Ordinal);
    }

    /// <summary>Whether an mDNS service's TXT <c>k</c> names <paramref name="key"/>.</summary>
    public static bool HasPrefix(string key, string? k) =>
        IsKey(key) && k is { Length: PrefixLength } && k.All(IsLowerHex) && key.StartsWith(k, StringComparison.Ordinal);
}
