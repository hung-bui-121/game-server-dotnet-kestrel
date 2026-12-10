using System.Text.RegularExpressions;
using Shouldly;

namespace GameServer.Architecture.Tests;

/// <summary>
/// The naming rule of environment variables (guide environments-and-local-run §2.1): the framework's code, templates, tools and
/// operator documents name variables in upper case with single underscores, never in the old .NET form with a double underscore
/// between the segments. The old form is still read at run time; its tests live under <c>tests/</c>, which is not scanned, and the
/// release notes of earlier versions (<c>docs/releases</c>), <c>specs/</c> and <c>AgentMemories/</c> are history.
/// </summary>
public sealed partial class EnvironmentVariableNameRuleTests
{
    /// <summary>Folders and files that must follow the rule, relative to the repository root.</summary>
    private static readonly string[] Scanned = ["src", "templates", "tools", "docs/guides", "docs/pcr", "README.md", "CHANGELOG.md"];

    /// <summary>Build output and package folders: generated, not written by the framework.</summary>
    private static readonly string[] GeneratedFolders = ["bin", "obj", "node_modules", "dist"];

    /// <summary>
    /// Legitimate uses the pattern would report, as <c>file</c> (relative, <c>/</c>) and the exact text matched; each entry says why.
    /// Empty today: cookie prefixes (<c>__Host-gs_gm</c>) and build stamps (<c>__GM_BUILT_FOR__</c>) start with the underscores
    /// and are not matched at all, and the code that reads the old names builds them from a separator constant.
    /// </summary>
    private static readonly (string File, string Text)[] Allowed = [];

    [Fact]
    public void No_scanned_file_names_a_variable_in_the_old_double_underscore_form()
    {
        var found = new List<string>();
        foreach (var file in Files())
        {
            var relative = Path.GetRelativePath(RepositoryTooling.Root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var index = 0; index < lines.Length; index++)
            {
                foreach (Match match in OldForm().Matches(lines[index]))
                {
                    if (!Allowed.Contains((relative, match.Value)))
                    {
                        found.Add($"{relative}:{index + 1}: {match.Value}");
                    }
                }
            }
        }

        found.ShouldBeEmpty(
            "environment variables are written in upper case with single underscores (Couchbase:Password -> COUCHBASE_PASSWORD); " +
            "use EnvironmentVariableNames.ForKey in code, or add a reasoned entry to Allowed for a text that is not a variable:" +
            Environment.NewLine + string.Join(Environment.NewLine, found));
    }

    [Fact]
    public void The_scan_reads_the_files_it_is_meant_to()
    {
        var files = Files().Select(file => Path.GetRelativePath(RepositoryTooling.Root, file).Replace('\\', '/')).ToList();

        files.ShouldContain("src/GameServer.Platform/Config/EnvironmentVariableNames.cs");
        files.ShouldContain("templates/container/host.Dockerfile");
        files.ShouldContain("tools/local/start-hosts.ps1");
        files.ShouldContain("docs/guides/environments-and-local-run.md");
        files.ShouldContain("docs/pcr/platform.md");
        files.ShouldContain("README.md");
        files.ShouldNotContain(file => file.Contains("/obj/", StringComparison.Ordinal) || file.Contains("/bin/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("set Couchbase__Password first", "Couchbase__Password")]
    [InlineData("`GameServer__Hosting__ForwardedHeaders__KnownNetworks__0`", "GameServer__Hosting__ForwardedHeaders__KnownNetworks__0")]
    [InlineData("COUCHBASE__PASSWORD=x", "COUCHBASE__PASSWORD")]
    [InlineData("the variables Couchbase__* of the script", "Couchbase__")]
    [InlineData("k.StartsWith(\"Couchbase__\")", "Couchbase__")]
    [InlineData("$\"Couchbase__{name}\"", "Couchbase__")]
    public void The_old_form_is_found(string line, string expected) =>
        OldForm().Matches(line).Select(match => match.Value).ShouldBe([expected]);

    [Theory]
    [InlineData("COUCHBASE_PASSWORD and GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0")]
    [InlineData("cookies `__Host-gs_gm` / `__Host-gs_gm_csrf`")]
    [InlineData("the build stamp `__GM_BUILT_FOR__`")]
    [InlineData("private const string OldSeparator = \"__\";")]
    [InlineData("def __init__(self):")]
    [InlineData("snake_case and trailing_ and _leading")]
    public void Names_of_the_rule_cookie_prefixes_and_build_stamps_are_not(string line) =>
        OldForm().IsMatch(line).ShouldBeFalse();

    private static IEnumerable<string> Files()
    {
        foreach (var entry in Scanned)
        {
            var path = Path.Combine(RepositoryTooling.Root, entry);
            if (File.Exists(path))
            {
                yield return path;
                continue;
            }

            Directory.Exists(path).ShouldBeTrue($"{entry} is scanned by the environment variable rule but does not exist");
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var folders = Path.GetRelativePath(path, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!folders.SkipLast(1).Any(folder => GeneratedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)))
                {
                    yield return file;
                }
            }
        }
    }

    /// <summary>
    /// A name of letters and digits directly followed by a double underscore: <c>Couchbase__Password</c>, and the prefix forms
    /// <c>Couchbase__*</c>, <c>"Couchbase__"</c>. A name that starts with an underscore, or continues one, is not a variable.
    /// </summary>
    [GeneratedRegex("(?<![A-Za-z0-9_])[A-Za-z][A-Za-z0-9]*__(?!_)(?:[A-Za-z0-9]+(?:__[A-Za-z0-9]+)*)?", RegexOptions.CultureInvariant)]
    private static partial Regex OldForm();
}
