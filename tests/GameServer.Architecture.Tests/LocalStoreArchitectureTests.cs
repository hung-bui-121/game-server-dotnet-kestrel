extern alias samplehost;

using System.Reflection;
using System.Text.Json.Nodes;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Testing;
using Shouldly;

namespace GameServer.Architecture.Tests;

/// <summary>
/// Slice 021 US4 (FG-005, FR-030, FR-031, SC-004): the development stores live in <c>GameServer.Platform.LocalStore</c>, which depends on
/// the platform only; <c>GameServer.Platform.Testing</c> keeps the test doubles; no host project references the testing assembly.
/// </summary>
public sealed class LocalStoreArchitectureTests
{
    private static readonly Assembly LocalStore = typeof(InMemoryDocumentStore).Assembly;
    private static readonly Assembly Testing = typeof(FakeClock).Assembly;

    /// <summary>Production host projects of this repository (the fixture plays a game repository's host).</summary>
    private static readonly string[] HostProjects =
    [
        "samples/SampleHost/SampleHost.csproj",
        "tests/ConsumerFixture/src/Fixture.Host/Fixture.Host.csproj",
    ];

    /// <summary><c>Release</c> or <c>Debug</c>: the configuration this test assembly was built with, which also built the hosts.</summary>
    private static string Configuration =>
        AppContext.BaseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("Release") ? "Release" : "Debug";

    [Fact]
    public void The_local_store_assembly_holds_both_development_stores_and_their_registration()
    {
        LocalStore.GetName().Name.ShouldBe("GameServer.Platform.LocalStore");
        foreach (var type in new[] { typeof(InMemoryDocumentStore), typeof(FileDocumentStore), typeof(InMemoryServiceCollectionExtensions), typeof(FileStoreServiceCollectionExtensions), typeof(FileStoreOptions) })
        {
            type.Assembly.ShouldBe(LocalStore, type.Name);
            type.Namespace.ShouldBe("GameServer.Platform.LocalStore", type.Name);
        }
    }

    [Fact]
    public void The_local_store_depends_on_the_platform_only()
    {
        var framework = LocalStore.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(name => name.StartsWith("GameServer.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

        framework.ShouldBe(["GameServer.Core", "GameServer.Platform"]);
    }

    [Fact]
    public void The_testing_assembly_keeps_test_doubles_only()
    {
        Testing.GetExportedTypes().Select(t => t.Name).Order(StringComparer.Ordinal).ShouldBe([nameof(FakeClock), nameof(InMemoryAnalyticsSink)]);
    }

    /// <summary>
    /// SC-004 on the whole dependency closure: the host's <c>deps.json</c> (what a publish ships) lists the local store and never the
    /// testing assembly or the test kit, whether referenced directly or through <c>GameServer.Hosting</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(Hosts))]
    public void No_host_ships_the_testing_assembly(string project)
    {
        File.ReadAllText(Path.Combine(RepositoryTooling.Root, project)).ShouldNotContain("GameServer.Platform.Testing");
        var folder = Path.GetDirectoryName(Path.Combine(RepositoryTooling.Root, project))!;
        var deps = Path.Combine(folder, "bin", Configuration, "net10.0", Path.GetFileNameWithoutExtension(project) + ".deps.json");
        File.Exists(deps).ShouldBeTrue($"{deps} not found: build the solution in {Configuration} first.");

        var libraries = JsonNode.Parse(File.ReadAllText(deps))!["libraries"]!.AsObject().Select(p => p.Key.Split('/')[0]).ToArray();

        libraries.ShouldContain("GameServer.Platform.LocalStore");
        libraries.ShouldNotContain("GameServer.Platform.Testing");
        libraries.ShouldNotContain("GameServer.TestKit");
    }

    [Fact]
    public void The_sample_host_binary_does_not_reference_the_testing_assembly()
    {
        typeof(samplehost::Program).Assembly.GetReferencedAssemblies().Select(a => a.Name).ShouldNotContain("GameServer.Platform.Testing");
    }

    public static TheoryData<string> Hosts() => [.. HostProjects];
}
