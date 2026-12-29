namespace Gizlet.Core.Card;

/// <summary>
/// Evaluates periodic card-presence checks during card-mode operations.
/// Any definite media removal/swap (changed arrival timestamp, changed non-null media change count,
/// or a definite media-loss Win32 error) trips immediately; transient USB/bus query errors while the
/// reader's arrival timestamp is unchanged require <paramref name="maxTransientFailures"/> consecutive
/// ticks before declaring the card changed.
/// </summary>
public sealed class CardWatchdog(uint? expectedMediaChangeCount, long? expectedArrivedAt, int maxTransientFailures = 3)
{
    public const int ErrorFileNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorNotReady = 21;
    public const int ErrorDevNotExist = 55;
    public const int ErrorMediaChanged = 1110;
    public const int ErrorNoMediaInDrive = 1112;
    public const int ErrorDeviceNotConnected = 1167;
    public const int ErrorDeviceRemoved = 1617;

    readonly int maxTransient = Math.Max(1, maxTransientFailures);
    int consecutiveTransientFailures;

    public static bool IsDefiniteMediaLossError(int error) => error is
        ErrorFileNotFound
        or ErrorPathNotFound
        or ErrorNotReady
        or ErrorDevNotExist
        or ErrorMediaChanged
        or ErrorNoMediaInDrive
        or ErrorDeviceNotConnected
        or ErrorDeviceRemoved;

    /// <summary>Returns <see langword="true"/> while the confirmed card is still present, or <see langword="false"/> when it changed or disappeared.</summary>
    public bool Observe(uint? observedMediaChangeCount, int mediaQueryError, long? observedArrivedAt)
    {
        if (expectedArrivedAt is null || observedArrivedAt is null || observedArrivedAt != expectedArrivedAt)
        {
            return false;
        }
        if (observedMediaChangeCount is { } count)
        {
            if (expectedMediaChangeCount is null || count != expectedMediaChangeCount)
            {
                return false;
            }
            consecutiveTransientFailures = 0;
            return true;
        }
        if (IsDefiniteMediaLossError(mediaQueryError))
        {
            return false;
        }
        consecutiveTransientFailures++;
        return consecutiveTransientFailures < maxTransient;
    }
}
