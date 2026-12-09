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

    /// <summary>Canonical representative of the ring's component (the ring itself if it was never replaced).</summary>
    public string Root(string ring)
    {
        if (!_parent.TryGetValue(ring, out var parent))
        {
            return ring;
        }

        if (parent == ring)
        {
            return ring;
        }

        var root = Root(parent);
        _parent[ring] = root;
        return root;
    }

    public bool SameBird(string a, string b) => string.Equals(Root(a), Root(b), StringComparison.Ordinal);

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
