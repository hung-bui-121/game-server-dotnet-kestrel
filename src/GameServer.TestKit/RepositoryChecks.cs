using System.Text.Json;

namespace GameServer.TestKit;

/// <summary>
/// Checks of a game repository against its framework checkout that MSBuild cannot import (slice 021 FR-042, FG-008). Each returns
/// the problems as report lines (empty = passed) and needs no test framework: a game asserts the list is empty in one of its tests.
/// </summary>
public static class RepositoryChecks
{
    private const string GlobalJson = "global.json";

    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// The game's <c>global.json</c> pins what the framework's pins: every value of <c>{frameworkRoot}/global.json</c> (SDK version,
    /// roll-forward policy, test runner, ...) must be present and equal in <c>{gameRoot}/global.json</c>. The SDK reads only the
    /// nearest <c>global.json</c>, so the game's copy is the one every build and test of the game uses. Keys only the game sets
    /// (for example <c>msbuild-sdks</c>) are allowed.
    /// </summary>
    public static IReadOnlyList<string> GlobalJsonMatches(string frameworkRoot, string gameRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(frameworkRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRoot);
        var problems = new List<string>();
        var frameworkFile = Path.GetFullPath(Path.Combine(frameworkRoot, GlobalJson));
        var gameFile = Path.GetFullPath(Path.Combine(gameRoot, GlobalJson));
        var framework = Read(frameworkFile, "Fix: pass the framework checkout root (the folder that holds the framework's global.json).", problems);
        var game = Read(gameFile, "Fix: copy the framework's global.json to the game root; global.json cannot be imported.", problems);
        if (framework is null || game is null)
        {
            return problems;
        }

        foreach (var (path, expected) in framework)
        {
            if (!game.TryGetValue(path, out var actual))
            {
                problems.Add($"[global.json] '{path}' is missing in {gameFile}; the framework sets {expected}. Fix: set it to the framework's value.");
            }
            else if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                problems.Add($"[global.json] '{path}' is {actual} in {gameFile}; the framework's is {expected}. Fix: set it to the framework's value.");
            }
        }

        return problems;
    }

    /// <summary>The leaf values of a <c>global.json</c> by dotted path (raw JSON text), or null with a problem line.</summary>
    private static Dictionary<string, string>? Read(string file, string fixWhenMissing, List<string> problems)
    {
        if (!File.Exists(file))
        {
            problems.Add($"[global.json] {file} not found. {fixWhenMissing}");
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file), JsonOptions);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            Flatten(document.RootElement, string.Empty, values);
            return values;
        }
        catch (JsonException ex)
        {
            problems.Add($"[global.json] {file} is not valid JSON: {ex.Message} Fix: correct the file.");
            return null;
        }
    }

    private static void Flatten(JsonElement element, string path, Dictionary<string, string> values)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            values[path] = element.GetRawText();
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            Flatten(property.Value, path.Length == 0 ? property.Name : path + "." + property.Name, values);
        }
    }
}
