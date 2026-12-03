extern alias samplehost;

using System.Reflection;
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

    [Theory]
    [MemberData(nameof(Hosts))]
    public void No_host_project_references_the_testing_assembly(string project)
    {
        var text = File.ReadAllText(Path.Combine(RepositoryTooling.Root, project));

        text.ShouldNotContain("GameServer.Platform.Testing");
        text.ShouldContain("GameServer.Platform.LocalStore");
    }

    [Fact]
    public void The_sample_host_binary_loads_the_local_store_and_not_the_testing_assembly()
    {
        var references = typeof(samplehost::Program).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();

        references.ShouldContain("GameServer.Platform.LocalStore");
        references.ShouldNotContain("GameServer.Platform.Testing");
    }

    public static TheoryData<string> Hosts() => [.. HostProjects];
}
