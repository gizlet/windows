using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Gizlet.Core.Publish;

namespace Gizlet.Windows;

/// <summary>
/// DPAPI for the current user (<c>CryptProtectData</c> without <c>CRYPTPROTECT_LOCAL_MACHINE</c>):
/// what it protects only this Windows user can read again. The gizlet.io sign-in's token is kept so.
/// </summary>
public sealed partial class Dpapi : ISecretProtector
{
    const int UiForbidden = 0x1;

    /// <summary>Mixed into the protection, so a blob another program made for this user does not read as ours.</summary>
    static readonly byte[] Entropy = "gizlet-launcher-account"u8.ToArray();

    public byte[] Protect(byte[] secret) => Run(secret, protect: true);

    public byte[] Unprotect(byte[] protectedSecret) => Run(protectedSecret, protect: false);

    static unsafe byte[] Run(byte[] input, bool protect)
    {
        ArgumentNullException.ThrowIfNull(input);
        fixed (byte* data = input)
        fixed (byte* entropy = Entropy)
        {
            var blob = new DataBlob { Size = (uint)input.Length, Data = data };
            var salt = new DataBlob { Size = (uint)Entropy.Length, Data = entropy };
            DataBlob output;
            var ok = protect
                ? CryptProtectData(ref blob, null, ref salt, 0, 0, UiForbidden, out output)
                : CryptUnprotectData(ref blob, 0, ref salt, 0, 0, UiForbidden, out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastPInvokeError());
            try
            {
                return new ReadOnlySpan<byte>(output.Data, (int)output.Size).ToArray();
            }
            finally
            {
                LocalFree((nint)output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct DataBlob
    {
        public uint Size;
        public byte* Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref DataBlob data, string? description, ref DataBlob entropy, nint reserved, nint prompt, int flags, out DataBlob output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref DataBlob data, nint description, ref DataBlob entropy, nint reserved, nint prompt, int flags, out DataBlob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
