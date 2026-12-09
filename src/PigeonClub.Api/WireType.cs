using PigeonClub.Domain;

namespace PigeonClub.Api;

/// <summary>The protocol's <c>type</c> values (docs/TASK.md protocol).</summary>
internal static class WireType
{
    public const string Race = "race";
    public const string Arrival = "arrival";
    public const string PowerOn = "power_on";
    public const string ClockCheck = "clock_check";
    public const string RingReplaced = "ring_replaced";

    public static string Of(TimerEventType type) => type switch
    {
        TimerEventType.Arrival => Arrival,
        TimerEventType.PowerOn => PowerOn,
        TimerEventType.ClockCheck => ClockCheck,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
