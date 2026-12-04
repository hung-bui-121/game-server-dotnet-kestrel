using System.Text;
using Shouldly;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>
/// Golden files kept in the source tree (slice 024 FR-012): <see cref="Match"/> compares a value with its committed fixture byte for
/// byte; with <c>UPDATE_GOLDEN=1</c> it writes the fixture instead (run once on the code the fixture pins, then commit it).
/// </summary>
public static class GoldenFiles
{
    public const string UpdateVariable = "UPDATE_GOLDEN";

    /// <summary>Compares <paramref name="actual"/> with the file at <paramref name="repositoryPath"/> (relative to the repository root).</summary>
    public static void Match(string repositoryPath, string actual)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentNullException.ThrowIfNull(actual);
        var path = Path.Combine(RepositoryRoot(), repositoryPath);
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return;
        }

        File.Exists(path).ShouldBeTrue($"Golden file {repositoryPath} is missing. Fix: run the test once with {UpdateVariable}=1 on the pinned code.");
        File.ReadAllText(path, Encoding.UTF8).ShouldBe(actual, $"{repositoryPath} differs from what the code produces now.");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GameServer.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("GameServer.slnx not found above the test output.");
    }
}
