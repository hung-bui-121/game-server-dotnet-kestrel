using GameServer.TestKit;
using Shouldly;

namespace Fixture.Tests;

/// <summary>
/// Slice 021 FR-042 (FG-008): the game repository's <c>global.json</c> is a copy (MSBuild cannot import it), so a game test pins
/// it to its framework checkout with the kit's check, as a game does.
/// </summary>
public sealed class FixtureRepositoryTests
{
    [Fact]
    public void The_game_global_json_pins_the_framework_sdk_and_test_runner()
    {
        var gameRoot = GameRoot();
        var frameworkRoot = Path.GetFullPath(Path.Combine(gameRoot, "..", ".."));

        RepositoryChecks.GlobalJsonMatches(frameworkRoot, gameRoot).ShouldBeEmpty();
    }

    /// <summary>The fixture root (the folder with <c>Directory.Build.props</c> and <c>src/Fixture.Host</c>), above the test binaries.</summary>
    private static string GameRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "Fixture.Host")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Fixture root (src/Fixture.Host) not found above " + AppContext.BaseDirectory);
    }
}
