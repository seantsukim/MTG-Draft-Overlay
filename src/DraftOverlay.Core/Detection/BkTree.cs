namespace DraftOverlay.Core.Detection;

/// <summary>
/// Burkhard-Keller tree for nearest-neighbour search under an integer metric (here: Hamming distance of card hashes).
/// Build is O(M log M) on average for M reference cards, storage is O(M), and a bounded-radius query visits only
/// the subtrees whose edge distance lies in [d - r, d + r], which is typically far fewer than M nodes.
/// </summary>
public sealed class BkTree<T>
{
    private sealed class Node(T item)
    {
        public readonly T Item = item;
        public Dictionary<int, Node>? Children;
    }

    private readonly Func<T, T, int> _metric;
    private Node? _root;

    public int Count { get; private set; }

    public BkTree(Func<T, T, int> metric) => _metric = metric;

    public void Add(T item)
    {
        Count++;
        if (_root is null) { _root = new Node(item); return; }
        var node = _root;
        while (true)
        {
            int d = _metric(item, node.Item);
            node.Children ??= new Dictionary<int, Node>();
            if (!node.Children.TryGetValue(d, out var child))
            {
                node.Children[d] = new Node(item);
                return;
            }
            node = child;
        }
    }

    /// <summary>Every item within <paramref name="radius"/> of the query, closest first (for a shortlist).</summary>
    public List<(T Item, int Distance)> FindWithin(T query, int radius, int limit = 8)
    {
        var found = new List<(T, int)>();
        if (_root is null) return found;
        var stack = new Stack<Node>();
        stack.Push(_root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            int d = _metric(query, node.Item);
            if (d <= radius) found.Add((node.Item, d));
            if (node.Children is null) continue;
            foreach (var (edge, child) in node.Children)
                if (edge >= d - radius && edge <= d + radius) stack.Push(child);
        }
        found.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        if (found.Count > limit) found.RemoveRange(limit, found.Count - limit);
        return found;
    }

    /// <summary>Closest item within <paramref name="maxDistance"/>, or <c>default</c> when nothing is close enough.</summary>
    public (T? Item, int Distance, bool Found) FindNearest(T query, int maxDistance)
    {
        if (_root is null) return (default, int.MaxValue, false);
        T? best = default;
        int bestD = maxDistance + 1;
        bool found = false;
        var stack = new Stack<Node>();
        stack.Push(_root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            int d = _metric(query, node.Item);
            if (d < bestD) { bestD = d; best = node.Item; found = true; }
            if (node.Children is null) continue;
            // Shrinking radius: once we have a candidate at distance bestD we only need strictly better ones.
            int r = bestD - 1;
            foreach (var (edge, child) in node.Children)
                if (edge >= d - r && edge <= d + r) stack.Push(child);
        }
        return found ? (best, bestD, true) : (default, int.MaxValue, false);
    }
}
