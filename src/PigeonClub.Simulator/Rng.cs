namespace PigeonClub.Simulator;

/// <summary>
/// SplitMix64. Own implementation on purpose: System.Random's seeded sequence is an implementation detail,
/// and the generator must give the same bytes for the same (seed, race index) on every platform forever.
/// Integer-only API (no doubles) so results cannot differ between x64 and arm64.
/// </summary>
public sealed class Rng
{
    private ulong _state;

    public Rng(ulong seed) => _state = seed;

    /// <summary>Independent stream for (seed, raceIndex, stream). raceIndex -1 is the world setup.</summary>
    public static Rng Create(int seed, int raceIndex, int stream)
    {
        var s = new Rng(unchecked((ulong)seed * 0x9E3779B97F4A7C15UL ^ 0x5EEDBA5Eu));
        ulong a = s.NextU64() ^ unchecked((ulong)(long)raceIndex * 0xD1B54A32D192ED03UL);
        var t = new Rng(a);
        ulong b = t.NextU64() ^ unchecked((ulong)stream * 0x94D049BB133111EBUL);
        return new Rng(b);
    }

    public ulong NextU64()
    {
        ulong z = unchecked(_state += 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }

    /// <summary>Uniform integer in [minInclusive, maxExclusive).</summary>
    public int Next(int minInclusive, int maxExclusive)
    {
        if (maxExclusive <= minInclusive) throw new ArgumentOutOfRangeException(nameof(maxExclusive));
        ulong range = (ulong)((long)maxExclusive - minInclusive);
        return (int)(minInclusive + (long)(NextU64() % range));
    }

    /// <summary>True with probability percent/100.</summary>
    public bool Chance(int percent) => Next(0, 100) < percent;

    public T Pick<T>(IReadOnlyList<T> items) => items[Next(0, items.Count)];

    public void Shuffle<T>(IList<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Next(0, i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}
