using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Microsoft.Win32.SafeHandles;

namespace Gizlet.Windows;

/// <summary>
/// Unelevated, handle-bound writer for <c>GIZLETBOOT</c> frequency resets (<c>freq.txt</c> and legacy flags),
/// <c>dtbs/selection.txt</c>, and log cleanup. Never uses drive letters (<c>MountPoint</c>); opens the
/// volume's <c>\\?\Volume{GUID}\</c> directory handle directly while holding the disk query handle,
/// verifies disk identity, media-change count, volume label and volume serial on open handles, and
/// executes every file create/write/delete strictly relative to that open volume directory handle via
/// <c>NtCreateFile</c> and <c>SetFileInformationByHandle</c>.
/// </summary>
public static unsafe class BootVolumeWriter
{
    static readonly EnumerationOptions SafeRootOptions = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    /// <summary>
    /// Removes <c>freq.txt</c> and any legacy frequency / <c>diag-safe</c> override files from the verified
    /// <c>GIZLETBOOT</c> volume of <paramref name="disk"/> so the handheld boots at default safest fixed clocks.
    /// Returns the filenames that were removed.
    /// </summary>
    public static IReadOnlyList<string> ResetFreqConfig(DiskInfo disk, IEnumerable<string>? protectedPaths = null)
    {
        using var session = OpenVerified(disk, protectedPaths);
        var removed = new List<string>();
        foreach (var name in CardBootLogs.ResettableFreqFileNames)
        {
            if (session.DeleteFile(name))
            {
                removed.Add(name);
            }
        }
        return removed;
    }

    /// <summary>Writes <c>dtbs/selection.txt</c> (<c>"auto\n"</c> or <c>"&lt;file&gt;.dtb\n"</c>) on the verified <c>GIZLETBOOT</c> volume.</summary>
    public static void SetBoardSelection(DiskInfo disk, string selection, IEnumerable<string>? protectedPaths = null)
    {
        var payload = BoardSelection.FormatBytes(selection);
        using var session = OpenVerified(disk, protectedPaths);
        using var dtbsHandle = session.OpenSubdirectoryRequired(CardBootLogs.DtbsDirName);
        session.WriteFileIn(dtbsHandle, CardBootLogs.SelectionFileName, payload);
    }

    /// <summary>
    /// Deletes old diagnostic log/dump files (root <c>*.log</c>, <c>emmc-*.dtb</c>, <c>emmc-boot.txt</c>,
    /// and regular files inside <c>diagnostics/</c>) from the verified <c>GIZLETBOOT</c> volume.
    /// Never follows reparse points or deletes protected files (<c>setup.ini</c>, <c>authorized_keys</c>,
    /// <c>*.key</c>, <c>*.pem</c>, <c>features</c>, <c>freq.txt</c>, legacy boot flags, <c>Image</c>, <c>boot.scr</c>, or <c>dtbs/</c>).
    /// </summary>
    public static void ClearOldLogs(DiskInfo disk, IEnumerable<string>? protectedPaths = null)
    {
        using var session = OpenVerified(disk, protectedPaths);

        // 1. Collect clearable root files (read-only), then delete strictly relative to the open volume handle.
        var rootCandidates = new HashSet<string>(CardBootLogs.ClearableLogFiles, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateFiles(session.VolumeGuidPath, "*", SafeRootOptions))
            {
                var name = Path.GetFileName(path);
                if (CardBootLogs.IsClearableRootFileName(name) && InboxNames.IsWindowsName(name))
                {
                    rootCandidates.Add(name);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        foreach (var name in rootCandidates)
        {
            session.DeleteFile(name);
        }

        // 2. Open diagnostics/ relative to the verified volume handle without following reparse points,
        // delete depth-1 non-excluded regular files via that open handle, then remove the directory if empty.
        using (var diagHandle = session.TryOpenSubdirectory(CardBootLogs.DiagnosticsDirName))
        {
            if (diagHandle is not null)
            {
                var diagCandidates = new List<string>();
                try
                {
                    var diagPath = Path.Combine(session.VolumeGuidPath, CardBootLogs.DiagnosticsDirName);
                    foreach (var path in Directory.EnumerateFiles(diagPath, "*", SafeRootOptions))
                    {
                        var name = Path.GetFileName(path);
                        if (!CardBootLogs.IsExcludedFileName(name) && InboxNames.IsWindowsName(name))
                        {
                            diagCandidates.Add(name);
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
                {
                }

                foreach (var name in diagCandidates)
                {
                    session.DeleteFileIn(diagHandle, name);
                }
            }
        }

        session.TryDeleteEmptySubdirectory(CardBootLogs.DiagnosticsDirName);
    }

    /// <summary>
    /// Writes a recoverable backup copy of <paramref name="files"/> into an administrators-only
    /// <see cref="AdminFolder"/> via handle-bound <c>NtCreateFile(FileOpenReparsePoint)</c> calls
    /// and verifies every file by reading it back.
    /// </summary>
    public static void SaveRecoveryBackup(AdminFolder folder, IReadOnlyList<PreservedBootFile> files)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!PreservedBootFile.IsPreservedName(file.Name) || !InboxNames.IsWindowsName(file.Name))
            {
                throw new ArgumentException($"Refused unexpected boot file name: {file.Name}", nameof(files));
            }
            if (!seen.Add(file.Name))
            {
                throw new ArgumentException($"Duplicate preserved boot file: {file.Name}", nameof(files));
            }
            if (file.Data.Length > PreservedBootFile.MaxFileBytes)
            {
                throw new IOException($"'{file.Name}' exceeds the {PreservedBootFile.MaxFileBytes} byte limit.");
            }
        }

        using var dirHandle = OpenNonReparseDirectoryHandle(folder.Path);
        foreach (var file in files)
        {
            WriteAndVerifyFileRelative(dirHandle, file.Name, file.Data);
        }
    }

    /// <summary>
    /// Restores preserved <c>authorized_keys</c> and <c>setup.ini</c> files to the newly written
    /// <c>GIZLETBOOT</c> volume of <paramref name="expectedIdentity"/>, matching the physical disk
    /// via <see cref="DiskIdentity.SameMedia"/> (since the new image brings a new boot volume serial),
    /// rejecting reparse points, and verifying every file by reading it back after flushing.
    /// </summary>
    public static void RestorePreservedBootFiles(
        DiskIdentity expectedIdentity,
        IReadOnlyList<PreservedBootFile> files,
        IEnumerable<string>? protectedPaths = null,
        TimeSpan? mountWaitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(expectedIdentity);
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!PreservedBootFile.IsPreservedName(file.Name) || !InboxNames.IsWindowsName(file.Name))
            {
                throw new ArgumentException($"Refused unexpected boot file name: {file.Name}", nameof(files));
            }
            if (!seen.Add(file.Name))
            {
                throw new ArgumentException($"Duplicate preserved boot file: {file.Name}", nameof(files));
            }
            if (file.Data.Length > PreservedBootFile.MaxFileBytes)
            {
                throw new IOException($"'{file.Name}' exceeds the {PreservedBootFile.MaxFileBytes} byte limit.");
            }
        }

        var timeout = mountWaitTimeout ?? TimeSpan.FromSeconds(15);
        var deadline = DateTime.UtcNow + timeout;
        Exception? lastTransient = null;
        while (true)
        {
            var liveDisk = DiskEnumerator.List(protectedPaths)
                .FirstOrDefault(d => DiskRules.Refusal(d) is null && DiskIdentity.Of(d).SameMedia(expectedIdentity));
            var liveBoot = liveDisk?.Volumes.FirstOrDefault(v =>
                string.Equals(v.Label, CardBootLogs.GizletBootLabel, StringComparison.OrdinalIgnoreCase) && v.Serial is not null);
            if (liveDisk is not null && liveBoot is not null)
            {
                var expectedSerial = liveBoot.Serial!.Value;
                SafeFileHandle? diskHandle = null;
                SafeFileHandle? volumeHandle = null;
                var opened = false;
                try
                {
                    diskHandle = Native.OpenForQuery(liveDisk.DevicePath);
                    if (diskHandle.IsInvalid)
                    {
                        var err = Marshal.GetLastPInvokeError();
                        diskHandle.Dispose();
                        diskHandle = null;
                        throw new Win32Exception(err);
                    }
                    VerifyDiskHandle(diskHandle, liveDisk);
                    volumeHandle = OpenNonReparseDirectoryHandle(liveBoot.GuidPath);
                    VerifyVolumeMatches(volumeHandle, expectedSerial);
                    VerifyDiskHandle(diskHandle, liveDisk);
                    opened = true;

                    void VerifyOpened(SafeFileHandle handle)
                    {
                        VerifyVolumeMatches(handle, expectedSerial);
                        VerifyDiskHandle(diskHandle, liveDisk);
                    }

                    // Check existing root entries without skipping reparse points so symlinks are refused, not ignored.
                    var existingNames = Directory.EnumerateFileSystemEntries(liveBoot.GuidPath, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = false,
                        AttributesToSkip = 0,
                        IgnoreInaccessible = false,
                        MatchCasing = MatchCasing.CaseInsensitive,
                    }).Select(Path.GetFileName).OfType<string>().ToList();

                    foreach (var file in files)
                    {
                        VerifyDiskHandle(diskHandle, liveDisk);
                        VerifyVolumeMatches(volumeHandle, expectedSerial);
                        var matches = existingNames.Where(n => string.Equals(n, file.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (matches.Count > 1)
                        {
                            throw new IOException($"GIZLETBOOT contains duplicate entries for '{file.Name}'.");
                        }
                        if (matches.Count == 1 && !string.Equals(matches[0], file.Name, StringComparison.Ordinal))
                        {
                            DeleteFileRelative(volumeHandle, matches[0], VerifyOpened);
                        }
                        WriteAndVerifyFileRelative(volumeHandle, file.Name, file.Data, VerifyOpened);
                    }
                    return;
                }
                catch (Win32Exception e) when (!opened && e.NativeErrorCode is 2 or 3 or 21 or 32 or 1005 && DateTime.UtcNow < deadline)
                {
                    lastTransient = e;
                }
                finally
                {
                    volumeHandle?.Dispose();
                    diskHandle?.Dispose();
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw lastTransient ?? new IOException("Timed out waiting for the new GIZLETBOOT volume to mount.");
            }
            Thread.Sleep(250);
        }
    }

    /// <summary>
    /// Opens an existing directory for handle-relative operations without following a reparse-point root.
    /// </summary>
    public static SafeFileHandle OpenNonReparseDirectoryHandle(string directoryPath)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        var handle = Native.CreateFile(
            directoryPath,
            Native.FileListDirectory | Native.FileReadAttributes | Native.Synchronize,
            Native.FileShareRead | Native.FileShareWrite | Native.FileShareDelete,
            0,
            Native.OpenExisting,
            Native.FileFlagBackupSemantics | Native.FileFlagOpenReparsePoint,
            0);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(err);
        }
        try
        {
            EnsureRealDirectory(handle, directoryPath);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens an existing directory for handle-relative operations (used by both verified boot volume
    /// sessions and Windows API tests).
    /// </summary>
    public static SafeFileHandle OpenDirectoryHandle(string directoryPath)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        var handle = Native.CreateFile(
            directoryPath,
            Native.FileListDirectory | Native.FileReadAttributes | Native.Synchronize,
            Native.FileShareRead | Native.FileShareWrite | Native.FileShareDelete,
            0,
            Native.OpenExisting,
            Native.FileFlagBackupSemantics,
            0);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(err);
        }
        return handle;
    }

    /// <summary>Reads the volume label and serial number directly from an open file or directory handle.</summary>
    public static (string Label, uint Serial) ReadVolumeInfo(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var label = stackalloc char[261];
        var fs = stackalloc char[261];
        if (!Native.GetVolumeInformationByHandle(handle, label, 261, out var serial, out _, out _, fs, 261))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return (new string(label), serial);
    }

    /// <summary>
    /// Creates (or opens without truncating) a regular file strictly relative to <paramref name="directoryHandle"/>
    /// via <c>NtCreateFile</c> without following reparse points.
    /// </summary>
    public static void CreateEmptyFileRelative(SafeFileHandle directoryHandle, string fileName, Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        if (!InboxNames.IsWindowsName(fileName))
        {
            throw new ArgumentException($"Unsafe file name: {fileName}", nameof(fileName));
        }

        using var fileHandle = OpenRelative(
            directoryHandle,
            fileName,
            Native.FileWriteData | Native.FileReadAttributes | Native.Synchronize,
            Native.FileOpenIf,
            out var status);
        if (fileHandle is null)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"NtCreateFile failed for '{fileName}' (NTSTATUS 0x{(uint)status:x8})."));
        }

        EnsureRegularFile(fileHandle, fileName);
        verifyOpenedHandle?.Invoke(fileHandle);
        if (!Native.FlushFileBuffers(fileHandle))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>
    /// Reads an existing regular file strictly relative to <paramref name="directoryHandle"/> via
    /// <c>NtCreateFile(FileOpenReparsePoint)</c>, rejecting reparse points, directories, and files larger than <paramref name="maxBytes"/>.
    /// </summary>
    public static byte[] ReadFileRelative(SafeFileHandle directoryHandle, string fileName, int maxBytes = PreservedBootFile.MaxFileBytes, Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (!InboxNames.IsWindowsName(fileName))
        {
            throw new ArgumentException($"Unsafe file name: {fileName}", nameof(fileName));
        }

        using var fileHandle = OpenRelative(
            directoryHandle,
            fileName,
            Native.FileReadData | Native.FileReadAttributes | Native.Synchronize,
            Native.FileOpen,
            out var status);
        if (fileHandle is null)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"NtCreateFile failed for '{fileName}' (NTSTATUS 0x{(uint)status:x8})."));
        }

        EnsureRegularFile(fileHandle, fileName);
        verifyOpenedHandle?.Invoke(fileHandle);
        return ReadOpenFile(fileHandle, fileName, maxBytes);
    }

    /// <summary>
    /// Reads <c>authorized_keys</c> and <c>setup.ini</c> strictly relative to <paramref name="directoryHandle"/>
    /// without following reparse points or skipping symlinks/directories.
    /// </summary>
    public static IReadOnlyList<PreservedBootFile> ReadPreservedBootFilesRelative(
        SafeFileHandle directoryHandle,
        int maxBytes = PreservedBootFile.MaxFileBytes,
        Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        var files = new List<PreservedBootFile>();
        foreach (var name in PreservedBootFile.PreservedNames)
        {
            using var fileHandle = OpenRelative(
                directoryHandle,
                name,
                Native.FileReadData | Native.FileReadAttributes | Native.Synchronize,
                Native.FileOpen,
                out var status);
            if (fileHandle is null)
            {
                if (status is Native.StatusObjectNameNotFound or Native.StatusNoSuchFile) continue;
                if (status == Native.StatusFileIsADirectory)
                {
                    throw new IOException($"Refused directory: {name}");
                }
                throw new IOException(string.Create(CultureInfo.InvariantCulture, $"NtCreateFile failed for '{name}' (NTSTATUS 0x{(uint)status:x8})."));
            }

            EnsureRegularFile(fileHandle, name);
            verifyOpenedHandle?.Invoke(fileHandle);
            files.Add(new PreservedBootFile(name, ReadOpenFile(fileHandle, name, maxBytes)));
        }
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return files;
    }

    static byte[] ReadOpenFile(SafeFileHandle fileHandle, string fileName, int maxBytes)
    {
        var length = RandomAccess.GetLength(fileHandle);
        if (length < 0 || length > maxBytes)
        {
            throw new IOException($"'{fileName}' exceeds the {maxBytes} byte limit.");
        }

        using var output = new MemoryStream((int)length);
        var buffer = new byte[Math.Min(65_536, Math.Max(1, maxBytes + 1))];
        long offset = 0;
        while (offset <= maxBytes)
        {
            var want = (int)Math.Min(buffer.Length, (long)maxBytes + 1 - offset);
            var read = RandomAccess.Read(fileHandle, buffer.AsSpan(0, want), offset);
            if (read == 0) break;
            offset += read;
            if (offset > maxBytes)
            {
                throw new IOException($"'{fileName}' exceeds the {maxBytes} byte limit.");
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    /// <summary>
    /// Writes <paramref name="payload"/> to <paramref name="fileName"/> relative to <paramref name="directoryHandle"/>,
    /// flushes it, reads it back without following reparse points, and throws if bytes differ.
    /// </summary>
    public static void WriteAndVerifyFileRelative(SafeFileHandle directoryHandle, string fileName, ReadOnlySpan<byte> payload, Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        if (payload.Length > PreservedBootFile.MaxFileBytes)
        {
            throw new IOException($"'{fileName}' exceeds the {PreservedBootFile.MaxFileBytes} byte limit.");
        }
        WriteFileRelative(directoryHandle, fileName, payload, verifyOpenedHandle);
        var readBack = ReadFileRelative(directoryHandle, fileName, PreservedBootFile.MaxFileBytes, verifyOpenedHandle);
        if (!readBack.AsSpan().SequenceEqual(payload))
        {
            throw new IOException($"Verification failed after writing '{fileName}': read-back bytes did not match.");
        }
    }

    /// <summary>
    /// Creates or overwrites a regular file strictly relative to <paramref name="directoryHandle"/>
    /// via <c>NtCreateFile</c> without following reparse points, writing <paramref name="payload"/>
    /// and flushing to media.
    /// </summary>
    public static void WriteFileRelative(SafeFileHandle directoryHandle, string fileName, ReadOnlySpan<byte> payload, Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        if (!InboxNames.IsWindowsName(fileName))
        {
            throw new ArgumentException($"Unsafe file name: {fileName}", nameof(fileName));
        }

        using var fileHandle = OpenRelative(
            directoryHandle,
            fileName,
            Native.FileWriteData | Native.FileWriteAttributes | Native.FileReadAttributes | Native.Synchronize,
            Native.FileOpenIf,
            out var status);
        if (fileHandle is null)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"NtCreateFile failed for '{fileName}' (NTSTATUS 0x{(uint)status:x8})."));
        }

        EnsureRegularFile(fileHandle, fileName);
        verifyOpenedHandle?.Invoke(fileHandle);
        RandomAccess.SetLength(fileHandle, 0);
        if (!payload.IsEmpty) RandomAccess.Write(fileHandle, payload, 0);
        if (!Native.FlushFileBuffers(fileHandle))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>
    /// Opens an existing regular file strictly relative to <paramref name="directoryHandle"/> via
    /// <c>NtCreateFile</c> (no reparse-point traversal), verifies it, and deletes THAT open handle via
    /// <c>SetFileInformationByHandle(FileDispositionInfo)</c>. No-op if the file does not exist.
    /// </summary>
    public static bool DeleteFileRelative(SafeFileHandle directoryHandle, string fileName, Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        if (!InboxNames.IsWindowsName(fileName))
        {
            throw new ArgumentException($"Unsafe file name: {fileName}", nameof(fileName));
        }

        using var fileHandle = OpenRelative(
            directoryHandle,
            fileName,
            Native.DeleteAccess | Native.FileReadAttributes | Native.Synchronize,
            Native.FileOpen,
            out var status);
        if (fileHandle is null)
        {
            if (status is Native.StatusObjectNameNotFound or Native.StatusNoSuchFile) return false;
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"NtCreateFile failed for '{fileName}' (NTSTATUS 0x{(uint)status:x8})."));
        }

        EnsureRegularFile(fileHandle, fileName);
        verifyOpenedHandle?.Invoke(fileHandle);

        var disposition = new Native.FileDispositionInfo { DeleteFile = 1 };
        if (!Native.SetFileInformationByHandle(fileHandle, Native.FileDispositionInfoClass, &disposition, (uint)sizeof(Native.FileDispositionInfo)))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return true;
    }

    /// <summary>
    /// Opens an existing non-reparse subdirectory strictly relative to <paramref name="directoryHandle"/> via
    /// <c>NtCreateFile(FileDirectoryFile | FileOpenReparsePoint)</c>. Returns <see langword="null"/> when missing
    /// or not a directory, and throws <see cref="IOException"/> if the entry is a reparse point / junction / symlink.
    /// </summary>
    public static SafeFileHandle? OpenSubdirectoryRelative(
        SafeFileHandle directoryHandle,
        string directoryName,
        uint desiredAccess,
        Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        if (!InboxNames.IsWindowsName(directoryName))
        {
            throw new ArgumentException($"Unsafe directory name: {directoryName}", nameof(directoryName));
        }

        var subHandle = OpenRelativeEntry(
            directoryHandle,
            directoryName,
            desiredAccess,
            Native.FileShareRead | Native.FileShareWrite | Native.FileShareDelete,
            Native.FileOpen,
            Native.FileDirectoryFile | Native.FileOpenReparsePoint | Native.FileSynchronousIoNonalert,
            out var status);
        if (subHandle is null)
        {
            if (status is Native.StatusObjectNameNotFound or Native.StatusNoSuchFile or Native.StatusNotADirectory)
            {
                return null;
            }
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"NtCreateFile failed for directory '{directoryName}' (NTSTATUS 0x{(uint)status:x8})."));
        }

        try
        {
            EnsureRealDirectory(subHandle, directoryName);
            verifyOpenedHandle?.Invoke(subHandle);
            return subHandle;
        }
        catch
        {
            subHandle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Deletes an empty non-reparse subdirectory strictly relative to <paramref name="directoryHandle"/>.
    /// Returns <see langword="false"/> if the directory does not exist, is not empty, or is a reparse point.
    /// </summary>
    public static bool DeleteEmptyDirectoryRelative(
        SafeFileHandle directoryHandle,
        string directoryName,
        Action<SafeFileHandle>? verifyOpenedHandle = null)
    {
        ArgumentNullException.ThrowIfNull(directoryHandle);
        if (!InboxNames.IsWindowsName(directoryName))
        {
            throw new ArgumentException($"Unsafe directory name: {directoryName}", nameof(directoryName));
        }

        SafeFileHandle? subHandle;
        try
        {
            subHandle = OpenSubdirectoryRelative(
                directoryHandle,
                directoryName,
                Native.DeleteAccess | Native.FileReadAttributes | Native.Synchronize,
                verifyOpenedHandle);
        }
        catch (IOException)
        {
            return false;
        }

        if (subHandle is null) return false;
        using (subHandle)
        {
            var disposition = new Native.FileDispositionInfo { DeleteFile = 1 };
            if (!Native.SetFileInformationByHandle(subHandle, Native.FileDispositionInfoClass, &disposition, (uint)sizeof(Native.FileDispositionInfo)))
            {
                var err = Marshal.GetLastPInvokeError();
                if (err == Native.ErrorDirNotEmpty) return false;
                throw new Win32Exception(err);
            }
            return true;
        }
    }

    static SafeFileHandle? OpenRelative(SafeFileHandle directoryHandle, string fileName, uint desiredAccess, uint createDisposition, out int status) =>
        OpenRelativeEntry(
            directoryHandle,
            fileName,
            desiredAccess,
            0,
            createDisposition,
            Native.FileNonDirectoryFile | Native.FileOpenReparsePoint | Native.FileSynchronousIoNonalert,
            out status);

    static SafeFileHandle? OpenRelativeEntry(
        SafeFileHandle directoryHandle,
        string entryName,
        uint desiredAccess,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        out int status)
    {
        var addedRef = false;
        try
        {
            directoryHandle.DangerousAddRef(ref addedRef);
            var root = directoryHandle.DangerousGetHandle();
            fixed (char* namePtr = entryName)
            {
                var byteLen = checked((ushort)(entryName.Length * sizeof(char)));
                var unicodeName = new Native.UnicodeString
                {
                    Length = byteLen,
                    MaximumLength = checked((ushort)(byteLen + sizeof(char))),
                    Buffer = (nint)namePtr,
                };
                var attributes = new Native.ObjectAttributes
                {
                    Length = (uint)sizeof(Native.ObjectAttributes),
                    RootDirectory = root,
                    ObjectName = (nint)(&unicodeName),
                    Attributes = Native.ObjCaseInsensitive,
                };
                status = Native.NtCreateFile(
                    out var rawHandle,
                    desiredAccess,
                    ref attributes,
                    out _,
                    0,
                    Native.FileAttributeNormal,
                    shareAccess,
                    createDisposition,
                    createOptions,
                    0,
                    0);
                if (status < 0) return null;
                return new SafeFileHandle(rawHandle, ownsHandle: true);
            }
        }
        finally
        {
            if (addedRef) directoryHandle.DangerousRelease();
        }
    }

    static void EnsureRegularFile(SafeFileHandle fileHandle, string fileName)
    {
        Native.FileBasicInfo info;
        if (!Native.GetFileInformationByHandleEx(fileHandle, Native.FileBasicInfoClass, &info, (uint)sizeof(Native.FileBasicInfo)))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        if ((info.FileAttributes & Native.FileAttributeReparsePoint) != 0)
        {
            throw new IOException($"Refused reparse point or symbolic link: {fileName}");
        }
        if ((info.FileAttributes & Native.FileAttributeDirectory) != 0)
        {
            throw new IOException($"Refused directory: {fileName}");
        }
    }

    static void EnsureRealDirectory(SafeFileHandle dirHandle, string directoryName)
    {
        Native.FileBasicInfo info;
        if (!Native.GetFileInformationByHandleEx(dirHandle, Native.FileBasicInfoClass, &info, (uint)sizeof(Native.FileBasicInfo)))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        if ((info.FileAttributes & Native.FileAttributeReparsePoint) != 0)
        {
            throw new IOException($"Refused directory reparse point or junction: {directoryName}");
        }
        if ((info.FileAttributes & Native.FileAttributeDirectory) == 0)
        {
            throw new IOException($"Path is not a directory: {directoryName}");
        }
    }

    static VerifiedSession OpenVerified(DiskInfo disk, IEnumerable<string>? protectedPaths)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var expectedIdentity = DiskIdentity.Of(disk);
        var expectedBoot = disk.Volumes.FirstOrDefault(v => string.Equals(v.Label, CardBootLogs.GizletBootLabel, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Refused write: target disk has no GIZLETBOOT volume.");
        if (expectedBoot.Serial is not { } expectedSerial)
        {
            throw new InvalidOperationException("Refused write: GIZLETBOOT volume serial number is unknown.");
        }

        // Re-enumerate with system/protected disk rules and exact DiskIdentity match.
        var liveDisk = DiskEnumerator.List(protectedPaths)
            .FirstOrDefault(d => DiskRules.Refusal(d) is null && DiskIdentity.Of(d).SameAs(expectedIdentity))
            ?? throw new InvalidOperationException("The card changed since it was chosen.");
        var liveBoot = liveDisk.Volumes.FirstOrDefault(v =>
            string.Equals(v.GuidPath, expectedBoot.GuidPath, StringComparison.OrdinalIgnoreCase)
            && v.Serial == expectedSerial
            && string.Equals(v.Label, CardBootLogs.GizletBootLabel, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Refused write: GIZLETBOOT volume is no longer present on this card.");

        SafeFileHandle? diskHandle = Native.OpenForQuery(liveDisk.DevicePath);
        if (diskHandle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            diskHandle.Dispose();
            throw new Win32Exception(err);
        }

        SafeFileHandle? volumeHandle = null;
        try
        {
            VerifyDiskHandle(diskHandle, liveDisk);
            // Pin the mounted GIZLETBOOT volume directly via \\?\Volume{GUID}\ (never MountPoint).
            volumeHandle = OpenDirectoryHandle(liveBoot.GuidPath);
            VerifyVolumeMatches(volumeHandle, expectedSerial);
            VerifyDiskHandle(diskHandle, liveDisk);
            var session = new VerifiedSession(diskHandle, volumeHandle, liveDisk, liveBoot.GuidPath, expectedSerial);
            diskHandle = null;
            volumeHandle = null;
            return session;
        }
        finally
        {
            volumeHandle?.Dispose();
            diskHandle?.Dispose();
        }
    }

    static void VerifyDiskHandle(SafeFileHandle diskHandle, DiskInfo expectedDisk)
    {
        var facts = DiskEnumerator.Query(diskHandle)
            ?? throw new InvalidOperationException("The card is no longer accessible.");
        if (facts.Number != expectedDisk.Number
            || facts.Bus != expectedDisk.Bus
            || !DiskRules.IsSupportedBus(facts.Bus)
            || !facts.RemovableMedia
            || facts.Size != expectedDisk.Size
            || facts.BytesPerSector != expectedDisk.BytesPerSector
            || !string.Equals(facts.Vendor, expectedDisk.Vendor, StringComparison.Ordinal)
            || !string.Equals(facts.Product, expectedDisk.Product, StringComparison.Ordinal)
            || !string.Equals(facts.Serial, expectedDisk.Serial, StringComparison.Ordinal)
            || facts.MediaChangeCount is null
            || facts.MediaChangeCount != expectedDisk.MediaChangeCount)
        {
            throw new InvalidOperationException("The card changed since it was chosen.");
        }
        if (DiskEnumerator.ArrivalOf(expectedDisk.DevicePath) != expectedDisk.ArrivedAt)
        {
            throw new InvalidOperationException("The card reader was reconnected since the card was chosen.");
        }
    }

    static void VerifyVolumeMatches(SafeFileHandle handle, uint expectedSerial)
    {
        var (label, serial) = ReadVolumeInfo(handle);
        if (!string.Equals(label, CardBootLogs.GizletBootLabel, StringComparison.OrdinalIgnoreCase) || serial != expectedSerial)
        {
            throw new InvalidOperationException("Refused write: open handle is no longer on the verified GIZLETBOOT volume.");
        }
    }

    sealed class VerifiedSession(SafeFileHandle diskHandle, SafeFileHandle volumeHandle, DiskInfo disk, string volumeGuidPath, uint expectedSerial) : IDisposable
    {
        public string VolumeGuidPath { get; } = volumeGuidPath;

        public bool DeleteFile(string fileName) => DeleteFileIn(volumeHandle, fileName);

        public SafeFileHandle OpenSubdirectoryRequired(string directoryName)
        {
            VerifyDiskHandle(diskHandle, disk);
            VerifyVolumeMatches(volumeHandle, expectedSerial);
            return OpenSubdirectoryRelative(
                volumeHandle,
                directoryName,
                Native.FileListDirectory | Native.FileReadAttributes | Native.Synchronize,
                opened =>
                {
                    VerifyVolumeMatches(opened, expectedSerial);
                    VerifyDiskHandle(diskHandle, disk);
                }) ?? throw new DirectoryNotFoundException($"Missing {directoryName}/ directory on GIZLETBOOT.");
        }

        public void WriteFileIn(SafeFileHandle parentHandle, string fileName, ReadOnlySpan<byte> payload)
        {
            VerifyDiskHandle(diskHandle, disk);
            VerifyVolumeMatches(parentHandle, expectedSerial);
            WriteFileRelative(parentHandle, fileName, payload, opened =>
            {
                VerifyVolumeMatches(opened, expectedSerial);
                VerifyDiskHandle(diskHandle, disk);
            });
        }

        public bool DeleteFileIn(SafeFileHandle parentHandle, string fileName)
        {
            VerifyDiskHandle(diskHandle, disk);
            VerifyVolumeMatches(parentHandle, expectedSerial);
            return DeleteFileRelative(parentHandle, fileName, opened =>
            {
                VerifyVolumeMatches(opened, expectedSerial);
                VerifyDiskHandle(diskHandle, disk);
            });
        }

        public SafeFileHandle? TryOpenSubdirectory(string directoryName)
        {
            VerifyDiskHandle(diskHandle, disk);
            VerifyVolumeMatches(volumeHandle, expectedSerial);
            try
            {
                return OpenSubdirectoryRelative(
                    volumeHandle,
                    directoryName,
                    Native.FileListDirectory | Native.FileReadAttributes | Native.Synchronize,
                    opened =>
                    {
                        VerifyVolumeMatches(opened, expectedSerial);
                        VerifyDiskHandle(diskHandle, disk);
                    });
            }
            catch (IOException)
            {
                // Reparse point / junction: refuse to enter without aborting cleanup of legitimate root logs.
                return null;
            }
        }

        public void TryDeleteEmptySubdirectory(string directoryName)
        {
            VerifyDiskHandle(diskHandle, disk);
            VerifyVolumeMatches(volumeHandle, expectedSerial);
            DeleteEmptyDirectoryRelative(volumeHandle, directoryName, opened =>
            {
                VerifyVolumeMatches(opened, expectedSerial);
                VerifyDiskHandle(diskHandle, disk);
            });
        }

        public void Dispose()
        {
            volumeHandle.Dispose();
            diskHandle.Dispose();
        }
    }
}
