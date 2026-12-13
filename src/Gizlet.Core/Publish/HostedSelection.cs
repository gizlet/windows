using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary>A request for one project's management state, made in one sign-in.</summary>
public readonly record struct SelectionTicket(RepoKey Key, long Session, long Sequence);

/// <summary>
/// The account's projects and the one expanded inline. Fetching a row's details, completing an
/// upload and refreshing the list never expand a project. A reply updates only its own repository
/// and cannot outlive the list, a newer reply for that repository or a change of account.
/// </summary>
public sealed class HostedSelection
{
    readonly Lock gate = new();
    readonly Dictionary<RepoKey, (long Sequence, HostedState State)> details = [];
    readonly Dictionary<RepoKey, HostedSummary> projects = [];
    long sequence;
    long lastRefresh;

    public RepoKey? Key { get; private set; }
    public HostedState? State => Key is { } key ? Details(key) : null;
    public IReadOnlyList<HostedSummary>? Gizlets { get; private set; }

    /// <summary>Changes at each sign-in and sign-out.</summary>
    public long Session { get; private set; }

    public void Load(IEnumerable<HostedSummary> managed)
    {
        ArgumentNullException.ThrowIfNull(managed);
        lock (gate)
        {
            lastRefresh = ++sequence;
            details.Clear();
            projects.Clear();
            foreach (var summary in managed)
            {
                if (summary.CanManage && RepoKey.TryParse(summary.Repo, out var key)) projects.TryAdd(key, summary);
            }
            Gizlets = projects.Values.OrderByDescending(g => g.UpdatedAt).ToList();
            if (Key is not null && !projects.ContainsKey(Key)) Key = null;
        }
    }

    /// <summary>A freshly submitted build can be newer than the last account list.</summary>
    public IReadOnlyList<HostedSummary> Search(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var text = query.Trim();
        bool Matches(string? value) => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        lock (gate)
        {
            return projects.Where(pair => Matches(pair.Value.Name) || Matches(pair.Value.Repo)
                    || Matches(pair.Value.Id) || Matches(pair.Value.EffectiveGithub?.Repo))
                .OrderByDescending(pair =>
                {
                    var updated = pair.Value.UpdatedAt;
                    var build = details.GetValueOrDefault(pair.Key).State?.RecentBuild?.CreatedAt;
                    return updated is null || build > updated ? build : updated;
                })
                .Select(pair => pair.Value).ToList();
        }
    }

    public HostedSummary? Summary(RepoKey key)
    {
        lock (gate) return projects.GetValueOrDefault(key);
    }

    public HostedState? Details(RepoKey key)
    {
        lock (gate) return details.GetValueOrDefault(key).State;
    }

    public void Select(RepoKey? key)
    {
        lock (gate)
        {
            if (key == Key) return;
            if (Key is not null && !projects.ContainsKey(Key)) details.Remove(Key);
            Key = key;
        }
    }

    /// <summary>Signed in or out: nothing is shown, and every answer asked for before is dropped.</summary>
    public void Reset()
    {
        lock (gate)
        {
            Key = null;
            Gizlets = null;
            projects.Clear();
            details.Clear();
            Session++;
        }
    }

    public SelectionTicket Ask(RepoKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate) return new SelectionTicket(key, Session, ++sequence);
    }

    public bool IsCurrent(SelectionTicket ticket)
    {
        lock (gate) return ticket.Session == Session && ticket.Sequence > lastRefresh
            && (ticket.Key == Key || projects.ContainsKey(ticket.Key))
            && ticket.Sequence > details.GetValueOrDefault(ticket.Key).Sequence;
    }

    public bool Apply(SelectionTicket ticket, HostedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate)
        {
            if (!IsCurrent(ticket) || state.Repo != ticket.Key.ToString()) return false;
            details[ticket.Key] = (ticket.Sequence, state);
            return true;
        }
    }

    /// <summary>Record an edit even if the row has been collapsed, invalidating older reads.</summary>
    public bool Update(RepoKey key, Func<HostedState, HostedState> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            if (Details(key) is not { } state) return false;
            return Apply(Ask(key), change(state));
        }
    }

    /// <summary>Check the dialog's original target against the latest account and project state.</summary>
    public bool CanUpload(RepoKey key, UploadPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        lock (gate)
        {
            return preview.Session == Session && projects.TryGetValue(key, out var summary)
                && preview.Project.Repo == summary.Repo && preview.Ready
                && Details(key) is { CanManage: true } current && current.Id == preview.Project.Id
                && (string.IsNullOrEmpty(summary.Id) || summary.Id == preview.Scan.Toml.Id);
        }
    }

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
