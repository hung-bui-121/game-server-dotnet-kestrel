# Consumer guide — building a game on the framework

> Matches framework v0.8.0 (released 2026-12-05, tag `v0.8.0`; slices 017–024, release notes `docs/releases/v0.8.0.md`,
> short list in `CHANGELOG.md`).

This guide is for a **game repository** that uses this framework as a git submodule (the first consumer is
`zh-pvp-server`). Every code sample below is taken from `tests/ConsumerFixture`, a consumer-shaped repository inside the
framework that is built and tested on every framework build; only the path to the framework changes (the fixture
finds it two folders up, a game finds it in `framework/`). When this guide and the fixture differ, the fixture is right
and this guide has a bug. One known difference is by design: the fixture sits inside the framework tree and inherits the
formatting rules of `framework/.editorconfig` (analyzer severities come from the imported build files, section 2, in both).

Vietnamese pages on the same topics: `docs/guides/module-authoring.md` (writing a module),
`docs/guides/environments-and-local-run.md` (flavors, run-local, request log, versions), `docs/html/02-them-command.html`
(adding a command, with in-repo and consumer-repo variants), `docs/guides/gm-console.md` (GM console: local loop,
configuration, static host).

## 1. Repository layout and submodule

```text
<game>/
  framework/                  # this repository, git submodule pinned to an annotated tag
  src/<Game>/                 # game modules (business + adapters)
  src/<Game>.Host/            # the game's host (entry point)
  tests/<Game>.Tests/         # game tests on the framework test kit
  Directory.Build.props       # imports framework/build/GameServer.Consumer.props (section 2)
  Directory.Packages.props    # imports the framework's package versions (section 2)
  global.json                 # copy of framework/global.json, checked by a test (section 2)
  .editorconfig               # optional: formatting and game-only rules (section 2)
  <Game>.slnx
```

```powershell
git submodule add https://github.com/hung-bui-121/game-server-dotnet-kestrel.git framework
git -C framework checkout v0.8.0
git -C framework describe --tags --exact-match      # must print v0.8.0
git add .gitmodules framework
```

Rules:

- Pin an **annotated tag** (`vX.Y.Z`). Never a branch: no `branch =` line in `.gitmodules`, never
  `git submodule update --remote`. A bare commit only while testing an unreleased framework change locally.
- Never edit or commit files inside `framework/`; framework changes go through the framework repository and a new tag.
- After every `git pull` of the game: `git submodule update --init` (or `git pull --recurse-submodules`).
- A game may live below a folder named `tests`: framework test projects are detected relative to the framework root
  (FG-004 fixed in 0.7.0).

## 2. Build files

**Sealed** (the framework's own files govern framework projects; nothing of the game reaches them):

| File | Why it is sealed |
| --- | --- |
| `framework/Directory.Build.props` | MSBuild stops at the first `Directory.Build.props` found upward |
| `framework/Directory.Build.targets` | exists (behaviour-free) so a game's root `Directory.Build.targets` is never imported by framework projects (FG-003 fixed in 0.7.0) — the game may have its own |
| `framework/Directory.Packages.props` | nearest one for framework projects |
| `framework/.editorconfig` | `root = true`; formatting only since slice 021 |

**Imported by the game** (slice 021, FG-008: nothing to mirror by hand):

| File | What it gives |
| --- | --- |
| `framework/build/GameServer.Consumer.props` | target framework, nullable, implicit usings, language version, warnings as errors, deterministic build, central package management; for test projects the `Xunit` implicit using; for every other project `latest-recommended` analyzers, the banned-API analyzer and `framework/BannedSymbols.txt` (PERF-01, TIME-01) |
| `framework/build/GameServer.Consumer.globalconfig` | the analyzer severities of every project (for example `CA1716` off, so a type named `Step` builds); a global config, so it applies wherever the game repository sits |
| `framework/build/GameServer.Consumer.Tests.globalconfig` | the test-project severities (`CA1707` underscores in test names, `CA1515`, `CA2000`, `xUnit1051` on every `client.GetAsync(...)`) |
| `framework/Directory.Packages.props` | imported by the game's `Directory.Packages.props` (below) |

The framework's own `Directory.Build.props` imports the same `GameServer.Consumer.props`, so framework and game build with the
same settings by construction; `ConsumerBuildSettingsTests` evaluates a framework project and a fixture project of each kind
and fails on any difference, and fails if an analyzer severity appears in an `.editorconfig` section (which a game could not
import).

**Still copied** (cannot be imported):

| File | Rule |
| --- | --- |
| `global.json` | `dotnet` reads the `global.json` of the folder it runs in and above, so the game's copy decides the SDK (and the test runner) for framework projects too. Copy `framework/global.json` and pin it with `RepositoryChecks.GlobalJsonMatches` in a game test (below) |
| `nuget.config` | the NuGet configuration hierarchy of the folder `dotnet` runs in; the framework has none (nuget.org only) |
| `.editorconfig` | optional: formatting rules and game-only analyzer rules. A key set here (`dotnet_diagnostic.<id>.severity`) wins over the framework's global configs for the files it covers |

The game's `Directory.Build.props` (from `tests/ConsumerFixture/Directory.Build.props`; `GameServerRoot` points at the
submodule). The game decides which of its projects are tests (here by name) **before** the import:

```xml
<Project>
  <PropertyGroup>
    <GameServerRoot>$(MSBuildThisFileDirectory)framework/</GameServerRoot>
    <!-- By name, not by path: a game repository may itself sit under a folder named "tests". -->
    <IsTestProject Condition="$(MSBuildProjectName.EndsWith('.Tests'))">true</IsTestProject>
  </PropertyGroup>

  <Import Project="$(GameServerRoot)build/GameServer.Consumer.props" />
</Project>
```

Game-only settings go below the import (a property set after it wins). The `global.json` check, in any game test project
(from `tests/ConsumerFixture/tests/Fixture.Tests/FixtureRepositoryTests.cs`; the kit returns problem lines and needs no test
framework):

```csharp
[Fact]
public void The_game_global_json_pins_the_framework_sdk_and_test_runner()
{
    var gameRoot = GameRoot();                                  // the folder with the game's global.json
    var frameworkRoot = Path.Combine(gameRoot, "framework");    // the fixture: Path.Combine(gameRoot, "..", "..")

    RepositoryChecks.GlobalJsonMatches(frameworkRoot, gameRoot).ShouldBeEmpty();
}
```

Every value of `framework/global.json` (`sdk.version`, `sdk.rollForward`, `test.runner`) must be present and equal in the
game's; keys only the game sets (`msbuild-sdks`) are allowed; comments and trailing commas are accepted. A line reads
`[global.json] 'sdk.version' is "10.0.100" in <game>/global.json; the framework's is "10.0.403". Fix: set it to the framework's value.`

The game's `Directory.Packages.props` imports the framework's versions, so game and framework projects always resolve
the same packages:

```xml
<Project>
  <!-- Package versions of the framework: game and framework projects always resolve the same versions. -->
  <Import Project="$(MSBuildThisFileDirectory)framework/Directory.Packages.props" />
</Project>
```

Game-only packages are added below the import with `<PackageVersion Include="…" Version="…" />`. Never `Include` a
package the framework already pins (NU1506); if a game really must override one, use `<PackageVersion Update="…" />` and
record why. Framework projects never read the game's file: they import the nearest `Directory.Packages.props`, the
framework's own (checked by `BuildSealingTests` with a conflicting file above the framework). A game pin that differs
from the framework's version therefore applies to the game's projects only, and when a game project references a
framework project the restore reports the downgrade as **NU1605** (an error with warnings as errors): expected
behaviour — align the version or drop the pin.

## 3. Project references

Reference framework projects by path through `$(GameServerRoot)`. A game module (from
`tests/ConsumerFixture/src/Fixture.Game/Fixture.Game.csproj`; a two-project module references `GameServer.Core` from its
business project and `GameServer.Platform.Web` from its adapter, see `templates/module/README.md`):

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="$(GameServerRoot)src/GameServer.Platform.Web/GameServer.Platform.Web.csproj" />
  </ItemGroup>
</Project>
```

The host (from `tests/ConsumerFixture/src/Fixture.Host/Fixture.Host.csproj`); `<Version>` is the **game version**
(section 7):

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <Version>1.2.3</Version>
  </PropertyGroup>
  <ItemGroup>
    <!-- Hosting brings Platform.Web, Platform.Couchbase, Platform.LocalStore and Platform.Observability (slice 021). -->
    <ProjectReference Include="$(GameServerRoot)src/GameServer.Hosting/GameServer.Hosting.csproj" />
    <ProjectReference Include="$(GameServerRoot)src/GameServer.Modules.Identity.Adapters/GameServer.Modules.Identity.Adapters.csproj" />
    <ProjectReference Include="$(GameServerRoot)src/GameServer.Modules.Gm.Adapters/GameServer.Modules.Gm.Adapters.csproj" />
    <ProjectReference Include="../Fixture.Game/Fixture.Game.csproj" />
  </ItemGroup>
  <ItemGroup>
    <Content Update="config\**\*" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

Add `GameServer.Modules.Economy.Adapters` or `GameServer.Modules.Iap.Adapters` when the host registers those modules. A host
that composes explicitly (section 4.2) references `GameServer.Platform.Web`, `GameServer.Platform.LocalStore`,
`GameServer.Platform.Couchbase` and `GameServer.Platform.Observability` instead of `GameServer.Hosting`. A host never references
`GameServer.Platform.Testing` (test doubles only; the InMemory and File stores are in `GameServer.Platform.LocalStore` since
slice 021, FG-005). Framework projects keep the framework's build settings and version stamp when built
as project references from the game.

## 4. Host composition

### 4.1 The short form — `GameServerHost` (slice 021, FG-009)

`GameServer.Hosting` composes a host exactly like the framework's `samples/SampleHost/Program.cs`, so a game no longer copies
it. From `tests/ConsumerFixture/src/Fixture.Host/Program.cs`:

```csharp
using Fixture.Game;
using Fixture.Host;
using GameServer.Hosting;
using GameServer.Modules.Gm;
using GameServer.Modules.Identity;
using GameServer.Platform.Web.Requests;

// The host as a game writes it with the framework's hosting helpers (slice 021, FG-009): the flavor is the host environment name,
// appsettings.{Flavor}.json over the shared base; --provision, --export-wire-contract and --check-config are modes of the same binary.
return await GameServerHost.Create(args)
    .AddDevelopmentTools()
    .AddModules(gameServer =>
    {
        gameServer.AddModule<IdentityModule>().AddModule<GmModule>().AddModule<FixtureModule>();
        gameServer.Services.AddSingleton<OutcomeCounts>();
    })
    .ConfigureApp(app =>
    {
        // As a game would: per-request behaviour on the framework's outcome, outside the framework pipeline (FR-084).
        var outcomes = app.Services.GetRequiredService<OutcomeCounts>();
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            await next(context);
            outcomes.Add(context.RequestOutcome().ResultCode!);
        });
    })
    .RunAsync();

/// <summary>Entry point type, exposed for WebApplicationFactory.</summary>
public partial class Program;
```

`RunAsync()` does, in this order, inside one startup-error boundary (a `GameServerStartupException` prints the report on stderr
and returns 1): `GameServerCommandLine.Parse(args)`, `WebApplication.CreateBuilder`, `AddGameServer()`, `AddObservability()`,
`AddAnalyticsFiles()`, `AddGameServerStore()` (`GameServer:Store`: Couchbase / File / InMemory), test authentication (only with
`AddDevelopmentTools`, only in Development/Test), the `AddModules` callbacks, the Dev modules of
`AddDevelopmentTools(dev => dev.AddModule<CheatModule>())` (only where `AllowsDevProfile`), `Build()`, the `ConfigureApp` hooks
(middleware outside the framework pipeline), the `MapEndpoints` hooks (host routes declared in `AddModules` with
`DeclareRoutes`), then `RunGameServerAsync(mode)` (exit codes 0/1/2). The SampleHost with six modules and the cheat module
is 23 lines (`samples/SampleHost/Program.cs`). Every callback also has an overload that receives the `HostMode`
(`AddModules((gameServer, mode) => …)`, `ConfigureApp((app, mode) => …)`, `MapEndpoints((routes, mode) => …)`): the hooks run in
every mode, and `--check-config` / `--export-wire-contract` promise no store, secret or port, so a hook resolves or calls a
store-backed service only when the mode is `HostMode.Serve` or `HostMode.Provision`.

### 4.2 Explicit composition

The helpers are optional. A host that needs another order or another step (a secret provider added to `builder.Configuration`
before `AddGameServer`, no file analytics, a step that needs the mode) composes with the same building blocks, in the order of
`GameServerHost`: `AddGameServerStore()`, then `AddTestAuthenticationWhereAllowed()` (Development/Test only; leave it out when the
game has its own, narrower rule), the modules, then `AddDevModulesWhereAllowed(devModules)` (only where `AllowsDevProfile`). The two
halves are `AddDevelopmentTools(devModules)` split around the modules; use them instead of a hand-written
`if (gameServer.Options.AllowsDevProfile)`:

```csharp
HostMode mode;
WebApplication app;
try
{
    var commandLine = GameServerCommandLine.Parse(args);
    mode = commandLine.Mode;
    var builder = WebApplication.CreateBuilder(commandLine.HostArgs);
    var gameServer = builder.AddGameServer();
    gameServer.AddObservability();
    gameServer.AddAnalyticsFiles();
    gameServer.AddGameServerStore();
    gameServer.AddTestAuthenticationWhereAllowed();                         // Development/Test only
    gameServer.AddModule<IdentityModule>().AddModule<FixtureModule>();
    gameServer.AddDevModulesWhereAllowed(dev => dev.AddModule<CheatModule>()); // only where AllowsDevProfile
    app = builder.Build();
}
catch (GameServerStartupException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return HostExitCodes.InvalidConfiguration;
}

return await app.RunGameServerAsync(mode);
```

### 4.3 Rules of every host

- **Dev (cheat) modules only when the Dev profile is allowed.** Register them with `AddDevelopmentTools(dev => …)` (as SampleHost
  does with `CheatModule`) or, in an explicit composition, `AddDevModulesWhereAllowed(dev => …)` (section 4.2). The Dev profile is allowed in Development/Test and, since slice 021 (FG-039), in
  Staging when the operator sets `GameServer:Staging:AllowCheatModule` to `true`: then every player bearer of that deployment may
  call Dev commands, one startup warning names the switch and each committed Dev command writes a `dev_command` analytics
  record. The switch in Production is a startup fault. Test authentication stays on `AllowsDevelopmentTools` (Development/Test
  only), as do the GM staff seed, the GM OpenAPI page, the fake IAP verifier, the development pepper and the local stores.
  A Dev endpoint or Dev command anywhere the Dev profile is not allowed fails startup with one report line each; a Dev route
  mapped after `UseGameServer` answers 403 `FORBIDDEN` and the runner refuses Dev commands (FG-010).
- **Cheats are Dev commands.** Only a command mapped with `MapDevCommand` (it runs through the command runner) writes the
  `dev_command` audit record; another route marked `AsDevEndpoint()` has no audit, so a cheat that changes player state must be a
  Dev command. Dev endpoints get the Player envelope in every environment: maintenance and minimum-version gate, Player timeout,
  command limiter (slice 021 review). With the Staging switch on, analytics must be active (`AddAnalyticsFiles()` and
  `GameServer:Analytics:Enabled` = `true`), or startup (and `--check-config`) fails with a `[deployment]` line naming the switch.
- Flavor files: `appsettings.json` (shared: `GameServer:GameId`, `GameServer:ConfigPath`) plus one
  `appsettings.{Flavor}.json` per flavor (`Local`, `Dev`, `Beta`, `Uat`, `Live`) with `GameServer:DeploymentEnvironment`,
  `GameServer:EnvironmentId` and `GameServer:Store`. The fixture's `appsettings.Local.json` uses the file store
  (`FileStore:Folder`) and turns the console on (section 8). Details: `docs/guides/environments-and-local-run.md`.
- Game config: the host loads `config/base/*.json` (overlaid by `config/env/{DeploymentEnvironment}/`) from its content
  root (`GameServer:ConfigPath`, default `config`); `config/base/manifest.json` is required even without config files,
  else startup fails with `[config] '…/config/base/manifest.json' not found`. The fixture's
  `config/base/manifest.json` (one file, `notes.json`, which the fixture module lists in `RequiredConfigFiles`):

  ```json
  {
    "label": "fixture-1",
    "files": [
      "notes.json"
    ],
    "clientVisible": []
  }
  ```

  The host project copies the folder to its output (`<Content Update="config\**\*" CopyToOutputDirectory="PreserveNewest" />`,
  section 3), so `LocalFlavorFactory` and `run-local` find it.
- `Properties/launchSettings.json` with a `local` profile: `applicationUrl` (first `http://` URL = port) and
  `environmentVariables.ASPNETCORE_ENVIRONMENT` (= flavor). run-local needs both (section 6).
- A game middleware that needs the request result is registered on `app` before `RunGameServerAsync` (`GameServerHost`:
  `ConfigureApp`), so it wraps the framework pipeline, and reads `HttpContext.RequestOutcome()` after `await next(context)`;
  never parse response bodies.
- **Keep `GameServerCommandLine.Parse(args)` and `app.RunGameServerAsync(mode)`** (`GameServerHost` does both). Besides
  `--provision`, they implement the export mode the Unity code generation runs (`--export-wire-contract <file>`, section 10.3):
  the host builds its composition, writes the route and section catalog and exits without serving, opening the store, loading
  game config or reading a secret; and `--check-config [<path>]` (slice 021, FG-037): the host checks its game config and exits
  0/1 without a store, secrets, endpoints or ports (`docs/guides/environments-and-local-run.md` §6.1, container step in
  `docs/guides/container.md`). A `Program` that calls `app.Run()` itself cannot be used by the generator.
- **Every endpoint is declared** (section 10.1). Module endpoints are declared in `ModuleDescriptor.Routes`. An endpoint the
  host maps itself, outside any module, is declared on the builder before `Build()` and mapped from the declaration:

  ```csharp
  // Before builder.Build() (GameServerHost: inside AddModules):
  gameServer.DeclareRoutes(HostRoutes.Status);

  // After Build(), anywhere before RunGameServerAsync (also after UseGameServer; GameServerHost: inside MapEndpoints):
  app.MapDeclared(HostRoutes.Status, () => Results.Ok()).AsPublicEndpoint(protobuf: false);

  public static class HostRoutes
  {
      public static RouteDeclaration Status { get; } = RouteDeclaration.Get("host.status", "/v1/status", SecurityProfile.Public, RouteSurface.Host);
  }
  ```

  A host route with profile `Public` still needs its template in the operator allowlist `GameServer:PublicEndpointAllowlist`
  (SEC-09); declaring it does not open it. An endpoint that is mapped but not declared fails startup in every environment
  (section 10.2).
- **The assembly name prefix `GameServer.` is reserved for the framework.** The catalog gives every module from an assembly
  named `GameServer.*` the origin `framework`; the generator then leaves its routes and sections out of the game's
  generated files (they belong to the Unity package). Name game assemblies after the game (`ZhPvp.Game`, `Fixture.Game`).
  Host-level routes (`DeclareRoutes`) always have the origin `game`.

## 5. Tests

The test project references the framework **test kit** (`src/GameServer.TestKit`, namespace `GameServer.TestKit`) and the
game projects, and links no file of the framework's `tests/` folder. From
`tests/ConsumerFixture/tests/Fixture.Tests/Fixture.Tests.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="xunit.v3" />
    <PackageReference Include="xunit.runner.visualstudio" PrivateAssets="all" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="Shouldly" />
  </ItemGroup>
  <ItemGroup>
    <!-- The consumer test kit is the only framework reference; Microsoft.AspNetCore.Mvc.Testing flows through it (V4). -->
    <ProjectReference Include="$(GameServerRoot)src/GameServer.TestKit/GameServer.TestKit.csproj" />
    <ProjectReference Include="../../src/Fixture.Game/Fixture.Game.csproj" />
    <ProjectReference Include="../../src/Fixture.Host/Fixture.Host.csproj" />
  </ItemGroup>
</Project>
```

Run a test project with `dotnet test --project <test csproj> -c Release` (the fixture, from `tests/ConsumerFixture`:
`dotnet test --project tests/Fixture.Tests/Fixture.Tests.csproj -c Release`; the mirrored `global.json` selects the
Microsoft.Testing.Platform runner, section 2). The fixture's codegen tests run the built generator of **the same
configuration** (`tools/GameServer.WireGen/bin/<configuration>/net10.0/`), so build it first with that configuration, from
the framework root: `dotnet build tools/GameServer.WireGen -c Release` for the command above (the solution build with
`-c Release` does it too). Without it the test fails with `… GameServer.WireGen.dll is missing. Build the tool with the
configuration of this test run first: dotnet build tools/GameServer.WireGen -c Release …`.

A direct `Microsoft.AspNetCore.Mvc.Testing` reference is not needed (its build targets flow through the kit) but does no
harm. The kit has no test framework dependency; the samples use xUnit v3 and Shouldly. Reference the kit from test
projects only: a host with `GameServer.TestKit` loaded fails startup outside Development/Test (`[deployment] the consumer
test kit (GameServer.TestKit) is loaded in …`), except on the kit's own in-process test server.

Config rules are tested without a host through the kit call `ConfigDeclarationCheck.Check(config, modules)` (section 12.4).
The game's GM contract is tested with the kit call `GmOpenApiSnapshot.DiffAsync(factory.Services, committedPath)` over the
game host, with `committedPath` = the repository root + `docs/api/gm-openapi.json` as an absolute path (a relative path resolves
against the test output folder; section 14.3).

### 5.1 Handler unit test — `CommandContextDouble`

`CommandContextDouble.Create(operation, modules…)` is an `ICommandContext` without host, store or DI. It wraps the
runner's own context, so every access rule (Touches/Reads, state type, claim limit, duplicate claims) throws exactly what
the runner throws. Pass every module whose aggregates the command touches or reads (`new IdentityModule()` for
`profile`). Configure (`AsPlayer`, `AsGm`, `WithActor`, `At`, `WithConfig`, `WithRequestId`/`WithReceiptId`, `Seed`,
`SeedClaim`, `WithCommandSettings`) before the handler runs; read `Writes`/`Written<T>`, `Outbox`, `Claims` afterwards.
`Writes`, `Outbox` and `Claims` are the **handler's buffer for the attempt**: a `Set` of the loaded (seeded or default) state,
or a change set back, is no write, but a handler that writes and then rejects keeps its writes there — the runner commits the
buffer only for an OK outcome without violations. `CheckCommit(outcome)` returns what the runner would refuse at commit, with
the runner's rules and messages; empty = the runner commits. `PreviewCommit(outcome)` / `PreviewCommit(outcome,
encodeResult)` (slice 022, FG-035, FG-036) answers both questions in one record: `Commits`, `Violations` (= `CheckCommit` of
the same overload), the `Writes`, `Outbox` (with the runner's `dev_command` entry of a Dev command) and `Claims` that commit
(empty unless `Commits`), and the sizes the runner stores — `ResultBytes`, `ReceiptBytes` (with the encoder) and `Aggregates`
(`AggregateId`, `DocumentBytes`, `WarnBytes`, `HardBytes` of every written aggregate). Sizes are reported even when a rule is
broken; a rejection has none. Without the encoder the result and receipt limits are not checked: `OutputLimitsChecked` is false and
`Commits` can be true for a command the runner refuses with `COMMAND_OUTPUT_TOO_LARGE` (review r1 m4). The double's own `Outbox` is never changed by a preview:

| Check | Done by the double | Note |
| --- | --- | --- |
| commit code catalogued and HTTP 200 (API-11) | yes | |
| GM command exactly one audit, others none (SEC-14) | yes | |
| written aggregate within its `HardBytes` (runner: `AGGREGATE_TOO_LARGE`, nothing commits) | yes (size: `PreviewCommit(...).Aggregates`) | the runner's envelope `{schemaVersion, rev, updatedAtUtc, state}` (slice 019: no game, environment, player or aggregate id, so the measure does not depend on them) in the aggregate's state format |
| result within `ResultCompactMaxBytes` (CMD-03, runner: `COMMAND_OUTPUT_TOO_LARGE`, part `result`, nothing commits) | only `CheckCommit(outcome, encodeResult)` / `PreviewCommit(outcome, encodeResult)` (size: `ResultBytes`) | pass the endpoint's encoding, e.g. `r => ToWire((MyResult)r).ToByteArray()`; limits = framework defaults or `WithCommandSettings(...)` |
| receipt within `ReceiptMaxBytes` (CMD-03, runner: `COMMAND_OUTPUT_TOO_LARGE`, part `receipt`, nothing commits) | only `CheckCommit(outcome, encodeResult)` (0.7.0, FG-016) / `PreviewCommit(outcome, encodeResult)` (size: `ReceiptBytes`) | measured with the runner's own receipt builder from the configured actor, request id, receipt id, config, `At`, seeded revisions (`Seed(id, state, rev)`), claims and outbox; the request body hash is a 64-character placeholder (same length as the runner's); section 13.4 |
| Touches/Reads, state type, claim limits | while the handler runs | the shared context throws, before any commit check |

From `tests/ConsumerFixture/tests/Fixture.Tests/SaveNoteHandlerTests.cs`:

```csharp
using Fixture.Game;
using GameServer.Config;
using GameServer.Modules.Identity;
using GameServer.TestKit;
using Shouldly;

private static readonly IGameConfig Rules =
    TestGameConfig.FromJson(new Dictionary<string, string> { [FixtureModuleDefinition.RulesFile] = "{\"maxLength\":10}" }, "fixture-test");

private static CommandContextDouble Context() =>
    CommandContextDouble.Create(SaveNoteHandler.Operation, new IdentityModule(), new FixtureModule()).AsPlayer("p_1").WithConfig(Rules);

[Fact]
public async Task Save_replaces_the_note_and_the_runner_would_commit_it()
{
    var context = Context().Seed(FixtureModuleDefinition.NotesAggregate, new NotesState { Text = "old", Saves = 1 });

    var outcome = await new SaveNoteHandler().HandleAsync(new SaveNote("new"), context);

    context.CheckCommit(outcome).ShouldBeEmpty();
    outcome.Result.ShouldBe(new SaveNoteResult("new", 2));
    context.Written<NotesState>(FixtureModuleDefinition.NotesAggregate).ShouldBe(new NotesState { Text = "new", Saves = 2 });
    context.Outbox.ShouldBeEmpty();
}
```

A rejection is the handler's `CommandOutcome<T>.Error` (the declared `ErrorCode` instance), not a `Code` string: the
string (`"FIXTURE_TOO_LONG"`) exists only on the wire, in `CommandResponse.Code`. A rejected outcome commits nothing; assert it
on the preview, not on `context.Writes` (a handler that grants and then rejects still holds the grant in `Writes`, slice 022
FG-036; same file):

```csharp
[Fact]
public async Task A_note_that_is_too_long_is_rejected_and_commits_nothing()
{
    var context = Context();

    var outcome = await new SaveNoteHandler().HandleAsync(new SaveNote("far too long"), context);

    outcome.IsOk.ShouldBeFalse();
    outcome.Error.ShouldBe(FixtureErrors.TooLong);
    var preview = context.PreviewCommit(outcome);
    preview.Commits.ShouldBeFalse();
    preview.Writes.ShouldBeEmpty();
    preview.Outbox.ShouldBeEmpty();
    preview.Claims.ShouldBeEmpty();
}
```

Time: `ICommandContext.Now` is a `DateTimeOffset`, the server time fixed for the attempt (read it instead of
`DateTime.UtcNow` in a handler). The double starts at `2026-01-01T00:00:00Z`; set another instant with
`At(DateTimeOffset now)` (returns the double, so it chains:
`Context().At(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero))`).

`TestGameConfig`: `Empty`, `FromJson(files, label)` and `FromDirectory(configRoot, deploymentEnvironment)` (the host
loader itself, same `ConfigVersion`).

An account initializer has its own double, `CommandContextDouble.ForAccountInitializer(name, modules…)` with
`CheckAccountCreation()` and `PreviewAccountCreation()` (section 13.2).

**A scoped command (slice 024).** A command registered with `.ScopedBy<TScope>()` loads only the aggregates its request needs (PCR
platform §2). The double has no DI to build the scope resolver, so without a scope it runs on the bound (`Descriptor` =
`BoundDescriptor`, the registration's descriptor) — the runner would narrow it. Give it the request's scope:

- `WithScope(new CommandScope(Touches: [...], Reads: [...]))` — checked at once with the runner's rule; a scope outside the bound
  throws `InvalidOperationException` with the runner's line (`Command {op} scope from {type} is outside its declared bound: … Fix: …`).
- `WithScopeOf(resolver, request)` — the resolver runs when the double freezes (its first context call), with the config set by
  `WithConfig` at that time, exactly once (as the runner runs it once per execution); `IapPurchaseScope` is public for this.

Then `Get`/`Set` outside the scope throw the runner's DAT-11/DAT-09 messages (they name the scope and the bound), a `Seed` of an
aggregate outside the scope is not loaded, and `Descriptor`, `CheckCommit`, `PreviewCommit` and `ReceiptBytes` follow the scope's
Touches (receipt parity with the host: `CommandContextDoubleScopeTests`). An account initializer double has no scope.

**An old document or a split (slice 026).** `Seed<TState>` seeds a current state. To test what a player stored at an older
version or before a split sees, seed the stored envelope: `SeedDocument(aggregateId, schemaVersion, state, rev = 1, splits = null)`
(a `JsonObject` state as the store holds it; `splits` for a source that carries entries). The double loads it like the host — the
upgraders run, an absent split target reads its split state from its seeded source, a document the host cannot read throws the
host's exception at the first call — and `PreviewCommit` plans the host's writes: the handler's changes, the write-backs (section
19.1) and the carried entries, with the same receipt size. `SeedDocument` accepts an aggregate of Touches or Reads, the split source
of one of them, or a split target of a Touches source; another id throws and names the allowed ones. `Presence(id)` answers like the
host (`AggregatePresence(Exists, Rev, FromSplit)`; `Seed` = exists at rev 1); `WithAggregateSettings(...)` turns write-back off for
a test. `AggregateEvolutionCheck.Split(...)` previews one stored source document split into its targets (section 20.2).

### 5.2 The game host on its real local flavor — `LocalFlavorFactory<Program>`

`LocalFlavorFactory<TEntryPoint>` is a `WebApplicationFactory` that runs the host with its own `appsettings.Local.json`
and redirects everything with side effects into one temporary root per factory (`Root` with `data/`, `analytics/`,
`logs/`; deleted on dispose unless `LocalFlavorOptions.Folder` is given). From
`tests/ConsumerFixture/tests/Fixture.Tests/FixtureHostSmokeTests.cs` (shortened; `Program` is the host's entry point type,
`public partial class Program;`):

```csharp
using System.Net;
using Fixture.Game;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using Google.Protobuf.WellKnownTypes;

await using (var factory = new LocalFlavorFactory<Program>())
{
    var client = factory.CreateClient();
    (await client.GetAsync("/health/ready")).StatusCode.ShouldBe(HttpStatusCode.OK);

    var login = await client.LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
    var player = factory.CreateClient();
    player.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login.SessionToken);
    var response = await player.PostProtobufAsync(FixtureModule.SaveRoute, new StringValue { Value = "hello" }, ProtobufHttp.NewRequestId());
    var command = await response.ReadProtobufAsync<CommandResponse>();

    command.Code.ShouldBe("OK");
}
```

`CommandResponse` (`GameServer.Protocol.Core.V1`, from `core.proto`): `Code` (`"OK"` or the business code), `CodeNumber`,
`ReceiptId` (empty on a rejection), `Updates` (repeated `SectionUpdate`), `Result` (the bytes of the command's result
message: `StringValue.Parser.ParseFrom(command.Result)`), `ConfigVersion`, `ServerTimeUtcMs`, `Replayed`. A `SectionUpdate`
carries `Id`, `BaseRev`, `NewRev`, `Payload` and `Full` directly (no nested section): `command.Updates[0].NewRev`,
`Wire.CardState.Parser.ParseFrom(command.Updates[0].Payload)`. Only aggregates the command changed are in `Updates`.

The settings the factory applies (`LocalFlavorSettings.Keys`; overrides through `LocalFlavorOptions.Settings`, services
through `LocalFlavorOptions.Services`, the sweeper through `LocalFlavorOptions.OutboxSweeper`):

| Key | Value |
| --- | --- |
| `FileStore:Folder` | `{Root}/data` (`factory.DataFolder`) |
| `GameServer:Outbox:SweeperEnabled` | `false` |
| `GameServer:Jobs:Enabled` | `false` |
| `GameServer:Hosting:DrainDelaySeconds` | `0` |
| `GameServer:Analytics:Directory` | `{Root}/analytics` (`factory.AnalyticsFolder`) |
| `Observability:InstanceId` | `lf-{8 hex}`, unique per factory (`factory.InstanceId`) |
| `Observability:Logging:Directory` | `{Root}/logs` (`factory.LogFolder`) |
| `Observability:Logging:Console:Enabled` | `false` (tests do not print) |

Rule: a framework setting that writes to disk, starts background work or writes to the console joins this list in the
slice that introduces it, so a game never copies settings by hand. Game settings with side effects go into the game's own
`LocalFlavorOptions.Settings`.

A startup failure throws `GameServerStartupException` from `StartServer()`/`CreateClient()` with the report as `Violations`
(the real host prints it and exits 1). Disposing a factory whose start failed does not throw and still deletes its root.

### 5.3 In-process host with chosen modules — `TestHost`

`TestHost.StartAsync(modules: …, settings: …, config: …)` builds a host on TestServer with the in-memory store, a fake clock
(`host.Clock`), test authentication (`host.PlayerClient(id)`, `host.GmClient(staff, permissions…)`), an in-memory analytics
sink (`host.Analytics`) and captured logs (`host.Logs`, structured `host.LogEntries`). Defaults: Identity only and an empty
game config. `storeKind: TestStoreKind.File` (or `GAMESERVER_TEST_STORE=File`) runs on a temporary file store.

**Snapshots that mix two commits (slice 022, FG-031).** The local store (in-memory and file) reads every key of one snapshot,
login or replay refresh **atomically**; Couchbase reads the keys in parallel, each section consistent at its own `rev`, so a
command committing during the read gives a snapshot whose sections come from two commits. The local store reproduces that only
when a test asks: `host.Store.Faults.InterleaveNextGetMany(afterKeys, action, collection)` makes the next non-transactional
multi-key read of more than `afterKeys` keys (with a key in `collection` when set) read its first `afterKeys` keys, await
`action`, then read the rest. One-shot, in order; transactional reads and single-key reads never take it. From
`tests/GameServer.Platform.Web.Tests/SnapshotInterleaveHttpTests.cs` (sections read in the requested order, `inventory` then
`wallet`):

```csharp
host.Store.Faults.InterleaveNextGetMany(
    1,
    async () => (await player.BuyAsync("potion_pack", 1)).Code.ShouldBe("OK"),
    collection: "pa_" + EconomyAggregates.Wallet);
var skewed = await SnapshotAsync(player);   // inventory from before the buy, wallet from after it
```

The Unity SDK never moves a section back (`Set` stores a snapshot copy only when its `rev` is at least the local one), so the
command's update and a skewed snapshot end at the newest revisions in either order; do not derive one section from another of
the same snapshot.

**Receipts read right after a command (after `v0.8.1`).** A command whose receipt has **no** outbox entries may be answered
before its receipt is finished (the relay fields removed and the expiry set): `GameServer:Outbox:FinishQueueCapacity`, unset =
2048 on Couchbase and 0 (finish before answering) on the in-memory and file stores. `TestHost` and `LocalFlavorFactory` run on the
local stores, so their tests see the finished receipt as before. A game's own test host **on Couchbase** that reads the receipt
document right after the response finds it still pending (`outboxPending: true`, no expiry) for a moment: set
`GameServer:Outbox:FinishQueueCapacity` to `0` in that host's settings, or wait for
`host.Services.GetRequiredService<ReceiptFinisher>().FlushAsync(cancellationToken)` (`GameServer.Platform.Outbox`) before
asserting. A receipt **with** entries is relayed before the answer on every store, so projections and analytics records of the
command are asserted as before. Replay and the receipt lookup route do not depend on the finish.

### 5.4 The request outcome in tests

The fixture's middleware (section 4) counts `HttpContext.RequestOutcome().ResultCode` per code; its smoke test reads the
counts after each response returned (`OutcomeCounts`), e.g. `OK` for the save and `NOT_FOUND` for an unknown route — the
codes the client received. In a `TestHost`, the request event itself is a `LogEntries` entry of category
`GameServer.Requests` (event id 1) with `ResultCode`, `Status`, `Operation`, `Replayed`, `NotModified`, `RouteName` (the
catalog name of the matched route; also `HttpContext.RequestOutcome().RouteName`).

### 5.5 Wire-mapper conformance — `WireConformance`

A wire mapper that forgets a state member sends a default value to Unity without any error. The kit's conformance check
proves that every client-visible aggregate's mapper carries every persisted member that is not declared hidden, and that
every proto field it sets is not left at its default. It needs no host, no store and no test framework. From
`tests/ConsumerFixture/tests/Fixture.Tests/FixtureConformanceTests.cs`:

```csharp
[Fact]
public void The_game_and_framework_mappers_pass()
{
    var report = WireConformance.CheckModules([new IdentityModule(), new FixtureModule()]);

    report.CheckedAggregates.ShouldBe([FixtureModuleDefinition.CardAggregate, IdentityAggregates.Profile]);
    report.ThrowIfFailed();
}
```

- `WireConformance.CheckModules(modules, options?)` runs each module's `ConfigureServices` against a bare service collection
  and checks every client-visible aggregate the modules declare. Pass the framework modules whose sections the game
  sends too (`IdentityModule`, `EconomyModule`). `Check(module, aggregateId, options?)` checks one aggregate;
  `CheckAll(services, options?)` checks every client-visible aggregate of a built composition (`factory.Services` of a
  `LocalFlavorFactory`, `TestHost.BuildApp(...).Services`). `Check` and `CheckModules` see the mappers the modules
  register; only `CheckAll` sees a host's `ConfigureExtensions(e => e.ReplaceWireMapper(…))` override (section 10.2).
- When a test is needed: one `CheckModules` test per game covers every client-visible aggregate its modules declare, so a
  new command whose mapper and state are unchanged needs nothing new (the existing test still passes). Rerun it, and
  extend its expected `CheckedAggregates`, when a module adds a client-visible aggregate or changes a state type or its
  mapper. A state that only a command produces (values the default sample does not reach) is checked with
  `WithSampleState` (below).
- `ThrowIfFailed()` throws `WireConformanceException` with one line per finding:
  `[aggregate {id}] {problem}: {path} — {fix}`. `report.Findings` lists them as data (`AggregateId`, `Problem`, `Path`,
  `Message`); `report.Passed` is true when there is none.
- How it works: the kit builds a sample state from the JSON contract (`GameServerJson.Options`) of the aggregate's state
  type (a mapper typed on a base class is still checked for the derived members), maps it, and parses the wire bytes. A proto field still at its default is `FieldAtDefault` (proto field path, e.g.
  `slots.unlock_end_utc_ms`). Then it changes one state member at a time; when the wire message does not change, the
  member is `MemberNotOnWire` (C# member path, e.g. `Slots.UnlockEndUtc`), unless it is declared hidden. A hidden member
  that does change the wire is `HiddenMemberOnWire`.
- Sample and change per member type:

  | Member type | Sample | Change |
  | --- | --- | --- |
  | integer types | `n` (ordinal of the member) | `+1` |
  | `float`, `double`, `decimal` | `n + 0.5` | `+1` |
  | `bool` | `true` | `false` |
  | `string` | `"s{n}"` | `+ "x"` |
  | enum | the defined values other than 0 in turn, one per element of a list (the first one outside a list) | another value, not the one the same member has in the other element |
  | `DateTimeOffset`, `DateTime` (UTC) | `2026-01-02T03:04:05.006Z` + `n` minutes | `+1 s` (survives a millisecond wire field) |
  | `TimeSpan` | `n` s | `+1 s` |
  | `Guid` | deterministic from `n` | another deterministic value |
  | `byte[]` | `[n]` | `[n, 1]` |
  | `T?` | sample of `T` | change of `T` |
  | list / collection | two elements | the first and the last element's members, one at a time (a mapper that keeps only one end, `.First()`, `Take(1)`, `.Last()` or `Skip(1)`, is `MemberNotOnWire`) |
  | dictionary | two entries (`"k{n}"`, `n`, enum or `Guid` key; an enum with a single non-zero value gives one entry) | the first and the last entry's key, then its value's members |
  | anything else (`object`, `JsonNode`, an interface) | none: `MemberNotFillable` | — |

- `WireConformanceOptions`: `WithMemberValue(aggregateId, memberPath, value)` supplies the sample for a member the kit
  cannot fill (`MemberNotFillable`; that member is then not changed); `WithSampleState(aggregateId, state)` uses your own
  state as the sample (the changes still apply to it; give its collections two elements, since the first and the last are changed).
  Each `With*` returns the options, so they chain. Pass the options as the last argument of `Check*` (from
  `FixtureConformanceTests.cs`):

  ```csharp
  var options = new WireConformanceOptions()
      .WithSampleState(FixtureModuleDefinition.CardAggregate, new CardState
      {
          Title = "after save",
          Counts = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 },
          Slots = [new CardSlot("sword", DateTimeOffset.UnixEpoch.AddDays(1)), new CardSlot("shield", DateTimeOffset.UnixEpoch.AddDays(2))],
          Nickname = "n",
          UpdatedUtc = DateTimeOffset.UnixEpoch.AddDays(3),
          InternalNote = "kept on the server",
      });

  WireConformance.CheckModules([new IdentityModule(), new FixtureModule()], options).ThrowIfFailed();
  ```
- Other problems: `SampleNotSerializable` (the sample does not deserialize into the state type, or the mapper throws),
  `UntypedMapper` (registered with the obsolete one-type `AddAggregateWireMapper<TState>`, section 10.2), `NoMapper` (a
  client-visible aggregate without a mapper).
- Fix a finding in the mapper, or declare at the registration what the server keeps on purpose (section 10.2):
  `o.Hidden("ActiveBattle.ConfigVersion")` for a state member, `o.MayStayDefault("mode")` for a proto field whose
  meaningful value is its default (an enum zero).

## 6. Local run

Run the game host with the framework's script (no copy in the game):

```powershell
framework/tools/local/run-local.ps1 -HostProject src/ZhPvp.Host -LaunchProfile local -Name "ZhPvp"
```

```bash
framework/tools/local/run-local.sh --host-project src/ZhPvp.Host --launch-profile local --name "ZhPvp"
```

- `-HostProject` / `--host-project`: the host project file or its folder (relative to the current directory). Default
  without it: the framework's SampleHost.
- `-LaunchProfile` / `--launch-profile` (default `local`): flavor = the profile's `ASPNETCORE_ENVIRONMENT`, port = its
  first `http://` URL (none → 5080 with a note). `-Port`, `-Reset` (empties only the host's `FileStore:Folder` after
  locking it), `-Lan` as for the sample.
- `-Name` / `--name`: banner title (default: the project name).
- The script reads the host's `Properties/launchSettings.json`, `appsettings.json` + `appsettings.{flavor}.json` and
  environment variables (data and log folder) and the nearest `global.json`; it never writes into the game repository.
- Exit codes: 0 graceful stop, 2 invalid argument or host input (message names the fix), 3 SDK, 4 port busy, 5 build,
  6 host exited before ready, 7 not ready in time (tail of the newest log file). A game wrapper may add its own codes
  (≥ 8) for game-only checks and must pass the framework codes through.

Contract: `specs/013-consumer-readiness/contracts/run-local-cli.md`.

## 7. Versions

- Framework: `GameServerVersion.Framework` (`0.8.0`) and `GameServerVersion.FrameworkInformational` (`0.8.0+{git sha}`),
  stamped into every framework assembly from the framework's `Directory.Build.props`, also when built as project
  references from the game. The Unity package `com.gameserver.client` has the same version.
- Game: the host's `<Version>`; read it with `GameServerVersion.InformationalOf(assembly)` or from
  `GameServerRuntimeInfo.GameVersion`.
- `GameServerRuntimeInfo` (DI singleton, also `GameServerBuilder.Runtime`): game id, environment id, deployment
  environment, instance id, game assembly, game version, framework version.
- The framework logs one Information line at startup (category `GameServer.Startup`):
  `Starting fixture 1.2.3+… on framework 0.8.0+…: environment local (Development), instance lf-1a2b3c4d.` A game does not
  log its own version line.
- Telemetry resource: `service.version` = game version, `gameserver.framework.version` = framework version.
- GM `GET /gm/v1/ops/version` (permission `ops.read`) returns the five values of the instance; public endpoints and health
  probes never show a version.
- A game that checks "checked-out framework tag = pinned tag" can compare its pinned tag with `v` +
  `GameServerVersion.Framework`. The framework tags `v{GameServerFrameworkVersion}`.

From `tests/ConsumerFixture/tests/Fixture.Tests/FixtureVersionTests.cs`:

```csharp
var runtime = factory.Services.GetRequiredService<GameServerRuntimeInfo>();

runtime.GameAssembly.ShouldBe("Fixture.Host");
runtime.GameVersion.ShouldStartWith("1.2.3");
runtime.FrameworkVersion.ShouldBe(GameServerVersion.FrameworkInformational);
```

## 8. Request log and console

The framework writes one structured event per HTTP request (category `GameServer.Requests`; never for `/health/live` and
`/health/ready`): method, route template, profile, operation, actor, request id, trace id, status, result code (what the
client received), replayed, not-modified, aborted, duration — never bodies, query strings, headers, cookies, tokens or IPs.

| Flavor | Request event | Console |
| --- | --- | --- |
| Development (`local`, `dev`) and test hosts | on (`GameServer:RequestLog:Enabled` unset) | set `Observability:Logging:Console:Enabled: true` in the game's `appsettings.Local.json` (and `Dev`); `LocalFlavorSettings` forces it off in tests |
| Staging (`beta`, `uat`), Production (`live`) | off unless `GameServer:RequestLog:Enabled=true` (startup Warning with the volume estimate) | off |

- `GameServer:RequestLog:ExcludedPaths`: more paths never logged (segment prefix, case-insensitive).
- `Observability:Logging:Console:MinimumLevel` (`Information`), `Observability:Logging:Console:BufferSize` (1 000): the
  console has its own bounded queue that drops (counted in `log_dropped_total{sink="console"}`, apart from the file's
  `sink="file"`) and never blocks a request. Control characters in console values become `?` (no terminal escapes).
- Unmatched requests (404, 405) log only the first path segment: `GET /api/...`, never the rest of the path.
- Volume: ~300–400 B per event in the file (≈ 13–17 GB per instance per day at 500 requests/s); before enabling it in
  Staging/Production raise the file limits or ship logs (`docs/guides/environments-and-local-run.md` §8).
- `IRequestOutcomeFeature` (`HttpContext.RequestOutcome()`, namespace `GameServer.Platform.Web.Requests`): set by the
  framework for every response it writes; after the framework pipeline (a middleware placed before `UseGameServer`, after
  `await next()`) every member is final and `ResultCode` is never null (`OK`, business code at HTTP 200, error code,
  `ABORTED`, `HTTP_{status}`). A game endpoint may set `ResultCode`/flags for its own responses.

Contract: `docs/pcr/platform.md` §13.

## 9. Error codes

| Range | Owner |
| --- | --- |
| 0–999 | framework core |
| 10000–10099, 11000–11099, 12000–12099, 13000–13099, 14000–14099, 40000–40099 | framework modules and samples (`sample.counter`, `economy`, `iap`, `gm`, `identity`, `sample.game`; `docs/pcr/platform.md` §8) |
| **50000–89999** | **game modules** (`ErrorCodeBands.GameStart`–`GameEnd`) |
| 90000–99999 | framework territory (`ErrorCodeBands.FrameworkReservedStart`–`FrameworkReservedEnd`; the module template's example 90000–90099) |

Each game module picks its own sub-range inside 50000–89999 (the fixture: 50000–50099). The framework never puts a code
in the game band (architecture test), so a framework bump cannot collide with game codes. Overlapping ranges or duplicate
names/numbers between registered modules fail startup.

**What a code says about a commit (slice 022, FG-034).** SDK `ErrorCodes.IsDefinitelyNotCommitted(code)` is `true` only for
codes whose server paths answer an attempt before or instead of any commit for it; every other code (including one a newer
server adds) is unknown. That is the meaning of **one attempt**. A thrown error covers the **whole SDK call** (every attempt the
SDK sent with the same request id, review r1 C1): `GameServerError.IsDefinitelyNotCommitted` is true only when the code is on
that list **and** no earlier attempt of the call got no answer or an unknown-outcome answer (`COMMIT_UNKNOWN_RETRY`,
`REQUEST_TIMEOUT`, a proxy's 502); `GameServerError.EarlierAttemptMayHaveCommitted` tells which. Example: a command's first attempt
commits but the answer is lost, the retry hits `MAINTENANCE` — the error is `MAINTENANCE` with `IsDefinitelyNotCommitted` false,
and the pending entry (section 13.5) stays so a resend with the same id replays the commit. A resend of a pending entry
(`ResendPendingAsync`), or `SendCommandAsync` with a caller-owned id still in the pending store, starts uncertain (review r2 C1):
the entry exists because an earlier call — maybe in an earlier app run — left its outcome unknown, so even its first attempt
cannot prove nothing committed, and a final answer keeps the entry. Logins never retry such attempts, so for a login the code's
meaning is the call's. A call made earlier by the game whose id is no longer in the pending store (for example a deletion
answered `ACCOUNT_DELETED` because a previous call committed it) is not covered.

| Framework code | HTTP | Retryable | Committed by this attempt |
| --- | --- | --- | --- |
| `OK` | 200 | — | yes |
| `BAD_REQUEST`, `UNAUTHENTICATED`, `FORBIDDEN`, `NOT_FOUND`, `METHOD_NOT_ALLOWED`, `PAYLOAD_TOO_LARGE`, `UNSUPPORTED_MEDIA_TYPE` | 400, 401, 403, 404, 405, 413, 415 | no | no |
| `RATE_LIMITED` | 429 | yes | no |
| `MAINTENANCE`, `UPDATE_REQUIRED` | 503, 426 | yes (SDK raises the event, no retry), no | no |
| `IDEMPOTENCY_PAYLOAD_MISMATCH` | 409 | no | no (the first use of the id may have) |
| `CONCURRENT_UPDATE` | 409 | yes | no (login: the identity mapping may exist, a retry reuses it) |
| `ACCOUNT_SUSPENDED`, `ACCOUNT_DELETED`, `SESSION_REPLACED`, `IDENTITY_CONFLICT`, `SWITCH_ACCOUNT`, `CSRF_FAILED` | 403, 401, 401, 409, 409, 403 | no | no |
| `IDENTITY_PROOF_INVALID`, `PROVIDER_UNAVAILABLE` (identity) | 401, 503 | no, yes | no |
| `STORE_UNAVAILABLE` (iap) | 503 | yes | no (receipt verification runs before the command) |
| `PURCHASE_PARKED` (iap, slice 023) | 200 (business) | no | **yes** (paid and kept in section `iap`: acknowledge, section 17) |
| `PRODUCT_NOT_CONFIGURED` (iap, slice 023) | 200 (business) | no | no (do not acknowledge) |
| `ALREADY_GRANTED` (economy; iap purchase) | 200 (business) | no | no (an earlier claim was kept: acknowledge an IAP purchase; iap: `details.granted_to`) |
| `RESOURCE_RETIRED` (economy, slice 027) | 200 (business) | no | no (a grant of a retired resource; section 19.5) |
| `PURCHASE_ACCOUNT_MISMATCH` (iap, slice 023, `Iap:AccountBinding=IfPresent`) | 200 (business) | no | no (do not acknowledge) |
| `AGGREGATE_VERSION_AHEAD`, `AGGREGATE_UNREADABLE` | 503, 500 | yes, no | no (refused before the handler) |
| `AGGREGATE_TOO_LARGE`, `COMMAND_OUTPUT_TOO_LARGE` | 200 (business) | no | no |
| `COMMIT_UNKNOWN_RETRY` | 503 | yes | **unknown** |
| `INTERNAL` | 500 | no | **unknown** (a failure after the commit) |
| `REQUEST_TIMEOUT` | 503 | yes | **unknown** |
| `NETWORK_ERROR`, `INVALID_RESPONSE` (SDK) | — | — | **unknown** |

Commands are deduplicated by request id, so the SDK retries every retryable code with the same bytes; the column matters for
logins (not deduplicated, section 13.1) and for a game's own retry decisions. A business code (HTTP 200, in
`CommandResult.Code`) can be committed: `CommandOutcome<T>.Commit(result, code)` writes state and a receipt with a code (for
example `BATTLE_EXPIRED` of the sample game). Ask `CommandResult.Committed` (review r1 M1): a non-empty `ReceiptId` = committed
(or replayed); an empty one = this answer was a rejection. `CommandResult.Result` holds the committed result of every committed
answer, business codes included (`PURCHASE_PARKED`: `Parked`, `ParkedId`), and is null on a rejection; tell the outcome by `Code`,
never by `Result != null`. When `CommandResult.EarlierAttemptMayHaveCommitted` is true (an earlier
attempt or call with the same id got no answer or an unknown-outcome answer, review r2 m1), that earlier attempt may still have
committed: do not resend with a new id. The two HTTP 200 codes of the "no" rows above, `AGGREGATE_TOO_LARGE` and
`COMMAND_OUTPUT_TOO_LARGE`, cannot be committed: the runner (and the kit) refuse such a commit as a programming error (review r1
m8).

From `tests/ConsumerFixture/src/Fixture.Game/FixtureModuleDefinition.cs`:

```csharp
/// <summary>Game error codes: the first block of the game band (50000–89999).</summary>
public static class FixtureErrors
{
    public static readonly ErrorCode Unchanged = new(50001, "FIXTURE_UNCHANGED", 200, false, "The note is unchanged.");
    public static readonly ErrorCode TooLong = new(50002, "FIXTURE_TOO_LONG", 200, false, "The note is too long.");

    public static ErrorCodeSet All { get; } = new(50000, 50099, Unchanged, TooLong);
}
```

## 10. Unity SDK

Install the client SDK by UPM git URL pinned to the same tag as the submodule (`Packages/manifest.json` of the Unity
project):

```text
https://github.com/hung-bui-121/game-server-dotnet-kestrel.git?path=sdk/unity/com.gameserver.client#v0.8.0
```

The package version equals the framework version (`0.8.0`). It ships the framework's messages and two generated files,
`Runtime/Generated/FrameworkRoutes.cs` (player-facing framework routes) and `FrameworkSections.cs` (framework sections:
`wallet`, `inventory`, `profile`). The game generates the same three kinds of file for its own routes, sections and
`.proto` messages from its own repository with the framework's generator, **WireGen** (sections 10.3–10.6). Nothing in the
framework is edited or copied.

Config versions (0.7.0, 015/BC-4): `client.ClientConfigVersion` is the version of the client-visible files (the server's
`client_config_version`, or `config_version` from a server before 0.7.0); `client.ServerConfigVersion` stays the server
version, for correlating receipts only. `ConfigOutdated`, `ConfigVersionChanged(version)` and the config cache key follow the
client version, so a server-only config edit no longer raises `ConfigVersionChanged` or triggers a download. Compare a cache
with `ClientConfigVersion`. Keep the bundle across app starts with the persistent cache (section 12.8). Boot on the login
answer, pass request ids and keep unanswered commands across app restarts with the pending store: section 13 (13.1, 13.5).

### 10.1 Declare every route

A new command needs more than its route. First add the command itself, in this order (`docs/html/02-them-command.html`
§5, steps (1)–(5), worked through for `counter.reset`): the request/result messages in the game's `.proto` (section 10.3
for its C# namespace), the domain records, the handler with its `CommandDescriptor` (Touches/Reads), and its registration
`Command.Define<TRequest, TResult>(Handler.Descriptor).HandledBy<Handler>()` in `ModuleDescriptor.Commands` (a route that
runs an unregistered command fails startup, ARC-07). Then declare and map its route as below. From
`FixtureModuleDefinition.Describe()`:

```csharp
Commands = [Command.Define<SaveNote, SaveNoteResult>(SaveNoteHandler.Descriptor).HandledBy<SaveNoteHandler>()],
```

A route is declared once, as data, in the module's business project (no ASP.NET, no Protobuf), and listed in
`ModuleDescriptor.Routes`. From `tests/ConsumerFixture/src/Fixture.Game/FixtureModuleDefinition.cs`:

```csharp
public static class FixtureRoutes
{
    public const string SaveTemplate = "/api/v1/fixture/save";

    public const string CardTemplate = "/api/v1/fixture/card";

    public static RouteDeclaration Save { get; } = RouteDeclaration.Command(SaveNoteHandler.Descriptor, SaveTemplate);

    /// <summary>The player's card (a plain read route: no command, returns the <c>card</c> section).</summary>
    public static RouteDeclaration Card { get; } = RouteDeclaration.Post("fixture.card", CardTemplate, SecurityProfile.Player);

    // A query route (section 16): RouteDeclaration.Query(CardTitleHandler.Descriptor, CardTitleTemplate).
}

// In Describe():
Routes = [FixtureRoutes.Save, FixtureRoutes.Card],
```

- `RouteDeclaration.Command(descriptor, template, name?, condition?)`: `POST` running the command; the name is the
  operation (`fixture.save`), profile and permission come from the command descriptor. `Get`/`Post`/`Put`/`Delete`
  (name, template, profile, surface = `PlayerApi`, permission, condition) for other routes; `AnyMethod` for a probe.
- Name rule: `<area>.<route>` in lower case, `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$`, at most 64 characters, unique in the
  host. The name is the generated member name in Unity (`fixture.save` → `FixtureRoutes.FixtureSave`) and appears in the
  request log (`RouteName`); renaming it is a breaking change for the client.
- Template: one leading `/` and a version segment (`/api/v1/…`). A player-facing route the client calls can use plain
  `{name}` parameters (also inside a segment, `{id}.json`), no constraints, optional parameters, defaults or catch-alls,
  and one method per declaration.
- Map the endpoint from the declaration in the adapter (`FixtureModule.cs`):

  ```csharp
  routes.MapPlayerCommand<StringValue, SaveNote, SaveNoteResult>(FixtureRoutes.Save, ToDomain, result => new StringValue { Value = result.Text });

  routes.MapDeclared(FixtureRoutes.Card, async (HttpContext http) => { /* … */ }).AsPlayerEndpoint();
  ```

  `MapPlayerCommand`/`MapDevCommand`/`MapGmCommand(declaration, …)` take method, template, operation and permission from
  the declaration. `MapDeclared(declaration, handler)` maps its methods and template; call the `As*Endpoint()` helper of
  the declared profile as before. A library helper endpoint (`MapHealthChecks`) is tagged with `.WithDeclaration(route)`.
- Map from the **same instance** that `ModuleDescriptor.Routes` lists (the static property, `FixtureRoutes.Save`): an
  endpoint mapped from a declaration no module lists is "not declared", and one mapped from a copy (`new`/`Post(...)` again
  with the same name) is `[endpoint …] is mapped from a declaration named … that is not the one {owner} lists`. Either way
  the route would be missing from the export and from the generated client routes.
- The request and result types of `MapPlayerCommand<TWireRequest, TRequest, TResult>` are the protoc classes of the game's
  messages. A proto without `option csharp_namespace` gets protoc's package rule: `package fixture.v1;` →
  namespace `Fixture.V1` (each `.`-separated part with its first letter upper-cased, `_` removed, a letter after a digit
  upper-cased). Domain and wire types often share names, so alias the wire namespace (`FixtureModule.cs`):

  ```csharp
  using Wire = Fixture.V1;

  services.AddAggregateWireMapper<CardState, Wire.CardState>(FixtureModuleDefinition.CardAggregate, ToWire, o => o.Hidden(nameof(CardState.InternalNote)));
  // a command with its own messages: routes.MapPlayerCommand<Wire.RenameRequest, Rename, RenameResult>(FixtureRoutes.Rename, …);
  ```
- A route listed in `ModuleDescriptor.PublicEndpoints` must be declared with profile `Public` (else startup fails, 014/BC-5).
- Hosting conditions: a declaration with `condition: "x"` is mapped only where condition `x` holds; the module registers
  it with `services.AddRouteCondition("x", sp => …)`. Built in: `development_tools` (Development/Test servers), which Dev
  routes use. The check holds both ways: a declaration whose condition holds must be mapped, and an endpoint mapped while
  its condition does not hold fails startup (`[route {name}] is mapped but its condition 'x' does not hold. …`); a Public
  route mapped while its condition does not hold gets that line only. A condition that reads options failing validation
  does not hold, and the options failure is a line of the report (also for options with `Validate()` but no
  `ValidateOnStart()`).

### 10.2 The endpoint check and typed section mappers

At startup the host compares every mapped endpoint with the declarations and refuses to serve on any fault (exit 1, one
line per fault, each naming the fix), in every environment. Checked: an endpoint that is not declared (also one mapped
from a declaration instance no module lists, section 10.1), a template, method, profile, command or permission that
differs from its declaration, an endpoint mapped while its hosting condition does not hold, and a declaration that is
never mapped. The check also covers endpoints mapped **after** `UseGameServer` (directly on `app`, inside `MapGroup`): they
are validated with the same rules before the server accepts a connection. For an otherwise passing configuration,
endpoint faults now surface from `StartAsync`/`RunAsync` (and the `WebApplicationFactory` start), not from
`UseGameServer`, and the startup line (`Starting {game} … on framework …`) moves there too: it is logged once the endpoint
check passed. With another fault, `UseGameServer` still throws one report that holds the endpoint lines as well. Example
line:

```text
[endpoint POST /api/v1/account/init] is not declared in the route catalog. Fix: declare it in the module's ModuleDescriptor.Routes (or GameServerBuilder.DeclareRoutes for a host endpoint) and map it from the declaration (FG-026).
```

Register each client-visible aggregate's wire mapper **with its message type**, and declare what the server keeps on
purpose next to it (`FixtureModule.cs`):

```csharp
services.AddAggregateWireMapper<CardState, Wire.CardState>(FixtureModuleDefinition.CardAggregate, ToWire, o => o.Hidden(nameof(CardState.InternalNote)));
```

- The message type gives the section its message in the catalog, so the generator emits a typed key and Unity gets a
  parser (section 10.5).
- `o.Hidden("Member", "Nested.Member")`: state members that never reach the client, as C# member names joined by `.`
  (collection elements and dictionary values are transparent). `o.MayStayDefault("field")`: proto fields whose meaningful
  value may be the default, as proto field names joined by `.`. An unknown path fails startup naming the aggregate and the
  path. Both lists are in the catalog export (`hiddenMembers`, `mayStayDefault`) and are checked by the conformance test
  (section 5.5).
- The one-type `AddAggregateWireMapper<TState>(id, Func<TState, IMessage>)` is obsolete (CS0618, a build error under
  `TreatWarningsAsErrors`); a section registered that way still works but gets a startup Warning and no parser in Unity.
- The mapper's `TState` must be the aggregate's state type (or a base of it): otherwise every snapshot of the section
  would fail with a cast error, so startup fails instead:
  `[aggregate {id}] wire mapper takes {TState} but the aggregate holds {state}. Fix: AddAggregateWireMapper<{state}, TWire>(…) (API-10).`
- One mapper per aggregate: a second registration for the same id fails startup. To replace a framework mapper use
  `gameServer.ConfigureExtensions(e => e.ReplaceWireMapper<WalletState, Wire.WalletState>("wallet", map, o => …))`. The
  replacement **must keep the message** of the mapper it replaces (`TWire`): the Unity client parses the section with that
  message's parser (for a framework section, the one in the package), so another message fails startup with
  `[aggregate wallet] ReplaceWireMapper must keep gameserver.economy.v1.WalletState; a new payload needs a new aggregate (FG-021).`
  A new payload needs a new client-visible aggregate of the game. The replacement **inherits the hidden members** of the
  mapper it replaces, joined with its own `o.Hidden(…)` (`profile` keeps `Ban`, `Deleted` and `Identities` hidden from other
  players' queries even when the override forgets them); mapping an inherited hidden member onto the wire is reported by the
  conformance check. Conformance of an override is checked by `WireConformance.CheckAll` on the built host only (section 5.5).

### 10.3 Generator config — `wiregen.json`

Commit one config in the game repository. Paths are relative to the config file's folder (`/` and `\` both accepted).
The zh-pvp shape (server repository with the framework at `framework/`, Unity client in a sibling checkout):

```json
{
  "format": "gameserver.wiregen/1",
  "catalog": { "hostProject": "../../src/ZhPvp.Host", "environment": "Local" },
  "origin": "game",
  "protos": [
    { "root": "../../src/ZhPvp.Game.Adapters/Protos", "files": ["zhpvp_game.proto"] }
  ],
  "output": {
    "root": "../../../research-and-development-games/src/GameClient",
    "marker": "Assets/MadProject/Scripts",
    "directory": "Assets/MadProject/Scripts/Online/Generated",
    "layout": "flat",
    "lineEndings": "crlf"
  },
  "namespace": "ZhPvp.Client",
  "routesClass": "GameRoutes",
  "sectionsClass": "GameSections"
}
```

| Field | Meaning |
| --- | --- |
| `catalog.hostProject` | the game host project; the tool runs it with `--environment <catalog.environment> --export-wire-contract <temp file>` (default flavor `Local`). Or `catalog.file`: a committed export instead of a host run. The host writes the export next to its path as `<file name>.<guid>.wire-contract.tmp` and moves it over the path; a run killed in between can leave that file behind (safe to delete) |
| `origin` | `game` (default): only the game's own routes and sections are generated (the framework's are in the package) |
| `protos[]` | the game's `.proto` files, each list under its protoc import root. Framework protos (`gameserver/core/v1/core.proto`, identity, economy, iap) are always import roots: import them, never list or copy them. `importRoots[]` adds the game's other import roots |
| `output.root` | the Unity project folder (must exist); `--output-root <dir>` overrides it for another checkout |
| `output.marker` | a path that must exist under the root (guards against a wrong root); relative, inside the root |
| `output.directory` | the folder that receives the files (must exist; the tool never creates it); relative to the root and inside it (an absolute path or a `..` that leaves the root is exit 1) |
| `output.layout` | `flat` (file name only, default) or `by-root` (the proto's folder under its root) |
| `output.lineEndings` | `lf` (default) or `crlf` |
| `namespace`, `routesClass`, `sectionsClass` | namespace and class names of the route and section files (defaults `GameRoutes`, `GameSections`) |

Outputs: one C# file per listed proto (`zhpvp_game.proto` → `ZhpvpGame.cs`, protoc naming), `<routesClass>.cs` and
`<sectionsClass>.cs`. The message classes keep protoc's namespace, the same on server and client: `option
csharp_namespace` when the proto sets it, else the package rule of section 10.1 (`fixture.v1` → `Fixture.V1`); the
`namespace` of the config applies to the route and section classes only. Every input or contract error (missing path, protoc error, a game message that redefines a
framework message, a route template the client cannot express, a name collision) stops the run with exit 1 before any
file is written; each line names the fix. When the host project itself does not build, the tool relays only the
`dotnet run` summary ("The build failed…"): run `dotnet build <host project>` to see the compiler errors.

**Line endings.** Every output file is normalized to `output.lineEndings`, UTF-8 without BOM. Choose what the client
repository has in its working tree: the zh-pvp client commits CRLF, so its config says `crlf`. If git converts line
endings on checkout there (`core.autocrlf`, `.gitattributes`), `verify` compares with the converted files, so the config
must match the checkout.

### 10.4 Generate and verify

```text
# game repo (framework submodule at framework/), client in a sibling checkout
dotnet run --project framework/tools/GameServer.WireGen -c Release -- generate --config tools/unity-codegen/wiregen.json
dotnet run --project framework/tools/GameServer.WireGen -c Release -- generate --config tools/unity-codegen/wiregen.json --output-root D:/work/research-and-development-games/src/GameClient

# game CI, after the solution build
dotnet run --project framework/tools/GameServer.WireGen -c Release -- verify --config tools/unity-codegen/wiregen.json --no-build

# the consumer fixture inside the framework, run from tests/ConsumerFixture (the framework is two folders up)
dotnet run --project ../../tools/GameServer.WireGen -c Release -- generate --config tools/wiregen.json
```

- `generate` writes only the files whose bytes differ (an unchanged file keeps its timestamp, so Unity does not
  reimport it) and prints one line per written file. `verify` writes nothing and exits 2 listing each file that differs
  or is missing: run it in CI so the committed client files cannot drift from the server. Exit codes: 0 done, 1 input or
  contract error (nothing written; an unexpected failure of the tool itself is exit 1 with an `[internal] …` line), 2
  `verify` found differences.
- Options: `--output-root <dir>`, `--catalog <export file>` (no host run), `--configuration <cfg>` (default `Release`),
  `--no-build` (the host is already built), `--dotnet <path>` (the dotnet executable to run the host with).
- The run is deterministic: the same inputs give the same bytes on every machine and checkout path (no timestamp,
  absolute path, user or machine name in the output).
- **Version pair.** The tool generates with the framework's pinned protoc (`Grpc.Tools` 2.84.0, `libprotoc 35.1`), and
  the Unity package ships `Runtime/Plugins/Google.Protobuf.dll` 3.36.2. The game must use the same versions: the tool
  stops with exit 1 when the export's `frameworkVersion` is not the tool's, when the host's `Google.Protobuf` is not
  3.36.2, or when the host project's `Grpc.Tools`/`Google.Protobuf` package versions (central package management) differ
  from the pin; the message names both versions and which side to change. Mirror the framework's
  `Directory.Packages.props` versions (section 2).
- **Cleaning.** The generated files are not outputs of any MSBuild project: `dotnet clean` or a rebuild never deletes them,
  and the tool itself never deletes a file. When a proto is removed from the config, delete its generated file (and its
  `.meta`) by hand.
- **`.meta` files.** The tool never reads, writes or deletes `.meta` files. For a file it creates it prints
  `new file <path>: Unity creates <path>.meta on import; commit it`: in a Unity project (`Assets/…`), open the project
  once and commit the `.meta` Unity created with the file. Inside a UPM package folder (immutable when installed from
  git) Unity cannot create it: the `.meta` must be written and committed with the file (the framework does this for its
  package).
- **IL2CPP / `link.xml`.** The generated route and section files reference their messages' `Parser` directly, so
  managed stripping keeps what they use: no `link.xml` entry is needed for generated code. An existing `link.xml` that
  preserves the message assembly may stay.

### 10.5 Use the generated code in Unity

```csharp
// Unity game code
client.Sections.Register(GameSections.Table);                          // once, after creating the client
var progress = client.Sections.Get(GameSections.Progress);              // ProgressState or null
var wallet = client.Sections.Get(FrameworkSections.Wallet);
var init = await client.SendCommandAsync(GameRoutes.AccountInit, new InitAccountRequest(), InitAccountResult.Parser);

client.Sections.SectionChanged += id =>
{
    switch (client.Sections.TryRead(id, out var message))
    {
        case SectionRead.Parsed when message is ProgressState p: /* … */ break;
        case SectionRead.Absent: /* removed (login, logout, deletion, Clear): drop the copy, never use a default */ break;
        case SectionRead.Unknown: /* newer server: section kept raw, update the client */ break;
    }
};

// Optional: a read model that reloads as a whole (slice 022, FG-033).
client.Sections.SectionsReset += reset => readModel.Reload();   // reset.Removed, reset.Kept, reset.PlayerChanged
```

- Routes: `GameRoutes.X` is the route path without the leading slash (relative to the SDK base URL), `GameRoutes.XMethod`
  its HTTP method; a route with parameters is a method, `GameRoutes.X(string id)`, which escapes each value. Only
  player-facing routes (profiles Player, Public, Dev; never GM) are generated, and never the unversioned health probes
  (`/health/live`, `/health/ready`: they serve load balancers, not the client).
- Sections: `GameSections.X` is a typed key (`SectionKey<TMessage>`), `GameSections.XId` the id constant,
  `GameSections.Table` every key. `FrameworkSections.Table` is registered by the SDK itself; register the game's table
  once. `Get(key)` returns the parsed message or null when the client has not received it; `TryRead(id, out message)`
  returns `Absent`, `Unknown` (no registered table knows the id: kept raw, never parsed) or `Parsed`.
  `Get<T>(id, parser)`, `TryGet` and `RevOf(id)` are unchanged.
- Events (slice 022, FG-033): **every** change of a section raises `SectionChanged(id)`, a removal included (`TryRead` answers
  `Absent`, `Get` null), so a read model kept only from that event equals the store; no reload after a login is needed. A
  login, a logout, a committed deletion and `Sections.Clear()` are applied as one batch first; then the store raises
  `SectionChanged` per changed id (removed ids, then the login's sections in wire order, then the copies a same-player login
  kept because it lists them as unavailable), `AvailabilityChanged` per changed mark and `SectionsReset` once
  (`Removed`, `Kept`, `PlayerChanged`). Every handler reads the whole new state, whichever event it runs for. A failed login
  raises nothing. A throwing handler is reported through `HandlerFailed`; the other handlers and events still run (an exception
  from a `HandlerFailed` handler itself is ignored, review r1 M2).
- No route string or section id literal is needed in client code any more; the framework's own sample client
  (`samples/SampleGame/KestrelDemo/Assets/SampleGame/SampleGameClient.cs`) is checked for that by a test.

### 10.6 Checklist for the game

1. Register the command in `ModuleDescriptor.Commands` (`Command.Define<…>().HandledBy<…>()`), declare the route
   (`ModuleDescriptor.Routes`, `DeclareRoutes` for host endpoints) and map from the declaration (section 10.1).
2. Register every section mapper typed, with `Hidden`/`MayStayDefault` where the server keeps data on purpose.
3. Add the conformance test once (section 5.5). Rerun `CheckModules` (and update its `CheckedAggregates`) for a new
   client-visible aggregate or a changed state or mapper; use `WithSampleState` to check a state that a command
   produces. A new command with an unchanged mapper and state needs no new conformance test.
4. Commit `wiregen.json`; run `generate`; commit the generated files and the `.meta` files Unity creates.
5. Add `verify --no-build` to CI after the solution build.

## 11. Bump checklist

1. Read the release notes of the new tag (annotated tag message): fixed FG ids, breaking changes with migration steps,
   workarounds that become removable, new settings.
2. Move the submodule: `git -C framework fetch --tags origin`, `git -C framework checkout vX.Y.Z`,
   `git -C framework describe --tags --exact-match`.
3. Copy `framework/global.json` → `global.json` (the game test with `RepositoryChecks.GlobalJsonMatches` fails until you
   do). Build settings, banned APIs, analyzer severities and package versions come through the imports (section 2), so
   nothing else is mirrored; a game that still mirrors the settings from before slice 021 switches to the import once
   (release notes of 021). Diff the flavor files of `samples/SampleHost` (since slice 021 the host composition is `GameServerHost`, section 4.1, so
   `Program.cs` is no longer copied; a host that composes explicitly, section 4.2, still diffs `samples/SampleHost/Program.cs`
   of the previous tag against the helpers).
4. Update every place that names the tag (game props, README, UPM URL `#vX.Y.Z` in the Unity project).
5. Act on the breaking changes the release notes list. For 0.7.0: declare every route and map it from the declaration
   (an undeclared endpoint fails startup, 014/BC-1) and switch every section mapper to the typed
   `AddAggregateWireMapper<TState, TWire>` (the one-type overload is CS0618, 014/BC-3) — section 10. Game config (slice 015,
   section 12): replace `new GameConfig(label, FileGameConfigLoader.ComputeVersion(label, files), files, clientVisible)` with
   `new GameConfig(label, files, clientVisible)` (CS0618, 015/BC-6); start each flavor once and fix every `[module …] config …`,
   `[config] … twice at …` or bundle-size line (015/BC-1, 015/BC-2, 015/BC-7); move config checks out of `IStartupCheck`s that take
   `IGameConfig` into file declarations and rules, or make the check take `GameConfigStatus` (section 12.5); turn lazy catalog
   factories in `ConfigureServices` into `ConfigCatalogs` declarations (section 12.3); rewrite tests that pin a config version
   (section 12.6). A check moved into a rule reports in the framework line format, so tests that assert its old text change
   (`[module zhpvp.game] config ConfigGunChest.json row 2: …` instead of `[zhpvp.game] config ConfigGunChest.json: row 2: …`).
   A game test helper with the name of a kit type (a game `TestGameConfig`) is ambiguous (CS0104) in a file that also has
   `using GameServer.TestKit;`: add a `using` alias for the game type or rename it.
   Login and commands (slice 016, section 13): move a "first login" game command into an `IAccountInitializer` (13.2,
   016/BC-6, 016/BC-9) and reset dev data created before the bump (accounts are never seeded later); tests that asserted a
   new player's defaults (`rev = 0`, an init flag of 0, no starter items) now see the seeded state, and tests that used the
   removed command as their example command (a config-version or request-log test) need another command; read
   `LoginResponse.IsNewPlayer` and boot on the login sections instead of a second snapshot (13.1); handle
   `unavailable_sections` and the codes `AGGREGATE_VERSION_AHEAD`/`AGGREGATE_UNREADABLE` where the game matched `INTERNAL`
   (13.3, 016/BC-3, 016/BC-4, 016/BC-8); expect `COMMAND_OUTPUT_TOO_LARGE` instead of a 500 for an oversized result or receipt,
   keep every `GameServer:Commands:*` value inside its range and replace file-store size measurements with the kit check (13.4,
   016/BC-1, 016/BC-2); match the typed login store failures `COMMIT_UNKNOWN_RETRY`/`CONCURRENT_UPDATE` (016/BC-10); keep
   module rejection details safe to show, they now reach the client (016/BC-11); pass request ids and set the pending store for
   commands that must not run twice (13.5).
6. Regenerate the client files (`generate`, section 10.4), commit them and the `.meta` files Unity creates in the client
   repository, and check that `verify --no-build` passes (the framework's protoc, messages or generator may have changed).
7. Run the GM snapshot test (section 14.3); on a diff, review it (a framework bump changes framework operations, a game change
   its own) and rewrite `docs/api/gm-openapi.json` in write mode (`UPDATE_OPENAPI=1`). The first bump to a framework with
   the GM contract (slice 017) adds the test and commits the document for the first time; nothing changes for
   `gm.auth_methods` (Public by declaration, no allowlist line); check tests that pin the full list of route names (four new
   framework routes: `gm.auth_methods`, `gm.console_catalog`, `economy.resource_options`, `identity.ban_scopes`) and GM
   bodies that already carry DataAnnotations (now enforced, 400 with `errors`). Every non-nullable value type of a GM body
   (`int`, `long`, `bool`, enum) without a default is now required: an absent one is a 400 with `errors` (make it nullable
   or give its constructor parameter a default to keep it optional; computed get-only members are never required).
   GM hosting (slice 018, section 15): **BC-1** every staff member signs in again once (cookies are now `__Host-gs_gm` /
   `__Host-gs_gm_csrf` with `Path=/` outside Development, `gs_gm_dev` / `gs_gm_dev_csrf` in Development; the old `gs_gm`
   with `Path=/gm` is ignored) — tell staff, and change tools, scripts and tests that read or send `gs_gm`; **BC-2** replace
   `GmCookieAuthenticationHandler.CookieName` and `GmCookies.CsrfCookieName` (compile error) with
   `GmCookies.SessionName(options)` / `GmCookies.CsrfName(options)` or the constants `GmCookies.HostSessionName`,
   `HostCsrfName`, `DevelopmentSessionName`, `DevelopmentCsrfName`; **BC-4** a host that sets `Gm:Cors:AllowedOrigins` now also
   needs `Gm:Console:BaseUrl` of the same origin (startup fails with one line); a host with neither needs nothing; **BC-8**
   `gm.ui` (`/gm/v1/ui`) is mapped only with development tools: remove it from route lists your tests pin for Staging and
   Production flavors (it answers 404 there).
   Storage footprint (slice 019, release note `specs/019-storage-footprint/release-notes-draft.md`): every player logs in once
   more (session token format, 13.1); a host with economy outside Development/Test needs active analytics (the ledger is the
   analytics event `ledger`, no `ledger` collection or GM ledger route any more); receipts expire after
   `GameServer:Commands:ReceiptRetentionHours`; tests that pin receipt or aggregate byte counts, or read `gameId`/`createdAtUtc`
   from stored documents, change (13.4); a custom `IKeyValueStore` implements `RemoveAsync(StoredDocument)`; game audit trails
   kept as projections move to `ctx.AddAnalyticsEvent`; an aggregate may opt in to `StateFormat.Compact` after
   `StorageConformance.Check<TState>()` passes (PCR platform §25).
   Stores and analytics (slice 025, release note `specs/025-store-analytics/release-notes-draft.md`): a custom `IKeyValueStore`
   implements `TouchAsync` (BC-1; forward it, count it as a write); outbox analytics lines gain `operation` and, for another
   actor than the player, `actorId` — rename a game event field with either name (BC-3); callers of
   `EconomyAnalytics.Fields` / `DevCommandAnalytics.Fields` use the shorter signatures and tests read `actorId` / `operation`
   from the line, not the receipt payload (BC-4); `RetainLocalDays` now cleans every instance of the game, so give each
   deployment its own analytics directory (BC-5). See §18.
   Aggregate evolution (slice 026, release note `specs/026-aggregate-evolution/release-notes-draft.md`): rename dashboards on
   `aggregate_upgrades_total` to `aggregate_upgrade_reads_total` (BC-1); a command that touches a document stored at an older
   version now writes it at the code version even when the handler leaves it unchanged (rev + 1, a receipt entry, a section update
   with the same payload) — tests that assert "no write" on old documents expect it, or set
   `GameServer:Aggregates:WriteBackUpgrades=false` (BC-2); code that calls `AggregateDocumentSerializer.Load` directly on a split
   target goes through the host readers or the kit (BC-3); raw readers of `pa_*` ignore the envelope field `splits` (BC-4). A game
   workaround that moved data between aggregates by hand becomes a `SplitFrom` declaration (section 20.2).
   Economy resources (slice 027, release note `specs/027-economy/release-notes-draft.md`): a `clientVisible: false` resource is
   read through `BalanceOf` / `QuantityOf` / `EconomyOperations.Balance`, not `Balances[id]` / `Items[id]` (BC-1); write wallet and
   inventory only through `EconomyOperations` (BC-2); move a game-kept lifetime counter into `resources.json` with `"ledger": false`
   and `GrantUpTo`; `RESOURCE_RETIRED` (11006) is a new business code; tests that pin `economy.resource_options` labels or expect a
   debit above a lowered cap to fail change; a flag written in another case (`"Retired"`) and an `iap.json` grant of a
   `"ledger": false` resource now stop the host; IAP results and section `iap` leave out hidden resources. See §19.
8. Build Debug and Release (0 warnings) and run the full game test suite; run the host once with `run-local`.
9. Remove the workarounds the release notes list as removable (code, `FRAMEWORK-GAP` markers, friction-log entries).
10. Commit the gitlink, the copied files, the regenerated client files, the GM document, the docs and the removed workarounds
    together (`chore: bump framework to vX.Y.Z`).

## 12. Game config

Config is a folder of files the host loads once at startup (`GameServer:ConfigPath`, default `config` under the content root).
From 0.7.0 the framework checks the **content** of every file a module declares, builds every declared catalog before traffic
and reports each fault as one startup line naming module, file, location and fix (FG-018). PCR platform §21 has every line
template.

### 12.1 Manifest and overlay

`config/base/manifest.json` lists the files, the label and which files clients receive. From
`tests/ConsumerFixture/src/Fixture.Host/config/base/manifest.json`:

```json
{
  "label": "fixture-1",
  "files": [
    "notes.json"
  ],
  "clientVisible": []
}
```

`config/env/<DeploymentEnvironment>/manifest.json` (optional) overlays it: a non-empty label replaces the base label, a file
of the same name in `config/env/<env>/` replaces the base bytes, and its `clientVisible` adds to the base set. A rule line for an
overlaid file names it: `resources.json (config/env/Staging)`. The loader reports **every** fault in one start (015/BC-3), and a
property name that appears twice in one JSON object is a fault (015/BC-2): `[config] '{path}' has property '{name}' twice at
{jsonPath} (line {line}, byte {byte}). Fix: keep one property; the last one used to win silently (CFG-01).` Two names that
differ only in case (`maxQuantity`, `MaxQuantity`) are the same fault, because config is read ignoring case: `[config] '{path}'
has properties '{first}' and '{name}' at {jsonPath} (line {line}, byte {byte}), which differ only in case. Fix: keep one
property; config is read ignoring case, so the last one used to win silently (CFG-01).` Case-variant keys fail startup even in
files a game reads with its own case-sensitive reader: the loader checks every listed `.json` file, whoever reads it. A file the host process cannot read is
one line too: `[config] '{path}' cannot be read: {message} Fix: check that the host process can read the file (CFG-01).`

### 12.2 File declarations, rules and the line format

A module declares each file it reads in its `ModuleDescriptor`, with the rules that check its content. The economy module
(`src/GameServer.Modules.Economy/EconomyModuleDefinition.cs`):

```csharp
ConfigFiles = [ConfigFileDeclaration.Required(ResourceCatalog.ConfigFile, EconomyConfigRules.Resources)],
ConfigCatalogs = [ConfigCatalogDeclaration.Of(c => ResourceCatalog.Load(c.Config), ResourceCatalog.ConfigFile)],
```

A rule is a name and a check over `ConfigContext`; it reports through `ConfigProblems` and never throws. Write it with
`ConfigJson` so every module uses the same wording. The fixture's rule
(`tests/ConsumerFixture/src/Fixture.Game/FixtureModuleDefinition.cs`):

```csharp
public static class FixtureConfigRules
{
    /// <summary>Rule <c>fixture.notes</c>: <c>maxLength</c> is an integer of at least 1.</summary>
    public static ConfigRule Notes { get; } = new("fixture.notes", CheckNotes);

    private static void CheckNotes(ConfigContext context) =>
        ConfigJson.RequiredInteger(
            context.Json(FixtureModuleDefinition.RulesFile),
            "maxLength",
            ConfigLocation.WholeFile,
            context.Problems,
            min: 1,
            fix: "set the longest note a player may save, at least 1");
}
```

declared with `ConfigFiles = [ConfigFileDeclaration.Required(RulesFile, FixtureConfigRules.Notes)]`. Each fault is one line
`[module {module}] config {file}{location}: {problem}. Fix: {fix}.`, where the location is empty, ` row {n}`, ` key '{key}'` or
` at {jsonPath}`. The framework's economy rule, for example:

```text
[module economy] config resources.json row 3: 'maxQuantity' must be an integer of at least 1, found "999". Fix: set the largest quantity a player may hold (ECO-07).
[module economy] config resources.json row 4: id 'gold' is already defined in row 1. Fix: give every resource a unique id (ECO-07).
```

- `ConfigFileDeclaration.Required(name, rules…)` / `Optional(name, rules…)`; `RequiredConfigFiles` still means "required,
  no rules". A missing required file gives the existing `[module {module}] required config file '{file}' is missing. …` line, and
  no rule of that file runs.
- A game may put its own rule on a framework file (a "CASH and GOLD must be currencies" rule on `resources.json`): both the
  economy lines and the game lines appear, each naming its module.
- Porting a check that builds its own text lines: report each fault as
  `context.Problems.Error(ConfigLocation.Row(n), problem, fix)` (or `WholeFile`, `Key`, `Path`); `problem` and `fix` are both
  required and end without a period, and the framework adds the module, the file and the location, so they are not repeated in
  `problem`. A rule may read other files (`context.Config`, `context.Json(file)`) for cross-file checks.
- A "JSON integer" is `TryGetInt64`: `1.0`, `1e3` and `"5"` are faults. Unknown properties are ignored.
- `ConfigJson` helpers (namespace `GameServer.Config`) take the JSON element first, then the property name, the location and
  the problem sink; an `out` value comes next, and the optional `fix` is always last (named: `fix: "…"`). Without `fix` the
  line says `set '{property}' to {type}`. Each helper reports at most one problem and returns what it read:

  | Helper | Returns |
  | --- | --- |
  | `TryGetObject(owner, property, at, problems, out JsonElement value, fix: null)` | true and the object; false after reporting |
  | `TryGetArray(owner, property, at, problems, out JsonElement value, fix: null)` | true and the array; false after reporting |
  | `RequiredString(owner, property, at, problems, allowEmpty: false, fix: null)` | the string, or null after reporting |
  | `RequiredInteger(owner, property, at, problems, min, max, fix: null)` | `long?`, null after reporting |
  | `OptionalInteger(owner, property, at, problems, min, max, fix: null)` | null when absent (no problem); a problem when present but wrong |
  | `RequireObject(element, at, problems, fix: null)` | true when the element (a row) is an object |
  | `PathOf(segments…)` | `$.a.b`, `$.items['key with.dot']`, `$.rows[2]` (0-based index, as JSON paths are) |

  The problems read `'{property}' is missing`, `'{property}' is null`, `'{property}' must be {type}, found {kind}` and
  `'{property}' must be an integer of at least 1, found "999"`. Locations: `ConfigLocation.WholeFile` (no location),
  `ConfigLocation.Row(n)` (` row {n}`, **1-based**: the first row of the array is `Row(1)`), `ConfigLocation.Key(key)`
  (` key '{key}'`) and `ConfigLocation.Path("$.a.b")` (` at $.a.b`, must start with `$`); `.InFile(file)` names another file.

A full row-array rule, the framework's `resources.json` rule (`src/GameServer.Modules.Economy/EconomyConfigRules.cs`,
shortened):

```csharp
public static ConfigRule Resources { get; } = new("economy.resources", CheckResources);

private static void CheckResources(ConfigContext context)
{
    var problems = context.Problems;
    if (!ConfigJson.TryGetArray(context.Json(ResourceCatalog.ConfigFile), "resources", ConfigLocation.WholeFile, problems, out var rows, "put the resource rows in a \"resources\" array (ECO-07)"))
    {
        return;
    }

    var firstRow = new Dictionary<string, int>(StringComparer.Ordinal);
    var number = 0;
    foreach (var row in rows.EnumerateArray())
    {
        var at = ConfigLocation.Row(++number);
        if (!ConfigJson.RequireObject(row, at, problems, "write each resource as an object (ECO-07)"))
        {
            continue;
        }

        if (ConfigJson.RequiredString(row, "id", at, problems, fix: "give every resource a non-empty id (ECO-07)") is { } id && !firstRow.TryAdd(id, number))
        {
            problems.Error(at, $"id '{id}' is already defined in row {firstRow[id]}", "give every resource a unique id (ECO-07)");
        }

        ConfigJson.RequiredInteger(row, "maxQuantity", at, problems, min: 1, fix: "set the largest quantity a player may hold (ECO-07)");
    }
}
```
- A warning (`context.Problems.Warning(…)`) has the same text and is logged once at startup; it does not stop the host.
- The framework ships rules for `resources.json` (`economy.resources`) and `iap.json` (`iap.products`, grants checked
  against the well-formed rows of `resources.json`); PCR economy and PCR iap list every line. A deployment whose config was
  accepted only because nothing read the bad row before now stops at startup (015/BC-1).

### 12.3 Catalogs

Declare every typed view of a config file as a catalog (`ConfigCatalogs` above). The platform builds it once before traffic,
only when its files are present and free of rule errors (an absent file declared `Optional` does not stop the build: the build
must then return an empty catalog, and a build that throws stops the host), and registers the instance in DI; handlers take it as a constructor
parameter. **Never register a declared catalog in `ConfigureServices`** (a registration there is caught by the
framework's own architecture test for its modules) — an undeclared catalog stays lazy and its faults surface on the first request
instead of at startup. A host or test that registers an instance of the catalog type, before or after `AddModule`, wins.

A catalog is a plain class with a static build over `IGameConfig`. `ResourceCatalog`
(`src/GameServer.Modules.Economy/EconomyModel.cs`):

```csharp
public sealed class ResourceCatalog
{
    public const string ConfigFile = "resources.json";

    private readonly Dictionary<string, ResourceDefinition> _resources;

    public ResourceCatalog(IEnumerable<ResourceDefinition> resources) => _resources = resources.ToDictionary(r => r.Id, StringComparer.Ordinal);

    public ResourceDefinition? Find(string id) => _resources.GetValueOrDefault(id);

    public static ResourceCatalog Load(IGameConfig config) => new(config.GetFile<ResourcesFile>(ConfigFile).Resources);

    private sealed record ResourcesFile(IReadOnlyList<ResourceDefinition> Resources);
}
```

`GetFile<T>` binds with `GameServerJson.Options`, the System.Text.Json web defaults: camelCase JSON names bind PascalCase
properties and names match ignoring case, enums are camelCase strings, and a number may be read from a string (`"5"`). The rules
run first and are stricter than the binding, so a build reads files that passed them. A build reports a problem it finds with
`c.Problems.Error(ConfigLocation.Row(n).InFile(file), problem, fix)` and returns null: `[module {module}] catalog {Type}
({file} row {n}): {problem}. Fix: {fix}.` A build that throws gives `[module {module}] catalog {Type}: the build threw
{ExceptionType}: {message}. Fix: report problems through ConfigProblems instead of throwing (FG-018).` (when the build reads an
absent optional file through `c.Json`: `[module {module}] catalog {Type}: the build read optional config file '{file}', which is
absent. Fix: build an empty catalog when Config.HasFile("{file}") is false, or declare the file Required (FG-018).`), and a null without a problem gives `[module {module}] catalog {Type}: the build
returned no catalog and reported no problem. Fix: return the catalog or report why (FG-018).` Each of them stops the host: no
declared catalog is ever built on first use.

Code that builds a service collection from a module's `ConfigureServices` alone (without `AddGameServer`) no longer finds
`ResourceCatalog`, `IapCatalog`, `BattleCatalog` or `ShopCatalog` (015/BC-8). Register the instance, or use the kit (12.4):
`ConfigDeclarationCheck.Check(config, modules).ThrowIfFailed().AddCatalogsTo(services)`.

### 12.4 The test kit call

`ConfigDeclarationCheck.Check(config, modules…)` runs the same declarations as the host, without a host, and gives exactly
the host's lines. From `tests/ConsumerFixture/tests/Fixture.Tests/FixtureConfigTests.cs`:

```csharp
[Fact]
public void The_committed_config_passes_the_rules()
{
    var config = TestGameConfig.FromDirectory(CommittedConfig());

    var report = ConfigDeclarationCheck.Check(config, new IdentityModule(), new FixtureModule()).ThrowIfFailed();

    report.Passed.ShouldBeTrue();
    report.Warnings.ShouldBeEmpty();
}

[Theory]
[InlineData("{\"maxLength\": 0}", "0")]
[InlineData("{\"maxLength\": \"40\"}", "\"40\"")]
public void A_bad_max_length_gives_the_startup_line(string notes, string found)
{
    var config = TestGameConfig.FromJson(new Dictionary<string, string> { [FixtureModuleDefinition.RulesFile] = notes }, "fixture-test");

    var report = ConfigDeclarationCheck.Check(config, new IdentityModule(), new FixtureModule());

    report.Passed.ShouldBeFalse();
    report.Errors.ShouldBe(
    [
        $"[module fixture] config notes.json: 'maxLength' must be an integer of at least 1, found {found}. " +
        "Fix: set the longest note a player may save, at least 1.",
    ]);
}
```

The report also has `Warnings`, `Catalog<T>()` (throws listing the lines when the catalog was not built), `TryGetCatalog<T>()`
and `AddCatalogsTo(services)`.

`TestGameConfig.FromJson` must include every `Required` file of the modules passed: a missing one is the registry line
(`[module {module}] required config file '{file}' is missing. …`). So declaring a new `Required` file breaks every kit test whose
`FromJson` config lacks it; add the file there (or use `FromDirectory` on the committed config).

**Calling the SDK from a game test.** Reference the SDK with an alias:

```xml
<ProjectReference Include="$(GameServerRoot)sdk/GameServer.Client/GameServer.Client.csproj" Aliases="sdk" />
```

```csharp
extern alias sdk;
using sdk::GameServer.Client;
```

The alias is required: the SDK and the server compile the same generated protocol types. Use HttpClientTransport over
factory.CreateClient(). Shortened from `tests/ConsumerFixture/tests/Fixture.Tests/FixtureSdkConfigTests.cs`:

```csharp
await using var factory = new LocalFlavorFactory<Program>();
var http = factory.CreateClient();
var client = new GameServerClient(new GameServerClientOptions(http.BaseAddress!, "1.2.3", "editor", "fixture-test"), new HttpClientTransport(http));

await client.LoginGuestAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
if (client.ConfigOutdated)
{
    await client.RefreshConfigAsync();
}

client.Config.Version.ShouldBe(factory.Services.GetRequiredService<IGameConfig>().ClientConfigVersion);
```

A test project that pins its references (the fixture's `FixtureProjectTests` allows exactly the kit, the aliased SDK and the
game's own projects) adds the SDK reference to that allow-list, with its `Aliases="sdk"`.

**The host on a real port.** `LocalFlavorFactory` runs on the in-process `TestServer`. A test that needs a socket (an external
client, a second process) sets `LocalFlavorOptions.Settings["Urls"] = "http://127.0.0.1:{free port}"` (never the flavor's own
port, which a developer's `run-local` may hold), points `Settings["GameServer:ConfigPath"]` at the config to serve, then calls
`factory.UseKestrel()` and `factory.StartServer()`. A test of a refused start uses `TestHost.StartAsync(…, config: …)` or
`LocalFlavorFactory.StartServer()`; both throw the `GameServerStartupException` with the report as `Violations`.

**A new route and the generated client files.** A route added to a module changes the client files: regenerate them
(`generate`, section 10.4), or `verify` and the game's codegen test fail. The fixture's `FixtureCodegenTests` run the built
generator of the test run's configuration, so build it first with the same `-c`: `dotnet build tools/GameServer.WireGen -c
Release` for a `-c Release` test run (section 5; the solution build with the same configuration does it too).

### 12.5 Startup checks read config through `GameConfigStatus`

Every `IStartupCheck` is created from its registration in its own isolation, once per start, and never disposed (015/BC-10); a
constructor that throws adds one line naming the check and the other checks still run. A check that reads config takes
`GameConfigStatus` (namespace `GameServer.Platform`), never `IGameConfig`:

- `State`: `NotLoaded` (provision mode, which never loads config, 015/BC-9), `Loaded` or `Failed`;
- `Config`: the instance handlers get (`TryGetConfig(out config)`);
- `DeclarationsPassed`: no required-file, rule or catalog line in this start (warnings do not count).
- `TryGetCatalog<T>(out catalog)`: a declared catalog built in this start (false otherwise).

It is published once, before the checks run, and none of its members throws. A check from the framework's tests
(`tests/GameServer.Platform.Web.Tests/StartupCheckHostTests.cs`) that only reports the state:

```csharp
private sealed class StatusCheck(GameConfigStatus status) : IStartupCheck
{
    public void Check(StartupCheckResult result) => result.Errors.Add($"status: {status.State}");
}
```

A real check returns when `!status.TryGetConfig(out var config) || !status.DeclarationsPassed` (the report already has the
cause) and otherwise reads `config`, or a declared catalog with `status.TryGetCatalog<MyCatalog>(out var catalog)`. Never
rebuild a catalog with its `Load` in a check (the build already ran once). A check that still takes `IGameConfig` or a catalog
is safe: when the config or the catalog is unavailable it gets one "did not run" line (a warning in provision mode) instead of
repeating the cause.

Register a check with `services.AddSingleton<IStartupCheck, MyCheck>()` in the module's `ConfigureServices` or in the host.
Register every IStartupCheck in IServiceCollection; a registration made only in a third-party container builder is not seen and
never runs. The check lives in the module's `.Adapters` project (or the host), because `IStartupCheck` and `GameConfigStatus` are
in `GameServer.Platform` (the fixture has a single game project, `Fixture.Game`, which references `GameServer.Platform.Web`). Each string added to `result.Errors` (or `Warnings`) is one report line, printed as it is: write it in
the framework's format, `[{check or module}] {problem}. Fix: {fix}.` A constructor that throws a `GameServerStartupException`
adds its `Violations` as they are. The fixture's check (`tests/ConsumerFixture/src/Fixture.Game/NotesResultSizeCheck.cs`):

```csharp
public sealed class NotesResultSizeCheck(GameConfigStatus status, GameServerOptions options) : IStartupCheck
{
    public void Check(StartupCheckResult result)
    {
        if (!status.DeclarationsPassed || !status.TryGetConfig(out var config))
        {
            return;
        }

        var maxLength = config.GetFile<NotesRules>(FixtureModuleDefinition.RulesFile).MaxLength;
        // … one line when maxLength * 3 > options.Commands.ResultCompactMaxBytes
    }
}
```

In a unit test build the status with `TestGameConfigStatus.NotLoaded()`, `.Failed()` or `.From(report)`. `From(report)` is
exactly what the host publishes for that config and those modules (`DeclarationsPassed = report.Passed`, the report's catalogs
for `TryGetCatalog`):

```csharp
var report = ConfigDeclarationCheck.Check(TestGameConfig.FromDirectory(dir), new IdentityModule(), new GameModule());
var result = new StartupCheckResult();

new RewardsCheck(TestGameConfigStatus.From(report)).Check(result);

result.Errors.ShouldBeEmpty();
```

### 12.6 Two versions

| Version | Hashes | Carried as |
| --- | --- | --- |
| server (`IGameConfig.ConfigVersion`) | label, every effective file, the `clientVisible` set | `config_version` (meaning unchanged), receipts, `ICommandContext.ConfigVersion`, metric `config_version_info`, readiness `configVersion` |
| client (`IGameConfig.ClientConfigVersion`) | label, the client-visible files only | `client_config_version` on login, snapshot, command, error envelope and `GetConfig` responses; metric `client_config_version_info`; readiness `clientConfigVersion` |

| Change | Server version | Client version |
| --- | --- | --- |
| a server-only file's bytes | changes | **unchanged** |
| a client-visible file's bytes | changes | changes |
| a file added to or removed from `clientVisible` (base or overlay) | changes | changes |
| the label | changes | changes |
| order or duplicates in the manifest lists | unchanged | unchanged |

Do not bump the label because a file became client-visible: both versions change by themselves. The server version's value
changes once at the upgrade to 0.7.0 (015/BC-5). `GetConfig` answers `not_modified` for either current version. Custom
`IGameConfig` implementations add `ClientConfigVersion`; build test configs with `TestGameConfig` or
`new GameConfig(label, files, clientVisible)` (the 4-argument constructor is obsolete, 015/BC-6).

### 12.7 Compression and the bundle limit

`GetConfig` is compressed per request with Brotli (quality 4) or gzip (level 6) when the request's `Accept-Encoding` asks for
it, the response carries files and is at least 1024 bytes; an encoding that does not shrink the bundle (checked once at
startup) is never used, and at most max(1, CPUs / 4) responses per host are compressed at the same time (others are sent
uncompressed, so a burst of full downloads cannot take the CPU); no other route is ever compressed. Each full response sent
uncompressed although the client accepted an encoding is counted in `config_compression_skipped_total{reason}`: `busy` (no free
permit) or `probe` (the client accepts only encodings the startup probe dropped). `not_modified` and small bodies
are sent as they are. Unity's UnityWebRequest sends `Accept-Encoding: deflate, gzip` and decodes gzip itself (Editor and
Windows player checked); `HttpClient` without `AutomaticDecompression` sends no header and gets the plain body. No client change
is needed. `GameServer:ConfigCompression=false` is the rollback switch (today's bytes and headers, no `Vary`).

`GameServer:Limits:ConfigBundleBytes` (1 MiB) limits the **uncompressed** response. The host computes the largest response its
config can produce at startup; over the limit it stops with `[config] the client-visible bundle needs a GetConfig response of
up to {size} bytes ({files} files), over GameServer:Limits:ConfigBundleBytes = {limit}. Fix: raise the limit or remove files from
'clientVisible' (CFG-03, API-06).` (015/BC-7; before, every client got 413). The startup log has one line with both versions:
`Config {Label}: version {ConfigVersion}, client version {ClientConfigVersion}, {FileCount} files ({ClientVisibleCount}
client-visible, bundle {BundleBytes} B, compression {Compression}), {RuleCount} rules, {CatalogCount} catalogs.`, where
`{Compression}` is `off` (rollback switch) or the encodings the probe kept and the host's permits, e.g. `br,gzip, permits 2`.

### 12.8 The persistent cache in Unity

`PersistentConfigCache` keeps the last client config on disk, so a second app start has `client.Config` before login and,
while the client version is unchanged (also across server-only edits), downloads nothing. One folder per server environment:
`UnityConfigCache.Create(environmentName)` roots it at `Application.persistentDataPath/gameserver-config/{environmentName}`.
A name outside the rule (1 to `PersistentConfigCache.MaxFolderNameLength` = 64 of `a-z 0-9 . _ -`, no leading or trailing `.`,
no Windows device name) throws `ArgumentException`. Check it early in the Editor with the SDK's own rule instead of a copy
(slice 022, FG-032): `UnityConfigCache.NameProblem(name)` / `UnityPendingCommandStore.NameProblem(name)` (or the Core forms
`PersistentConfigCache.FolderNameProblem(name)` / `PersistentPendingCommandStore.FolderNameProblem(name)`) return null for a
valid name, otherwise the message passed to the factory's `ArgumentException` (its `Message` also appends the parameter name). Pass the exact name the game hands to `Create` (with any
suffix it appends):

```csharp
#if UNITY_EDITOR
private void OnValidate()
{
    var problem = UnityConfigCache.NameProblem(FolderName) ?? UnityPendingCommandStore.NameProblem(FolderName);
    if (problem != null)
    {
        Debug.LogWarning("OnlineSettings: " + problem, this);
    }
}
#endif
```

From `samples/SampleGame/KestrelDemo/Assets/SampleGame/SampleGameClient.cs`:

```csharp
var client = new GameServerClient(
    new GameServerClientOptions(serverUrl, Application.version, platform, Application.buildGUID),
    new UnityWebRequestTransport(),
    config: UnityConfigCache.Create("local"));
```

and after login:

```csharp
// The persistent cache (FG-019) holds the last client config: a start whose version is unchanged downloads nothing.
if (client.ConfigOutdated)
{
    if (await client.RefreshConfigAsync())
    {
        log($"config downloaded {client.Config.Version}: {string.Join(", ", client.Config.Files.Keys)}");
    }
}
else if (client.Config.Version != null)
{
    log($"config from cache {client.Config.Version}: {string.Join(", ", client.Config.Files.Keys)}");
}
```

`environmentName` is a plain folder name chosen by the game, one per server it talks to (`local`, `dev`, `beta`, `live`): keep
it in the client settings next to the server URL. `Create` accepts 1 to 64 lowercase letters, digits, `.`, `_` and `-` (not
starting or ending with `.`, not a Windows device name such as `con` or `nul`), the same on every platform, and throws
`ArgumentException` otherwise: `localhost:5080` is refused everywhere (use `localhost-5080`). On iOS the folder is excluded from
iCloud/iTunes backup. Without the
`ConfigOutdated` gate above, a start with an unchanged client version still sends one `GetConfig`, answered `not_modified` (no
files downloaded).

A damaged or unknown-format file reads as an empty cache (`LoadProblem` says why); a failed save keeps the new files in memory
(`WriteProblem`); it never throws for file problems. It is not thread-safe (use it from the main thread, like the client) and
not encrypted. Format and rules: PCR unity-sdk.

## 13. Login, account creation and command robustness

Slice 016 (FG-013, FG-015, FG-029, FG-016, FG-022). The breaking changes are listed as `016/BC-1` … `016/BC-12` in the release
notes; PCR platform §22 has the limits table and PCR unity-sdk the client rules.

### 13.1 The login flow

`LoginResponse.is_new_player` (SDK `LoginResponse.IsNewPlayer`) is `true` only for the login whose transaction created the
player. It is `false` for a returning player, for the loser of two racing first logins of one credential, for a second
device, for an unconfirmed `switch_account` and — the case to design for — **for the retry of a first login whose response
was lost**: the server committed the creation, so the retry is a normal login. Use the flag for presentation only (a welcome
screen); keep onboarding progress that must survive a lost response in the game's own state (an aggregate the game writes,
for example a `tutorialStep` that an account initializer seeds, section 13.2). The analytics login record's `isNewUser`
comes from the same value.

The login answer holds every client-visible section with its `rev`: **the login sections are the boot read**. Apply them and
mark the client ready; no second snapshot call is needed. The SDK stores the whole login before the first section event, and
a section the store held that the login neither carries nor keeps raises `SectionChanged` as removed (section 10.5), so a
read model driven by the events is right after every login, same player or not. From
`samples/SampleGame/KestrelDemo/Assets/SampleGame/SampleGameClient.cs`:

```csharp
var login = await client.LoginGuestAsync(localId, secret);
log($"Player {login.PlayerId}, server time {client.ServerNow:O}");

// The login answer holds every client-visible section with its rev: it is the boot read, no snapshot call (FG-013).
log($"new player: {login.IsNewPlayer}");
```

The guest credential is made once on the device and kept there (secure storage in a real game; KestrelDemo keeps it in
`PlayerPrefs`, `SampleGameFlow.StoredDevice`):

- `localId` (`string`): 1 to 64 characters of `A-Z`, `a-z`, `0-9`, `_` and `-` (`^[A-Za-z0-9_-]{1,64}$`). It only names the
  guest account, so it need not be secret; KestrelDemo uses `"dev-"` + 16 hex characters of a new GUID.
- `secret` (`byte[]`): 32 to 256 random bytes from a cryptographic generator (`RandomNumberGenerator`). It proves possession;
  the server stores only its HMAC, so a lost secret is a lost guest account. The same pair logs into the same player on every
  later start; a known `localId` with another secret is refused. Anything outside these rules is `BAD_REQUEST`.

**Session tokens (slice 019, FG-053).** A player has one session document; each login replaces it. The token is
`{playerId}.{secret}` (72 characters: the 28-character player id, a `.`, 43 base64url characters) and the server stores only its
SHA-256. Every token of an earlier login (or of a login that lost a race with another) answers `SESSION_REPLACED`, however
many logins ago it was replaced: show "signed in on another device" rather than logging in again by yourself, which would take
the session from that device. A token in the `v0.7.0` format (no `.`) or a forged one answers `UNAUTHENTICATED`: after the
upgrade every player logs in once more. The SDK is unchanged: it keeps the token in memory (`InMemorySessionStore`) and hands
`UNAUTHENTICATED` to the game like an expired session, which the game answers by logging in with its stored credential (a
game that logs in at every start, like KestrelDemo, never sends an old token). A game that stores the token itself (in a save,
a cookie, a test fixture) must accept the new length and the `.`, must not parse or build it (its secret carries a MAC the
server checks), and must not keep tokens of earlier logins (they are refused). Logout removes the session only while it still holds the token sent.

A section the server cannot read is left out and listed (section 13.3). Login store failures answer typed codes instead of
500 (016/BC-10): an ambiguous commit `COMMIT_UNKNOWN_RETRY` (503, retryable), an expired transaction or three lost insert races
`CONCURRENT_UPDATE` (409, retryable).

**What a failed login wrote (slice 022, FG-034)** — the same table as PCR identity and PCR unity-sdk. The identity mapping is
written outside and before the profile transaction (guest: a KV insert on the first login; provider: its own claim
transaction), so it exists after every failed first login past that step; the next login reuses it. Which failures keep
`is_new_player = true` for the retry: every "nothing" and "only the mapping" row, unless another login of the same identity (another
device, a parallel call) committed in between; after `COMMIT_UNKNOWN_RETRY`, `INTERNAL`,
`REQUEST_TIMEOUT` or no answer the creation may be committed and the retry may answer `false`.

| Code (HTTP) | What the failed login wrote | Retry of a first login | SDK retries the login |
| --- | --- | --- | --- |
| `RATE_LIMITED` (429), `BAD_REQUEST` (400), `UNAUTHENTICATED` (401), `IDENTITY_PROOF_INVALID` (401), `PROVIDER_UNAVAILABLE` (503) | nothing (answered before the mapping or right after reading it) | `is_new_player = true` unless another login of the same identity committed in between | `RATE_LIMITED` (guest and provider) |
| `ACCOUNT_SUSPENDED` (403), `ACCOUNT_DELETED` (401), `SWITCH_ACCOUNT` (409) | nothing (before the profile transaction or inside a rolled-back attempt) | — (the account exists) | no |
| `AGGREGATE_VERSION_AHEAD` (503), `AGGREGATE_UNREADABLE` (500) | of `profile`: nothing (read before the transaction or inside a rolled-back attempt); at a first login, an initializer's aggregate that cannot be read: **only the mapping** | — (existing account); first login: `is_new_player = true` unless another login of the same identity committed in between | no |
| `CONCURRENT_UPDATE` (409) | **only the mapping** (first login): the profile transaction expired or lost three races, the guest mapping vanished, the provider claim raced or expired | `is_new_player = true` unless another login of the same identity committed in between | **guest: yes** (same bytes, `retry_after_ms`, at most 2 retries — each counts against the per-device login rate limit — within `MaxRetries`); provider: no (single-use Play Games codes) |
| `COMMIT_UNKNOWN_RETRY` (503) | **may have committed** the profile (epoch + 1; first login: account, initializers, receipt) | may be `false` | no |
| `INTERNAL` (500) | failed transaction, failed initializer, or an ambiguous/failed provider claim (the claim runs before the profile transaction): at most the mapping; **after** the profile commit (session write, section read): the profile **may be committed** | may be `false` | no |
| `REQUEST_TIMEOUT` (503) | **may have committed**: the profile transaction ignores the request token, the session write and the section read take it | may be `false` | no |
| `NETWORK_ERROR`, `INVALID_RESPONSE` (SDK) | unknown | may be `false` | no (the game calls again) |

The SDK retries a guest login answered `CONCURRENT_UPDATE` by itself (same bytes, `retry_after_ms`, up to `MaxRetries`);
it never retries a login after an unknown outcome — the game shows a retry, and may use `ex.Error.IsDefinitelyNotCommitted`
(section 9; for a login it is the meaning of the code, because the SDK never resends an uncertain login) to retry silently when
nothing was committed.

### 13.2 Account initializers

An `IAccountInitializer` (namespace `GameServer.Accounts`) writes the starting state of a new account **in the transaction
that creates it**: either the profile and every initializer's writes commit together, or nothing does. Register it in the
module's `ModuleDescriptor.AccountInitializers`. From `tests/ConsumerFixture/src/Fixture.Game/FixtureWelcomeInitializer.cs`
and `FixtureModuleDefinition.cs`:

```csharp
public sealed class FixtureWelcomeInitializer : IAccountInitializer
{
    public const string Name = "fixture.welcome";
    public const string WelcomeText = "Welcome! Write your first note here.";

    public static AccountInitializerRegistration Registration { get; } =
        AccountInitializerRegistration.Of<FixtureWelcomeInitializer>(Name, [FixtureModuleDefinition.NotesAggregate]);

    public ValueTask<ErrorCode?> InitializeAsync(ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var maxLength = context.Config.GetFile<NotesRules>(FixtureModuleDefinition.RulesFile).MaxLength;
        var text = WelcomeText.Length <= maxLength ? WelcomeText : WelcomeText[..maxLength];
        context.Set(FixtureModuleDefinition.NotesAggregate, new NotesState { Text = text, Saves = 0 });
        return ValueTask.FromResult<ErrorCode?>(null);
    }
}

// FixtureModuleDefinition.Describe():
// Runs once per account, in the transaction that creates it (FG-015): the welcome note.
AccountInitializers = [FixtureWelcomeInitializer.Registration],
```

**Registration** is that list entry and nothing else: no DI registration is needed. The account writer creates the
initializer per transaction attempt from the root service provider (`ActivatorUtilities`), so only its constructor
dependencies (catalogs, options) must be in DI.

Rules (checked at startup; one report line per fault, 016/BC-9):

- **Name**: lowercase segments separated by dots (`^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$`) that start with the first segment of
  the module name and a dot (module `fixture` → `fixture.welcome`, module `sample.game` → `sample.starting_gold`); unique per
  deployment. A wrong name is the line `[module {m}] account initializer '{name}' has an invalid name. Fix: use '{prefix}<name>' in lowercase.`
  A module whose name does not start with a lowercase segment (`Sample.Game`) gets `[module {m}] module name '{m}' cannot prefix an account initializer. Fix: start the module name with a lowercase segment.` once instead of a prefix check.
- **Touches**: the aggregates it may read and write, never `profile`. `profile` plus the union of every initializer's touches
  is at most 4 aggregates (`CommandDescriptor.MaxTouches`); the claim markers of all initializers together are at most 2. A
  `Get`/`Set` outside the touches throws the runner's message naming the initializer
  (`Command 'identity.create_account (initializer fixture.welcome)' wrote aggregate 'inventory' which is not declared in Touches (DAT-09).`).
- **Purity**: like a command handler. The transaction may run it more than once (a conflict re-runs the attempt), so read
  only the context (`Config`, `Now`, `NewId`, `NewSeed`) and DI-injected catalogs; no I/O, clock or random of its own. It is
  created per attempt from DI (constructor injection). `NewId(purpose)` and `NewSeed(purpose)` are scoped to the initializer's
  name: two initializers that use the same purpose get different values, and every attempt of one login gets the same ones.
- **Order**: module registration order, then list order, over one shared context.
- **Receipt**: when an initializer changed an aggregate, reserved a claim or added an outbox entry, the creation writes one
  receipt `identity.create_account` (actor type `system`, actor id = the player); its outbox (the `ledger` analytics events of
  grants, slice 019) is relayed like a command's, and the receipt expires like any other. Without effects, only the profile is
  written.
- **Failure**: a returned code, a throw or a broken rule (aggregate size, an audit entry, receipt size) fails the creation:
  nothing is written, the login answers 500 `INTERNAL`, one Error line in category `GameServer.Accounts`
  (`Account creation of player {id} failed: … Nothing was created; the next login retries.`, never an exception message; the
  error middleware writes no second line, the request log records `INTERNAL`) and
  `account_initializer_failures_total{initializer, result}` plus `account_creations_total{result="failed"}`. The next login of
  the same credential retries the creation. A store failure inside the initializer's context calls (for example the read of
  a claim) is not the initializer's: it is the login's store failure (016/BC-10 codes, no `GameServer.Accounts` line). A
  claim with an empty key, or in a collection no module declares (or `receipts`, `pa_*`), fails before that read as a
  creation rule naming the initializer (`Command 'identity.create_account (initializer {name})': …`, `result="rule"`). The
  runner checks the same before a command's claim read.
- **Legacy accounts** (created before the initializer was registered) are never seeded later (no backfill). Two ways out:
  keep the old "init" game command for them (guarded by a state flag, as before), or — before launch — reset the dev and
  test data so every account is created with the initializer.

Test it host-free with the kit: `ForAccountInitializer(name, modules…)` runs it behind the account writer's view (system
actor for `p_test`, touches at their default state, operation `identity.create_account`), and `CheckAccountCreation()`
returns the writer's rule lines (empty = the creation commits); `PreviewAccountCreation()` returns the same lines in a
`CommitPreview` with what the creation commits and its sizes (`ResultBytes` 0, `ReceiptBytes` null when the creation writes,
claims and queues nothing, `Aggregates`). From
`tests/ConsumerFixture/tests/Fixture.Tests/FixtureInitializerTests.cs`:

```csharp
private static CommandContextDouble Creation(int maxLength) =>
    CommandContextDouble.ForAccountInitializer(FixtureWelcomeInitializer.Name, new IdentityModule(), new FixtureModule())
        .WithConfig(TestGameConfig.FromJson(
            new Dictionary<string, string> { [FixtureModuleDefinition.RulesFile] = $"{{\"maxLength\":{maxLength}}}" },
            "fixture-test"));

[Fact]
public async Task A_new_account_starts_with_the_welcome_note_and_the_creation_would_commit()
{
    var context = Creation(maxLength: 40);

    (await new FixtureWelcomeInitializer().InitializeAsync(context)).ShouldBeNull();

    context.Written<NotesState>(FixtureModuleDefinition.NotesAggregate)
        .ShouldBe(new NotesState { Text = FixtureWelcomeInitializer.WelcomeText, Saves = 0 });
    context.Outbox.ShouldBeEmpty();
    context.CheckAccountCreation().ShouldBeEmpty();
}
```

An initializer that grants writes the `ledger` analytics event to `context.Outbox` (kind `analytics`, slice 019); its `Payload`
is the stored JSON (camelCase) `{event, schemaVersion, timeField, fields}`, so assert it as
`context.Outbox.ShouldHaveSingleItem().Payload!["fields"]!["sourceType"]!.GetValue<string>()`. To check the creation
receipt against a smaller `ReceiptMaxBytes`, pass `WithCommandSettings(new CommandSettings { ReceiptMaxBytes = …,
ResultCompactMaxBytes = … })` (`CommandSettings` is in `GameServer.Platform`). Over the limit, the line is the account
writer's, which the writer also logs inside its `Account creation of player … failed:` line; an aggregate over its
`HardBytes` gives the second line:

```text
Command 'identity.create_account (initializer {name})' receipt would be {bytes} bytes; ReceiptMaxBytes is {limit}: the account writer refuses the creation and the login answers INTERNAL. Fix: fewer outbox entries (analytics events, audit) or raise GameServer:Commands:ReceiptMaxBytes.
Command 'identity.create_account (initializer {name})' would store aggregate '{aggregateId}' as {bytes} bytes; its HardBytes is {hardBytes}: the account writer refuses the creation and the login answers INTERNAL. Fix: keep the state smaller or split it into another aggregate.
```

Nothing is created and the next login retries. A creation that seeds three aggregates with one grant measured about 1.1 KB
on `v0.7.0` (zh-pvp-server: 1073 B), well under the default 4096; slice 019 receipts are smaller (no duplicate ids, a smaller
ledger entry) — re-measure with `PreviewAccountCreation().ReceiptBytes`.

Every new player of a host with an initializer that has effects gets one creation receipt; a test that counts a new
player's receipts or asserts `rev = 0` on a seeded section changes (016/BC-6).

### 13.3 Degraded reads

One broken aggregate no longer takes down the snapshot or the login (FG-029). Two codes:

| Code | Number | HTTP | Retryable | Cause |
| --- | --- | --- | --- | --- |
| `AGGREGATE_VERSION_AHEAD` | 24 | 503 | yes (`retry_after_ms = 1000`) | the stored `schemaVersion` is newer than the code's (a rolling deploy) |
| `AGGREGATE_UNREADABLE` | 25 | 500 | no | an upgrader is missing or threw, an envelope field has the wrong type, the state is missing, `null`, not a JSON object or does not deserialize, the `splits` field is damaged, the split state of an absent target cannot be built (`split_failed`, section 20.2), or the wire mapper threw |

- The snapshot, the login, a command replay, the command response after a mapper failure and the GM player view answer 200
  **without** the broken section and list it in `unavailable_sections` (`{id, code, code_number}`, ordered by id). A section is
  never sent with an empty payload; every other section is byte-identical (016/BC-3).
- A command that touches or reads a broken aggregate answers the typed error envelope before its handler and writes
  nothing (016/BC-4). A broken `profile` fails the login and every authenticated request with the code.
- The SDK marks the section and keeps its last good copy: `client.Sections.IsUnavailable(id)`,
  `client.Sections.Unavailable[id].Code`, event `AvailabilityChanged(id)`; the next `Set`/`Apply` of it clears the mark. A login
  of the **same** player keeps the copies it lists as unavailable and raises `SectionChanged` for each kept copy (unchanged;
  slice 022); another player's login starts empty (016/BC-8). On a login the availability event fires only for a change:
  once for a section that is readable again, never for one that is still unavailable with the same code. The mark is
  dropped only after the new copy is stored, so an `AvailabilityChanged` handler of a recovered section reads it (`TryGet`
  is `true`, the revision is the new one) for a login, a snapshot and a command update alike. `Clear()` (logout, deletion)
  raises `AvailabilityChanged` for every mark it drops.
  `AGGREGATE_VERSION_AHEAD` is retried by the SDK's retryable rule with the same bytes and request id.
- Show a recoverable state for a marked section (for example "this part of your account is being updated, try again"),
  and never treat a missing section as "default state": a write from that state would overwrite the real data.
- **Deploy order** (PCR platform §6, unchanged): deploy code that reads a new `schemaVersion` everywhere before any instance
  writes it. The degradation only keeps the other sections and the login working during the window; alert on
  `aggregate_read_failures_total{reason="version_ahead"}` during a deploy.

### 13.4 Command limits

The six `GameServer:Commands:*` settings are validated at startup, one line per value out of range (016/BC-2):
`GameServer:Commands:ReplayWindowHours` 1..168 (default 24), `GameServer:Commands:ReceiptRetentionHours` ≥ `ReplayWindowHours`
(default `ReplayWindowHours + 1`, slice 019), `GameServer:Commands:PerPlayerQueueLimit` 0..16 (2),
`GameServer:Commands:ReceiptMaxBytes` 1110..65536 (4096), `GameServer:Commands:ResultCompactMaxBytes` 64..16384 (512),
`GameServer:Commands:MaxAggregatesPerGame` 1..16 (16), plus the cross rule `⌈4·ResultCompactMaxBytes/3⌉ + 1024 ≤
ReceiptMaxBytes` (the largest result must fit its own receipt). The lower bound 1110 is that rule for the smallest result:
`⌈4·64/3⌉ + 1024` (1112 before slice 019). PCR platform §22 has every limit with its cost.

**Receipt size fix (slice 019, FG-040).** The result is stored as unpadded base64url, which JSON never escapes, so its stored
length is exactly `⌈4R/3⌉` and the startup rule now holds at run time. Before, the standard base64 of a result could contain
`+`, which the JSON writer escaped to six bytes (`\u002B`): a result within `ResultCompactMaxBytes` could still
overflow `ReceiptMaxBytes` and answer `COMMAND_OUTPUT_TOO_LARGE`. Old receipts (standard base64) still replay. The limit
applies at commit only: once the relay delivered the outbox, the receipt drops it and expires after
`ReceiptRetentionHours` (PCR platform §25).

Which to raise: `ReceiptMaxBytes` when a command adds many outbox entries; `ResultCompactMaxBytes` when a result is large
(prefer returning less: the result is stored base64url in the receipt and replayed byte-identical). An entry's size depends on
its payload: on `v0.7.0` the grant ledger entry of the economy module was about 278 bytes in the receipt (at 4096 about 11 of
them fit, at 16384 about 55); the slice 019 `ledger` analytics event is smaller (no player or actor copy, no null fields).
Measure your own command's entries with `PreviewCommit(outcome, encodeResult).ReceiptBytes` below instead of assuming a
number (no limit trick, no line to parse; slice 022, FG-035). Cost: every
receipt is stored until `ReceiptRetentionHours` after its commit (with its outbox only until the relay delivered it) and read
on every replay, so a larger limit means larger receipt documents at commit and more bytes per replay; the maximum (65536)
keeps a receipt within the 64 KiB document budget.

Going over a limit is the business rejection `COMMAND_OUTPUT_TOO_LARGE` (23, HTTP 200, not retryable, 016/BC-1) with details
`part` (`result` or `receipt`), `bytes` and `limit`; exactly at the limit commits. Nothing commits and no receipt is written,
so a retry with the same request id runs again and gets the same code. The server logs one Error line (`Command {Operation}
refused with COMMAND_OUTPUT_TOO_LARGE: {Part} is {Bytes} bytes, limit {Limit}. Fix: return less or raise
GameServer:Commands:{SettingName} (PCR platform §22).`) and counts `command_output_too_large_total{operation, part}`. Treat it as
a design bug of the command. Rejection details of every HTTP 200 code reach the client in `CommandResponse.details`
(module codes too, 016/BC-11): keep them safe to show.

Check it in a unit test instead of measuring on a file store: `CheckCommit(outcome, encodeResult)` checks the receipt with
the runner's own builder and `PreviewCommit(outcome, encodeResult)` reports the measured `ResultBytes`, `ReceiptBytes` and
aggregate `DocumentBytes` (section 5.1) — record those numbers in the game's PCR. From
`tests/ConsumerFixture/tests/Fixture.Tests/FixtureReceiptSizeTests.cs`:

```csharp
/// <summary>The endpoint's result mapping (<c>FixtureModule.MapPlayerApi</c>): the receipt stores these bytes.</summary>
private static byte[] Encode(object result) => new StringValue { Value = ((SaveNoteResult)result).Text }.ToByteArray();

[Fact]
public async Task A_save_fits_the_default_limits()
{
    var context = CommandContextDouble.Create(SaveNoteHandler.Operation, new IdentityModule(), new FixtureModule()).AsPlayer("p_1").WithConfig(Rules);

    var outcome = await new SaveNoteHandler().HandleAsync(new SaveNote(new string('n', 40)), context);

    outcome.IsOk.ShouldBeTrue();
    context.CheckCommit(outcome, Encode).ShouldBeEmpty();

    // The sizes the runner would store (slice 022, FG-035): no line to parse.
    var preview = context.PreviewCommit(outcome, Encode);
    preview.Commits.ShouldBeTrue();
    preview.ResultBytes.ShouldBe(Encode(outcome.Result!).Length);
    preview.ReceiptBytes!.Value.ShouldBeLessThanOrEqualTo(new CommandSettings().ReceiptMaxBytes);
    preview.Aggregates.ShouldHaveSingleItem().AggregateId.ShouldBe(FixtureModuleDefinition.NotesAggregate);
}
```

With `WithCommandSettings(new CommandSettings { ReceiptMaxBytes = … })` set to the game's value, a command whose receipt
would exceed it returns the runner's line. `CommandSettings` is in the namespace `GameServer.Platform` (`using
GameServer.Platform;`). Keep the value in one shared constant of the game's test project (for example
`GameLimits.ReceiptMaxBytes`, the same number as the host's `GameServer:Commands:ReceiptMaxBytes`), so the tests and the host
cannot drift apart:

```text
Command 'fixture.save' receipt would be {bytes} bytes; ReceiptMaxBytes is {limit}: the runner rejects the command with COMMAND_OUTPUT_TOO_LARGE (part receipt) and nothing commits. Fix: fewer outbox entries (analytics events, audit) or raise GameServer:Commands:ReceiptMaxBytes.
```

The host and the kit measure the **same** bytes only when the double gets the host's inputs: actor (ids, game, environment,
correlation id) through `WithActor`, `WithRequestId`, `WithReceiptId`, the host's config, `At` and the seeded revisions, as
`FixtureReceiptSizeTests.CheckAsync` does from a stored receipt. With the kit defaults (`p_test`, the default request id,
`test`/`test` scope) the measure differs by the length of those values, about 1–2 % of a typical receipt: leave that much
headroom below the limit, or match the inputs. The double applies the limit as given (the ranges are checked by the host at
startup). Seed the aggregates the command writes at the revision the host has (`Seed(id, state, rev)`): the receipt records
the new revisions.

### 13.5 Request ids and the pending store

A command whose answer is lost (app killed, network gone after the server committed) has an unknown outcome. Resending it
with the **same request id and the same bytes** replays the committed command instead of running it twice (CMD-02, within
`GameServer:Commands:ReplayWindowHours`, default 24 h).

- `GameServerClient.NewRequestId()` returns a lowercase UUID; pass it (or `null` = generated) as the fourth argument:
  `SendCommandAsync(route, request, parser, requestId)`. Every retry of the call sends it; `CommandResult.RequestId` and
  `GameServerError.RequestId` carry it. An id that is not a UUID in format D throws `ArgumentException` before any network
  call. The three-argument call is unchanged.
- A lost response surfaces only after the SDK's own retries: `GameServerClientOptions.MaxRetries` (default 4) more attempts
  with the same request id and bytes, then `GameServerException` with `NETWORK_ERROR` (or the last retryable code). Only
  then is the outcome unknown to the game.
- `GameServerClientOptions.PendingCommands` (opt-in, default null): with a store, every command is recorded before its first
  attempt and removed once the server answered it (a command response with any code, or an error that is not retryable). It
  stays when the outcome is unknown (no response, an unreadable response, a retryable last answer, cancellation) and when the
  request was refused before the command ran (`UNAUTHENTICATED`, `SESSION_REPLACED`, `ACCOUNT_*` such as
  `ACCOUNT_SUSPENDED`): resend it after the next login. `ACCOUNT_DELETED` is a final answer and removes the entry: no later
  login of that account can run it. Login, logout, snapshot, config and time calls never touch it. The SDK never resends by itself.
- **Sending an id that is already pending** (`SendCommandAsync` with the entry's `RequestId`, slice 022 review r3): the call is
  a resend. Re-recording keeps the first send's time (`RecordedAtServerUtc`), so repeated resends never keep the entry younger
  than the server's replay window. An `Expired` id (a resend may run the command again on the server) or an `OtherPlayer` id
  (never taken over by this session) is refused with `InvalidOperationException`, and the same id with other bytes or another
  route with `ArgumentException`, before any request or disk write. Without a session the call throws the client
  `UNAUTHENTICATED` first and leaves the entry as it is; for a pending id that error has `IsDefinitelyNotCommitted` false (the
  earlier call may have committed, review r4 m1). Prefer `ResendPendingAsync(entry, parser)`.
- **A token cancelled before the call** still records the entry (the record comes first) and sends nothing: the call throws
  `OperationCanceledException`, and a later resend runs the command for the first time (`Replayed` is `false`).
- The stores: in Unity `UnityPendingCommandStore.Create(environmentName)` →
  `Application.persistentDataPath/gameserver-pending/{environmentName}` (the config-cache name rule, section 12.8; iOS no
  backup; Editor check `UnityPendingCommandStore.NameProblem(name)`, which returns the message with "pending command store"). Outside Unity (a console client, a bot, an SDK test) `PendingCommands = new PersistentPendingCommandStore(folder)`
  keeps the entries in `folder` across restarts, and `InMemoryPendingCommandStore` keeps them for the life of the process
  (bots and tests that do not restart). **One client per folder**, used from one thread (the Unity main thread). From
  `samples/SampleGame/KestrelDemo/Assets/SampleGame/SampleGameClient.cs`:

```csharp
// How long a pending command may wait for its resend (the SDK default, named here because the resend loop uses it too).
static readonly TimeSpan PendingCommandMaxAge = TimeSpan.FromHours(23);

var client = new GameServerClient(
    new GameServerClientOptions(serverUrl, Application.version, platform, Application.buildGUID)
    {
        // A command whose answer was lost (app killed, network gone) stays on disk until the next start (FG-022).
        PendingCommands = UnityPendingCommandStore.Create("local"),
        PendingCommandMaxAge = PendingCommandMaxAge,
    },
    new UnityWebRequestTransport(),
    config: UnityConfigCache.Create("local"));
```

- **After login**, list `client.PendingCommands` (before login every entry is `OtherPlayer`: there is no session).
  `StatusOf(entry)` is `Resendable`, `OtherPlayer` (another player's, or no session) or `Expired`. Resend the `Resendable`
  ones with `ResendPendingAsync(entry, parser)` (a committed command answers `Replayed` with its original receipt), discard the
  `Expired` ones with `DiscardPendingCommand(id)` after deciding from the player's state, and leave young `OtherPlayer`
  entries alone: they are another account's on this device and become `Resendable` when that player logs in again.
  `StatusOf` reports `OtherPlayer` before `Expired`, so an `OtherPlayer` entry never turns `Expired` on its own; discard it
  once `client.ServerNow - pending.RecordedAtServerUtc` reaches `PendingCommandMaxAge` (that player may never log in here
  again, for example a deleted account; for that player it would be `Expired` anyway). `PendingCommands` is a read-only
  snapshot, so resending or discarding inside the `foreach` is safe, but an entry of the snapshot may already be gone when
  the loop reaches it (an earlier resend's answer removed it): check `IsPending` (the helper below) first. Read
  `PendingCommands` again for the current entries. Same file (`PendingCommandMaxAge` is the sample's constant, also passed
  to `GameServerClientOptions.PendingCommandMaxAge`):

```csharp
// PendingCommands is a snapshot: a resend or a discard inside the loop does not change it.
foreach (var pending in client.PendingCommands)
{
    // The snapshot predates the loop: an earlier resend may already have removed this entry.
    if (!IsPending(client, pending.RequestId))
    {
        continue;
    }

    var status = client.StatusOf(pending);
    log($"pending {pending.RequestId} {status}");
    var tooOld = client.ServerNow - pending.RecordedAtServerUtc >= PendingCommandMaxAge;
    if (status == PendingCommandStatus.Expired || (status == PendingCommandStatus.OtherPlayer && tooOld))
    {
        client.DiscardPendingCommand(pending.RequestId);
        continue;
    }

    if (status != PendingCommandStatus.Resendable)
    {
        continue;
    }

    bool replayed;
    switch (pending.Route)
    {
        case SampleGameRoutes.BattleStart:
            replayed = (await client.ResendPendingAsync(pending, StartBattleResult.Parser)).Replayed;
            break;
        case SampleGameRoutes.BattleEnd:
            replayed = (await client.ResendPendingAsync(pending, EndBattleResult.Parser)).Replayed;
            break;
        case SampleGameRoutes.ShopBuy:
            replayed = (await client.ResendPendingAsync(pending, BuyItemResult.Parser)).Replayed;
            break;
        default:
            // A route this build no longer sends: nothing to parse its result with.
            client.DiscardPendingCommand(pending.RequestId);
            continue;
    }

    log($"resent {pending.RequestId}: replayed={replayed}");
}
```

The `case` labels compare with the generated route constants, which are relative to the SDK base URL and have **no leading
slash** (`SampleGameRoutes.BattleEnd` is `"api/v1/battle/end"`); `PendingCommand.Route` is the same string.

For a command whose outcome is unknown after the SDK's retries (KestrelDemo's battle end, with a cancellation token), and the
`IsPending` helper both loops use:

```csharp
static bool IsPending(GameServerClient client, string requestId)
{
    foreach (var pending in client.PendingCommands)
    {
        if (pending.RequestId == requestId)
        {
            return true;
        }
    }

    return false;
}

var endRequestId = GameServerClient.NewRequestId();
try
{
    var end = await client.SendCommandAsync(
        SampleGameRoutes.BattleEnd,
        new EndBattleRequest { BattleId = start.Result!.BattleId, Won = true },
        EndBattleResult.Parser,
        endRequestId,
        cancellationToken);
    log($"EndBattle → {end.Code}");
}
catch (GameServerException) when (IsPending(client, endRequestId))
{
    // Unknown outcome (no answer after the retries): the store keeps it and the next start resends it.
    log($"EndBattle → pending {endRequestId}");
}
catch (OperationCanceledException) when (IsPending(client, endRequestId))
{
    // Cancelled (the scene closed): it may or may not have reached the server; the store keeps it for the next start.
    log($"EndBattle → cancelled, pending {endRequestId}");
}
```

A `GameServerException` whose entry was removed is a final answer (for example `IDEMPOTENCY_PAYLOAD_MISMATCH`): handle it
like any error. Rejection details (`CommandResult.Response.Details`, `GameServerError.Details`) are strings, numbers
included: `COMMAND_OUTPUT_TOO_LARGE` gives `{ part: "receipt", bytes: "4120", limit: "4096" }`; parse them with
`int.Parse(…, CultureInfo.InvariantCulture)`.

- **Max age vs replay window**: `GameServerClientOptions.PendingCommandMaxAge` (default 23 h, at most 168 h) marks entries
  `Expired` on the server clock, so a device clock change does not move it. Keep it below the server's `ReplayWindowHours`:
  after the window a resend would run the command again instead of replaying it. Raise both together if the game must
  survive longer offline periods.
- A disk failure never stops a command: the store keeps the entry in memory and reports `WriteProblem`; damaged files are
  skipped and named in `LoadProblem`. File format and the crash table: PCR unity-sdk.

### 13.6 Run the fixture host and an SDK console by hand

To try sections 13.1–13.5 against a real socket, run the consumer fixture's host on the Local flavor (from
`tests/ConsumerFixture`):

```text
dotnet run --project src/Fixture.Host --no-launch-profile -- --environment Local --urls http://127.0.0.1:5098
```

- **`--urls`**: always pass a free port. The flavor's own `Urls` (`appsettings.Local.json`, port 5180) may be held by a
  developer's `run-local`.
- **Short paths**: the Local flavor writes its file store, analytics and logs to `tests/ConsumerFixture/.local/`
  (`FileStore:Folder`, `GameServer:Analytics:Directory`, `Observability:Logging:Directory`). When the repository sits in a
  deep folder, the file store's document paths can pass the Windows path limit; move the folders to a short path on the
  command line: `--FileStore:Folder=D:\zfx\data --GameServer:Analytics:Directory=D:\zfx\analytics --Observability:Logging:Directory=D:\zfx\logs`.
- **`.local`** is git-ignored. `FixtureHostSmokeTests` tolerates it (it checks that its own factory wrote nothing there);
  delete it to start the next hand run from an empty store.
- Stop the host with Ctrl+C.

A scratch console that drives it with the SDK references `sdk/GameServer.Client/GameServer.Client.csproj` and uses
`HttpClientTransport` with `PendingCommands = new PersistentPendingCommandStore(folder)` (section 13.5). To compile it as
the Unity package does (C# 9), set `<LangVersion>9.0</LangVersion>` **and** `<ImplicitUsings>disable</ImplicitUsings>`:
implicit usings are `global using` directives (C# 10), so a C# 9 project that inherits `ImplicitUsings` from a
`Directory.Build.props` (section 2) does not compile; write the `using` lines yourself.

## 14. GM API contract

The framework serves a GM console from the **GM document**: the OpenAPI 3.1 description of every `/gm/**` endpoint of the
host, with `x-gm-*` keys a generic console reads (menus, forms, lists, confirmations). The console is framework work
(GM-2..GM-4); a game ships no frontend. Its part is to describe its own GM routes well (Vietnamese guide
`docs/guides/module-authoring.md` section 5.4) and to keep a committed copy of its document that CI compares with the host.

### 14.1 Routes a console uses

| Route | Auth | Answer |
| --- | --- | --- |
| `GET /gm/v1/auth/methods` | Public (allowlisted by its declaration, no configuration) | `{ "local": bool, "sso": bool }`: local accounts (development tools) and SSO (`Gm:Oidc` configured) |
| `GET /gm/v1/me` | `gm.access` | the signed-in staff, its permissions, `frameworkVersion` and `gameVersion` of the answering instance |
| `GET /gm/v1/console/openapi.json` | `gm.access` | the GM document, in **every** environment; strong `ETag`, `Cache-Control: private, no-cache`, `304` on a matching `If-None-Match` |
| `GET /gm/v1/openapi/gm.json` | Public, Development/Test only | the same document (unchanged route) |

The document is generated on the first catalog request (never at host start) and kept for the process. It holds no version,
no `servers` entry and no configuration value, so one composition has one document; flavors differ only by their
conditional routes (local login with development tools, SSO routes with `Gm:Oidc`).

### 14.2 What the document says about a GM route

- `operationId` = route name, tag = area (route-name segment before the first dot), `summary` from `WithSummary`.
- `x-gm-kind` (`command` / `query` for GET / `action`), `x-gm-operation` (commands), `x-gm-target` (`player` when the template
  has `{playerId}`, else `global`), `x-gm-confirm` (`simple` / `typed`, mutations only), `x-gm-paged` (paged lists),
  `x-gm-permission` and `x-gm-csrf`.
- GM commands (`MapGmCommand`): request body, `playerId` path parameter, required `X-Request-Id` header, `GmCommandResponse`.
- Request bodies: `required` lists exactly the `[Required]` properties and `reason`; DataAnnotations become JSON Schema
  keywords; `[GmOptions("<route>")]` becomes `x-gm-options`. The server enforces the same rules before `toDomain` and answers
  `400 BAD_REQUEST` with `errors` (JSON path → messages).

### 14.3 The snapshot test (CI-01)

One kit call over the game's real host (`LocalFlavorFactory<Program>`, section 5.2) writes or compares the committed
document. From `tests/ConsumerFixture/tests/Fixture.Tests/FixtureGmOpenApiTests.cs`:

```csharp
// The repository root of the game: walk up from the test output to the folder holding src/<Host> (here src/Fixture.Host).
private static string FixtureRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "Fixture.Host")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
}

private static string Committed => Path.Combine(FixtureRoot(), "docs", "api", "gm-openapi.json");

[Fact]
public async Task The_committed_gm_document_is_what_the_game_host_serves()
{
    await using var factory = new LocalFlavorFactory<Program>();
    if (Environment.GetEnvironmentVariable("UPDATE_OPENAPI") == "1")
    {
        await GmOpenApiSnapshot.WriteAsync(factory.Services, Committed);
    }

    (await GmOpenApiSnapshot.DiffAsync(factory.Services, Committed)).ShouldBeEmpty();
}
```

- `GmOpenApiSnapshot.GetDocumentAsync(services)` returns the canonical text the catalog route serves (indented JSON, LF, one
  final newline, UTF-8 without BOM); `WriteAsync(services, path)` writes it (folder created, temporary file replaced);
  `DiffAsync(services, path)` returns `""` when equal (line ends ignored: a CRLF checkout is equal), otherwise the first
  differing line with both texts and the write hint; a missing file is a message, not an exception. `TestHost` overloads exist
  for `WriteAsync` and `DiffAsync`.
- Run it once in write mode, read the file, run it again without the variable (it must pass), commit
  `docs/api/gm-openapi.json`. Git Bash: `UPDATE_OPENAPI=1 dotnet test --project tests/<Game>.Tests --filter-class
  "*GmOpenApiTests"`; PowerShell: `$env:UPDATE_OPENAPI='1'; dotnet test …; Remove-Item Env:UPDATE_OPENAPI`. A failing run in
  CI means the GM contract changed: review the diff, then rewrite and commit (bump checklist, section 11).
- The committed file is the input of console code generation (GM-2): keep it at `docs/api/gm-openapi.json`.

### 14.4 A GM command of the game

The fixture's `fixture.note_set` (`tests/ConsumerFixture/src/Fixture.Game/FixtureGmNote.cs`, mapped in
`FixtureModule.MapGmApi`) is a complete example: a body with `[property: Required, StringLength(140)] string? Text` and
`[property: GmOptions("fixture.note_presets")] string? Preset`, an option route `GET /gm/v1/fixture/note-presets` answering a
`GmOptionList`, a `WithSummary` on both. The host adds `GmModule` (`.AddModule<GmModule>()`, project reference
`$(GameServerRoot)src/GameServer.Modules.Gm.Adapters/GameServer.Modules.Gm.Adapters.csproj`). A `[GmOptions]` that names no GM
GET route of the host fails startup with one report line. GM routes generate nothing for Unity (WireGen selects Player and
Host surfaces only). Register the command in `ModuleDescriptor.Commands`, its permission in `Permissions` and **both**
declarations (command and option route) in `Routes`; give the option route the command's permission. Exercise the command in
tests as `FixtureGmOpenApiTests.The_game_gm_command_enforces_its_annotated_body` does: `LocalFlavorFactory<Program>`, the
test-authentication GM headers (`TestAuthenticationHandler.GmHeader` = staff id, `GmPermissionsHeader` = the permission;
development flavors only, no CSRF needed) and an `X-Request-Id` UUID header. Module-authoring guide §5.4 has the full code
with its `using` lines.

## 15. GM console for a game

The framework ships the GM console (slice 018, GM-2): a static web app in `framework/gm-console` that calls the game host's
GM API from its own origin on the same site (`https://gm.<env>.<domain>` → `https://gm-api.<env>.<domain>`). A game
without pages of its own deploys the framework's default app; it writes no frontend code. Full guide (Vietnamese, with the
security rules and troubleshooting): `docs/guides/gm-console.md`.

### 15.1 CI recipe (game without pages, Q18)

A separate job of the game's CI; Node **22.20** is needed in this job only (`framework/gm-console/.nvmrc`; `engine-strict`
refuses an older Node). `dotnet build` and `dotnet test` never need Node.

```bash
npm ci --prefix framework/gm-console                 # exact versions from the framework's package-lock.json
npm run build -w app --prefix framework/gm-console   # → framework/gm-console/app/dist/ (same build for every environment)
npm run check:dist --prefix framework/gm-console     # optional: no inline script, no third-party URL, no config.json, ≤ 500 KB gzip
```

The budget is **≤ 500 KB gzip** for the JS+CSS that `index.html` loads (`check:dist` prints it, about 185 KB today). Vite prints
the raw size (about 510 kB for the JS file) and may warn about a large chunk: that is fine.

Then, per environment:

1. Copy `framework/gm-console/app/dist/` and add that environment's `config.json` next to `index.html` (`dist/` never contains
   one):

   ```json
   { "apiBaseUrl": "https://gm-api.beta.example.com", "gameId": "zhpvp", "environmentId": "beta" }
   ```

   `apiBaseUrl`: absolute `http`/`https` URL of the GM API, no query, fragment or user info; `gameId` and `environmentId`:
   1..64 characters, equal to what `GET /gm/v1/me` of that host returns (otherwise the console blocks with "Wrong server").
   Schema: `framework/gm-console/deploy/config.schema.json`.
2. Apply the response headers of `framework/gm-console/deploy/security-headers.json` on the static host (table
   `deploy/headers.md`, nginx example `deploy/nginx.conf.example`), with `{{apiOrigin}}` in the CSP `connect-src` replaced by the
   origin of `apiBaseUrl`. They must be HTTP response headers, not `<meta>`.
3. Upload to a **custom domain under the company domain with TLS**, on the same site as the GM API. A CDN/PaaS default
   domain (`*.cloudfront.net`, `*.pages.dev`, …) is another site and is not supported.

To try the result locally: `GM_CONSOLE_CONFIG=<absolute path of a config.json> npm run preview --prefix framework/gm-console`
serves `dist/` on `http://localhost:5173` with the reference headers and that file (PowerShell: set
`$env:GM_CONSOLE_CONFIG` first).

### 15.2 Server settings per environment

| Key | Environment with a console | Environment without a console |
| --- | --- | --- |
| `Gm:Cors:AllowedOrigins` | `["https://gm.<env>.<domain>"]` — exactly one origin outside Development | unset |
| `Gm:Console:BaseUrl` | `https://gm.<env>.<domain>/` — same origin, path ends with `/`, `https` outside Development | unset |
| `Gm:Cookies:SameSite` | unset (`Lax`) | unset |

Both console keys go together (one without the other fails startup). As environment variables:
`GM_CORS_ALLOWEDORIGINS_0`, `GM_CONSOLE_BASEURL`. SSO then returns to the console
(`BaseUrl#/login?error=sso_denied` on a denial); the identity provider's redirect URI stays
`https://<GM API host>/gm/v1/auth/sso/callback`. Behind a TLS-terminating proxy, `GameServer:Hosting:ForwardedHeaders` must be
enabled (the CSRF route needs HTTPS outside Development). The game's Local flavor may use the framework's local values
(`http://localhost:5173` and `http://localhost:5173/`) to run the console against the game host with `npm run dev`.

### 15.3 Deploy order, sign-out, tests

- Deploy the **server first**, then the console built from the same framework tag. Between the two, the console warns when the
  framework `major.minor` differs and blocks only on another game or environment.
- The first deploy of a framework with slice 018 signs every staff member out once (new cookie names, section 11 BC-1).
- Game tests that pin `gs_gm` (cookie name, `Path=/gm`) or list `gm.ui` for every flavor change: in Development the cookies
  are `gs_gm_dev` / `gs_gm_dev_csrf` with `Path=/`; `gm.ui` exists only with development tools (section 11, BC-1, BC-8).

### 15.4 Pages of the game (later)

Pages and player tabs of a game's own come with GM-4 (a game workspace with `framework/gm-console/packages/shell` and
`createGmConsole({ extensions })`); GM commands of the game appear in GM-3's generic forms from the GM document (section 14)
without frontend code. Points seen while preparing GM-4 (slice 018 T064): the game workspace must include the whole
`framework/gm-console` folder (the shell's tsconfig extends `tsconfig.base.json`), the game app defines its own build stamp,
a game theme ships its CSS variables as static CSS (the CSP keeps `style-src 'self'`), and the game root needs its own
`.npmrc` with `@gameserver:registry=https://registry.invalid/` (npm reads the `.npmrc` of the workspace root it runs in; without
it a missing workspace link could resolve `@gameserver/gm-shell` from the public registry).

## 16. Add a query (slice 020, v0.8.0)

A **query** is a read-only module operation: it reads aggregates by key and answers, with no transaction, no receipt, no
outbox, no claim and no write (FG-048). Use it for anything that only looks, e.g. another player's profile card; use a command
for anything that changes state. Commands and queries share one operation namespace (`<module>.<name>`), so a name is either a
command or a query, never both.

### 16.1 Declare, register, route, map

From `tests/ConsumerFixture/src/Fixture.Game/FixtureModuleDefinition.cs` (business project, no ASP.NET):

```csharp
public sealed record CardTitleQuery(string PlayerId);

public sealed record CardTitleResult(string Title);

public sealed class CardTitleHandler : IQueryHandler<CardTitleQuery, CardTitleResult>
{
    public const string Operation = "fixture.card_title";

    public static QueryDescriptor Descriptor { get; } = new(Operation, reads: [FixtureModuleDefinition.CardAggregate], target: QueryTarget.AnyPlayer);

    public async ValueTask<QueryOutcome<CardTitleResult>> HandleAsync(IQueryContext context, CardTitleQuery request, CancellationToken cancellationToken)
    {
        var card = await context.ReadAsync<CardState>(request.PlayerId, FixtureModuleDefinition.CardAggregate, cancellationToken);
        return card.IsAvailable
            ? QueryOutcome<CardTitleResult>.Ok(new CardTitleResult(card.State.Title))
            : QueryOutcome<CardTitleResult>.Reject(FixtureErrors.PlayerUnavailable);
    }
}

// FixtureRoutes
public static RouteDeclaration CardTitle { get; } = RouteDeclaration.Query(CardTitleHandler.Descriptor, CardTitleTemplate);

// FixtureModuleDefinition.Describe()
Queries = [Query.Define<CardTitleQuery, CardTitleResult>(CardTitleHandler.Descriptor).HandledBy<CardTitleHandler>()],
Routes = [/* … */ FixtureRoutes.CardTitle, /* … */],
```

And the adapter (`FixtureModule.MapPlayerApi`, `using GameServer.Platform.Web.Queries;`):

```csharp
routes.MapPlayerQuery<StringValue, CardTitleQuery, CardTitleResult>(
    FixtureRoutes.CardTitle,
    request => string.IsNullOrEmpty(request.Value)
        ? throw new GameServerException(CoreErrorCodes.BadRequest, "player id is required.")
        : new CardTitleQuery(request.Value),
    result => new StringValue { Value = result.Title });
```

`MapPlayerQuery` applies the player endpoint (profile, gate, timeout, body limit), parses the body, runs the query and writes a
`QueryResponse { code, result, server_time_utc_ms, details }`. `X-Request-Id` is optional (correlation only: there is no replay).

### 16.2 The descriptor rules (startup)

| Rule | Startup line when broken |
| --- | --- |
| name `<module>.<name>` in lowercase, unique across commands and queries | `[module X] query 'op' has an invalid name …` / `… has the name of a command of module 'Y' …` / `… is already registered …` |
| `Reads`: 1..8 distinct registered aggregate ids | `… reads {n} aggregates …` / `… reads unknown aggregate 'id' …` |
| profile Player only (GM reads use the GM API) | `… uses profile {P} …` |
| `QueryTarget.AnyPlayer`: every aggregate in `Reads` is client-visible | `… may read any player but declares server-only aggregate 'id' …` |
| `QueryTarget.AnyPlayer`: `maxOtherPlayers` is 1..100 (default 20; after `v0.8.1`) | `… may read {n} other players per request. Fix: set maxOtherPlayers on the QueryDescriptor to 1..100.` |
| a query route maps a registered query with the same operation, a command route a command | `[endpoint …] runs command 'x' but route … declares query 'x' …` and the reverse |
| handler constructor reaches no store, reader, writer, runner, store initializer, raw store access or `IServiceProvider`, also through `IEnumerable<T>`, `Lazy<T>`, `Func<T>` or an array (review r1 M2, r2 m2) | `… handler H takes IKeyValueStore 'store': a query reads only through IQueryContext …` |
| hidden members of an aggregate an `AnyPlayer` query reads can come back as defaults (review r1 M1) | `[aggregate id] hidden member 'X' is required, and query 'op' reads the aggregate of other players …` |

`QueryTarget.Self` (the default) reads the caller only, server-only aggregates included. `AnyPlayer` reads anyone, client-visible
aggregates only.

**The other-player limit (after `v0.8.1`).** One request of an `AnyPlayer` query reads, or asks the status of, at most
`maxOtherPlayers` distinct other players (`QueryDescriptor.DefaultMaxOtherPlayers` = 20). The request that asks for one more is
answered `BAD_REQUEST` before that player is looked up, with one Warning line naming the query and the limit. The caller, malformed
ids and a player asked for twice are not counted. A query that shows a list (a leaderboard page, a friends list) declares its page
size: `new QueryDescriptor(Operation, reads: […], target: QueryTarget.AnyPlayer, maxOtherPlayers: 50)`
(`QueryDescriptor.MaxOtherPlayersLimit` = 100; split larger lists into several requests). Each other player costs a status lookup
and one read per aggregate, in the request's time budget. `QueryContextDouble` applies the same limit.

### 16.3 What the handler sees (run time)

- `ReadAsync<TState>(playerId, aggregateId)` returns a `QueryRead<TState>`: `IsAvailable` + `State` (the default state when the
  player never wrote that aggregate), or `Unavailable`. **Unavailable** is one value for an unknown player, a malformed id, an
  account with a pending deletion and a purged account (no existence leak). Map it to a code of your game (the sample uses
  `PLAYER_UNAVAILABLE`, the fixture `FIXTURE_PLAYER_UNAVAILABLE`). A banned player is still shown. A target profile that cannot be
  read (broken, or written by a newer version during a rolling deploy) is `Unavailable` too: its typed failure would reveal the player.
- **Another player's state comes without its hidden members.** The members the aggregate's wire mapper declares `Hidden` (FG-027,
  e.g. `profile`'s `Ban`, `Deleted`, `Identities`) are removed before the handler sees another player's state and come back as their
  defaults: a handler cannot leak what the framework hides even from the owner's own client. The caller's own state (a `Self` query, or
  an `AnyPlayer` query reading the caller) is whole. Startup refuses a hidden member that cannot come back as its default (a `required`
  member, a constructor parameter of a non-nullable reference type without a default value, or a non-nullable reference member whose
  default is null, e.g. `string Secret { get; init; } = null!`) on an aggregate an `AnyPlayer` query reads. The last case is found by
  deserializing the declaring type from `{}`; when its constructor refuses default arguments the rule cannot tell, and the member comes
  back as whatever that constructor gives it.
- `GetPlayerStatusAsync(playerId)` gives the same status without reading an aggregate. The caller is always `Active`.
- Reading an aggregate not in `Reads`, or another player from a `Self` query, is a module bug: the client gets `INTERNAL`.
- A broken stored aggregate throws the typed read failure (`AGGREGATE_UNREADABLE` / `AGGREGATE_VERSION_AHEAD`, `details.aggregate`);
  catch `GameServerException` with that code to answer your own code, or let it through.
- A read the store did not answer in time (a Couchbase timeout or temporary failure, `TransientStoreException`) answers the
  retryable 503 `REQUEST_TIMEOUT` with `retry_after_ms` 1000 and one Warning (after `v0.8.1`; before: `INTERNAL`). Do not catch it
  in the handler. The same holds for snapshot, section and login reads; a command's commit keeps `COMMIT_UNKNOWN_RETRY`. In a
  `TestHost`, `host.Store.Faults.TransientReads = true` makes every read fail that way until it is set back.
- **Never answer `SESSION_REPLACED`, `ACCOUNT_DELETED`, `ACCOUNT_SUSPENDED`, `SWITCH_ACCOUNT`, `MAINTENANCE` or `UPDATE_REQUIRED`**,
  from the handler or from the request mapping (`toDomain`): the SDK acts on them for the whole client (ends the session, blocks the
  account, raises the maintenance or update event). The framework turns them into `INTERNAL` with one Error log line. A rejection with
  `OK` is `INTERNAL` too.
- A rejection with an HTTP 200 code is `QueryResponse.code` (+ `details`); any other code is the error envelope, as for commands.
- Queries have their own per-player limiter (`GameServer:Queries:PerPlayerConcurrency`, default 2, allowed 1..8;
  `GameServer:Queries:PerPlayerQueueLimit`, default 4, allowed 0..16; beyond: `RATE_LIMITED`, retry after 500 ms), separate from
  the command queue: a player's queued commands do not block its queries. They do share the per-instance `gs-command` limiter with
  commands (`RATE_LIMITED`, retry after 1000 ms). A caller banned from commands may still query.
- **Handler constructor:** the handler is created from the host's root services, so startup refuses a constructor parameter that is or
  reaches (through a concrete class's constructor, or as the type argument of `IEnumerable<T>`, `Lazy<T>`, `Func<T>` or an array's
  element type) a store, `PlayerSnapshotReader`, `IPlayerAggregateWriter`, a runner, the outbox, analytics, `IStoreInitializer`, a raw
  store access type (`IRawStoreAccess`: `CouchbaseConnection`, `FileDocumentStore`) or `IServiceProvider`: everything a query reads
  goes through `IQueryContext`. A logger's category (`ILogger<T>`) is not followed. An interface the game implements itself
  cannot be followed before DI exists; keep store access out of it.

### 16.4 Unit test — `QueryContextDouble` and `QueryCheck`

From `tests/ConsumerFixture/tests/Fixture.Tests/CardTitleHandlerTests.cs`:

```csharp
private static QueryContextDouble Context() =>
    QueryContextDouble.Create(CardTitleHandler.Operation, new IdentityModule(), new FixtureModule()).AsPlayer("p_1");

[Fact]
public async Task Another_players_card_title_is_answered()
{
    var context = Context().Seed("p_2", FixtureModuleDefinition.CardAggregate, new CardState { Title = "Knight" });

    var report = await QueryCheck.RunAsync(new CardTitleHandler(), context, new CardTitleQuery("p_2"));

    report.IsOk.ShouldBeTrue();
    report.Outcome!.Value.Result.ShouldBe(new CardTitleResult("Knight"));
    report.Reads.ShouldBe([new RecordedRead("p_2", FixtureModuleDefinition.CardAggregate)]);
}
```

The double wraps the runner's own context, so the declared-reads, target and malformed-id rules throw the runner's messages
(collected in `Violations`), and another player's state comes without the members the modules' wire mappers hide. `Create` runs the
host's startup rules of the query (client-visible reads, handler constructor, hidden members) and throws `ArgumentException` with
their lines. Configure (`AsPlayer`, `WithActor`, `At`, `WithConfig`, `Seed(playerId, aggregateId, state)`,
`Break(playerId, aggregateId, reason)`, `WithStatus(playerId, status)`) before the handler runs. Another player is `Active` when
it has a seed or a broken aggregate, `Unavailable` otherwise, unless `WithStatus` says so. `QueryCheck.RunAsync` never throws for
what the handler does: `report.Code` is the code the client would get (`INTERNAL` for a violation, another exception or an
account code).

### 16.5 Unity

WireGen labels a query route `query <op>` in the generated route constant. Send it with `SendQueryAsync`
(`tests/ConsumerFixture/client/Assets/FixtureClientUsage.cs`):

```csharp
public static Task<QueryResult<StringValue>> CardTitleAsync(GameServerClient client, string playerId, CancellationToken cancellationToken = default) =>
    client.SendQueryAsync(FixtureRoutes.FixtureCardTitle, new StringValue { Value = playerId }, StringValue.Parser, cancellationToken);
```

The SDK retries a query like a read (transport failures, retryable codes), with a new request id per call; it never records a
query in the pending-command store and applies no section. `QueryResult<T>` holds `Code`, `IsOk`, `Value` and `Details`; a
business code is a result, a non-200 code throws `GameServerException`.

## 17. In-app purchases (slice 023, v0.8.0)

PCR iap is the reference (flow, codes, startup lines); this section is what a game and its client do.

### 17.1 What the client must do with a purchase

The server verifies the receipt and grants; it never acknowledges (Google) or finishes (Apple) the store purchase. The client does,
and only when the server kept the payment: `IapPurchases.ShouldAcknowledge(result)` (SDK, PCR unity-sdk) is true for a committed
answer (`OK`, `PURCHASE_PARKED`) and for `ALREADY_GRANTED`, false for every rejection and every thrown error.

| Answer of `FrameworkRoutes.IapPurchase` | Client |
| --- | --- |
| `OK` | acknowledge / finish; the goods are in `wallet` / `inventory` |
| `PURCHASE_PARKED` (committed) | acknowledge / finish; show "waiting for space" from section `iap` (`FrameworkSections.Iap`) or from `result.Result` (`Parked` = the kept grants, `ParkedId` = the entry, `Granted` empty); after the player makes room, send `FrameworkRoutes.IapDeliverParked` (empty `IapDeliverParkedRequest`) |
| `ALREADY_GRANTED` | acknowledge / finish (the claim was kept earlier). `IapPurchases.GrantedTo(result)`: `this_player` = a restore or store re-delivery of this player (nothing to show); `other_player` = another account holds it (show the support path); null = unknown |
| `INVALID_RECEIPT`, `PRODUCT_NOT_CONFIGURED`, `QUANTITY_LIMIT_EXCEEDED` (parked list full, or grants that could never fit), `PURCHASE_ACCOUNT_MISMATCH`, any rejection of a self-granting resolver (17.6) | do **not** acknowledge; the store presents the purchase again (or refunds it) |
| thrown `STORE_UNAVAILABLE` or an unknown outcome (`NETWORK_ERROR`, `COMMIT_UNKNOWN_RETRY`, …) | do **not** acknowledge; resend the pending command with the same request id (section 13.5) |
| thrown `RATE_LIMITED` (429): the player started more Google receipt verifications than `Iap:VerifyPerPlayerPerMinute` allows on that instance (default 30 a minute, enforced as 15 per 30-second window; Apple purchases are verified locally and never limited); answered before the store is called, nothing committed | do **not** acknowledge; the pending entry stays: resend it with the same request id after `retry_after_ms` (at most 30 000, so the SDK waits and retries by itself with the default `MaxRetryAfter` of 30 s). A restore of many Google purchases should send them one after another, not all at once |

A parked purchase is never delivered automatically. Keep UX rules that avoid parking (for example hide "Remove Ads" once owned); a
second Remove Ads bought with a new token parks and becomes a support case (refund in the store console, then GM
`iap.discard_parked`, PCR iap "Quy trình support").

### 17.2 A game route that verifies a purchase

Resolve `IStoreReceiptVerifiers` (registered by `IapModule`; fakes only in Development/Test, real Google/Apple verifiers elsewhere,
also in Staging with `GameServer:Staging:AllowCheatModule`) and call `IapVerification.VerifyAsync` in the `toDomainAsync` of
`MapPlayerCommand`, never in a handler: the helper answers `BAD_REQUEST` and `STORE_UNAVAILABLE` (503, `retry_after_ms` 2000) exactly
like the framework's purchase route, and both mean "nothing committed" only because the runner has not started. The per-player
limit `Iap:VerifyPerPlayerPerMinute` is enforced inside the helper, for the player of the request: your route shares one budget
per player with the framework's purchase route and **can answer 429 `RATE_LIMITED`** (`retry_after_ms` 1 000..30 000, before the
store is called, nothing committed) where the real verifiers serve, with no code on your side. Handle it as in the table of 17.1:
resend the same request id after the delay. A request id that already committed is replayed before `toDomainAsync` and is not
counted. Not counted: a call outside a player's request, and a route that passes an `IStoreReceiptVerifiers` you built yourself
in place of the module's. Your own test `IStoreReceiptVerifier` that does not override `CallsStore` has the default `true` and
is rate limited: override it to `false` in test fakes (or raise the key in the test host). The fake/real rule itself is
public: `iapOptions.UsesFakeVerifier(gameServerOptions)` (`UseFakeVerifier ?? IapOptions.AllowsFakeVerifier(gameServerOptions)`), so
a host check needs no copy of it. `FakeStoreReceiptVerifier` can no longer be constructed outside the framework. PCR iap "Verifier"
has the recipe.

### 17.3 The Google service account

Set it exactly one way: the key file Google Cloud issues (its JSON text or base64) in `Iap:Google:ServiceAccountJson`, the path of
that file (a mounted secret) in `Iap:Google:ServiceAccountJsonFile`, or the old pair `Iap:Google:ServiceAccountEmail` +
`Iap:Google:ServiceAccountPrivateKeyPem`. A deployment that already uses another variable name declares it in code:
`builder.AddModule(new IapModule(o => o.GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64")))`; a root key with
single underscores is its own environment variable, and `AddModule` excludes every alias from the framework's mapping of
upper-case variables to hierarchical keys (an alias never also sets the `Iap:Google:*` key its name spells; a root key the host
reads on its own needs `gameServer.ExcludeFromEnvironmentVariableMapping("MY_KEY")`, environments guide §2.1). The startup lines
then name that variable first. Two ways set at once fail the
start with one line naming the keys; a broken value gives one line with the key (and path) and the reason, never the value. The JSON
key and every alias get the OPS-08 check outside Development/Test (not in an `appsettings*.json`). `token_uri` in the file is
ignored: `Iap:Google:TokenUri` stays the only source. A host workaround that decoded the key file and fed the pair (zh-pvp
`GoogleServiceAccountJson.cs`) is no longer needed; see the slice 023 release notes.

### 17.4 Deciding what a purchase grants

`iap.json` stays the list of products the server sells; a game whose grants depend on game state registers a grant resolver:

```csharp
builder.AddModule(new IapModule(o => o.UseGrantResolver<StageGrantResolver>(reads: [SampleGameAggregates.Progression])));

public sealed class StageGrantResolver : IIapGrantResolver
{
    public ValueTask<IReadOnlyList<IapGrant>?> ResolveAsync(IapGrantRequest request, IIapGrantContext context)
    {
        if (request.Purchase.ProductId != "gems_100")
        {
            return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(null); // the iap.json grants
        }

        var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
        List<IapGrant> grants = [new IapGrant("gem", 100L * stage)];
        if (context.PurchaseCount(request.Purchase.Store, request.Purchase.ProductId) == 0)
        {
            grants.Add(new IapGrant("gold", 500)); // first-time bonus
        }

        return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(grants);
    }
}
```

This example is compiled and run as written in `tests/SampleGame.Tests/IapGrantResolverHandlerTests.cs`
(`GuideStageGrantResolver`); `StageGrantResolver.cs` next to it is the same rule with a test probe, used over HTTP. The resolver is created
from DI for every attempt, reads `wallet`, `inventory`, `iap` and the declared aggregates (read-only: no write, claim or outbox),
runs after the claim (never for `ALREADY_GRANTED` or a replay), and its grants are granted or parked like catalog grants. Return null
for the catalog grants; an empty list, more than `IapGrantRequest.MaxGrants` (32) grants, an unknown or retired resource, a resource with `"ledger": false` (paid goods keep their ledger record), a quantity below 1, or
quantities of one resource adding up to more than its `maxQuantity` (such a purchase could never be delivered) fails the purchase with `INTERNAL`
and commits nothing. `PurchaseCount` counts purchases from slice 023 on: players who bought before the upgrade get a first-time bonus
once more. Test it with `CommandContextDouble.Create("iap.purchase", …, new IapModule(o => o.UseGrantResolver<T>(…)))` and `Seed`
(`tests/SampleGame.Tests/IapGrantResolverHandlerTests.cs`). Do not use `ReplaceHandler` for this: it keeps the descriptor, so the
replacement cannot read game aggregates.

### 17.5 Restore and account binding

There is no restore route: when the store presents a purchase again (reinstall, Unity IAP restore), send it to
`FrameworkRoutes.IapPurchase` as usual. The same player gets `ALREADY_GRANTED` with `details.granted_to = this_player` and
acknowledges; `other_player` means another account holds the claim (acknowledge, show the support path; moving goods between
accounts is not supported, PCR iap "Ngoài phạm vi").

To stop a leaked purchase token from being claimed by another account, pass `IapPurchases.AccountToken(playerId)` when you start the
purchase (Google `SetObfuscatedAccountId`, Apple `appAccountToken`) and set `Iap:AccountBinding=IfPresent` on the server (default
`Off`): a purchase whose token belongs to another player answers `PURCHASE_ACCOUNT_MISMATCH` before the claim (do not acknowledge),
and a purchase without a token is checked as before. The token is a UUID derived from the player id only; the server computes the
same value (`IapAccountToken.For`).

### 17.6 Selling products from a game table (slice 024, v0.8.0)

A game that prices products in its own table (gems per unlocked stage, a pack that unlocks game state, Dead Gate's `ConfigShopIap`)
registers a **self-granting resolver** instead of copying the purchase command. The framework keeps everything a purchase needs —
verification, the claim and `ALREADY_GRANTED` / `granted_to`, account binding, purchase counts, the `payment` record, the `iap`
ledger source — and the game's code writes what the product gives through the command context:

```csharp
builder.AddModule(new IapModule(o => o.UseSelfGrantingResolver<StagePackResolver>(
    mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
    mayRead: [SampleGameAggregates.Progression])));

public sealed class StagePackResolver(StagePackCatalog packs, ResourceCatalog resources) : IIapSelfGrantingResolver
{
    public IapGrantPlan? Plan(string store, string productId, IGameConfig config) =>
        packs.Find(store, productId) is { } pack
            ? new IapGrantPlan(EconomyAggregates.TouchesFor(resources, Resources(pack)), [SampleGameAggregates.Progression])
            : null; // not sold from the table: the iap.json way

    public IEnumerable<IapProductKey> Products(IGameConfig config) =>
        packs.Packs.Keys.Select(key => key.Split(':', 2)).Select(parts => new IapProductKey(parts[0], parts[1]));

    public ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context)
    {
        var pack = packs.Find(request.Purchase.Store, request.Purchase.ProductId)!;
        var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
        List<IapGrant> granted = [new IapGrant("gem", pack.GemPerStage * stage)];
        if (pack.Potion > 0)
        {
            granted.Add(new IapGrant("potion", pack.Potion));
        }

        foreach (var line in granted)
        {
            if (EconomyOperations.Grant(context, resources, line.Resource, line.Quantity, request.Ledger) is { } refused)
            {
                return ValueTask.FromResult(IapSelfGrantOutcome.Reject(refused)); // nothing commits; the client does not acknowledge
            }
        }

        return ValueTask.FromResult(IapSelfGrantOutcome.Ok(granted));
    }

    private static string[] Resources(StagePack pack) => pack.Potion > 0 ? ["gem", "potion"] : ["gem"];
}
```

This example is compiled and run as written in `tests/SampleGame.Tests/GuideStagePackResolverTests.cs` (`GuideStagePackResolver`);
the sample's `StagePackResolver` (`samples/SampleGame/SampleGame/`, table `stage_packs.json`, registered by `samples/SampleHost/Program.cs`)
is the same rule. What to know:

- **One path per product.** `Plan` decides: non-null → the resolver sells it; null → `iap.json` (and the read-only resolver of 17.4,
  which may be registered too). A product in neither answers `PRODUCT_NOT_CONFIGURED`. A product listed by `Products` **and** present in
  `iap.json` stops the host at startup: remove it from `iap.json` in the same config change (BC-3). The check also asks `Plan` for
  every `iap.json` key, so a product `Plan` answers for stops the start even when `Products` forgets to list it. `Plan` must be pure:
  it runs for the request's scope and again in the handler, and a different answer is `INTERNAL` with a "plan different from the
  request's scope" line (or "no plan although the request's scope came from one" when the second call answers null). The resolver's constructor follows the scope-resolver rule (no store, runner, writer or provider: startup line).
- **The plan is the request's scope.** `iap.purchase` loads only the plan's Touches, `iap` and the plan's Reads (PCR platform "Bound
  và scope theo request"). Build Touches with `EconomyAggregates.TouchesFor(resources, [...])` from what the product grants; declare
  every id a plan may name in `mayTouch` / `mayRead` (at most 4 Touches with `wallet`, `inventory`, `iap`). A plan outside that bound
  stops the host at startup (one line per product); a plan that **omits** an aggregate `GrantAsync` writes is only seen at the first
  purchase (`INTERNAL`, nothing committed), so give every product a kit test (below).
- **`GrantAsync` is a handler.** It runs once per transaction attempt with the state of that attempt; write only through the context,
  always with `request.Ledger` (source `iap`, the payment's transaction id and order id); no claim (the framework holds the one claim),
  no write to `iap` (`request.PurchaseCount` is the number of earlier purchases of the product, both paths). `Reject(code)` with a
  business code (HTTP 200, not `OK`, `ALREADY_GRANTED` or `PURCHASE_PARKED`) commits nothing: the client must not acknowledge, the store
  presents the purchase again and it is granted once the player has room. **But Google refunds a purchase left unacknowledged for 3
  days**: a player who stays at the cap that long loses the purchase (it is refunded, nothing granted). On a resolver rejection the
  game should show a "make room" prompt (the code, e.g. `QUANTITY_LIMIT_EXCEEDED`, says why) so the next delivery succeeds in time;
  Apple presents the purchase again and never refunds by itself (PCR iap "Lỗi", store facts V30). Rejections are logged (Warning) and counted
  (`iap_self_grant_rejected_total{code}`). The `granted` list is what the client shows (at most 32 lines, quantity ≥ 1).
- **Never parked.** Parking is the `iap.json` way; `iap.deliver_parked` / `iap.discard_parked` do not see these products.

Test each product the resolver lists with the double of the host's own module (`Module()`: the `IapModule` the host adds) and
the request's scope (`iapJson`: the host's `IapCatalog`):

```csharp
var resolver = new GuideStagePackResolver(packs, resources);
foreach (var product in resolver.Products(config))
{
    var command = new IapPurchaseCommand(new VerifiedPurchase(true, product.Store, product.ProductId, "t-" + product.ProductId, null, null));
    var context = CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new SampleGameModule(), Module())
        .AsPlayer("p1")
        .Seed(SampleGameAggregates.Progression, new ProgressionState { Stage = 3 })
        .WithScopeOf(new IapPurchaseScope(new IapPurchaseScopeSettings([]), resolver), command);
    var outcome = await new IapPurchaseHandler(iapJson, resources, selfGrantingResolver: resolver).HandleAsync(command, context);
    context.PreviewCommit(outcome, _ => [1]).Commits.ShouldBeTrue(); // DAT-09 here if the plan misses an aggregate it writes
}
```

If the host also has a read-only resolver with reads (`UseGrantResolver<T>([...])`), pass the same
`IapPurchaseScopeSettings` to both the scope and the handler (`scopeSettings: settings`). A handler built without it
treats every `iap.json` purchase on that scope as a plan that vanished and answers "Plan must be pure". A real host is
wired by DI and is not affected.

## 18. Stores and analytics for jobs (slice 025, v0.8.1)

Four small capabilities for lease jobs and the data team. Contract: PCR platform §27.

### 18.1 Renewing an expiry

`IKeyValueStore.TouchAsync(key, expiry, ct)` moves the expiry of a key-value document without rewriting it: a cooldown
extended, a cache entry renewed.

```csharp
var alive = await store.TouchAsync(new DocumentKey("cooldowns", cooldownKey), TimeSpan.FromDays(30), ct);
if (!alive)
{
    // The document is gone (never written, removed or already expired): touch never creates one.
}
```

- `expiry: null` makes the document permanent; zero or negative throws `ArgumentOutOfRangeException`.
- The touch changes the CAS: a `ReplaceAsync` / `RemoveAsync` with a handle read before the touch returns `false`. Read again
  before a CAS write.
- Same refusals as writes: `receipts` and `pa_*` collections throw `InvalidOperationException`.
- On Couchbase a touch is **not durable** (the SDK has no durability for it): a failover right after it can lose the new expiry,
  and the document then expires at its old time. Do not use a touch where losing the renewal loses money.
- A custom `IKeyValueStore` (a test decorator, a counting store) must implement it: forward to the inner store and count it
  as a write.

### 18.2 Walking a collection in a lease job

A collection with no field to query (no `ReferenceQuery` index) is listed with `IMaintenanceScanStore`: one pass over the keys
that start with a prefix **as the store holds them when the pass starts — on Couchbase, the vbuckets' on-disk snapshot, so a
document written or removed shortly before the pass may be missing or still listed**. Take it in the constructor of an `ILeaseJob` (never in a query handler, scope resolver or grant
resolver: startup rejects that with one line).

```csharp
public sealed class OrphanSweepJob(IMaintenanceScanStore scans, IKeyValueStore store) : ILeaseJob
{
    public const string JobName = "demo.orphan-sweep";
    public const string Collection = "scan_demo";
    public const string KeyPrefix = "rec::";

    public async Task RunAsync(IJobContext context)
    {
        await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(Collection, KeyPrefix), context.Cancellation))
        {
            var document = await store.GetAsync(new DocumentKey(Collection, key), context.Cancellation);
            if (document?.Content["orphan"]?.GetValue<bool>() == true)
            {
                // Compare-and-swap: a document rewritten since the read stays for the next pass to judge again.
                await store.RemoveAsync(document, context.Cancellation);
            }
        }
    }
}
```

This example is compiled and run as written in `tests/GameServer.Platform.Web.Tests/KeyScanJobTests.cs` (`OrphanSweepJob`,
registered with `JobDescriptor` by a test module): a run cancelled mid-pass leaves the rest, the next run removes it.

- **No order and no cursor.** Keys arrive in an unspecified order (in-memory and File happen to be sorted; Couchbase is not).
  A run that stops (shutdown, lost lease, cancellation) does not resume: the next run starts a new pass. So make the work per
  key idempotent (a removed key is simply gone; a CAS write that loses is judged again next pass) and the job restartable.
- **"Complete" needs a quiet pass.** A job whose result must be complete ("no orphan left") finishes only after a pass that
  found no work, or after a pass that started at least a delay the job documents after the last write that could create work.
  One pass alone proves nothing on Couchbase (see below).
- **Exactly once per pass** for documents that exist for the whole pass; a document created or removed during the pass may or
  may not appear. On Couchbase the scan reads the vbuckets' **on-disk** snapshot: a document written or removed shortly before
  the pass may be missing or still listed until it is persisted (and for a moment after: even a durable write can lag about a
  second). Read each key and skip a `null` result, as above; the next pass sees what this one missed.
- `new KeyScanQuery(collection)` (empty prefix) walks the whole collection; any provisioned collection may be walked, `pa_*`
  included (read only). An invalid query throws `ArgumentException` at the call; an unprovisioned collection throws
  `CollectionNotProvisionedException` when the pass starts.
- Couchbase needs **Server 7.6 or later** (an older server throws `NotSupportedException` with a `Fix:`) and the `Data Reader`
  role (the runtime identity has it). The cost is linear in the collection (each id read once, ids only): about 120 000 keys/s on
  a local single-node EE 7.6.13 (PCR platform §27).
- Test a job with the in-memory or File host (`SampleTestHost`) and `LeaseJobRunner.RunOnceAsync(jobName, ct)`.

### 18.3 Game analytics events

- Every event a command records with `ctx.AddAnalyticsEvent` gets `operation` (the command's operation) after `receiptId`, and
  `actorId` when another actor than the player ran the command (a GM staff id, or a consumer-built system actor). Do not put either in the fields: a field
  with that name is dropped from such a record (one Error log per event type). Best-effort events (`IAnalyticsEmitter.TryEmit`)
  have neither key and keep fields with these names.
- An event recorded for another player (`forPlayerId`, the counterparty of a command, §21.5) has that player as `userID` and **no**
  `actorId` (slice 028): the id of the player who ran the command never appears in the other player's record.
- An event type may leave empty fields out:

```csharp
public static readonly AnalyticsEventType RewardClaimed = new("reward_claimed", 1, "claimTime") { Omit = AnalyticsFieldOmission.Empty };
```

  `Empty` drops, recursively, members that are `null`, `""`, `false`, an empty array or an object that is empty once pruned.
  Numbers stay (0 included); array items keep their positions (an object item may become `{}`). The default `Null` drops only
  top-level nulls, as before. The pruned payload is what the receipt stores and what `CommandContextDouble.Outbox` shows.
- Enum fields serialize as numbers by default; put `[JsonConverter(typeof(JsonStringEnumConverter))]` on the property for names.

### 18.4 Analytics files on a reused volume

- `GameServer:Analytics:RetainLocalDays` deletes, at start and at each UTC day change, the old data files of **every** instance
  of the game in the directory, so the files of a replaced pod are cleaned by the pods that remain. The pass runs in the
  background, never on the write path. A file that cannot be deleted is skipped (one Warning per pass) and tried again the next
  day. The lock file `.{game}-{instance}.lock` of another instance goes too once nobody holds it and that instance last started
  before the same day; other files stay.
- Use **one analytics directory per deployment**: beta and uat of one game, or games `x` and `x-y`, must not share one. File
  names cannot tell them apart (game `x` with instance `y-pod1` and game `x-y` with instance `pod1` write the same prefix), so
  every sink writes a marker `.{gameId}.{environmentId}.deployment` at start, and retention **skips the pass** with one Error
  (`Fix: one analytics directory per deployment …`) while the directory holds another deployment's marker. Delete a marker only
  once its deployment is gone for good.
- Keep the directory on SSD or a block volume: every batch with an at-least-once record (payment, ledger, dev_command, game
  events) is fsynced before the command's inline ack; on HDD that is 20–300 ms per batch, enough to push deliveries past
  `DeliveryTimeoutMs`.

## 19. Economy resources: hidden, unledgered, retired, clamped (slice 027, v0.8.1)

PCR economy is the reference (schema, operations, lines); this section is what a game does with it.

### 19.1 Resource flags

Three optional booleans on a `resources.json` row; an absent flag keeps today's meaning, every combination is valid:

| Flag | Default | `false` / `true` means |
| --- | --- | --- |
| `clientVisible` | `true` | `false`: the balance is kept in `WalletState.HiddenBalances` / `InventoryState.HiddenItems` and never reaches the client, whatever member holds it: no section (login, snapshot, `updates`, replay), no other player's query, no `iap.purchase` / `iap.deliver_parked` result and no entry of section `iap` names it; the server, GM and the player's own queries read it. `cheat.grant` (Development/Test only) still returns its `BalanceAfter` |
| `ledger` | `true` | `false`: no `ledger` analytics record for this resource from any write (game commands, GM, cheat, IAP, initializers); GM audits stay |
| `retired` | `false` | `true`: every grant answers `RESOURCE_RETIRED` (11006, HTTP 200, not retryable); debits and reads work |

```json
{"id": "CASH_EARNED", "kind": "currency", "maxQuantity": 1000000000000000, "displayName": "Cash earned", "clientVisible": false, "ledger": false}
```

A value that is not a JSON boolean (`null` included) stops the host with `'{flag}' must be a boolean, found {kind}`; a flag written in
another case stops it with `'Retired' must be written 'retired'` (the catalog would read `"Retired"`, the config rules would not).
Flipping `clientVisible` on live data needs no migration: from the next start the economy's client state filter drops the resource from
every payload, wherever it is stored, and the key moves to its member at the next economy write of that aggregate, without a balance
change or a ledger record. The other way round (hidden made visible) the client sees the balance only after that write. Accounts that
hold no hidden resource store exactly the `v0.8.0` state bytes and send exactly the `v0.8.0` section bytes.

`wallet` and `inventory` are at `schemaVersion: 2` since `v0.8.1` (027/BC-13, r3 close review M2): version 2 may hold the hidden
members, which a `v0.8.0` server would read past and erase at its next write. The upgrader 1 → 2 changes nothing, so a `v0.8.0`
document reads as is and write-back (§20.1) stores it at version 2 on the next command that touches it; a `v0.8.0` instance answers
`AGGREGATE_VERSION_AHEAD` for a version 2 document instead of dropping the hidden balances. Roll out as in §20.1 step 2: every instance
on `v0.8.1` before any serves, never back to `v0.8.0` once one has served. After a database reset every document is simply written at
version 2.
A replay returns the stored result bytes, so an `iap.purchase` / `iap.deliver_parked` result committed before the flip can still name
the now hidden grant when its request is replayed, for up to `GameServer:Commands:ReplayWindowHours` (027 review r2 n1).
`clientVisible: false` hides the balance; the resource row itself ships with GetConfig when `resources.json` is in the manifest's
`clientVisible` list.

Paid goods keep their ledger: an `iap.json` grant of a `"ledger": false` resource stops the host. A resolver is game code the rule
cannot read, so the purchase itself is checked: a grant resolver (17.4) that returns such a resource, or a self-granting resolver
(17.6) that reports one in its granted lines, answers `INTERNAL` with nothing committed (the claim stays free). Grant only ledgered
resources for what a player pays; a `"ledger": false` counter the self-granting resolver adds to without reporting it is not checked.

### 19.2 Reading a balance

Read through the economy, never through the dictionaries: `EconomyOperations.Balance(context, resources, id)` in a handler,
`wallet.BalanceOf(id)` / `inventory.QuantityOf(id)` on a state you already hold (both members added). `Balances["CASH_EARNED"]` of
a hidden resource is absent (027/BC-1). Write only through `EconomyOperations`: every write normalizes the aggregate (027/BC-2), a
direct `context.Set` of `wallet` / `inventory` does not.

### 19.3 A lifetime counter

A counter is an ordinary resource of the **same kind** as what it counts (same aggregate, no extra Touch) with `"ledger": false`,
`"clientVisible": false` when the client must not see it, and a large `maxQuantity`. What counts is game code: call `GrantUpTo` on
the counter right after the grant it counts, in the same command. `GrantUpTo` clamps at the cap (a full counter stops counting, it
never rejects the command) and writes nothing when it applies 0.

```csharp
/// <summary>Grants cash a battle earned and counts it into the lifetime counter CASH_EARNED (hidden, unledgered).</summary>
public static class GameCash
{
    public const string Cash = "CASH";
    public const string CashEarned = "CASH_EARNED";

    public static ErrorCode? GrantEarned(ICommandContext context, ResourceCatalog resources, long amount, LedgerSource source)
    {
        if (EconomyOperations.Grant(context, resources, Cash, amount, source) is { } error)
        {
            return error;
        }

        // Counted right after the grant it counts, clamped at the counter's cap; "ledger": false, so no ledger record.
        return EconomyOperations.GrantUpTo(context, resources, CashEarned, amount, source).Error;
    }

    public static long Earned(ICommandContext context, ResourceCatalog resources) => EconomyOperations.Balance(context, resources, CashEarned);
}
```

A game that kept such a counter in its own aggregate (and its own "earned" ledger) moves it into `resources.json` and drops the
aggregate; reset dev data at the bump.

Never retire a counter that code still counts into: `GrantUpTo` of a retired resource answers `RESOURCE_RETIRED`, and the counting
command is rejected with it (the sample's `battle.json` rule refuses a retired `gold_earned` or `trophy`). To stop counting, delete the
`GrantUpTo` call first; then the row can go through §19.5 like any resource.

### 19.4 Penalties and prices

| Need | Call | At a balance below the amount |
| --- | --- | --- |
| a price (the player must have it) | `EconomyOperations.Debit` | `INSUFFICIENT_FUNDS`, nothing written |
| a penalty (take what is there) | `EconomyOperations.DebitUpTo` | takes the balance; at 0 writes nothing, no ledger record |
| a reward that must not fail at the cap | `EconomyOperations.GrantUpTo` | grants up to `maxQuantity` |

`GrantUpTo` / `DebitUpTo` return `EconomyChange(Error, Applied, BalanceAfter)`: `Error` is `INVALID_QUANTITY`, `UNKNOWN_ITEM` or
(grant) `RESOURCE_RETIRED`, with nothing written. The floor is 0 for every resource. A debit is never refused for being above
`maxQuantity`: after you lower a cap, players above it can still spend.

```csharp
var lost = EconomyOperations.DebitUpTo(context, resources, "TROPHY", 20, new LedgerSource("battle"));
if (lost.Error is { } error)
{
    return CommandOutcome<BattleResult>.Reject(error);
}
```

### 19.5 Retiring a resource

1. Set `"retired": true`. Grants stop (`RESOURCE_RETIRED`; show "no longer available" if a client action can reach one). Startup
   refuses config that grants it: `iap.json` grants and the sample's rewards report `resource '{id}' is retired in resources.json`;
   give your own grant rules `ResourceReferences.CheckLine(…, retiredFix: "…")` (prices pass nothing: a debit is fine). An account
   initializer must not grant it (account creation would fail).
2. Convert or remove the balances players still hold: a game command (`Debit` / `DebitUpTo`, then grant the replacement) or GM
   `economy.adjust` with a negative delta (a positive one answers `RESOURCE_RETIRED`). Nothing removes balances automatically.
3. Delete the row. A stray balance found later: re-add the row retired, with the same `clientVisible` it had (else the next write moves
   the key, and a hidden resource re-added visible would reach the client), then debit it.

A parked IAP purchase that grants a retired resource is kept (one Warning per delivery): un-retire to deliver it, or refund and
`iap.discard_parked` (PCR iap). A self-granting resolver gets `RESOURCE_RETIRED` from `EconomyOperations` and may `Reject` with it.

### 19.6 Testing with the kit

`CommandContextDouble` uses the real economy: seed the aggregates, run the code, read `Written<WalletState>` (both members) and the
outbox (`ledger` records only for ledgered resources).

```csharp
[Fact]
public void Earned_cash_is_counted_hidden_and_unledgered()
{
    var context = CommandContextDouble.Create(BattleEndHandler.Operation, new EconomyModule(), new GameModule())
        .Seed(EconomyAggregates.Wallet, new WalletState());

    GameCash.GrantEarned(context, Resources, 50, new LedgerSource("battle")).ShouldBeNull();

    var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
    wallet.Balances["CASH"].ShouldBe(50);
    wallet.HiddenBalances!["CASH_EARNED"].ShouldBe(50); // never sent to the client
    context.Outbox.Count(e => e.Payload!["event"]!.GetValue<string>() == "ledger").ShouldBe(1); // CASH only
}
```

## 20. Evolving an aggregate (slice 026, v0.8.1)

Change what a player aggregate stores without losing data: bump its version with an upgrader, or move part of it to a new aggregate
with `SplitFrom`. Contract: PCR platform §6 (rules, metrics, removal rule) and §17 (host modes).

### 20.1 Bump a version

1. Raise `schemaVersion` in the descriptor and add an upgrader from the previous version
   (`new DelegateAggregateUpgrader(fromVersion, state => …)`, a `JsonObject` in and out; every step from 1 needs one).
2. Deploy the code on **every** instance before any instance serves the new version: an old instance answers
   `AGGREGATE_VERSION_AHEAD` for a document a new one wrote. With write-back (below) a new instance writes the new version at the
   first command that touches the document, so finish the rollout before opening traffic.
3. Old documents are upgraded on every read (`aggregate_upgrade_reads_total`). **Write-back** (`GameServer:Aggregates:
   WriteBackUpgrades`, default `true`): a command that touches an old document stores it at the new version in its own transaction
   even when the handler leaves it unchanged (rev + 1, listed in the receipt, the section in `updates`); it is dropped, never
   refused, when it would pass the aggregate budget or the receipt limit, so a command's answer never changes because of it.
   `aggregate_upgrade_writes_total{writer}` counts the documents stored at the new version.
4. Count what is left: `<host> --aggregate-census progress` prints
   `census progress: 1200 documents; schemaVersion 1=40, 2=1160; carrying none; unreadable 0`. Rewrite the rest without waiting
   for players: `<host> --upgrade-aggregates progress` (rate `GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond`, default
   100/s; safe next to live traffic; skips players being purged). The census is paced too (`MaxCensusDocumentsPerSecond`, default
   1000/s), and after `v0.8.1` the upgrade's reads follow that same rate, so a pass that writes nothing no longer reads the
   collection at full speed. A page may keep the store's key scan paused `PageSize / rate` seconds; the host refuses to start when that passes 30 s for
   either rate. Both run as separate processes on the deployment's flavor and configuration, like `--provision`
   (docs/guides/environments-and-local-run.md §6.2), and stop cleanly on Ctrl+C or SIGTERM (a Kubernetes Job).
5. Remove the upgrader from version v only when a census shows no document at v. **When the count is final**: the scan reads what
   the store has persisted (Couchbase: the on-disk snapshot), so run the census, or the upgrade pass whose last line says
   `upgrade: complete`, after every server runs the new code and the store has written its queue to disk (a few minutes after the
   last old server stopped). The upgrade says `complete` only after a pass that wrote nothing; run it again until it does. Exit
   codes: 0 complete (census: done); 3 the pass wrote documents, run it again (a loop `until exit 0` keeps going); 4 the pass wrote
   nothing but left documents unreadable, in conflict or skipped (fix or wait, then run again); 5 the store failed; 6 interrupted
   (Ctrl+C or SIGTERM); 1 invalid configuration or an unknown id. Every pass is safe to repeat.

### 20.2 Split an aggregate

Move `guideSeen` out of `progress` (v1) into a new aggregate `guide`: the source's upgrader drops the part, the target declares where
its state comes from while it has no document of its own.

```csharp
// v1 of "progress" was { stage, guideSeen: [string] }; v2 moves guideSeen to the new aggregate "guide".
public sealed record ProgressState
{
    public int Stage { get; init; }
}

public sealed record GuideState
{
    public List<string> Seen { get; init; } = [];
}

public sealed record MarkSeen(string Step);

public sealed class GuideProgressModule : IGameModule
{
    public static readonly PlayerAggregateDescriptor<ProgressState> Progress = new(
        "progress", 2, clientVisible: true, () => new ProgressState(), [new DelegateAggregateUpgrader(1, DropGuide)]);

    public static readonly PlayerAggregateDescriptor<GuideState> Guide = new("guide", 1, clientVisible: true, () => new GuideState())
    {
        // Built from "progress" as stored at v1 (the last version holding guideSeen) while "guide" has no document of its own.
        SplitFrom = new AggregateSplit("progress", sourceSchemaVersion: 1, initialState: GuideFromProgressV1),
    };

    public ModuleDescriptor Describe() => new()
    {
        Name = "guide_progress",
        DependsOn = ["identity"],
        Aggregates = [Progress, Guide],
        Commands = [Command.Define<MarkSeen, GuideState>(MarkSeenHandler.Descriptor).HandledBy<MarkSeenHandler>()],
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
    }

    // The source's upgrader from SourceSchemaVersion drops the moved part.
    private static JsonObject DropGuide(JsonObject v1)
    {
        v1.Remove("guideSeen");
        return v1;
    }

    // Pure: the source state at v1 in, the target state at its InitialSchemaVersion (1) out; null = the target's default.
    private static JsonObject? GuideFromProgressV1(JsonObject v1) =>
        v1["guideSeen"] is JsonArray { Count: > 0 } seen ? new JsonObject { ["seen"] = seen.DeepClone() } : null;
}

// Touches "guide" only: no Touch or Read of "progress" is needed to see the moved data.
public sealed class MarkSeenHandler : ICommandHandler<MarkSeen, GuideState>
{
    public static CommandDescriptor Descriptor { get; } = new("guide.mark_seen", ["guide"]);

    public ValueTask<CommandOutcome<GuideState>> HandleAsync(MarkSeen request, ICommandContext context)
    {
        var guide = context.Get<GuideState>("guide");
        var next = guide with { Seen = [.. guide.Seen, request.Step] };
        context.Set("guide", next);
        return ValueTask.FromResult(CommandOutcome<GuideState>.Ok(next));
    }
}
```

Test that every member of the old document lands exactly once, and what a handler sees for a player stored before the split:

```csharp
// 1. Every member of the old document lands exactly once: in the source at its new version or in a target.
var old = new JsonObject { ["stage"] = 4, ["guideSeen"] = new JsonArray("intro", "shop") };
var preview = AggregateEvolutionCheck.Split("progress", 1, old, new IdentityModule(), new GuideProgressModule());
preview.Source.ToJsonString().ShouldBe("""{"stage":4}""");
preview.Targets["guide"]!.ToJsonString().ShouldBe("""{"seen":["intro","shop"]}""");

// 2. A player stored before the split: the handler sees the moved data; its first write stores "guide" (rev 0 → 1).
var context = CommandContextDouble.Create("guide.mark_seen", new IdentityModule(), new GuideProgressModule())
    .AsPlayer("p1")
    .SeedDocument("progress", 1, old);
var outcome = await new MarkSeenHandler().HandleAsync(new MarkSeen("battle"), context);
outcome.Result!.Seen.ShouldBe(["intro", "shop", "battle"]);
context.Presence("guide").ShouldBe(new AggregatePresence(Exists: false, Rev: 0, FromSplit: true));
context.PreviewCommit(outcome, _ => [1]).Commits.ShouldBeTrue();
```

This example is compiled and run as written in `tests/SampleGame.Tests/GuideAggregateSplitTests.cs`. What the framework does:

- **Every reader shows the target from the first login.** While `guide` has no document, snapshot, login, queries (own player and
  others), the GM player view, a command's `Get` and a replay all show its split state at rev 0, read from `progress` in the same
  store call; the section is a normal section and the first write of `guide` is a normal update (base rev 0 → 1). No client fallback,
  no copy in the source section. A read never shows the default of a `guide` that has data, even while a commit storing it becomes
  visible document by document on Couchbase: when `guide` is absent and `progress` (at v2) carries no entry for it, the read checks
  the pair again in a read-only transaction, but only while a commit can still be half visible: `progress` written less than 5 minutes
  before the read (its `updatedAtUtc`; the transaction expiration + Couchbase's 60 s lost-transaction cleanup + clock skew). So a
  player whose `guide` is absent with its default state (new players, players who had nothing to move) pays one extra read-only
  transaction per read only in the 5 minutes after a write of `progress`; later reads trust the default. A game without a split pays
  nothing.
- **Nothing is lost or read twice.** Once `progress` is written at v2 (it no longer holds `guideSeen`) while `guide` is still absent,
  the moved state is **carried** in the `progress` document (envelope field `splits`) until `guide` is stored; a command touching
  `progress` stores the absent targets by write-back and drops their entries. A stored `guide` never looks at `progress` again.
  The entries count against the source's 64 KiB budget, so complete the split early (below).
- **Rules at startup** (one line each, `… (FG-062)`): the source must be registered, bumped past `sourceSchemaVersion`, not the
  target itself, not `profile`; no chains (a target is never a source). A source may have several targets. A source with a client
  state filter (the economy's `wallet` and `inventory`, or a game aggregate with `AddClientStateFilter`) is refused in every host mode:
  `[aggregate {target}] is split from '{source}', which has a client state filter: …` — the split state is built from the source's
  whole stored state, so it would copy what the filter keeps off the client (hidden balances) into a target no filter covers (r3 close
  review M2).
- **Commands need no change.** A command on the target touches only the target; a command on the source touches only the source.
  `ICommandContext.Presence(id)` says whether the aggregate exists, its rev and whether its state came from the split.

**Deploy rule for a split.** No instance of the code before the split may serve once any instance with the `SplitFrom` serves: ship
the first release with the split by **recreate** (stop every old instance, then start the new ones) or **blue/green** (switch all
traffic at once), not by a rolling deploy, and never roll back to the code before the split once the new one has served (roll
forward). Why: a new instance stores `guide` (a command that touches only `guide`) while `progress` is still at v1; an old instance then
changes `guideSeen` inside `progress` v1; every reader from then on reads the stored `guide` only, so that change is lost silently.
`WriteBackUpgrades=false` does not help: storing `guide` there is the handler's write, not a write-back.

The rollout: deploy the code (the deploy rule above, and the one of 20.1 for the source's new version); count with
`--aggregate-census progress,guide` (`carrying guide=…` is the number of `progress` documents still carrying the part); complete
the split with `<host> --upgrade-aggregates progress` — it stores every absent `guide` that has data, writes `progress` at v2 without
entries and skips players being purged. `--upgrade-aggregates guide` upgrades only stored `guide` documents: absent ones are found
only from their source, and the line printed says so. **Removal rule:** remove `SplitFrom` and the source's upgrader from v1 only
when a census (timed as in 20.1) shows no `progress` document at v1 and `carrying none` for `guide`; removing them earlier reads every
un-stored split state as the default — data lost by configuration, and nothing at startup can see it. A source document that still
carries an entry for a target whose `SplitFrom` was removed is never rewritten without it: a command writing that source fails
`AGGREGATE_UNREADABLE` (`split_failed` on the removed target, one log line, nothing committed), a write-back of it is skipped
(`aggregate_upgrade_writes_skipped_total{reason="split_failed"}`) and the bulk upgrade counts it `skipped` (exit 4). Fix: declare the
`SplitFrom` again, run `--upgrade-aggregates progress` until the census shows `carrying none`, then remove it.

**Old clients.** A client built before the split reads the moved fields from the source section and does not know the new section.
There is no section alias: raise the minimum client version (`gm.ops_gate_min_client_version`, PCR platform §15) when the new
server ships, so only clients that read `guide` connect.

## 21. Google account conflict, take-over and default names (slice 028, v0.8.1)

A player on a guest account links Google Play Games, but that Google account already belongs to another account of the game (an
old install, a second device). The framework answers with a ticket, shows the game what the other account holds, and moves the Google
account on the player's confirmation. Nothing is merged. Contract: PCR identity "Chuyển liên kết"; platform pieces: PCR platform §28.

### 21.1 The flow

1. `LinkProviderAsync(credential)` throws `IDENTITY_CONFLICT` (409) with details `provider` and `conflict_ticket` (valid
   `Identity:LinkConflict:TicketSeconds`, default 300 s, bound to this player and to the other account's current session epoch).
   The ticket is the proof that the Google code was verified: its expiry is set here and **never extended**.
2. `GetLinkConflictAsync(ticket)` → the other account's summary (the game's message), `pending_deletion_until_utc_ms` and the ticket
   re-bound to what the summary showed (the other account's current epoch), with the **same expiry**. Reading the summary again does
   not buy time: once the ticket expires (`LINK_NOT_CONFLICTED` `state=expired`), link again with a new Google code.
3. The player chooses within that time:
   - **USE LOCAL** (keep this device's progress): `TakeOverLinkAsync(conflict.ConflictTicket)` moves the Google account to this player in one
     transaction. The other account loses it, all its sessions end, and with the default policy it is put on the deletion path
     (`Identity:LinkTakeOver:FormerHolder` = `RequestDeletion`, purged after `Identity:Deletion:GraceDays`; `Keep` only takes the
     identity and the sessions — unless the identity was the other account's last one: nobody could log in to it again, so it gets
     the deletion request all the same and `former_holder_purge_after_utc_ms` is set; an account whose profile did not list the
     identity is kept as it is).
   - **USE CLOUD** (continue the other account): log in with a **new** Google code and `switchAccount: true`
     (`LoginWithProviderAsync(code, switchAccount: true)`); this device's guest account stays as it is.
4. Codes of steps 2 and 3, all business codes (HTTP 200) with nothing written: `LINK_NOT_CONFLICTED` (details `state`: `changed` —
   the other account logged in, was taken over or changed since the ticket; `expired`; `unlinked` — nobody holds it any more, link
   again; `self` — it is already this player's), `LINK_HOLDER_SUSPENDED` (the other account is banned), `LINK_HOLDER_PURGING` (the
   other account is being erased; the identity becomes free when the purge ends). The take-over also answers
   `PROVIDER_ALREADY_LINKED` and, when this player asked for its own deletion, `ACCOUNT_DELETED`.
   The claim is checked before the expiry in both calls: `unlinked` and `self` are answered for an expired ticket too.
   An identity whose first login never created its account (the login failed after reserving the identity) has nothing behind it:
   the summary answers OK over default states (your `ILinkConflictSummaryProvider` sees every aggregate as new) and the take-over
   moves it with `former_holder_purge_after_utc_ms` = 0, one `identity_link` record (`receiver`) and no `ILinkTakeOverRule` call (a
   rule needs the other account's profile). A first login with that identity that races the take-over ends on one account either
   way: when the take-over commits first, that login answers `ACCOUNT_DELETED` once and the next login enters this player; when the
   login commits first, the other account exists and the take-over answers `LINK_NOT_CONFLICTED` (`changed`).
   Recovery for `changed`: from the take-over, read the summary again with the same ticket (it shows the new state and re-binds the
   ticket to it; a login of the other account is not a veto, only a guard against acting on what the player did not see); from the
   summary, link again with a new code. The ticket's expiry is never extended, so `expired` always means "link again".

### 21.2 Server hooks

Both optional. The summary, from the sample (`samples/SampleGame/SampleGame.Adapters/SampleLinkConflictSummary.cs`):

```csharp
public sealed class SampleLinkConflictSummary : ILinkConflictSummaryProvider
{
    public const string Gold = "gold";

    public const string Gem = "gem";

    public IReadOnlyList<string> Reads { get; } = [SampleGameAggregates.Progression, EconomyAggregates.Wallet];

    public IMessage? Summarize(LinkConflictHolder holder)
    {
        ArgumentNullException.ThrowIfNull(holder);
        var progression = holder.Get<ProgressionState>(SampleGameAggregates.Progression);
        var wallet = holder.Get<WalletState>(EconomyAggregates.Wallet);
        return new Wire.SampleLinkSummary
        {
            Level = progression.Level,
            Stage = progression.Stage,
            Gold = wallet.BalanceOf(Gold),
            Gem = wallet.BalanceOf(Gem),
        };
    }
}

// SampleGameModule.ConfigureServices
services.AddSingleton<ILinkConflictSummaryProvider, SampleLinkConflictSummary>();
```

- `Reads` are loaded in one read, also for an account pending deletion. A client-visible aggregate arrives as another player's query
  sees it (hidden members and client-filtered values removed); a server-only aggregate you list arrives whole, so list one only when
  the player may see what you take from it. A missing document reads as the default state.
- Keep the message small (≤ 4096 bytes) and pure; never put the other account's player id, display name or ban in it. A throwing or
  oversized summary answers 500 `INTERNAL`; an unknown id in `Reads` fails startup.
- A veto: `ILinkTakeOverRule { ErrorCode? Check(LinkTakeOverFacts facts) }` (both profiles, provider, time; pure), registered with
  `services.AddSingleton<ILinkTakeOverRule, T>()`. Return null to allow, or a business code (HTTP 200) of your module's
  `ErrorCodeSet`; a non-200 code is a bug (500 `INTERNAL`).

### 21.3 Client calls and the retry contract

```csharp
try
{
    var linked = await client.LinkProviderAsync(credential);
    // OK, or PROVIDER_ALREADY_LINKED as before.
}
catch (GameServerException ex) when (LinkConflicts.TicketOf(ex.Error) is { } ticket)
{
    var conflict = await client.GetLinkConflictAsync(ticket);
    if (!conflict.IsOk)
    {
        // LINK_NOT_CONFLICTED (conflict.Details["state"]), LINK_HOLDER_SUSPENDED, LINK_HOLDER_PURGING: tell the player, link again later.
        return;
    }

    var summary = SampleLinkSummary.Parser.ParseFrom(conflict.Value!.Summary);
    if (await AskUseLocalOrCloudAsync(summary) == Choice.UseLocal)
    {
        var moved = await client.TakeOverLinkAsync(conflict.Value.ConflictTicket);
        // moved.IsOk: this account now logs in with Google; moved.Result.AlreadyLinked on a resend.
    }
    else
    {
        await client.LoginWithProviderAsync(await GetNewGoogleCodeAsync(), switchAccount: true);
    }
}
```

- `GetLinkConflictAsync` is a read: send it again freely. `TakeOverLinkAsync` is a command: after an unknown outcome (no answer,
  `COMMIT_UNKNOWN_RETRY`) resend it with the **same request id** (the SDK does while retrying; with the pending-command store, after a
  restart, `ResendPendingAsync`) — a committed take-over replays. A new request id after a move answers `already_linked = true`.
- The holder's state (`LINK_HOLDER_SUSPENDED`, `LINK_HOLDER_PURGING`, `LINK_NOT_CONFLICTED`) comes back as a business code (HTTP 200):
  it never touches this session. Your own server code that refuses a request because of **another** player with an error envelope
  (non-200, e.g. a ban code) marks it about that player: `throw new GameServerException(code) { AboutTarget = true }`, or put
  `[ErrorDetails.Subject] = ErrorDetails.SubjectTarget` in a non-200 `CommandOutcome.Reject` details. Such an error carries
  `subject=target`: the SDK keeps this session and raises no `AccountBlocked` (review r1 m1).
- `IDENTITY_PROOF_INVALID` from a link or a provider login carries `retry=new_request` (`GameServerError.RetryWithNewRequest`): Google
  codes are single-use, so the SDK never resends it and drops its pending entry. It means **this attempt** committed nothing; when
  `error.EarlierAttemptMayHaveCommitted` is true an earlier attempt (lost answer, `COMMIT_UNKNOWN_RETRY`) may have linked already: refresh
  the state (snapshot / profile `identities`) before telling the player it failed, then get a new code and call again with a new
  request id if it is still needed (review r1 m3).
- The other account, still logged in somewhere, gets `ACCOUNT_DELETED` (default policy) or `SESSION_REPLACED` (policy `Keep`) on its
  next request; a racing Google login of it answers `CONCURRENT_UPDATE` with `reason=identity_moved` (or `ACCOUNT_DELETED`) and the next
  Google login enters this player.

### 21.4 Durable analytics outside a command

Record events in a command when you can (`context.AddAnalyticsEvent`, committed with the receipt). Code that writes in its own
transaction (a store adapter, a job) and needs the event exactly when its writes commit uses `AdapterOutbox`:

```csharp
var batch = new AdapterOutboxBatch(playerId, "mygame.season_close", batchId: seasonId);
batch.AddAnalyticsEvent(SeasonClosed, new { season = seasonId, rank });
await store.RunTransactionAsync(
    async tx =>
    {
        // ... the adapter's own reads and writes ...
        await adapterOutbox.StageAsync(tx, batch);
        return true;
    },
    new TransactionRunOptions(TimeSpan.FromSeconds(10)));
await adapterOutbox.RelayAsync(batch, cancellationToken); // best effort; the sweeper delivers what is left
```

The same `batchId` stages nothing twice (a retried job is safe). `operation` is `<module>.<name>` and not a command; 1..16 entries.
`IAnalyticsEmitter.TryEmit` stays best effort. Analytics guide "Analytics bền ngoài command".

### 21.5 A command that changes another player

The take-over is a counterparty command: it reads and writes one aggregate of a second player in the same transaction, moves a claim
between the two and records an event for each. Write and unit-test your own with `docs/guides/module-authoring.md` §3.2
(a command that changes another player). In short: `counterpartyTouches` in the descriptor (counts in the 4 touches), `.WithCounterparty<TResolver>()`,
`GetCounterparty` / `SetCounterparty`, `ReassignClaimAsync`, `AddAnalyticsEvent(..., forPlayerId: other)`. The other player is not
checked by guards (ban, deletion) nor leased: check its state in the handler. `GetCounterparty` returns the other player's state
**unfiltered** (hidden members and values a client state filter removes included): never return it, or part of it, to the actor in the
result, nor put it in the actor's analytics or outbox; to show the actor something of it, filter it the way `OtherPlayerStates` (another
player's query) does (review r1 m5).

**No ordering guarantee between two players.** The runner stages the actor's writes first, then the counterparty's. Two commands
that run at the same moment in opposite directions (A changes B while B changes A) therefore stage the two players' documents in
opposite order: on Couchbase each attempt finds the other's staged write, rolls back and retries with backoff, so they retry each
other, and one or both may answer `CONCURRENT_UPDATE` (retryable; nothing committed for that attempt). It is not a deadlock: an
attempt never waits past the transaction's expiry. The framework does not order the writes by player id. The only counterparty
command of the framework is `identity.take_over_link`, where both directions at once need two players each holding the identity the
other is linking. If your own counterparty command can legitimately run in both directions between the same two players (a trade, a
gift exchange), expect `CONCURRENT_UPDATE` under contention and let the client retry with the same request id. Not measured on a
cluster.

**A missing counterparty document is re-read only by a command that moves a claim.** A commit that calls `ReassignClaimAsync`
re-reads the counterparty documents its first read found missing and re-runs the command when one exists now, so its decision
on "the counterparty has no such document" is serialized with a writer that creates the document and writes the same claim
marker in one transaction (the limitation documented on `ICommandContext.ReassignClaimAsync`). Your own
counterparty command that decides on a missing counterparty document (`GetCounterparty` returned null) and moves no claim is
**not** serialized with whoever creates that document: both can commit. If that decision matters, anchor it on a claim marker
both writers write, or make the document exist before the command can run.

### 21.6 Default display name

New accounts (and old ones with an empty name, at their next login) get the game's starting name. From the sample
(`samples/SampleGame/SampleGame/SampleDefaultDisplayName.cs`):

```csharp
public sealed class SampleDefaultDisplayName : IDefaultDisplayName
{
    public const string Prefix = "HERO_";

    private const uint DigitSpace = 1_000_000;

    public string For(string playerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(playerId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(playerId));
        var number = BitConverter.ToUInt32(hash, 0) % DigitSpace;
        return Prefix + number.ToString("D6", CultureInfo.InvariantCulture);
    }
}

// SampleGameModule.ConfigureServices
services.AddSingleton<IDefaultDisplayName, SampleDefaultDisplayName>();
```

Pure and fast (it runs inside the login's write). The result must pass the display-name rules and your `IDisplayNamePolicy`; if not,
the name stays empty, the login succeeds and one Error line per process plus `identity_default_display_name_rejected_total` tell you.
Account initializers still never write `profile`: this is the place for a starting name. Without a registration logins are unchanged.
