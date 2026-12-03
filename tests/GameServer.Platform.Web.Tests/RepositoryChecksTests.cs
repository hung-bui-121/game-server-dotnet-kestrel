using GameServer.TestKit;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>Slice 021 FR-042 (FG-008): the kit compares a game's <c>global.json</c> with the framework's, without a test framework.</summary>
public sealed class RepositoryChecksTests : IDisposable
{
    private const string Framework = """
        {
          "sdk": { "version": "10.0.403", "rollForward": "latestPatch" },
          "test": { "runner": "Microsoft.Testing.Platform" }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "gs-repo-checks-" + Guid.NewGuid().ToString("N"));

    private string FrameworkRoot => Path.Combine(_root, "framework");

    private string GameRoot => _root;

    private string GameFile => Path.Combine(GameRoot, "global.json");

    public RepositoryChecksTests()
    {
        Directory.CreateDirectory(FrameworkRoot);
        File.WriteAllText(Path.Combine(FrameworkRoot, "global.json"), Framework);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void A_copy_with_comments_other_formatting_and_game_only_keys_passes()
    {
        File.WriteAllText(GameFile, """
            // copied from framework/global.json
            {
              "msbuild-sdks": { "Game.Sdk": "1.0.0" },
              "test": { "runner": "Microsoft.Testing.Platform" },
              "sdk": { "rollForward": "latestPatch", "version": "10.0.403", },
            }
            """);

        RepositoryChecks.GlobalJsonMatches(FrameworkRoot, GameRoot).ShouldBeEmpty();
    }

    [Fact]
    public void A_different_or_missing_value_is_one_line_each()
    {
        File.WriteAllText(GameFile, """{ "sdk": { "version": "10.0.100", "rollForward": "latestPatch" } }""");

        RepositoryChecks.GlobalJsonMatches(FrameworkRoot, GameRoot).ShouldBe(
        [
            $"[global.json] 'sdk.version' is \"10.0.100\" in {GameFile}; the framework's is \"10.0.403\". Fix: set it to the framework's value.",
            $"[global.json] 'test.runner' is missing in {GameFile}; the framework sets \"Microsoft.Testing.Platform\". Fix: set it to the framework's value.",
        ]);
    }

    [Fact]
    public void A_missing_game_file_says_to_copy_it()
    {
        RepositoryChecks.GlobalJsonMatches(FrameworkRoot, GameRoot)
            .ShouldBe([$"[global.json] {GameFile} not found. Fix: copy the framework's global.json to the game root; global.json cannot be imported."]);
    }

    [Fact]
    public void A_wrong_framework_root_and_invalid_json_are_reported()
    {
        File.WriteAllText(GameFile, "{ \"sdk\": ");
        var wrongRoot = Path.Combine(_root, "not-the-framework");

        var problems = RepositoryChecks.GlobalJsonMatches(wrongRoot, GameRoot);

        problems.Count.ShouldBe(2);
        problems[0].ShouldBe(
            $"[global.json] {Path.Combine(wrongRoot, "global.json")} not found. Fix: pass the framework checkout root (the folder that holds the framework's global.json).");
        problems[1].ShouldStartWith($"[global.json] {GameFile} is not valid JSON: ");
    }

    [Fact]
    public void The_framework_repository_matches_itself()
    {
        var repository = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repository, "GameServer.slnx")))
        {
            repository = Path.GetDirectoryName(repository) ?? throw new InvalidOperationException("GameServer.slnx not found above the test binaries.");
        }

        RepositoryChecks.GlobalJsonMatches(repository, repository).ShouldBeEmpty();
    }
}
