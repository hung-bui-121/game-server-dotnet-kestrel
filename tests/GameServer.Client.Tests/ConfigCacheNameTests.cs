extern alias sdk;

using Shouldly;
using sdk::GameServer.Client;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 015 T071 U1 (T067 finding): <c>UnityConfigCache.Create</c> checks the cache name with one rule on every platform
/// (<see cref="PersistentConfigCache.FolderNameProblem(string)"/>), never with the running platform's invalid file-name characters.
/// </summary>
public sealed class ConfigCacheNameTests
{
    public static TheoryData<string> Accepted => ["local", "live", "localhost-5080", "dev.eu_1", "a", new string('a', 64)];

    public static TheoryData<string> Refused =>
    [
        string.Empty,
        " ",
        ".",
        "..",
        ".cache",
        "live.",
        "Live",
        "localhost:5080",
        "a/b",
        "a\\b",
        "con",
        "NUL",
        "nul.x",
        "com1",
        "lpt9.log",
        new string('a', 65),
        "caf" + (char)0xE9,
        "live ",
        "a" + (char)1,
    ];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void A_portable_name_is_accepted(string name)
    {
        PersistentConfigCache.FolderNameProblem(name).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_name_outside_the_rule_is_refused_with_the_message(string name)
    {
        PersistentConfigCache.FolderNameProblem(name).ShouldBe(
            $"'{name}' is not a valid config cache name. Fix: use 1 to 64 lowercase letters, digits, '.', '_' or '-', not starting or ending " +
            "with '.' and not a Windows device name (con, nul, com1, " + (char)0x2026 + "), for example 'local', 'live' or 'localhost-5080'.");
    }

    /// <summary>Slice 022 FG-032: the pending store's public rule is the same rule with its own kind in the message.</summary>
    [Theory]
    [MemberData(nameof(Refused))]
    public void The_pending_store_rule_refuses_the_same_names_with_its_own_message(string name)
    {
        PersistentPendingCommandStore.FolderNameProblem(name).ShouldBe(
            $"'{name}' is not a valid pending command store name. Fix: use 1 to 64 lowercase letters, digits, '.', '_' or '-', not starting " +
            "or ending with '.' and not a Windows device name (con, nul, com1, " + (char)0x2026 + "), for example 'local', 'live' or 'localhost-5080'.");
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void The_pending_store_rule_accepts_the_same_names(string name) => PersistentPendingCommandStore.FolderNameProblem(name).ShouldBeNull();

    [Fact]
    public void The_length_limit_is_public_and_matches_the_rule()
    {
        PersistentConfigCache.MaxFolderNameLength.ShouldBe(64);
        PersistentConfigCache.FolderNameProblem(new string('a', PersistentConfigCache.MaxFolderNameLength)).ShouldBeNull();
        PersistentConfigCache.FolderNameProblem(new string('a', PersistentConfigCache.MaxFolderNameLength + 1)).ShouldNotBeNull();
    }

    /// <summary>
    /// Slice 022 T031 (FR-021): the Unity factories are compiled only in Unity, so their source is checked: each forwards
    /// <c>NameProblem</c> to its Core rule and builds the <c>ArgumentException</c> of <c>Create</c> from <c>NameProblem</c>.
    /// </summary>
    [Theory]
    [InlineData("UnityConfigCache.cs", "PersistentConfigCache.FolderNameProblem(environmentName)")]
    [InlineData("UnityPendingCommandStore.cs", "PersistentPendingCommandStore.FolderNameProblem(environmentName)")]
    public void The_unity_factories_use_the_public_rule(string file, string rule)
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "sdk", "unity", "com.gameserver.client", "Runtime", "Unity", file));

        source.ShouldContain($"public static string? NameProblem(string environmentName) => {rule};");
        source.ShouldContain("var problem = NameProblem(environmentName);");
        source.ShouldContain("throw new ArgumentException(problem, nameof(environmentName));");
        CountOf(source, "FolderNameProblem(environmentName").ShouldBe(1, "only NameProblem calls the Core rule");
    }

    [Fact]
    public void Device_names_are_refused_only_as_the_part_before_the_first_dot()
    {
        PersistentConfigCache.FolderNameProblem("com10").ShouldBeNull();
        PersistentConfigCache.FolderNameProblem("com0").ShouldBeNull();
        PersistentConfigCache.FolderNameProblem("console").ShouldBeNull();
        PersistentConfigCache.FolderNameProblem("live.con").ShouldBeNull();
        PersistentConfigCache.FolderNameProblem("aux.live").ShouldNotBeNull();
    }

    [Fact]
    public void Null_is_an_argument_null_exception()
    {
        Should.Throw<ArgumentNullException>(() => PersistentConfigCache.FolderNameProblem(null!));
    }

    [Fact]
    public void The_package_runtime_never_consults_the_platforms_invalid_file_name_characters()
    {
        var runtime = Path.Combine(RepositoryRoot(), "sdk", "unity", "com.gameserver.client", "Runtime");
        var sources = Directory.GetFiles(runtime, "*.cs", SearchOption.AllDirectories);

        sources.ShouldNotBeEmpty();
        sources.Where(f => File.ReadAllText(f).Contains("GetInvalidFileNameChars", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(runtime, f))
            .ShouldBeEmpty("the cache-name rule is the same on every platform (U1)");
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GameServer.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("GameServer.slnx not found above " + AppContext.BaseDirectory);
    }
}
