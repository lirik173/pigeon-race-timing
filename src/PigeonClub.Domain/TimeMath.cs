namespace PigeonClub.Domain;

internal static class TimeMath
{
    /// <summary>Exact seconds from ticks (decimal, never double: sub-microsecond precision must survive).</summary>
    public static decimal Seconds(TimeSpan span) => span.Ticks / (decimal)TimeSpan.TicksPerSecond;
}
