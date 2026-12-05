using System.Reflection;
using System.Xml.Linq;
using GameServer.Platform.Commands;
using GameServer.TestKit;
using Mono.Cecil;
using NetArchTest.Rules;
using Shouldly;

namespace GameServer.Architecture.Tests;

/// <summary>
/// Slice 013 T032 (FR-010, FR-014): the consumer test kit stays a consumer-referenceable library — no test framework, sample
/// or test project behind it, no host or framework project in front of it, and Platform internals limited to what the
/// command-context double shares with the runner (review rule).
/// </summary>
public sealed class TestKitArchitectureTests
{
    private const string KitProject = "src/GameServer.TestKit/GameServer.TestKit.csproj";

    private static readonly Assembly TestKit = typeof(CommandContextDouble).Assembly;
    private static readonly Assembly Platform = typeof(CommandRunner).Assembly;
    private static readonly Assembly PlatformWeb = typeof(GameServer.Platform.Web.Aggregates.AggregateWireMapperRegistry).Assembly;
    private static readonly string Root = RepositoryRoot();

    /// <summary>
    /// Platform internals the kit may use: the runner's context, the commit rules and the loaded-aggregate constructor; and the
    /// config declaration engine with the registry's required-file lines, so ConfigDeclarationCheck reports the host's lines
    /// (slice 015, FR-018).
    /// </summary>
    private static readonly string[] AllowedInternalTypes =
    [
        "GameServer.Platform.Commands.CommandContext",
        "GameServer.Platform.Commands.CommitRules",
        "GameServer.Platform.Config.ConfigDeclarationRunner",
        "GameServer.Platform.Config.ConfigDeclarationResult",
        "GameServer.Platform.Config.CatalogBinding",

        // The account initializer double (slice 016 T030, FR-017): the writer's view, the receipt builder and its size rule.
        "GameServer.Platform.Commands.InitializerContext",
        "GameServer.Platform.Commands.ReceiptBuilder",
        "GameServer.Platform.Commands.ReceiptInputs",
        "GameServer.Platform.Commands.CommitViolation",
        "GameServer.Platform.Registry.RegisteredAccountInitializer",

        // The compact storage check (slice 019 T035, FR-032; review r1 M6): the round trip shared with the startup check.
        "GameServer.Platform.Aggregates.CompactStorageCheck",
        "GameServer.Platform.Aggregates.CompactStorageFinding",
        "GameServer.Platform.Aggregates.CompactStorageProblem",

        // The member tree of aggregate states and its sample document, shared by the startup checks (hidden members, compact storage)
        // and the kit's wire and storage checks (slice 014 FG-027; moved from GameServer.Platform.Web by slice 019 review r1 M6).
        "GameServer.Platform.Aggregates.StateMembers",
        "GameServer.Platform.Aggregates.StateMember",
        "GameServer.Platform.Aggregates.StateNode",
        "GameServer.Platform.Aggregates.StateLeaf",
        "GameServer.Platform.Aggregates.StateObject",
        "GameServer.Platform.Aggregates.StateNullable",
        "GameServer.Platform.Aggregates.StateCollection",
        "GameServer.Platform.Aggregates.StateDictionary",
        "GameServer.Platform.Aggregates.StateUnfillable",
        "GameServer.Platform.Aggregates.SampleStates",
        "GameServer.Platform.Aggregates.SampleStateDocument",

        // The query context double (slice 020 T030, FR-050): the runner's own context and the delegates it reads through.
        "GameServer.Platform.Queries.QueryContext",
        "GameServer.Platform.Queries.QueryStatusReader",
        "GameServer.Platform.Queries.QueryAggregateReader",

        // Review r1 M1: the double removes hidden members as the runner does and runs the same startup rule.
        "GameServer.Platform.Aggregates.HiddenStateStripper",

        // Slice 026 (FR-070, FR-071, FR-073: internal, not public): the double loads through the runner's read set and split plan and
        // previews with the runner's write planner; CarriedSplit is a parameter of the LoadedAggregate constructor.
        "GameServer.Platform.Aggregates.CarriedSplit",
        "GameServer.Platform.Aggregates.AggregateReadSet",
        "GameServer.Platform.Aggregates.AggregateSplits",
        "GameServer.Platform.Commands.AggregateWriteInput",
        "GameServer.Platform.Commands.AggregateWritePlanner",
        "GameServer.Platform.Commands.PlannedWrite",
        "GameServer.Platform.Commands.SkippedWriteBack",

        // Slice 028 (FR-016): the double gives the runner's context the counterparty view the runner builds.
        "GameServer.Platform.Commands.CounterpartyView",
    ];

    private static readonly string[] AllowedInternalMembers =
    [
        "GameServer.Platform.Aggregates.LoadedAggregate::.ctor",
        "GameServer.Platform.Registry.ModuleRegistry::ValidateConfig",

        // TestGameConfigStatus (slice 015 T071 G2): the status a startup check gets, in the state the host would publish.
        "GameServer.Platform.GameConfigStatus::.ctor",
        "GameServer.Platform.GameConfigStatus::PublishLoaded",
        "GameServer.Platform.GameConfigStatus::PublishFailed",

        // The account initializer double (slice 016 T030): the initializers in run order and the label of their rule lines.
        "GameServer.Platform.Registry.ModuleRegistry::get_AccountInitializers",
        "GameServer.Platform.Commands.AccountCreation::InitializerOperation",

        // QueryCheck (slice 020 T030): the client event codes the runner answers INTERNAL (FR-024, review r1 m1).
        "GameServer.Platform.Queries.QueryRunner::IsClientEventCode",

        // QueryContextDouble (review r1 m2): the startup rules of one query and the server-only refusal of the runner's reader.
        "GameServer.Platform.Registry.ModuleRegistry::QueryFaults",
        "GameServer.Platform.Aggregates.PlayerSnapshotReader::ServerOnlyMessage",

        // Slice 026: the split plan of the double and the split startup lines of AggregateEvolutionCheck.Split (FR-072).
        "GameServer.Platform.Registry.ModuleRegistry::get_Splits",
        "GameServer.Platform.Registry.ModuleRegistry::SplitErrors",
    ];

    /// <summary>
    /// Platform.Web internals the kit may use: the startup-failure marker of LocalFlavorFactory (slice 015). The member tree of
    /// aggregate states moved to GameServer.Platform (slice 019 review r1 M6).
    /// </summary>
    private static readonly string[] AllowedWebInternalTypes =
    [
        // LocalFlavorFactory (slice 015 T071 G3): a startup failure is rethrown to the test instead of exit code 1.
        "GameServer.Platform.Web.Hosting.StartupFailureMode",
    ];

    [Fact]
    public void The_kit_references_no_test_framework_sample_or_test_assembly()
    {
        var references = TestKit.GetReferencedAssemblies().Select(a => a.Name!).ToArray();
        references.ShouldContain(Platform.GetName().Name!, "the reference walk must see a real reference");

        references.Where(IsForbiddenAssembly).ShouldBeEmpty("GameServer.TestKit must not reference xUnit, Shouldly, a sample or a test assembly (FR-010)");
        var result = Types.InAssembly(TestKit).ShouldNot().HaveDependencyOnAny("Xunit", "Shouldly", "Sample", "SampleGame").GetResult();
        result.IsSuccessful.ShouldBeTrue($"Violations: {string.Join(", ", result.FailingTypeNames ?? [])}");

        var project = XDocument.Load(Path.Combine(Root, KitProject));
        project.Descendants("PackageReference").Select(p => (string)p.Attribute("Include")!)
            .Where(name => name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Shouldly", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
            .ShouldBeEmpty("GameServer.TestKit must not force a unit-test framework on the consumer (FR-010)");
        project.Descendants("ProjectReference").Select(p => Normalize((string)p.Attribute("Include")!))
            .Where(path => path.StartsWith("../../tests/", StringComparison.Ordinal)
                || path.StartsWith("../../samples/", StringComparison.Ordinal)
                || path.StartsWith("../../modules/", StringComparison.Ordinal))
            .ShouldBeEmpty("GameServer.TestKit references framework src projects only (FR-010)");
    }

    [Fact]
    public void No_project_outside_tests_references_the_kit()
    {
        var projects = SolutionProjects().Where(p => !p.StartsWith("tests/", StringComparison.Ordinal) && p != KitProject).ToArray();
        projects.ShouldContain("samples/SampleHost/SampleHost.csproj", "the rule must see the sample host");

        var offenders = projects.Where(ReferencesKit).ToArray();

        offenders.ShouldBeEmpty("hosts, framework, module, template and tool projects never reference the test kit (FR-010, FR-014)");
    }

    [Fact]
    public void The_kit_uses_only_the_platform_internals_shared_with_the_runner()
    {
        var used = InternalsUsedByKit(Platform);

        used.ShouldContain(AllowedInternalTypes[0], "the rule must see the kit's use of the runner's context");
        used.ShouldContain(AllowedInternalTypes[1]);
        used.ShouldContain(AllowedInternalTypes[2], "the rule must see the kit's use of the config declaration engine");
        used.ShouldContain(AllowedInternalMembers[0]);
        used.ShouldContain(AllowedInternalMembers[1]);
        used.Where(u => !AllowedInternalTypes.Any(t => u == t || u.StartsWith(t + "::", StringComparison.Ordinal)) && !AllowedInternalMembers.Contains(u))
            .ShouldBeEmpty(
                "GameServer.TestKit may use only CommandContext, CommitRules, the LoadedAggregate constructor, the config declaration " +
                "engine, ModuleRegistry.ValidateConfig, the GameConfigStatus constructor and publish methods, and the account initializer " +
                "view, receipt builder and initializer list, the state member tree with the compact storage check, and the split read set, " +
                "split plan and write planner of GameServer.Platform's " +
                "internals (InternalsVisibleTo for the command-context " +
                "double, FR-025, the config check, FR-018, TestGameConfigStatus, FG-023, and the initializer double, FR-017); anything " +
                "else needs a review and a new entry here");
    }

    [Fact]
    public void The_kit_uses_only_the_login_seams_of_the_identity_internals()
    {
        // Slice 028 FR-084: IdentityTestSeams sets and clears LoginCompletion's two test seams; nothing else of the identity internals.
        var used = InternalsUsedByKit(typeof(GameServer.Modules.Identity.LoginCompletion).Assembly);

        used.ShouldBe(
            [
                "GameServer.Modules.Identity.LoginCompletion::get_AfterMappingRead",
                "GameServer.Modules.Identity.LoginCompletion::get_AfterProfileWritten",
                "GameServer.Modules.Identity.LoginCompletion::set_AfterMappingRead",
                "GameServer.Modules.Identity.LoginCompletion::set_AfterProfileWritten",
            ],
            "GameServer.TestKit may use only the login seams of the identity module's internals (IdentityTestSeams); anything else needs a review");
    }

    [Fact]
    public void The_kit_uses_only_the_startup_failure_marker_of_the_web_platform_internals()
    {
        var used = InternalsUsedByKit(PlatformWeb);

        used.Where(u => !AllowedWebInternalTypes.Any(t => u == t || u.StartsWith(t + "::", StringComparison.Ordinal)))
            .ShouldBeEmpty(
                "GameServer.TestKit may use only the startup-failure marker of GameServer.Platform.Web's internals (LocalFlavorFactory); " +
                "anything else needs a review and a new entry here");
    }

    /// <summary>Non-public types and members of <paramref name="target"/> the kit's IL refers to (type references and member references).</summary>
    private static SortedSet<string> InternalsUsedByKit(Assembly target)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(TestKit.Location)!);
        using var module = ModuleDefinition.ReadModule(TestKit.Location, new ReaderParameters { AssemblyResolver = resolver });
        var platform = target.GetName().Name;
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var reference in module.GetTypeReferences().Where(r => r.Scope.Name == platform))
        {
            if (reference.Resolve() is { } type && !IsVisible(type))
            {
                used.Add(type.FullName);
            }
        }

        foreach (var reference in module.GetMemberReferences().Where(r => r.DeclaringType.GetElementType().Scope.Name == platform))
        {
            var member = (IMemberDefinition?)reference.Resolve();
            var hidden = member switch
            {
                MethodDefinition method => !method.IsPublic && !method.IsFamily && !method.IsFamilyOrAssembly,
                FieldDefinition field => !field.IsPublic && !field.IsFamily && !field.IsFamilyOrAssembly,
                _ => false,
            };
            if (member is not null && (hidden || !IsVisible(member.DeclaringType)))
            {
                used.Add($"{member.DeclaringType.FullName}::{member.Name}");
            }
        }

        return used;
    }

    private static bool IsVisible(TypeDefinition type) =>
        type.IsPublic || (type.IsNestedPublic && IsVisible(type.DeclaringType));

    private static bool IsForbiddenAssembly(string name) =>
        name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Shouldly", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Sample", StringComparison.Ordinal)
        || name.EndsWith("Tests", StringComparison.Ordinal);

    private static IEnumerable<string> SolutionProjects() =>
        XDocument.Load(Path.Combine(Root, "GameServer.slnx")).Descendants("Project").Select(p => Normalize((string)p.Attribute("Path")!));

    private static bool ReferencesKit(string project) =>
        XDocument.Load(Path.Combine(Root, project)).Descendants("ProjectReference")
            .Any(r => Normalize((string)r.Attribute("Include")!).EndsWith("/GameServer.TestKit.csproj", StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string path) => path.Replace('\\', '/');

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
