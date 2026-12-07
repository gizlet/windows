namespace Gizlet.Core.Card;

/// <summary>
/// The helper's <c>abort</c>: it stops every request read before it, whether gizlet-card is running it,
/// the helper is still copying the user's files into its staging folder for it, or it is waiting its
/// turn, and no request read after it. Each request takes <see cref="Token"/> as it is read.
/// </summary>
public sealed class AbortSignal : IDisposable
{
    readonly Lock gate = new();
    CancellationTokenSource current = new();

    /// <summary>Cancelled by the next <see cref="Abort"/>.</summary>
    public CancellationToken Token
    {
        get
        {
            lock (gate) return current.Token;
        }
    }

    /// <summary>Stops every request that took <see cref="Token"/> until now.</summary>
    public void Abort()
    {
        CancellationTokenSource stopped;
        lock (gate)
        {
            stopped = current;
            current = new CancellationTokenSource();
        }
        // Left undisposed: the requests it stops still look at their tokens.
        stopped.Cancel();
    }

    public void Dispose()
    {
        lock (gate) current.Dispose();
    }
}
