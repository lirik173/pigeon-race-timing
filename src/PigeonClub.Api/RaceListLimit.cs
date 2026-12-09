namespace PigeonClub.Api;

/// <summary>How many races <c>GET /races</c> returns (most recent first); each one is computed on read.</summary>
internal static class RaceListLimit
{
    private const int Default = 100;
    private const int Min = 1;
    private const int Max = 1000;

    public static int Clamp(int? requested) => Math.Clamp(requested ?? Default, Min, Max);
}
