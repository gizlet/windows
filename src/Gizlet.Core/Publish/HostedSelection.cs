using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary>A request for a hosted gizlet's state, made while it was shown in one sign-in.</summary>
public readonly record struct SelectionTicket(RepoKey Key, long Session, long Sequence);

/// <summary>
/// Which hosted gizlet the publish console shows, and its state. Requests take a
/// <see cref="SelectionTicket"/> before they go out, and their answer is shown only while the same
/// gizlet is shown in the same sign-in and no later answer has been: one that arrives after
/// another gizlet was chosen, after signing out, or after a newer one, is dropped. Actions on a
/// build check <see cref="Shows"/>, so a build number is never sent for another gizlet than the one
/// it was shown for.
/// </summary>
public sealed class HostedSelection
{
    readonly Lock gate = new();
    long sequence;
    long applied;

    public RepoKey? Key { get; private set; }
    public HostedState? State { get; private set; }

    /// <summary>Changes at each sign-in and sign-out.</summary>
    public long Session { get; private set; }

    /// <summary>Shows another gizlet, its state unknown until an answer for it comes.</summary>
    public void Select(RepoKey? key)
    {
        lock (gate)
        {
            if (key == Key) return;
            Key = key;
            State = null;
        }
    }

    /// <summary>Signed in or out: nothing is shown, and every answer asked for before is dropped.</summary>
    public void Reset()
    {
        lock (gate)
        {
            Key = null;
            State = null;
            Session++;
        }
    }

    /// <summary>A ticket for a request about <paramref name="key"/>, taken before it is sent.</summary>
    public SelectionTicket Ask(RepoKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate) return new SelectionTicket(key, Session, ++sequence);
    }

    /// <summary>Shows the answer to a ticket's request if it is still current; false when dropped.</summary>
    public bool Apply(SelectionTicket ticket, HostedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate)
        {
            if (ticket.Session != Session || ticket.Key != Key || ticket.Sequence <= applied || state.Repo != ticket.Key.ToString()) return false;
            applied = ticket.Sequence;
            State = state;
            return true;
        }
    }

    /// <summary>Changes the shown state after an action on <paramref name="key"/> worked, if it is still shown.</summary>
    public bool Update(RepoKey key, Func<HostedState, HostedState> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            if (key != Key || State is not { } state || state.Repo != key.ToString()) return false;
            State = change(state);
            return true;
        }
    }

    /// <summary>Whether <paramref name="build"/> is one of the builds shown for <paramref name="key"/>.</summary>
    public bool Shows(RepoKey key, HostedBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        lock (gate)
        {
            return key == Key && State is { } state && state.Repo == key.ToString()
                && state.Builds.Any(b => b.Build == build.Build && b.Tag == build.Tag && b.Channel == build.Channel);
        }
    }
}
