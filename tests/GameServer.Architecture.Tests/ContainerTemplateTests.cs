using System.Text.Json;
using Shouldly;

namespace GameServer.Architecture.Tests;

/// <summary>
/// Slice 021 FR-050, FR-051 (FG-038): the reference container image. No file named <c>Dockerfile</c> within 3 levels of the
/// repository root (a pipeline that runs <c>find . -maxdepth 3 -name Dockerfile</c> in a game checkout would build it), the
/// template's SDK is the one of <c>global.json</c>, and the template keeps the traps measured in a game fixed.
/// </summary>
public sealed class ContainerTemplateTests : IDisposable
{
    private const string Template = "templates/container/host.Dockerfile";
    private const string DockerIgnore = "templates/container/dockerignore";
    private const int MaxDepth = 3;

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "gs-dockerfile-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Fact]
    public void No_file_named_Dockerfile_sits_within_three_levels_of_the_repository_root()
    {
        File.Exists(Path.Combine(RepositoryTooling.Root, Template)).ShouldBeTrue("the template exists under another name");

        Dockerfiles(RepositoryTooling.Root).ShouldBeEmpty(
            "a file named Dockerfile within 3 levels is built by Dockerfile-detecting pipelines of a game checkout; name it <x>.Dockerfile (FR-050)");
    }

    [Fact]
    public void The_dockerfile_search_reports_levels_one_to_three_in_any_case_and_nothing_deeper()
    {
        foreach (var file in new[] { "Dockerfile", "a/dockerfile", "a/b/DOCKERFILE", "a/b/c/Dockerfile", "a/host.Dockerfile", "a/Dockerfile.dev", ".git/x/Dockerfile" })
        {
            var path = Path.Combine(_scratch, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "FROM scratch");
        }

        Dockerfiles(_scratch).ShouldBe(["Dockerfile", "a/b/DOCKERFILE", "a/dockerfile"], ignoreOrder: true);
    }

    [Fact]
    public void The_template_builds_with_the_sdk_of_global_json()
    {
        using var globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryTooling.Root, "global.json")));
        var sdk = globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString();

        var declared = TemplateLines().Where(l => l.StartsWith("ARG SDK_VERSION=", StringComparison.Ordinal)).ToArray();

        declared.ShouldHaveSingleItem($"{Template} declares ARG SDK_VERSION once");
        declared[0].ShouldBe($"ARG SDK_VERSION={sdk}", $"{Template}: the SDK image must be the global.json SDK; change both on an SDK bump (FR-051)");
        TemplateLines().ShouldContain("FROM mcr.microsoft.com/dotnet/sdk:${SDK_VERSION} AS build");
    }

    [Fact]
    public void The_template_keeps_the_measured_traps_fixed()
    {
        var lines = TemplateLines();
        var commands = lines.Where(l => !l.StartsWith('#')).ToArray();

        commands.ShouldContain(l => l.Contains("dotnet publish \"$HOST_PROJECT\" -c Release -o /app", StringComparison.Ordinal));
        commands.ShouldNotContain(l => l.Contains("--no-build", StringComparison.Ordinal) && l.Contains("publish", StringComparison.Ordinal),
            "a --no-build publish after the game solution build fails with MSB3030: the framework projects were built in Debug");
        commands.ShouldContain(l => l.Contains("--check-config", StringComparison.Ordinal), "the image build runs the config check (FG-037)");
        commands.ShouldContain(l => l.Contains("$TEST_FILTER", StringComparison.Ordinal), "the test stage leaves out tests that need .git");
        commands.ShouldContain("FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime", "Ubuntu with tzdata, not -alpine or -noble-chiseled");
        commands.Count(l => l.StartsWith("ARG HOST_ASSEMBLY=", StringComparison.Ordinal)).ShouldBe(2, "an ARG is per stage: build and runtime");
        commands.ShouldContain("USER $APP_UID", "a numeric user, so runAsNonRoot can check it (review m7)");
        commands.ShouldContain("EXPOSE 8080");
        commands.ShouldContain(l => l.StartsWith("ENTRYPOINT", StringComparison.Ordinal) && l.Contains("exec dotnet", StringComparison.Ordinal),
            "dotnet must be PID 1 to receive SIGTERM");
    }

    [Fact]
    public void The_dockerignore_drops_git_and_keeps_every_framework_part_a_game_build_reads()
    {
        var patterns = File.ReadAllLines(Path.Combine(RepositoryTooling.Root, DockerIgnore))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToArray();

        patterns.ShouldContain(".git");
        patterns.ShouldContain("**/.git", "the submodule's .git file");
        patterns.ShouldContain("framework/samples/", "the Unity project of the samples");
        foreach (var kept in new[] { "framework/build", "framework/src", "framework/proto", "framework/sdk", "framework/tools" })
        {
            patterns.ShouldNotContain(p => p.TrimEnd('/') == kept || p.StartsWith(kept + "/", StringComparison.Ordinal), $"{kept} is read by a game build");
        }

        patterns.ShouldNotContain(p => p.StartsWith("framework/", StringComparison.Ordinal) && !p.TrimEnd('/').Contains('/', StringComparison.Ordinal),
            "a framework root file (global.json, Directory.*.props, BannedSymbols.txt) is read by a game build");
    }

    /// <summary>Files named <c>Dockerfile</c> (any case) at levels 1..3 below <paramref name="root"/>, as relative paths; never under <c>.git</c>.</summary>
    private static string[] Dockerfiles(string root)
    {
        var found = new List<string>();
        var level = new List<string> { root };
        for (var depth = 1; depth <= MaxDepth && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var directory in level)
            {
                found.AddRange(Directory.EnumerateFiles(directory)
                    .Where(f => string.Equals(Path.GetFileName(f), "Dockerfile", StringComparison.OrdinalIgnoreCase))
                    .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));

                // Only the folder list of each level, never a recursive walk (samples/ holds a Unity Library folder).
                next.AddRange(Directory.EnumerateDirectories(directory).Where(d => !string.Equals(Path.GetFileName(d), ".git", StringComparison.Ordinal)));
            }

            level = next;
        }

        return [.. found];
    }

    private static string[] TemplateLines() => File.ReadAllLines(Path.Combine(RepositoryTooling.Root, Template)).Select(l => l.Trim()).ToArray();
}
