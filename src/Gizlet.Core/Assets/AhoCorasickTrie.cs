namespace Gizlet.Core.Assets;

/// <summary>
/// Byte-level Aho-Corasick multi-pattern trie (pure C#, zero external packages) for single-pass
/// matching of all <c>checks[].contains</c> literals over a file's &lt;= 64 KiB header buffer.
/// </summary>
public sealed class AhoCorasickTrie
{
    sealed class Node
    {
        public Dictionary<byte, int>? Next;
        public int Fail;
        public List<int>? Outputs;
    }

    readonly List<Node> nodes = [new Node()];
    bool built;

    public int PatternCount { get; private set; }

    public void AddPattern(ReadOnlySpan<byte> pattern, int tag)
    {
        if (pattern.IsEmpty) return;
        built = false;
        var state = 0;
        foreach (var b in pattern)
        {
            var node = nodes[state];
            node.Next ??= new Dictionary<byte, int>(4);
            if (!node.Next.TryGetValue(b, out var next))
            {
                next = nodes.Count;
                nodes.Add(new Node());
                node.Next[b] = next;
            }
            state = next;
        }
        var terminal = nodes[state];
        terminal.Outputs ??= [];
        terminal.Outputs.Add(tag);
        PatternCount++;
    }

    public void Build()
    {
        if (built) return;
        var queue = new Queue<int>();
        var root = nodes[0];
        if (root.Next is not null)
        {
            foreach (var child in root.Next.Values)
            {
                nodes[child].Fail = 0;
                queue.Enqueue(child);
            }
        }
        while (queue.TryDequeue(out var state))
        {
            var node = nodes[state];
            if (node.Next is null) continue;
            foreach (var (b, child) in node.Next)
            {
                var fail = node.Fail;
                while (fail != 0 && (nodes[fail].Next is null || !nodes[fail].Next!.ContainsKey(b)))
                {
                    fail = nodes[fail].Fail;
                }
                if (nodes[fail].Next is { } failNext && failNext.TryGetValue(b, out var target) && target != child)
                {
                    nodes[child].Fail = target;
                }
                else
                {
                    nodes[child].Fail = 0;
                }
                var failOutputs = nodes[nodes[child].Fail].Outputs;
                if (failOutputs is { Count: > 0 })
                {
                    nodes[child].Outputs ??= [];
                    nodes[child].Outputs!.AddRange(failOutputs);
                }
                queue.Enqueue(child);
            }
        }
        built = true;
    }

    /// <summary>
    /// Scans <paramref name="haystack"/> once and adds every matched pattern tag into <paramref name="matchedTags"/>.
    /// </summary>
    public void Match(ReadOnlySpan<byte> haystack, HashSet<int> matchedTags)
    {
        ArgumentNullException.ThrowIfNull(matchedTags);
        if (PatternCount == 0 || haystack.IsEmpty) return;
        if (!built) Build();
        var state = 0;
        foreach (var b in haystack)
        {
            while (state != 0 && (nodes[state].Next is null || !nodes[state].Next!.ContainsKey(b)))
            {
                state = nodes[state].Fail;
            }
            if (nodes[state].Next is { } next && next.TryGetValue(b, out var target))
            {
                state = target;
            }
            if (nodes[state].Outputs is { } outputs)
            {
                foreach (var tag in outputs) matchedTags.Add(tag);
            }
        }
    }
}
