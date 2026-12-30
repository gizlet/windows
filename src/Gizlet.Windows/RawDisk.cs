using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Gizlet.Core.Flash;
using Microsoft.Win32.SafeHandles;

namespace Gizlet.Windows;

/// <summary>
/// A whole disk opened for unbuffered, write-through sector access (administrators only), so a
/// read-back reads the card rather than Windows' cache.
/// </summary>
public sealed unsafe class RawDisk : IBlockDevice, IDisposable
{
    const int BufferBytes = 1 << 20;
    readonly SafeFileHandle handle;
    readonly byte* buffer;

    RawDisk(SafeFileHandle handle, long length, int sectorSize)
    {
        this.handle = handle;
        Length = length;
        SectorSize = sectorSize;
        buffer = (byte*)NativeMemory.AlignedAlloc(BufferBytes, 4096);
    }

    public long Length { get; }
    public int SectorSize { get; }
    public SafeFileHandle Handle => handle;

    /// <summary>Opens the disk at a device interface path (<c>\\?\usbstor#...</c>), the one the user confirmed.</summary>
    public static RawDisk Open(string devicePath)
    {
        ArgumentNullException.ThrowIfNull(devicePath);
        if (!devicePath.StartsWith(@"\\?\", StringComparison.Ordinal)) throw new ArgumentException("Not a device interface path", nameof(devicePath));
        var handle = Native.CreateFile(devicePath, Native.GenericRead | Native.GenericWrite,
            Native.FileShareRead | Native.FileShareWrite, 0, Native.OpenExisting, Native.FileFlagNoBuffering | Native.FileFlagWriteThrough, 0);
        if (handle.IsInvalid)
        {
            var openError = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(openError, $"open disk failed (Win32 {openError})");
        }
        // Best-effort: allow writing past partition boundaries on drivers that enforce them.
        Native.Ioctl(handle, Native.FsctlAllowExtendedDasdIo, [], [], out _);
        Span<byte> geometry = stackalloc byte[256];
        if (Native.Ioctl(handle, Native.IoctlDiskGetDriveGeometryEx, [], geometry, out var error) < 32)
        {
            handle.Dispose();
            throw new Win32Exception(error, $"query disk geometry failed (Win32 {error})");
        }
        return new RawDisk(handle, BinaryPrimitives.ReadInt64LittleEndian(geometry[24..]), BinaryPrimitives.ReadInt32LittleEndian(geometry[20..]));
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        Check(offset, data.Length);
        for (var done = 0; done < data.Length;)
        {
            var length = Math.Min(BufferBytes, data.Length - done);
            data.Slice(done, length).CopyTo(new Span<byte>(buffer, length));
            try
            {
                RandomAccess.Write(handle, new ReadOnlySpan<byte>(buffer, length), offset + done);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                throw new IOException($"write at offset {offset + done} ({length} bytes) failed: {DescribeOsError(e)}", e);
            }
            done += length;
        }
    }

    public void Read(long offset, Span<byte> data)
    {
        Check(offset, data.Length);
        for (var done = 0; done < data.Length;)
        {
            var length = Math.Min(BufferBytes, data.Length - done);
            int read;
            try
            {
                read = RandomAccess.Read(handle, new Span<byte>(buffer, length), offset + done);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                throw new IOException($"read at offset {offset + done} ({length} bytes) failed: {DescribeOsError(e)}", e);
            }
            if (read != length) throw new IOException($"read {read} of {length} bytes at offset {offset + done}");
            new ReadOnlySpan<byte>(buffer, length).CopyTo(data.Slice(done, length));
            done += length;
        }
    }

    public void Flush()
    {
        if (Native.FlushFileBuffers(handle)) return;
        var error = Marshal.GetLastPInvokeError();
        // Handle is opened with FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH; some USB card readers
        // do not implement SCSI SYNCHRONIZE CACHE and report ERROR_INVALID_FUNCTION or ERROR_NOT_SUPPORTED.
        if (error is VolumeLockPolicy.ErrorInvalidFunction or VolumeLockPolicy.ErrorNotSupported) return;
        throw new Win32Exception(error, $"flush disk failed (Win32 {error})");
    }

    /// <summary>Clears the partition table and removes stale Windows partition objects before a full erase. Returns 0 on success or the Win32 error code.</summary>
    public int DeleteDriveLayout() => Native.Ioctl(handle, Native.IoctlDiskDeleteDriveLayout, [], [], out var error) >= 0 ? 0 : error;

    /// <summary>Asks Windows to read the new partition table.</summary>
    public void UpdateProperties() => Native.IoctlOrThrow(handle, Native.IoctlDiskUpdateProperties);

    /// <summary>Lets the card go and ejects it, as Explorer's Eject does; false when the reader cannot.</summary>
    public bool Eject()
    {
        Native.Ioctl(handle, Native.IoctlStorageMediaRemoval, [0], [], out _);
        return Native.Ioctl(handle, Native.IoctlStorageEjectMedia, [], [], out _) >= 0;
    }

    /// <summary>
    /// A second handle to this open disk that child processes inherit, for <c>gizlet-card --handle</c>: the
    /// disk the helper identified and checks, never opened again by its path, where another card could be
    /// by then. It shares this handle's synchronous, unbuffered access. Close it once the child has started,
    /// so no later child inherits it.
    /// </summary>
    public SafeFileHandle Inheritable() => Inheritable(handle);

    /// <summary>A duplicate of <paramref name="handle"/> that child processes inherit; the original stays private.</summary>
    public static SafeFileHandle Inheritable(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var self = Native.GetCurrentProcess();
        if (!Native.DuplicateHandle(self, handle, self, out var copy, 0, inherit: true, Native.DuplicateSameAccess))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return new SafeFileHandle(copy, ownsHandle: true);
    }

    /// <summary>Whether child processes inherit <paramref name="handle"/>.</summary>
    public static bool IsInheritable(SafeHandle handle) =>
        Native.GetHandleInformation(handle, out var flags) ? (flags & Native.HandleFlagInherit) != 0 : throw new Win32Exception(Marshal.GetLastPInvokeError());

    /// <summary>The reader's media change count, as <see cref="DiskInfo.MediaChangeCount"/> reads it.</summary>
    public uint? MediaChangeCount() => QueryMediaChangeCount().Count;

    /// <summary>The reader's media change count and Win32 error code (0 on success).</summary>
    public (uint? Count, int Error) QueryMediaChangeCount() => QueryMediaChangeCount(handle);

    /// <summary>The reader's media change count via a non-blocking query handle, avoiding contention with synchronous writes.</summary>
    public static (uint? Count, int Error) QueryMediaChangeCount(string devicePath)
    {
        ArgumentNullException.ThrowIfNull(devicePath);
        using var queryHandle = Native.OpenForQuery(devicePath);
        if (queryHandle.IsInvalid) return (null, Marshal.GetLastPInvokeError());
        return QueryMediaChangeCount(queryHandle);
    }

    static (uint? Count, int Error) QueryMediaChangeCount(SafeFileHandle diskHandle)
    {
        Span<byte> changes = stackalloc byte[4];
        return Native.Ioctl(diskHandle, Native.IoctlStorageCheckVerify2, [], changes, out var error) >= 4
            ? (BinaryPrimitives.ReadUInt32LittleEndian(changes), 0)
            : (null, error);
    }

    static string DescribeOsError(Exception e)
    {
        if (e is Win32Exception w) return $"{w.Message} (Win32 {w.NativeErrorCode})";
        var hr = e.HResult;
        if ((hr & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            return $"{e.Message} (Win32 {hr & 0xFFFF})";
        }
        return e.Message;
    }

    void Check(long offset, int length)
    {
        if (offset < 0 || offset % SectorSize != 0 || length % SectorSize != 0 || offset + length > Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"{length} bytes at {offset} on a {Length}-byte disk of {SectorSize}-byte sectors");
        }
    }

    public void Dispose()
    {
        handle.Dispose();
        NativeMemory.AlignedFree(buffer);
    }
}

/// <summary>
/// The volumes of a disk, locked and dismounted (and offlined if needed) so Windows lets their
/// sectors be written; released when disposed.
/// </summary>
public sealed class LockedVolumes : IDisposable
{
    sealed record HeldVolume(string GuidPath, string Label, SafeFileHandle Handle, bool Locked, bool Offlined, VolumeLockOutcome Outcome);

    readonly List<HeldVolume> held = [];
    readonly HashSet<string> guids = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The volume GUID paths (<c>\\?\Volume{GUID}\</c>) currently held by this instance.</summary>
    public IReadOnlySet<string> VolumeGuids => guids;

    /// <summary>Compact diagnostic summary of all held volumes and how each was locked/dismounted/offlined.</summary>
    public string FormatSummary() =>
        held.Count == 0
            ? "none"
            : string.Join(", ", held.Select(v => $"{v.Label}={v.Outcome.FormatSummary()}"));

    static SafeFileHandle OpenVolume(string guidPath) => Native.CreateFile(
        guidPath.TrimEnd('\\'),
        Native.GenericRead | Native.GenericWrite,
        Native.FileShareRead | Native.FileShareWrite | Native.FileShareDelete,
        0,
        Native.OpenExisting,
        0,
        0);

    public static LockedVolumes Lock(IEnumerable<DiskVolume> volumes, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        var locked = new LockedVolumes();
        try
        {
            locked.LockAdditional(volumes, timeout);
            return locked;
        }
        catch
        {
            locked.Dispose();
            throw;
        }
    }

    /// <summary>Locks and dismounts any volumes in <paramref name="volumes"/> not already held.</summary>
    public void LockAdditional(IEnumerable<DiskVolume> volumes, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        var delay = TimeSpan.FromMilliseconds(250);
        // Spend up to ~2s politely retrying FSCTL_LOCK_VOLUME (bounded by timeout), then escalate
        // to forced FSCTL_DISMOUNT_VOLUME + reopen live handle + retry lock + IOCTL_VOLUME_OFFLINE fallback.
        var politeMs = Math.Min(2000.0, Math.Max(250.0, timeout.TotalMilliseconds));
        var politeAttempts = Math.Max(1, (int)Math.Ceiling(politeMs / delay.TotalMilliseconds));

        foreach (var volume in volumes)
        {
            if (guids.Contains(volume.GuidPath)) continue;
            var label = volume.Label is { Length: > 0 } volLabel && volume.MountPoint is { Length: > 0 } mp
                ? $"{volLabel}({mp})"
                : volume.MountPoint ?? (volume.Label is { Length: > 0 } name ? name : volume.GuidPath);
            var handle = OpenVolume(volume.GuidPath);
            if (handle.IsInvalid)
            {
                var openError = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(openError, $"open volume {label} failed (Win32 {openError})");
            }
            int Reopen()
            {
                handle.Dispose();
                handle = OpenVolume(volume.GuidPath);
                if (handle.IsInvalid)
                {
                    var err = Marshal.GetLastPInvokeError();
                    handle.Dispose();
                    return err;
                }
                return 0;
            }
            VolumeLockOutcome outcome;
            try
            {
                outcome = VolumeLockPolicy.Acquire(
                    lockVolume: () => handle.IsInvalid || handle.IsClosed ? VolumeLockPolicy.ErrorNotReady : (Native.Ioctl(handle, Native.FsctlLockVolume, [], [], out var err) >= 0 ? 0 : err),
                    dismountVolume: () => handle.IsInvalid || handle.IsClosed ? VolumeLockPolicy.ErrorNotReady : (Native.Ioctl(handle, Native.FsctlDismountVolume, [], [], out var err) >= 0 ? 0 : err),
                    offlineVolume: () => handle.IsInvalid || handle.IsClosed ? VolumeLockPolicy.ErrorNotReady : (Native.Ioctl(handle, Native.IoctlVolumeOffline, [], [], out var err) >= 0 ? 0 : err),
                    sleep: Thread.Sleep,
                    politeAttempts: politeAttempts,
                    retryAfterDismountAttempts: 4,
                    retryDelay: delay,
                    reopenHandle: Reopen);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            if (!outcome.Acquired)
            {
                if (!handle.IsInvalid && !handle.IsClosed)
                {
                    if (outcome.Offlined) Native.Ioctl(handle, Native.IoctlVolumeOnline, [], [], out _);
                    if (outcome.Locked) Native.Ioctl(handle, Native.FsctlUnlockVolume, [], [], out _);
                }
                handle.Dispose();
                throw new Win32Exception(outcome.LastError, $"{label} {outcome.Stage} failed (Win32 {outcome.LastError}) [{outcome.FormatSummary()}]");
            }
            held.Add(new HeldVolume(volume.GuidPath, label, handle, outcome.Locked, outcome.Offlined, outcome));
            guids.Add(volume.GuidPath);
        }
    }

    public void Dispose()
    {
        foreach (var volume in held)
        {
            if (!volume.Handle.IsInvalid && !volume.Handle.IsClosed)
            {
                if (volume.Offlined) Native.Ioctl(volume.Handle, Native.IoctlVolumeOnline, [], [], out _);
                if (volume.Locked) Native.Ioctl(volume.Handle, Native.FsctlUnlockVolume, [], [], out _);
            }
            volume.Handle.Dispose();
        }
        held.Clear();
        guids.Clear();
    }
}
