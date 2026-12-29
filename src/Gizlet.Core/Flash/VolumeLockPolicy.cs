namespace Gizlet.Core.Flash;

/// <summary>Result of locking and dismounting one volume before raw disk access.</summary>
public readonly record struct VolumeLockOutcome(bool Acquired, bool Locked, bool Dismounted, bool Offlined, int LastError, string Stage);

/// <summary>
/// Polite-then-forced volume lock and dismount policy for Windows raw disk writes.
/// First tries <c>FSCTL_LOCK_VOLUME</c> politely; if background readers (Explorer, AutoPlay,
/// Windows Defender, SearchIndexer) keep holding open handles, escalates to <c>FSCTL_DISMOUNT_VOLUME</c>
/// (which invalidates open handles without needing a prior lock), retries <c>FSCTL_LOCK_VOLUME</c>,
/// and falls back to <c>IOCTL_VOLUME_OFFLINE</c> if Windows still refuses the lock. Volumes without
/// a mounted Windows filesystem (RAW or Linux ext4 partitions) are treated as already dismounted.
/// </summary>
public static class VolumeLockPolicy
{
    public const int ErrorInvalidFunction = 1;
    public const int ErrorAccessDenied = 5;
    public const int ErrorNotReady = 21;
    public const int ErrorSharingViolation = 32;
    public const int ErrorNotSupported = 50;
    public const int ErrorUnrecognizedVolume = 1005;

    public static bool IsBusyError(int error) => error is ErrorAccessDenied or ErrorSharingViolation;

    public static bool IsUnmountedVolumeError(int error) =>
        error is ErrorInvalidFunction or ErrorNotReady or ErrorNotSupported or ErrorUnrecognizedVolume;

    public static VolumeLockOutcome Acquire(
        Func<int> lockVolume,
        Func<int> dismountVolume,
        Func<int> offlineVolume,
        Action<TimeSpan> sleep,
        int politeAttempts = 8,
        int retryAfterDismountAttempts = 4,
        TimeSpan? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(lockVolume);
        ArgumentNullException.ThrowIfNull(dismountVolume);
        ArgumentNullException.ThrowIfNull(offlineVolume);
        ArgumentNullException.ThrowIfNull(sleep);
        var delay = retryDelay ?? TimeSpan.FromMilliseconds(250);
        var maxPolite = Math.Max(1, politeAttempts);
        var maxAfterDismount = Math.Max(1, retryAfterDismountAttempts);

        // 1. Polite phase: try to acquire an exclusive lock without abruptly invalidating handles.
        var lastLockError = 0;
        for (var attempt = 0; attempt < maxPolite; attempt++)
        {
            lastLockError = lockVolume();
            if (lastLockError == 0)
            {
                var dismountError = dismountVolume();
                if (dismountError == 0 || IsUnmountedVolumeError(dismountError))
                {
                    return new VolumeLockOutcome(true, Locked: true, Dismounted: dismountError == 0, Offlined: false, 0, "dismount");
                }
                var offlineError = offlineVolume();
                if (offlineError == 0)
                {
                    return new VolumeLockOutcome(true, Locked: true, Dismounted: false, Offlined: true, 0, "offline");
                }
                return new VolumeLockOutcome(false, Locked: true, Dismounted: false, Offlined: false, dismountError, "dismount");
            }
            if (IsUnmountedVolumeError(lastLockError))
            {
                var dismountError = dismountVolume();
                if (dismountError == 0 || IsUnmountedVolumeError(dismountError))
                {
                    return new VolumeLockOutcome(true, Locked: false, Dismounted: dismountError == 0, Offlined: false, 0, "dismount");
                }
                var offlineError = offlineVolume();
                if (offlineError == 0)
                {
                    return new VolumeLockOutcome(true, Locked: false, Dismounted: false, Offlined: true, 0, "offline");
                }
                return new VolumeLockOutcome(false, Locked: false, Dismounted: false, Offlined: false, dismountError, "dismount");
            }
            if (!IsBusyError(lastLockError))
            {
                return new VolumeLockOutcome(false, Locked: false, Dismounted: false, Offlined: false, lastLockError, "lock");
            }
            if (attempt + 1 < maxPolite) sleep(delay);
        }

        // 2. Escalation: persistent busy on lock -> force-dismount to invalidate open handles, then retry lock.
        var forcedDismountError = dismountVolume();
        if (forcedDismountError == 0)
        {
            var lastRetryLockError = 0;
            for (var attempt = 0; attempt < maxAfterDismount; attempt++)
            {
                lastRetryLockError = lockVolume();
                if (lastRetryLockError == 0)
                {
                    // Re-dismount under the lock so the filesystem stays detached while the handle is held.
                    _ = dismountVolume();
                    return new VolumeLockOutcome(true, Locked: true, Dismounted: true, Offlined: false, 0, "lock");
                }
                if (IsUnmountedVolumeError(lastRetryLockError))
                {
                    return new VolumeLockOutcome(true, Locked: false, Dismounted: true, Offlined: false, 0, "dismount");
                }
                if (!IsBusyError(lastRetryLockError))
                {
                    break;
                }
                if (attempt + 1 < maxAfterDismount) sleep(delay);
            }
            // FSCTL_DISMOUNT_VOLUME alone does not stop Windows from remounting the filesystem on
            // subsequent volume queries (e.g. CheckOpenDisk -> VolumesOf -> GetVolumeInformation).
            // Require IOCTL_VOLUME_OFFLINE to succeed when relocking failed; otherwise refuse raw writes.
            var postDismountOfflineError = offlineVolume();
            if (postDismountOfflineError == 0)
            {
                return new VolumeLockOutcome(true, Locked: false, Dismounted: true, Offlined: true, 0, "offline");
            }
            return new VolumeLockOutcome(
                false,
                Locked: false,
                Dismounted: true,
                Offlined: false,
                lastRetryLockError != 0 ? lastRetryLockError : postDismountOfflineError,
                "lock");
        }

        if (IsUnmountedVolumeError(forcedDismountError))
        {
            if (offlineVolume() == 0)
            {
                return new VolumeLockOutcome(true, Locked: false, Dismounted: false, Offlined: true, 0, "offline");
            }
            var confirmLockError = lockVolume();
            if (confirmLockError == 0)
            {
                _ = dismountVolume();
                return new VolumeLockOutcome(true, Locked: true, Dismounted: false, Offlined: false, 0, "lock");
            }
            if (IsUnmountedVolumeError(confirmLockError))
            {
                return new VolumeLockOutcome(true, Locked: false, Dismounted: false, Offlined: false, 0, "dismount");
            }
            return new VolumeLockOutcome(false, Locked: false, Dismounted: false, Offlined: false, confirmLockError, "lock");
        }

        // 3. Final fallback: take the volume offline when neither lock nor dismount succeeded.
        var finalOfflineError = offlineVolume();
        if (finalOfflineError == 0)
        {
            return new VolumeLockOutcome(true, Locked: false, Dismounted: false, Offlined: true, 0, "offline");
        }

        return new VolumeLockOutcome(false, Locked: false, Dismounted: false, Offlined: false, forcedDismountError, "dismount");
    }
}
