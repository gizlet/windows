using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Gizlet.Windows;

/// <summary>
/// The signed-in user's files, for the elevated helper. It names paths it is given only while
/// impersonating the Launcher's own token, so it can read and write no file the user could not:
/// never a system file, wherever a path or a link in it points. What it copies in goes to a folder
/// only administrators can write (<see cref="AdminFolder"/>), where gizlet-card reads it; what
/// gizlet-card copies out lands there first and is then copied to the user's path, as the user.
/// </summary>
public sealed class UserFiles : IDisposable
{
    readonly SafeAccessTokenHandle token;

    UserFiles(SafeAccessTokenHandle token) => this.token = token;

    const string IdentityPrefix = "gizlet-user-";

    /// <summary>A pipe the helper asks for the Launcher's identity on: <c>gizlet-user-</c> and 24 lowercase hex digits.</summary>
    public static bool IsIdentityPipe(string? name) =>
        name is { Length: 36 } && name.StartsWith(IdentityPrefix, StringComparison.Ordinal) && name[IdentityPrefix.Length..].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>
    /// The Launcher's identity, for the elevated helper, handed over on a pipe of the helper's own: the
    /// Launcher connects to it as a client at impersonation level (<see cref="HandOverAsync"/>), and the
    /// helper impersonates it to take its token, from that one process only, the one serving
    /// <paramref name="main"/>. Unlike opening the Launcher's process token this needs no privilege, so
    /// it works whichever account approved UAC: the signed-in user or another administrator.
    /// </summary>
    /// <param name="announce">Tells the Launcher the pipe's name.</param>
    public static UserFiles FromLauncher(SafeHandle main, Action<string> announce, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(announce);
        if (!Native.GetNamedPipeServerProcessId(main, out var launcher)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var name = IdentityPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var security = new PipeSecurity();
        // Whichever account the Launcher runs as may connect; only the Launcher's own process is taken.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        using (var self = WindowsIdentity.GetCurrent()) security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 16, 16, security);
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            announce(name);
            pipe.WaitForConnectionAsync(cancel.Token).GetAwaiter().GetResult();
            if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != launcher)
                throw new UnauthorizedAccessException("another process answered for the Launcher");
            // A pipe's client can be impersonated only once something was read from it.
            var buffer = new byte[1];
            if (pipe.ReadAsync(buffer, cancel.Token).AsTask().GetAwaiter().GetResult() != 1) throw new IOException("the Launcher sent nothing");
            WindowsIdentity? identity = null;
            pipe.RunAsClient(() => identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate));
            using (identity)
            {
                if (identity is null || !Native.DuplicateTokenEx(identity.AccessToken.DangerousGetHandle(), Native.TokenImpersonate | Native.TokenQuery, 0,
                        Native.SecurityImpersonation, Native.TokenTypeImpersonation, out var duplicate))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                var files = new UserFiles(new SafeAccessTokenHandle(duplicate));
                // The Launcher lets go of the pipe once this arrives.
                pipe.WriteAsync(buffer, cancel.Token).AsTask().GetAwaiter().GetResult();
                return files;
            }
        }
        catch (OperationCanceledException e)
        {
            throw new TimeoutException("The Launcher did not hand over its identity.", e);
        }
    }

    /// <summary>
    /// The Launcher's side of <see cref="FromLauncher"/>: connects to the pipe the helper
    /// <paramref name="helper"/> serves, at impersonation level, sends one byte and waits until the
    /// helper has taken its identity.
    /// </summary>
    public static async Task HandOverAsync(string name, uint helper, CancellationToken cancellationToken)
    {
        if (!IsIdentityPipe(name)) throw new ArgumentException("Not an identity pipe", nameof(name));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
        // Only the helper this Launcher started gets to act as its user.
        if (!Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != helper)
            throw new UnauthorizedAccessException("another process serves the identity pipe");
        var buffer = new byte[] { 1 };
        await pipe.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        _ = await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The token of a process of this account (tests); the helper takes the Launcher's with <see cref="FromLauncher"/>.</summary>
    public static UserFiles ForProcess(uint processId)
    {
        var process = Native.OpenProcess(Native.ProcessQueryLimitedInformation, false, processId);
        if (process == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            if (!Native.OpenProcessToken(process, Native.TokenDuplicate | Native.TokenQuery, out var primary)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                if (!Native.DuplicateTokenEx(primary, Native.TokenImpersonate | Native.TokenQuery, 0, Native.SecurityImpersonation, Native.TokenTypeImpersonation, out var duplicate))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return new UserFiles(new SafeAccessTokenHandle(duplicate));
            }
            finally
            {
                Native.CloseHandle(primary);
            }
        }
        finally
        {
            Native.CloseHandle(process);
        }
    }

    /// <summary>Runs <paramref name="action"/> as the user.</summary>
    public T AsUser<T>(Func<T> action) => WindowsIdentity.RunImpersonated(token, action);

    public void AsUser(Action action) => WindowsIdentity.RunImpersonated(token, action);

    /// <summary>What a copy did: files and bytes copied, and links and special files left out.</summary>
    public sealed record Copied(long Files, long Bytes, IReadOnlyList<string> Skipped);

    /// <summary>
    /// Copies a file or folder of the user's into <paramref name="destination"/> (a new path in an
    /// administrators' folder). Links and other reparse points are left out, as gizlet-card leaves
    /// them out of a card.
    /// </summary>
    public Copied CopyIn(string source, string destination, Action<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var skipped = new List<string>();
        long files = 0, bytes = 0;
        void Copy(string from, string to)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = AsUser(() => File.GetAttributes(from));
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Device))
            {
                skipped.Add(from);
                return;
            }
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                Directory.CreateDirectory(to);
                foreach (var entry in AsUser(() => Directory.GetFileSystemEntries(from))) Copy(entry, Path.Combine(to, Path.GetFileName(entry)));
                return;
            }
            using var input = AsUser(() => new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan));
            using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            bytes += CopyStream(input, output, done => progress?.Invoke(bytes + done), cancellationToken);
            files++;
        }
        Copy(source, destination);
        return new Copied(files, bytes, skipped);
    }

    /// <summary>
    /// Copies one of the user's files into <paramref name="destination"/>, checking it is
    /// <paramref name="size"/> bytes with SHA-256 <paramref name="sha256"/>.
    /// </summary>
    public void CopyInChecked(string source, string destination, long size, string sha256, Action<long>? progress = null, CancellationToken cancellationToken = default)
    {
        using var input = AsUser(() => new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan));
        if (input.Length != size) throw new InvalidDataException($"{Path.GetFileName(source)} is {input.Length} bytes, not {size}");
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[1 << 20];
            long done = 0;
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                done += read;
                progress?.Invoke(done);
            }
            if (done != size || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{Path.GetFileName(source)} does not match its SHA-256");
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> (a file or folder in an administrators' folder) to the user's
    /// <paramref name="destination"/>, which must not exist, creating everything as the user.
    /// </summary>
    public Copied CopyOut(string source, string destination, Action<long>? progress = null, CancellationToken cancellationToken = default)
    {
        long files = 0, bytes = 0;
        void Copy(string from, string to)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(from))
            {
                AsUser(() =>
                {
                    if (File.Exists(to) || Directory.Exists(to)) throw new IOException($"{to} exists");
                    Directory.CreateDirectory(to);
                });
                foreach (var entry in Directory.GetFileSystemEntries(from)) Copy(entry, Path.Combine(to, Path.GetFileName(entry)));
                return;
            }
            using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            using var output = AsUser(() => new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20));
            bytes += CopyStream(input, output, done => progress?.Invoke(bytes + done), cancellationToken);
            files++;
        }
        Copy(source, destination);
        return new Copied(files, bytes, []);
    }

    static long CopyStream(Stream input, Stream output, Action<long> progress, CancellationToken cancellationToken)
    {
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            done += read;
            progress(done);
        }
        return done;
    }

    public void Dispose() => token.Dispose();
}

/// <summary>
/// A new folder in Windows' own temporary folder that only administrators and the system can open:
/// where the elevated helper keeps gizlet-card and the files it copies, out of the user's reach.
/// Deleted with what it holds when disposed.
/// </summary>
public sealed class AdminFolder : IDisposable
{
    volatile bool keep;

    AdminFolder(string path) => Path = path;

    public string Path { get; }

    /// <summary>Creates a new administrators-and-SYSTEM-only recovery folder for preserved boot files that is not auto-pruned.</summary>
    public static AdminFolder CreateBootBackup() => CreateCore("gizlet-boot-backup-", pruneStale: false);

    /// <summary>Prevents <see cref="Dispose"/> from deleting this folder (used when boot-file restoration fails).</summary>
    public void Keep() => keep = true;

    public static AdminFolder Create() => CreateCore("gizlet-card-", pruneStale: true);

    static AdminFolder CreateCore(string prefix, bool pruneStale)
    {
        var parent = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        if (pruneStale)
        {
            // Left by a helper that did not finish: nothing else makes these, and only administrators can.
            foreach (var stale in Directory.Exists(parent) ? Directory.GetDirectories(parent, "gizlet-card-*") : [])
            {
                try
                {
                    var info = new DirectoryInfo(stale);
                    if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Name.Length == "gizlet-card-".Length + 32
                        && info.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)) info.Delete(recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        var path = System.IO.Path.Combine(parent, prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        foreach (var sid in new[] { administrators, system })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        security.SetOwner(administrators);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException($"{path} exists");
        new DirectoryInfo(path).Create(security);
        var created = new DirectoryInfo(path);
        if (created.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"{path} is a link");
        return new AdminFolder(path);
    }

    /// <summary>A new folder inside, made for one copy, and the path of <see cref="Name"/> in it.</summary>
    public sealed record Slot(string Directory, string Name, string Path);

    /// <summary>
    /// A new folder inside for one copy, holding <paramref name="name"/>, a plain Windows file name
    /// from the Launcher. Anything else (a drive, a separator, a stream, <c>..</c>, a device name) is
    /// refused, and the combined path is checked to be in the new folder.
    /// </summary>
    public Slot NewSlot(string name)
    {
        var path = Child(System.IO.Path.Combine(Path, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))), name)
            ?? throw new ArgumentException($"Not a plain file name: {name}", nameof(name));
        var directory = System.IO.Path.GetDirectoryName(path)!;
        if (System.IO.Directory.Exists(directory) || File.Exists(directory)) throw new IOException($"{directory} exists");
        System.IO.Directory.CreateDirectory(directory);
        var slot = new Slot(directory, name, path);
        lock (made) made.Add(slot);
        return slot;
    }

    /// <summary>
    /// <paramref name="name"/> in <paramref name="folder"/>, when it is a plain Windows file name and the
    /// full path lies directly in the folder; null otherwise.
    /// </summary>
    public static string? Child(string folder, string name)
    {
        if (!Core.Card.InboxNames.IsWindowsName(name)) return null;
        var root = System.IO.Path.GetFullPath(folder);
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, name));
        return string.Equals(System.IO.Path.GetDirectoryName(path), System.IO.Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
            && string.Equals(System.IO.Path.GetFileName(path), name, StringComparison.Ordinal)
            ? path
            : null;
    }

    readonly HashSet<Slot> made = [];

    /// <summary>Deletes a slot this folder made (<see cref="NewSlot"/>), and nothing else.</summary>
    public void Remove(Slot slot)
    {
        lock (made)
        {
            if (!made.Remove(slot)) return;
        }
        var directory = System.IO.Path.GetFullPath(slot.Directory);
        if (!string.Equals(System.IO.Path.GetDirectoryName(directory), System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (System.IO.Directory.Exists(directory) && !new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
                System.IO.Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        if (keep) return;
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
