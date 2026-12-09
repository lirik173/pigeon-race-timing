namespace PigeonClub.Api;

/// <summary>What a <c>/races/{race_id}/…</c> request asks for.</summary>
internal enum RaceView
{
    Results,
    Audit,
}

/// <summary>
/// Splits the tail of <c>/races/{race_id}/results|audit</c>. A race id may contain <c>/</c> (code review #5,
/// red team P3), sent raw or as <c>%2F</c>; the view is always the last segment. Kestrel decodes every escape in the
/// path except <c>%2F</c>, so only that one is decoded here (a literal "%2F" inside an id is therefore read as "/").
/// </summary>
internal static class RacePath
{
    private const string EncodedSlash = "%2F";

    private static readonly Dictionary<string, RaceView> Views = new(StringComparer.OrdinalIgnoreCase)
    {
        ["results"] = RaceView.Results,
        ["audit"] = RaceView.Audit,
    };

    public static bool TryParse(string? path, out string raceId, out RaceView view)
    {
        raceId = string.Empty;
        view = default;
        var trimmed = (path ?? string.Empty).TrimEnd('/');
        var cut = trimmed.LastIndexOf('/');
        if (cut <= 0 || !Views.TryGetValue(trimmed[(cut + 1)..], out view))
        {
            return false;
        }

        raceId = trimmed[..cut].Replace(EncodedSlash, "/", StringComparison.OrdinalIgnoreCase);
        return true;
    }
}
