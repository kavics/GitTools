namespace Kavics.GittLib.ReleasePlanning;

// Edges point from a consumer to its prerequisites. Keep all reasons for a single edge.
internal sealed class DependencyGraph<T>(Func<T, string> label) where T : notnull
{
    private readonly Dictionary<T, Dictionary<T, HashSet<string>>> _needs = new();

    public void Add(T node) => _needs.TryAdd(node, new());

    public void Require(T consumer, T prerequisite, string reason)
    {
        Add(consumer);
        Add(prerequisite);
        var edges = _needs[consumer];
        if (!edges.TryGetValue(prerequisite, out var reasons))
            edges.Add(prerequisite, reasons = new());
        reasons.Add(reason);
    }

    public IEnumerable<T> Prerequisites(T node) => _needs[node].Keys.OrderBy(label, StringComparer.Ordinal);

    public IEnumerable<T> TransitivePrerequisites(T node)
    {
        var seen = new HashSet<T> { node };
        var pending = new Stack<T>(_needs[node].Keys);
        while (pending.TryPop(out var dependency))
        {
            if (!seen.Add(dependency))
                continue;
            yield return dependency;
            foreach (var next in _needs[dependency].Keys)
                pending.Push(next);
        }
    }

    public IEnumerable<string> Reasons(T node, T prerequisite) =>
        _needs[node][prerequisite].Order(StringComparer.Ordinal);

    public List<T> Sort(HashSet<T> blocked, Action<T, string> report, Action<T, T>? reportWaiting = null)
    {
        var counts = _needs.ToDictionary(x => x.Key, x => x.Value.Count);
        var consumers = _needs.Keys.SelectMany(n => _needs[n].Keys.Select(p => (p, n)))
            .ToLookup(x => x.p, x => x.n);
        var ready = new PriorityQueue<T, string>(StringComparer.Ordinal);
        foreach (var (node, count) in counts)
            if (count == 0 && !blocked.Contains(node))
                ready.Enqueue(node, label(node));

        var result = new List<T>();
        while (ready.TryDequeue(out var node, out _))
        {
            result.Add(node);
            counts.Remove(node);
            foreach (var consumer in consumers[node])
                if (--counts[consumer] == 0 && !blocked.Contains(consumer))
                    ready.Enqueue(consumer, label(consumer));
        }

        // Only a path back to the starting node proves cycle membership. A repository
        // downstream of that cycle must be reported as waiting, not as part of the loop.
        foreach (var node in counts.Keys)
        {
            var cycle = FindCycle(node);
            if (cycle != null)
            {
                var reasons = Reasons(node, cycle[^2]);
                report(node, $"Cycle: {string.Join(" -> ", cycle.Select(label))} ({string.Join(", ", reasons)})");
            }
            else
            {
                foreach (var dep in Prerequisites(node).Where(counts.ContainsKey))
                    if (reportWaiting != null)
                        reportWaiting(node, dep);
                    else
                        report(node, $"Waiting for {label(dep)}: {string.Join(", ", Reasons(node, dep))}");
            }
            blocked.Add(node);
        }
        return result;

        List<T>? FindCycle(T start)
        {
            var parent = new Dictionary<T, T> { [start] = start };
            var queue = new Queue<T>();
            queue.Enqueue(start);
            while (queue.TryDequeue(out var current))
            {
                foreach (var dep in Prerequisites(current).Where(counts.ContainsKey))
                {
                    if (EqualityComparer<T>.Default.Equals(dep, start))
                    {
                        var cycle = new List<T> { start };
                        for (var n = current; !EqualityComparer<T>.Default.Equals(n, start); n = parent[n])
                            cycle.Add(n);
                        cycle.Add(start);
                        return cycle;
                    }
                    if (parent.TryAdd(dep, current))
                        queue.Enqueue(dep);
                }
            }
            return null;
        }
    }
}
