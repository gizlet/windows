namespace Gizlet.Core.Flash;

/// <summary>Result of locking and dismounting one volume before raw disk access.</summary>
public readonly record struct VolumeLockOutcome(bool Acquired, bool Locked, bool Dismounted, bool Offlined, int LastError, string Stage)
{
    /// <summary>Compact diagnostic summary for logs and write-failure diagnostics.</summary>
    public string FormatSummary()
    {
        var state = (Locked, Dismounted, Offlined) switch
        {
            (true, true, false) => "locked+dismounted",
            (true, false, true) => "locked+offlined",
            (true, false, false) => "locked",
            (false, true, true) => "dismounted+offlined",
            (false, false, true) => "offlined",
            (false, true, false) => "dismounted",
            _ => "unmounted",
        };
        return LastError == 0
            ? $"{state}({Stage})"
            : $"{state}({Stage},win32={LastError})";
    }
}

/// <summary>
/// Polite-then-forced volume lock and dismount policy for Windows raw disk writes.
/// First tries <c>FSCTL_LOCK_VOLUME</c> politely; if background readers (Explorer, AutoPlay,
/// Windows Defender, SearchIndexer) keep holding open handles, escalates to <c>FSCTL_DISMOUNT_VOLUME</c>
/// (which invalidates open handles without needing a prior lock), reopens a live handle when supplied
/// (because an unlocked dismount leaves the original handle attached to a dismounted VCB), retries
/// <c>FSCTL_LOCK_VOLUME</c> + dismount-under-lock, and falls back to <c>IOCTL_VOLUME_OFFLINE</c> if
/// Windows still refuses the lock. Volumes without a mounted Windows filesystem on the initial probe
/// (RAW or Linux ext4 partitions) are treated as already unmounted.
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
        TimeSpan? retryDelay = null,
        Func<int>? reopenHandle = null)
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
                // If an earlier attempt reported busy, a Windows filesystem WAS mounted: escalate to Phase 2
                // so we reopen/relock or offline instead of leaving it unlocked and online.
                if (attempt > 0)
                {
                    break;
                }
                var dismountError = dismountVolume();
                if (dismountError == 0)
                {
                    // A filesystem actually dismounted on an unexpected unmounted lock code; reopen and
                    // require either a held lock or IOCTL_VOLUME_OFFLINE so Windows cannot remount it.
                    var relockError = 0;
                    if (reopenHandle is not null)
                    {
                        var reopenError = reopenHandle();
                        if (reopenError != 0)
                        {
                            return new VolumeLockOutcome(false, Locked: false, Dismounted: true, Offlined: false, reopenError, "reopen");
                        }
                        relockError = lockVolume();
                        if (relockError == 0)
                        {
                            _ = dismountVolume();
                            return new VolumeLockOutcome(true, Locked: true, Dismounted: true, Offlined: false, 0, "relock");
                        }
                    }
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
                        relockError != 0 ? relockError : postDismountOfflineError,
                        relockError != 0 ? "relock" : "offline");
                }
                if (IsUnmountedVolumeError(dismountError))
                {
                    var offlined = offlineVolume() == 0;
                    return new VolumeLockOutcome(true, Locked: false, Dismounted: false, Offlined: offlined, 0, offlined ? "offline" : "unmounted");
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

        // 2. Escalation: persistent busy on lock -> force-dismount to invalidate open handles,
        // reopen a fresh handle (so we are no longer attached to the dead VcbNotMounted instance),
        // then retry FSCTL_LOCK_VOLUME + dismount-under-lock.
        var forcedDismountError = dismountVolume();
        if (forcedDismountError == 0)
        {
            var lastRetryLockError = 0;
            var handleOpen = true;
            for (var attempt = 0; attempt < maxAfterDismount; attempt++)
            {
                if (attempt > 0)
                {
                    sleep(delay);
                    if (handleOpen) _ = dismountVolume();
                }
                if (reopenHandle is not null)
                {
                    var reopenError = reopenHandle();
                    handleOpen = reopenError == 0;
                    if (reopenError != 0)
                    {
                        if (IsBusyError(reopenError))
                        {
                            lastRetryLockError = reopenError;
                            continue;
                        }
                        return new VolumeLockOutcome(false, Locked: false, Dismounted: true, Offlined: false, reopenError, "reopen");
                    }
                }
                lastRetryLockError = lockVolume();
                if (lastRetryLockError == 0)
                {
                    // Re-dismount under the lock so the filesystem stays detached while the handle is held.
                    _ = dismountVolume();
                    return new VolumeLockOutcome(true, Locked: true, Dismounted: true, Offlined: false, 0, "lock");
                }
                if (!IsBusyError(lastRetryLockError))
                {
                    break;
                }
            }
            // FSCTL_DISMOUNT_VOLUME alone does not stop Windows from remounting the filesystem on
            // subsequent volume queries or background shell/AV activity. Require IOCTL_VOLUME_OFFLINE
            // on a live handle when relocking failed; never return Acquired=true with Locked=false && Offlined=false.
            if (!handleOpen && reopenHandle is not null)
            {
                handleOpen = reopenHandle() == 0;
            }
            var postDismountOfflineError = handleOpen ? offlineVolume() : lastRetryLockError;
            if (handleOpen && postDismountOfflineError == 0)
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
            // Phase 1 observed busy errors, so a Windows filesystem was present; reopen a live
            // handle and require either an exclusive lock or IOCTL_VOLUME_OFFLINE.
            if (reopenHandle is not null)
            {
                var reopenError = reopenHandle();
                if (reopenError != 0)
                {
                    return new VolumeLockOutcome(false, Locked: false, Dismounted: false, Offlined: false, reopenError, "reopen");
                }
            }
            var confirmLockError = lockVolume();
            if (confirmLockError == 0)
            {
                _ = dismountVolume();
                return new VolumeLockOutcome(true, Locked: true, Dismounted: false, Offlined: false, 0, "lock");
            }
            if (offlineVolume() == 0)
            {
                return new VolumeLockOutcome(true, Locked: false, Dismounted: false, Offlined: true, 0, "offline");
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
