namespace PigeonClub.Domain;

/// <summary>SPEC §4.5 speed in metres per minute, rounded to 2 places, midpoint away from zero.</summary>
internal static class SpeedRule
{
    private const decimal SecondsPerMinute = 60m;
    private const int Decimals = 2;

    /// <summary>
    /// Multiply first, divide once: dividing the seconds by 60 first is inexact in decimal and misrounds exact x.xx5
    /// values (d=102517 m, s=4960 s must give 1240.13). False when the result leaves the decimal range (SPEC §4.0).
    /// </summary>
    public static bool TryMetresPerMinute(decimal distanceM, decimal flightSeconds, out decimal speed)
    {
        try
        {
            speed = distanceM * SecondsPerMinute / flightSeconds;
            return true;
        }
        catch (OverflowException)
        {
            speed = 0;
            return false;
        }
    }

    public static decimal Round(decimal speed) => Math.Round(speed, Decimals, MidpointRounding.AwayFromZero);
}
