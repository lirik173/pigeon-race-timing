namespace PigeonClub.Api;

internal static class DecimalText
{
    /// <summary>
    /// 1000 and 1000.0 must have one canonical form (dedupe compares canonical JSON) and print the way JSON
    /// producers print them; dividing by a scaled 1 drops the trailing zeros without changing the value.
    /// </summary>
    public static decimal TrimTrailingZeros(decimal d) => d / 1.0000000000000000000000000000m;
}
