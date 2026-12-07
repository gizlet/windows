namespace Gizlet.Core.Card;

public enum EjectOutcome
{
    Ejected,
    /// <summary>The reader refused every try: a volume or the reader still busy.</summary>
    Busy,
    /// <summary>The card was taken out or swapped: nothing more was sent to the reader.</summary>
    CardChanged,
}

/// <summary>
/// The elevated helper's eject of the confirmed card, tried again while the reader is busy for a moment.
/// The card is checked to be the confirmed one before every try and after every refused one, so once it was
/// taken out or swapped (during a pause, or by the try itself) no further eject is sent: the reader might
/// otherwise eject the card put in its place.
/// </summary>
public static class EjectAttempts
{
    /// <param name="sameCard">Whether the reader still holds the confirmed card; false also when that cannot be told.</param>
    /// <param name="eject">One eject request to the reader; false when it refused.</param>
    /// <param name="pause">The wait between two tries.</param>
    /// <param name="attempts">How many tries at most.</param>
    public static EjectOutcome Run(Func<bool> sameCard, Func<bool> eject, Action pause, int attempts)
    {
        ArgumentNullException.ThrowIfNull(sameCard);
        ArgumentNullException.ThrowIfNull(eject);
        ArgumentNullException.ThrowIfNull(pause);
        for (var attempt = 1; ; attempt++)
        {
            if (!sameCard()) return EjectOutcome.CardChanged;
            if (eject()) return EjectOutcome.Ejected;
            if (!sameCard()) return EjectOutcome.CardChanged;
            if (attempt >= attempts) return EjectOutcome.Busy;
            pause();
        }
    }
}
