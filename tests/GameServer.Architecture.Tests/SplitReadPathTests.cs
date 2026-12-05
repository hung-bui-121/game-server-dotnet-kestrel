using System.Text.RegularExpressions;
using Shouldly;

namespace GameServer.Architecture.Tests;

/// <summary>
/// Slice 026 T024 (FR-015): a player aggregate is loaded through <c>AggregateReadSet</c>, which reads a split target with its source. A
/// direct <c>AggregateDocumentSerializer.Load</c> / <c>TryLoad</c> call elsewhere in <c>src/</c> could show a split target's default
/// instead of the player's data; the allow-list names each remaining caller and why it is safe.
/// </summary>
public sealed partial class SplitReadPathTests
{
    /// <summary>File name → why its direct serializer calls are safe.</summary>
    private static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AggregateReadSet.cs"] = "the split-aware read helper itself",
        ["AggregateDocumentSerializer.cs"] = "the serializer's own overloads",
        ["AggregateDocumentSerializerSplits.cs"] = "the serializer's own overloads",
        ["AggregateWritePlanner.cs"] = "builds a target's split state with an explicit AggregateSplitInput (the carry of a probed target)",
        ["AccountWriter.cs"] = "profile only, never a split target or source (FR-003)",
        ["AccountWriterCreation.cs"] = "the new profile only, never a split target or source (FR-003)",
        ["AccountPurgeWriter.cs"] = "profile only, never a split target or source (FR-003)",
        ["AggregateEvolutionCheck.cs"] = "the kit's split preview: the source (never a target, no chains) and its targets with an explicit AggregateSplitInput",
    };

    [Fact]
    public void Only_the_allow_listed_files_call_the_serializer_load_directly()
    {
        var callers = SourceFiles()
            .Where(file => SerializerLoad().IsMatch(File.ReadAllText(file)))
            .Select(Path.GetFileName)
            .ToArray();

        callers.ShouldContain("AggregateReadSet.cs", "the rule must see the read set's own calls");
        callers.Where(name => !Allowed.ContainsKey(name!)).ShouldBeEmpty(
            "Load player aggregates through AggregateReadSet (PlayerSnapshotReader, the runner, the writers); a direct serializer Load/TryLoad " +
            "reads a split target without its source (slice 026 FR-015)");
    }

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepositoryTooling.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [GeneratedRegex(@"[Ss]erializer\.(Try)?Load\(")]
    private static partial Regex SerializerLoad();
}
