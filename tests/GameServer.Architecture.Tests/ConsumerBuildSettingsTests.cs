using System.Text.Json;
using System.Xml.Linq;
using Shouldly;

namespace GameServer.Architecture.Tests;

/// <summary>
/// Slice 021 FR-040, FR-041 (FG-008): framework and game build with the same settings. The framework's <c>Directory.Build.props</c>
/// and the consumer fixture's (a game repository's) both import <c>build/GameServer.Consumer.props</c>; MSBuild evaluates a framework
/// project and a fixture project of each kind (code, tests) and every setting of that file must come out equal, analyzer severity
/// files included. Severities live only in the global configs, never in an <c>.editorconfig</c> section a game cannot import.
/// </summary>
public sealed class ConsumerBuildSettingsTests
{
    private const string ConsumerProps = "build/GameServer.Consumer.props";
    private const string Severities = "build/GameServer.Consumer.globalconfig";
    private const string TestSeverities = "build/GameServer.Consumer.Tests.globalconfig";

    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The items of the consumer props whose values are compared (other items of these types are the project's own).</summary>
    private static readonly (string Type, string Identity)[] ComparedItems =
    [
        ("Using", "Xunit"),
        ("PackageReference", "Microsoft.CodeAnalysis.BannedApiAnalyzers"),
        ("AdditionalFiles", "BannedSymbols.txt"),
    ];

    [Theory]
    [InlineData("src/GameServer.Core/GameServer.Core.csproj", "tests/ConsumerFixture/src/Fixture.Game/Fixture.Game.csproj")]
    [InlineData("tests/GameServer.Platform.Tests/GameServer.Platform.Tests.csproj", "tests/ConsumerFixture/tests/Fixture.Tests/Fixture.Tests.csproj")]
    public async Task A_framework_project_and_a_game_project_of_the_same_kind_get_the_same_settings(string frameworkProject, string gameProject)
    {
        var dotnet = RepositoryTooling.Dotnet();
        Assert.SkipWhen(dotnet is null, "No dotnet executable (DOTNET_HOST_PATH, DOTNET_ROOT, PATH): the settings comparison needs the SDK.");
        var properties = ConsumerProperties();
        properties.ShouldContain("TreatWarningsAsErrors", "the comparison must see the consumer props' settings");

        var evaluations = await Task.WhenAll(EvaluateAsync(dotnet!, frameworkProject, properties), EvaluateAsync(dotnet!, gameProject, properties));
        var (framework, game) = (evaluations[0], evaluations[1]);

        foreach (var name in properties.Append("IsTestProject"))
        {
            game.Get(name).ShouldBe(framework.Get(name), $"'{name}' of {gameProject} differs from {frameworkProject} (FR-040)");
        }

        game.AnalyzerConfigs.ShouldBe(framework.AnalyzerConfigs, $"the analyzer severity files of {gameProject} differ from {frameworkProject} (FR-040)");
        framework.AnalyzerConfigs.ShouldContain(Full(Severities));
        framework.AnalyzerConfigs.Contains(Full(TestSeverities)).ShouldBe(framework.Get("IsTestProject") == "true", "test severities only on test projects");
        game.ComparedItems.ShouldBe(framework.ComparedItems, $"the framework items of {gameProject} differ from {frameworkProject} (FR-040)");
    }

    [Fact]
    public void Analyzer_severities_are_only_in_the_global_configs()
    {
        // An .editorconfig section is not importable: a severity there would apply to the framework and never to a game.
        foreach (var editorConfig in new[] { ".editorconfig", "tests/ConsumerFixture/.editorconfig" })
        {
            var path = Path.Combine(RepositoryTooling.Root, editorConfig);
            if (File.Exists(path))
            {
                File.ReadAllLines(path).ShouldNotContain(
                    line => line.TrimStart().StartsWith("dotnet_diagnostic.", StringComparison.Ordinal),
                    $"{editorConfig} sets an analyzer severity; put it in {Severities} (FR-040)");
            }
        }

        // Two global configs of the same level setting one key unset it (with a warning): the two files must not overlap.
        var common = SeverityKeys(Severities).Intersect(SeverityKeys(TestSeverities), StringComparer.Ordinal).ToArray();
        common.ShouldBeEmpty("a key set by both global configs is ignored by the compiler");
        SeverityKeys(Severities).ShouldNotBeEmpty();
        SeverityKeys(TestSeverities).ShouldNotBeEmpty();
    }

    /// <summary>The property names the consumer props set (any condition), read from the file so a new setting is compared too.</summary>
    private static string[] ConsumerProperties() =>
        XDocument.Load(Full(ConsumerProps)).Descendants("PropertyGroup").Elements().Select(e => e.Name.LocalName).Distinct(StringComparer.Ordinal).ToArray();

    private static string[] SeverityKeys(string file)
    {
        var lines = File.ReadAllLines(Full(file));
        lines.ShouldContain("is_global = true", $"{file} must be a global config");
        return lines.Where(l => l.StartsWith("dotnet_diagnostic.", StringComparison.Ordinal)).Select(l => l.Split('=')[0].Trim()).ToArray();
    }

    private static string Full(string relative) => Path.GetFullPath(Path.Combine(RepositoryTooling.Root, relative));

    private static async Task<Evaluation> EvaluateAsync(string dotnet, string project, IEnumerable<string> properties)
    {
        string[] arguments =
        [
            "msbuild", project, "-nologo", "-nodeReuse:false", "-p:Configuration=Release",
            "-getProperty:IsTestProject", .. properties.Select(p => "-getProperty:" + p),
            "-getItem:GlobalAnalyzerConfigFiles", .. ComparedItems.Select(i => i.Type).Distinct(StringComparer.Ordinal).Select(t => "-getItem:" + t),
        ];
        var result = await RepositoryTooling.RunAsync(dotnet, arguments, RepositoryTooling.Root, EvaluationTimeout);
        result.ExitCode.ShouldBe(0, $"dotnet msbuild {project} failed: {result.All}");

        using var json = JsonDocument.Parse(result.Output);
        var values = json.RootElement.GetProperty("Properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty);
        var items = json.RootElement.TryGetProperty("Items", out var all) ? all : default;
        // The SDK also lists a candidate .globalconfig in every folder above the project; only files that exist are applied.
        var analyzerConfigs = Items(items, "GlobalAnalyzerConfigFiles")
            .Select(i => Path.GetFullPath(i.GetProperty("FullPath").GetString()!))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Same identity (file name for AdditionalFiles) in both projects, and for files the same full path.
        var compared = ComparedItems
            .SelectMany(c => Items(items, c.Type)
                .Where(i => string.Equals(Path.GetFileName(i.GetProperty("Identity").GetString()!), c.Identity, StringComparison.OrdinalIgnoreCase))
                .Select(i => c.Type == "AdditionalFiles" ? $"{c.Type}:{Path.GetFullPath(i.GetProperty("FullPath").GetString()!)}" : $"{c.Type}:{c.Identity}"))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new Evaluation(values, analyzerConfigs, compared);
    }

    private static IEnumerable<JsonElement> Items(JsonElement items, string type) =>
        items.ValueKind == JsonValueKind.Object && items.TryGetProperty(type, out var list) ? list.EnumerateArray().ToArray() : [];

    private sealed record Evaluation(IReadOnlyDictionary<string, string> Properties, string[] AnalyzerConfigs, string[] ComparedItems)
    {
        public string Get(string name) => Properties.TryGetValue(name, out var value) ? value : string.Empty;
    }
}
