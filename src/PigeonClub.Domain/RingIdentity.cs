namespace PigeonClub.Domain;

/// <summary>
/// SPEC §4.2. <c>ring_replaced</c> edges form undirected connected components; one component is one bird.
/// No time ordering of replacements is assumed. Order-independent by construction (union-find).
/// </summary>
public sealed class RingIdentity
{
    private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);

    public RingIdentity(IEnumerable<RingReplacement> replacements)
    {
        foreach (var r in replacements)
        {
            Union(r.OldRing, r.NewRing);
        }
    }

    /// <summary>
    /// Canonical representative of the ring's component (the ring itself if it was never replaced).
    /// Iterative on purpose: a chain of replacements can be as long as the store allows, and SPEC §4.0 forbids
    /// recursion whose depth depends on input size.
    /// </summary>
    public string Root(string ring)
    {
        var root = FindRoot(ring);
        CompressPath(ring, root);
        return root;
    }

    public bool SameBird(string a, string b) => string.Equals(Root(a), Root(b), StringComparison.Ordinal);

    private string FindRoot(string ring)
    {
        var current = ring;
        while (_parent.TryGetValue(current, out var parent) && !string.Equals(parent, current, StringComparison.Ordinal))
        {
            current = parent;
        }

        return current;
    }

    /// <summary>Points every ring on the path straight at the root, so the next lookup is one step.</summary>
    private void CompressPath(string ring, string root)
    {
        var current = ring;
        while (!string.Equals(current, root, StringComparison.Ordinal))
        {
            var next = _parent[current];
            _parent[current] = root;
            current = next;
        }
    }

    private void Union(string a, string b)
    {
        _parent.TryAdd(a, a);
        _parent.TryAdd(b, b);
        var ra = Root(a);
        var rb = Root(b);
        if (ra == rb)
        {
            return;
        }

        // Deterministic root choice (ordinal-smaller wins) so the structure does not depend on input order.
        if (string.CompareOrdinal(ra, rb) < 0)
        {
            _parent[rb] = ra;
        }
        else
        {
            _parent[ra] = rb;
        }
    }
}
