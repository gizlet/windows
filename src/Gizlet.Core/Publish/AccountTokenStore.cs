using System.Security.Cryptography;
using System.Text;

namespace Gizlet.Core.Publish;

/// <summary>Encrypts a secret so only this user on this PC can read it again: DPAPI on Windows.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] secret);

    /// <summary>The secret again; throws <see cref="CryptographicException"/> when it cannot be read.</summary>
    byte[] Unprotect(byte[] protectedSecret);
}

/// <summary>
/// The gizlet.io token from the device sign-in, kept encrypted in <see cref="DataLayout.AccountToken"/>.
/// Signing out deletes it. A file that cannot be decrypted (another user's, or damaged) reads as
/// signed out.
/// </summary>
public sealed class AccountTokenStore(string path, ISecretProtector protector)
{
    readonly Lock gate = new();

    public string Path { get; } = path;

    public string? Read()
    {
        lock (gate)
        {
            try
            {
                var token = Encoding.UTF8.GetString(protector.Unprotect(File.ReadAllBytes(Path)));
                return token.Length > 0 && !token.Any(char.IsControl) ? token : null;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or CryptographicException or DecoderFallbackException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public void Write(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        lock (gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, protector.Protect(Encoding.UTF8.GetBytes(token)));
                File.Move(temporary, Path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    public void Delete()
    {
        lock (gate) File.Delete(Path);
    }
}
