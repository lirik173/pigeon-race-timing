namespace PigeonClub.Api.Tests;

/// <summary>
/// Locates <c>tests/scenarios</c> (SPEC §6) by walking up from the test binary to the repository root (the folder
/// holding <c>AGENTS.md</c>). Fails loudly when the folder is missing or holds no scenario, because a black-box suite
/// that silently runs nothing would pass without protecting anything (final review #6).
/// </summary>
internal static class ScenarioDirectory
{
    private const string RepositoryRootMarker = "AGENTS.md";

    /// <summary>The scenario files' full paths, ordered by file name (ordinal).</summary>
    public static IReadOnlyList<string> JsonFiles()
    {
        var dir = Find()
                  ?? throw new InvalidOperationException(
                      $"tests/scenarios was not found above {AppContext.BaseDirectory} (searched up to the folder with {RepositoryRootMarker})");
        var files = Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal).ToList();
        return files.Count > 0 ? files : throw new InvalidOperationException($"{dir} contains no *.json scenario");
    }

    private static string? Find()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "scenarios");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            if (File.Exists(Path.Combine(dir.FullName, RepositoryRootMarker)))
            {
                return null;
            }
        }

        return null;
    }
}
