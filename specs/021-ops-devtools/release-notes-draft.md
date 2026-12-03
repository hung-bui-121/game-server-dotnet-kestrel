# Release notes draft — slice 021 ops-devtools

Framework `0.7.0` + slice 021 (unreleased; the version is not bumped by this slice). Input of the next round note
(`docs/releases/v0.X.Y.md`), written like the 016 draft (cross-slice ids `021/BC-n`). Branch `021-ops-devtools`, commits
`5ba9ab6` (phase 1) … phase 7; started 2026-12-03 from `3e0720b`. The tag, the date and the restamp of pages are a round-close
step, not part of this slice.

**Fixed:** FG-039 (a Staging switch lets QA call cheat commands in beta/uat, audited, never in Production), FG-037 (the host
binary checks its game config without a store, secrets or ports: `--check-config`), FG-005 (the in-memory and File stores
live in `GameServer.Platform.LocalStore`; a host no longer ships `GameServer.Platform.Testing`), FG-009 (optional hosting
helpers: a game host no longer copies `samples/SampleHost/Program.cs`), FG-008 (a game imports the framework's build
settings and analyzer severities instead of mirroring them; the kit checks `global.json`), FG-038 (reference container
template and container guide; **VERIFY**: not built with Docker). **Breaking:** BC-1 to BC-8 (table below). Review r1
(2026-12-03) fixes are folded into the sections below (marked "review r1").

**Unchanged:** no route, wire message, proto field or persisted document shape changes; exit codes 0/1/2 unchanged
(`--check-config` uses 0/1); `AllowsDevelopmentTools` (test authentication, GM staff seed, InMemory/File stores, fake IAP, dev
pepper and master key) still means Development/Test only; the Unity package and `GameServerFrameworkVersion` stay `0.7.0`.

## FG-039 — Staging cheat switch (US1)

- **`GameServer:Staging:AllowCheatModule`** (default `false`). In a Staging deployment environment (beta, uat) with the
  switch on, `GameServerOptions.AllowsDevProfile` is true: Dev-profile (cheat) modules may be registered and **every player
  bearer** may call their commands (owner decision; no extra role). Only `AllowsDevProfile` widens; `AllowsDevelopmentTools`
  does not, so test authentication, the GM staff seed, the InMemory/File stores, the fake IAP verifier and the dev
  pepper/master key stay refused in Staging (tests: `StagingCheatSwitchTests`).
- One startup Warning when on: `[security] Dev-profile commands are enabled in Staging by GameServer:Staging:AllowCheatModule
  (environment id 'beta'): every player may call them; each committed Dev command writes a dev_command analytics record. Test
  authentication and the GM staff seed stay off (FG-039).`
- On outside Staging and outside Development/Test (Production, an unknown deployment environment) → exit 1:
  `[deployment] GameServer:Staging:AllowCheatModule is true in deployment environment 'Production' (environment id 'live').
  Fix: remove it; it enables Dev-profile (cheat) commands in Staging only, never in Production (FG-039).` Development/Test
  ignore it (Dev commands are already allowed).
- **Audit:** every committed Dev command, in every environment, adds one `dev_command` v1 analytics record through the
  outbox (`operation`, `actorType` `player`/`gm`/`system`, `actorId` only when it is not the player; the envelope carries
  `userID`, `commandTime`, game, environment and receipt id). A replay or a refused command writes none
  (`DevProfileRunnerTests`). Contract: PCR platform §18, `docs/guides/analytics.md`.
- **Analytics is required with the switch (review r1 M1).** The `dev_command` record is the only audit of a Staging cheat, and
  inactive analytics acknowledges outbox records without writing them. Staging + switch with `GameServer:Analytics:Enabled=false`
  or no analytics sink → exit 1, in serve and in `--check-config` (`DevAuditAnalyticsRequirement`, a platform options validator,
  so it applies without the economy module):
  `[deployment] GameServer:Staging:AllowCheatModule is true in deployment environment 'Staging' (environment id 'beta') but
  analytics is not active (GameServer:Analytics:Enabled is false or no analytics sink is registered), so Dev commands would run
  without their dev_command audit record (FG-039). Fix: call AddAnalyticsFiles() on the game server builder (or register an
  IAnalyticsSink) and keep GameServer:Analytics:Enabled=true, or turn GameServer:Staging:AllowCheatModule off.`
- **Player envelope on Dev endpoints (review r1 M2), every environment:** `AsDevEndpoint()` (and so `MapDevCommand`) adds the
  maintenance/version gate (`GateMetadata`), the Player request timeout and the `gs-command` limiter; the runner's per-player
  limiter stays on top (BC-8).
- Only Dev **commands** are audited: a route marked `AsDevEndpoint()` that is not a `MapDevCommand` writes no `dev_command`;
  cheats that change player state must be Dev commands (consumer guide §4.3, review r1 m9).
- Hosts register cheat modules where `AllowsDevProfile` (SampleHost: `AddDevelopmentTools(dev => dev.AddModule<CheatModule>())`;
  an explicit composition: `AddDevModulesWhereAllowed(dev => …)`, public since review r1 m6).
- The kit's `CommandContextDouble.CheckCommit` adds the same `dev_command` entry for a Dev command before measuring the receipt,
  so kit and runner give the same size (`ReceiptParityTests`, review r1 m2). The generated SDK route doc of a Dev route reads
  "profile Dev (Development/Test, and Staging with GameServer:Staging:AllowCheatModule)" (review r1 m1).
- Docs: PCR platform §17 ("Công tắc cheat ở Staging"), environments guide §1, consumer guide §4.3.

## FG-037 — `--check-config [<path>]` (US2)

- New host mode of the same binary: `dotnet <Host>.dll --check-config [<config root>]` runs the deployment identity check and
  the config phase of startup (manifest and files, registry rules including the Staging switch, required files, declared
  rules of every module, catalogs, `GetConfig` bundle size) and exits **0** with `Config check: OK (<label>, <n> files, <r>
  rules, <c> catalogs)` on stdout, or **1** with the startup report (`Game server startup validation failed:` + one ` - …` line
  per error) on stderr; config warnings print as `warning: …` on stderr.
- It opens no store (no `Couchbase:*` needed), validates no secret source and no module options, runs no `IStartupCheck`,
  maps no endpoint, starts no hosted service and binds no port. Measured: SampleHost process in Beta/Live with no Couchbase
  setting and no secret, 0.5–1.5 s (`SampleHostCheckConfigTests`); every flavor of a SampleHost publish passed with no file
  written to the publish folder (phase 6).
- The optional path after the switch replaces `GameServer:ConfigPath` (relative to the current folder). Misspellings
  (`--check-config=x`, `-check-config`, `/check-config`), the switch twice, or combined with `--provision` /
  `--export-wire-contract` → exit 1 with one line, e.g. `[check-config] '/check-config' is not the config check switch. …`.
- A following `key=value` (for example `--check-config GameServer:EnvironmentId=beta`) is configuration, not the path (review
  r1 m4). The check also reports the analytics requirement of the Staging switch (review r1 M1).
- Docs: environments guide §6 and §6.1, PCR platform §17 ("Kiểm config"), container guide §3.

## FG-005 — `GameServer.Platform.LocalStore` (US4)

- New assembly and namespace `GameServer.Platform.LocalStore`: `InMemoryDocumentStore`, `InMemoryServiceCollectionExtensions`
  (`AddInMemoryDocumentStore`), `FileDocumentStore`, `FileStoreOptions`, `FileStoreSettings`,
  `FileStoreServiceCollectionExtensions` (`AddFileDocumentStore`), `StoreFault`, `StoreFaultInjector` (BC-1).
- `GameServer.Platform.Testing` keeps the test doubles `FakeClock` and `InMemoryAnalyticsSink`; it references LocalStore, so
  a test project (through `GameServer.TestKit`) still sees both.
- Hosts reference `GameServer.Platform.LocalStore` (or `GameServer.Hosting`), never `GameServer.Platform.Testing`. The InMemory
  and File stores are still refused outside Development/Test at startup.
- Architecture tests: only LocalStore knows the file store; LocalStore depends on Core and Platform only; Testing exports only
  the two doubles; the `deps.json` of SampleHost and Fixture.Host contain LocalStore and neither Testing nor TestKit
  (`LocalStoreArchitectureTests`).

## FG-009 — hosting helpers (US3)

- New assembly `GameServer.Hosting` (references Platform.Web, Couchbase, LocalStore, Observability), all optional:
  - `GameServerBuilder.AddGameServerStore()` — the store of `GameServer:Store` (Couchbase with the `Couchbase` section, File
    with `FileStore:Folder`, InMemory otherwise); a Couchbase setting of the wrong type is a startup error.
  - `GameServerBuilder.AddDevelopmentTools(Action<GameServerBuilder>? devModules = null)` — fail-closed: test
    authentication only where `AllowsDevelopmentTools`, the Dev modules only where `AllowsDevProfile`.
  - `GameServerHost.Create(args).AddDevelopmentTools(…).AddModules(…).ConfigureApp(…).MapEndpoints(…).RunAsync()` — the
    whole `Program.cs`: parse → builder → `AddGameServer` → `AddObservability` → `AddAnalyticsFiles` → store → test auth →
    modules → Dev modules → build → app hooks → endpoint hooks → `RunGameServerAsync(mode)`; a `GameServerStartupException` of
    the composition prints the report and returns 1.
- Review r1 m5: `AddModules`, `ConfigureApp` and `MapEndpoints` have overloads that receive the `HostMode`
  (`(gameServer, mode) => …`). Hooks run in every mode; the check-config and export modes promise no store, so a hook touches a
  store-backed service only in `Serve`/`Provision`.
- Review r1 m6: `AddTestAuthenticationWhereAllowed()` and `AddDevModulesWhereAllowed(devModules)` (the two halves of
  `AddDevelopmentTools`) are public for explicit compositions (consumer guide §4.2, now in `GameServerHost` order).
- SampleHost's `Program.cs` is 23 lines; Fixture.Host uses `GameServerHost` with its post-build middleware in `ConfigureApp`.
- Docs: consumer guide §3 and §4 (4.1 short form, 4.2 explicit composition, 4.3 rules), README, HTML pages 01/02, module
  template README step 8.

## FG-008 — consumer build settings (US5)

- `framework/build/GameServer.Consumer.props`: target framework, nullable, implicit usings, language version, warnings as
  errors, deterministic, central package management; test projects (`IsTestProject` decided by the importer **before** the
  import) get the `Xunit` using and `GameServer.Consumer.Tests.globalconfig`; every other project gets `latest-recommended`
  analyzers, the banned-API analyzer and `BannedSymbols.txt`; every project gets `GameServer.Consumer.globalconfig`.
- The analyzer severities moved from `.editorconfig` sections to the two global configs (BC-4). The framework's own
  `Directory.Build.props` imports the same props file, so framework and game build alike; `ConsumerBuildSettingsTests`
  evaluates a framework and a fixture project of each kind with MSBuild and fails on any difference, and on a
  `dotnet_diagnostic` line in an `.editorconfig`.
- `RepositoryChecks.GlobalJsonMatches(frameworkRoot, gameRoot)` (TestKit): every value of the framework's `global.json` must be
  in the game's, equal; game-only keys allowed; returns report lines, needs no test framework.
- The ConsumerFixture imports the props (its build stays 0 warnings) and has a `global.json` copy checked by
  `FixtureRepositoryTests`. Docs: consumer guide §1, §2 (rewritten), §11 step 3.

## FG-038 — container template and guide (US6)

- `templates/container/host.Dockerfile` (never named `Dockerfile`: pipelines that build every `Dockerfile` within 3 levels
  of a game checkout would build it) and `templates/container/dockerignore`; the game copies them to its root.
  - Stage `build`: `sdk:${SDK_VERSION}` (= `global.json`), whole game repository as context, `dotnet build` + `dotnet test`
    of the game solution without tests tagged `Category=RequiresGit` (no `.git` in the context), then `dotnet publish` of the
    host project **without** `--no-build` (a game solution builds the framework projects in Debug: `MSB3030`), then
    `--check-config` of every flavor.
  - Stage `runtime`: `aspnet:10.0` (Ubuntu, tzdata), `/var/lib/gameserver/{logs,analytics}` owned by `app` (UID 1654),
    `USER $APP_UID` (numeric, so `runAsNonRoot` can verify it; review r1 m7), port 8080, `exec` entrypoint so
    `docker run <image> --check-config` / `--provision` run the modes.
  - The host project keeps `appsettings.Local.json` out of the publish (`CopyToPublishDirectory="Never"`); every published flavor
    file, `appsettings.Dev.json` included, ships in the image and holds no real secret (review r1 m8).
- `docs/guides/container.md`: ARGs, stages and traps, `--check-config` step, env by flavor, volumes, provisioning job, probes,
  grace ≥ 35 s, manifest skeleton, image size notes, bump checklist.
- **VERIFY:** no Docker on the framework build machine. The `RUN` commands were run outside Docker on SampleHost (publish
  13 MB; `--check-config` Dev/Beta/Uat/Live exit 0, nothing written to the publish folder) and the `--filter-not-trait`
  switch was checked on one project. Not verified (container guide VERIFY table, with fallbacks): `docker build` / `docker run`,
  the `sdk:10.0.403` tag on MCR, `RUN --mount=type=cache` (needs BuildKit; Kaniko or a non-BuildKit Auto DevOps builder fails —
  drop the mount), `--filter-not-trait` through `dotnet test --solution` inside the container, `ASPNETCORE_HTTP_PORTS=8080` from
  the base image, and the image size.
- `ContainerTemplateTests`: no file named `Dockerfile` (any case) within 3 levels of the repository root; the template's
  `ARG SDK_VERSION` equals `global.json`; the measured traps stay fixed; the dockerignore keeps every framework part a game
  build reads. `docs/html/03-deploy.html`: the seven container "→ 015" marks point at the guide.

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| BC-1 | The in-memory and File stores and the store fault seam move to assembly and namespace `GameServer.Platform.LocalStore` (FR-030): `InMemoryDocumentStore`, `AddInMemoryDocumentStore`, `FileDocumentStore`, `FileStoreOptions`, `FileStoreSettings`, `AddFileDocumentStore`, `StoreFault`, `StoreFaultInjector`. `StoreFault`/`StoreFaultInjector` moved too (deviation from the spec, which kept them in Testing): `InMemoryDocumentStore.Faults` is their public seam | Hosts (`using GameServer.Platform.Testing;` for the store switch) and tests that name these types | `CS0246` (type not found) for the types, `CS1061` (`IServiceCollection` has no `AddInMemoryDocumentStore` / `AddFileDocumentStore`) in a file without the new `using`; a host that keeps its `GameServer.Platform.Testing` reference still compiles after the `using` fix (Testing references LocalStore) but keeps shipping the test assembly | `using GameServer.Platform.LocalStore;`; the host project references `GameServer.Platform.LocalStore` (or `GameServer.Hosting`) instead of `GameServer.Platform.Testing`; test projects on the TestKit need no reference change |
| BC-2 | The Fix of the Dev-profile startup lines names `AllowsDevProfile` (FR-005), in `ModuleRegistry` and `EndpointSecurityValidator` | Tests that assert the old line text | Old: `… Fix: register Dev (cheat) modules only when development tools are allowed (GameServerOptions.AllowsDevelopmentTools: Development/Test, flavors local and dev) (OPS-09).` New: `… Fix: register Dev (cheat) modules only when the Dev profile is allowed (GameServerOptions.AllowsDevProfile: Development/Test, flavors local and dev; Staging with GameServer:Staging:AllowCheatModule=true) (OPS-09).` (`(OPS-09, SEC-08)` for the endpoint line) | Update the expected text; register cheats on `AllowsDevProfile` |
| BC-3 | Every committed Dev command adds a `dev_command` analytics outbox entry to its receipt (FR-006), in every environment (Development/Test included); the kit's `CheckCommit` counts it too (review r1 m2) | Dev commands close to `GameServer:Commands:ReceiptMaxBytes` (4096 by default); kit tests that measure a Dev command's receipt; analytics consumers | Measured for `cheat.grant`: +203 B (player actor) / +222 B (GM actor, with `actorId`) until the outbox is relayed (the stored receipt drops the entry afterwards); over the limit → `COMMAND_OUTPUT_TOO_LARGE` (part `receipt`), and the kit line `Command '…' receipt would be … bytes`; a new event `dev_command` v1 in the analytics files of Development/Test and of Staging with the switch | Keep Dev commands small, or raise `ReceiptMaxBytes`; let the data pipeline accept the event |
| BC-4 | The framework's `.editorconfig` no longer holds analyzer severities; they are `build/GameServer.Consumer.globalconfig` and `build/GameServer.Consumer.Tests.globalconfig` (FR-040) | Games that copy `framework/.editorconfig` instead of importing the props | A fresh copy has no `dotnet_diagnostic` lines: the game build fails under warnings-as-errors on the rules the framework turns off (e.g. `CA1716` on a type named `Step`, `xUnit1051` on `client.GetAsync(...)` in a test, `CA1848`). An old copy keeps working (same values) | Import `framework/build/GameServer.Consumer.props` (consumer guide §2); delete the copied severity lines (an `.editorconfig` key wins over the global configs) |
| BC-5 | `samples/SampleHost/Program.cs` uses `GameServerHost` and SampleHost references `GameServer.Hosting` (FR-024) | Games that diff SampleHost's `Program.cs` / csproj on every bump (FG-009 workflow) | The whole file differs from the previous tag | Use `GameServerHost` (consumer guide §4.1), or keep an explicit composition with `AddGameServerStore()` (§4.2) |
| BC-6 | `--check-config` is a host switch (FR-010): `-check-config`, `/check-config`, `--check-config=x`, twice, or combined with another mode → exit 1 | Deployments that pass such an argument today (it was ignored as an unknown key) | Exit 1 with `[check-config] … is not the config check switch. Fix: …` | Remove the argument |
| BC-7 | `HostMode` gains the member `CheckConfig` (FR-010; review r1 m10) | Code with an exhaustive `switch` over `HostMode` (no default arm) | `CS8509` (the switch expression does not handle `HostMode.CheckConfig`), an error under warnings-as-errors; `if`/`==` tests are unaffected (zh-pvp uses `mode == HostMode.Serve`: unaffected) | Add the arm (check-config never serves, opens no store) |
| BC-8 | Dev endpoints get the Player envelope in **every** environment (review r1 M2): maintenance/version gate, Player timeout (`gs-player`), command limiter (`gs-command`). Before, GM, health **and Dev** passed the gate | Development/Test tools or tests that call a cheat route during maintenance or with a client below the minimum version; load scripts that hit cheats concurrently; slow bulk cheats (zh-pvp ghost seeding) | `503 MAINTENANCE` / `426 UPDATE_REQUIRED` on the cheat route like any Player route (before authentication); `429 RATE_LIMITED` when the command limiter queue is full; `503 REQUEST_TIMEOUT` when a Dev command runs longer than `GameServer:Limits:PlayerTimeoutSeconds` (default 10; before, a cheat had no timeout) (review r2 m3) | Turn maintenance off (or send a client version) to use cheats; split a long cheat into several calls (for example seed ghosts in batches) or raise `GameServer:Limits:PlayerTimeoutSeconds` where the cheat runs; a Dev-only bypass was not kept: one rule in every environment, so Staging behaves like the tested Development host |

## zh-pvp-server migration checklist

Read (not run) against zh-pvp-server `c800188` (framework submodule `v0.7.0`); file:line references are that commit. Not
verified in a temp clone in this slice: the first bump records the real compile results here.

0. **Bump** the submodule; `<GameServerFrameworkTag>` in `Directory.Build.props:10`, `CLAUDE.md`, `README.md`.
1. **Build settings (FG-008, BC-4).**
   - `Directory.Build.props:6-34`: keep `GameServerRoot`, `GameServerSrc`, `GameServerFrameworkTag`, `Version` and the
     `IsTestProject` name rule, then `<Import Project="$(GameServerRoot)build/GameServer.Consumer.props" />`; delete the
     mirrored properties, the two `IsTestProject` blocks and the marker (line 6). The CI Cake project that inherits this file
     without the submodule (comment at `Directory.Packages.props:4`) needs
     `Condition="Exists('$(GameServerRoot)build/GameServer.Consumer.props')"` on the import, as the packages import already
     has its own condition.
   - `.editorconfig:13-40`: delete the copied `[*.cs]` and `[tests/**.cs]` severity sections and the marker (line 43); keep the
     formatting sections and the zhpvp additions (they start with their own section header).
   - `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.cs:79-82`: the `JsonNode.DeepEquals` check may become
     `RepositoryChecks.GlobalJsonMatches(RepositoryPaths.Framework, RepositoryPaths.Root).ShouldBeEmpty()` (same rule, one line
     per difference). `Directory.Packages.props:3` (marker) stays: package versions were already imported.
2. **LocalStore (FG-005, BC-1).** `src/ZhPvp.Host/ZhPvp.Host.csproj:4-5`: replace the `GameServer.Platform.Testing` reference
   and its marker with `GameServer.Hosting` (it brings Web, Couchbase, LocalStore, Observability; the three duplicates may go)
   or `GameServer.Platform.LocalStore`. Tests: `using GameServer.Platform.Testing;` stays for `FakeClock` (19 files) and gains
   `using GameServer.Platform.LocalStore;` where `InMemoryDocumentStore` (13 files) or `StoreFault`
   (`Identity/AccountLinkTakeOverRaceTests.cs:88`) is named; the test project references only the TestKit and needs nothing else.
3. **Host composition (FG-009).** `src/ZhPvp.Host/Program.cs:31-45`: replace the store `switch` with
   `gameServer.AddGameServerStore();` (`using GameServer.Hosting;` instead of `using GameServer.Platform.Testing;` at line 5;
   `GameServer.Platform.Couchbase` at line 2 if nothing else uses it). Keeping the explicit composition (consumer guide §4.2) is
   fine; since review r1 `GameServerHost` would also work, because `AddModules((gameServer, mode) => …)` receives the mode that
   `AddZhPvpGoogleServiceAccountJson(mode)` (line 58) needs. Either way **do not call `AddDevelopmentTools()` /
   `AddTestAuthenticationWhereAllowed()`**: zh-pvp allows test authentication only with its own switch on environment ids
   local/test (`ZhPvpDevToolsCheck.cs:31-39`), while the framework turns it on in every Development flavor, the shared `dev`
   server included; keep lines 49-53. The FG-009 marker (line 11) can go: what remains is the framework's documented call order
   plus the game's own steps.
4. **Staging cheats (FG-039).** `src/ZhPvp.Host/ZhPvpModules.cs:49` already registers cheats on
   `AllowsDevProfile && devTools.Cheats`, so beta/uat cheats need `GameServer__Staging__AllowCheatModule=true` **and**
   `ZHPVP__DEVTOOLS__CHEATS=true`; the hand-written condition may become
   `if (devTools.Cheats) { gameServer.AddDevModulesWhereAllowed(dev => …); }` (framework gate, review r1 m6). Analytics must be
   active in beta/uat (it already is: zh-pvp has the economy module, whose ledger requires it); cheats are refused during
   maintenance, go through the command limiter and get the Player timeout (BC-8): a ghost seeding cheat that runs past
   `GameServer:Limits:PlayerTimeoutSeconds` now answers `503 REQUEST_TIMEOUT`, so seed in batches or raise the timeout on beta/uat. Remove the FG-039 workaround: `ZhPvpDevToolsCheck.cs:41-47` (the "ignored (FG-039)"
   warning and its marker) — or reword it to name the framework switch (`… ignored: set GameServer:Staging:AllowCheatModule
   to true …`) — and its expectation `tests/ZhPvp.Tests/Host/DevToolsCheckTests.cs:101`. The rest of `ZhPvpDevToolsCheck`
   (strict parsing, Production refusal, test authentication on local/test only) is a game rule and stays: the spec's "drop
   `ZhPvpDevToolsCheck`" applies to its FG-039 part only. Update `docs/DEVOPS_CONTAINER.md:28-29,145,292` (beta/uat cheat
   column, the env table row, the Beta/Uat note): every player of beta/uat can call cheats when both switches are on, and each
   cheat writes a `dev_command` record.
5. **Container (FG-037, FG-038).** Compare `Dockerfile` with `framework/templates/container/host.Dockerfile`; keep the Auto
   DevOps marker lines (`# x-input-image-name=`, `# x-input-build-args=`) and the `/var/lib/zhpvp` paths if DevOps relies on
   them. Add the `--check-config` step of the template after the publish (`Dev Beta Uat Live`; `Local` is not published,
   `ZhPvp.Host.csproj:18`) and remove the FG-037 marker (`Dockerfile:32`; the test gate stays). Either keep
   `--filter-not-method …The_checked_out_framework_tag_is_the_one_the_host_was_built_for` or tag that test
   `[Trait("Category", "RequiresGit")]` and use the template's `--filter-not-trait Category=RequiresGit`, then update
   `RepositoryConsistencyTests.cs:86-96` (the test that pins the filter). The FG-038 marker (`Dockerfile:21`) goes when the file
   follows the template.
6. **Tests and checks.** Build Debug and Release at 0 warnings; run the game suite; start each flavor once
   (`dotnet ZhPvp.Host.dll --check-config` per flavor is the quick form). Record the results and the removed markers in
   `docs/framework-feedback/FRICTION_LOG.md` (game repository).

### Removable vs stays

| FG | Removable after this slice | Stays (game choice) |
| --- | --- | --- |
| FG-005 | `ZhPvp.Host.csproj:4-5` (Testing reference + marker) | — |
| FG-008 | `Directory.Build.props:6` and the mirrored block; `.editorconfig:13-40,43` | `global.json` copy (checked by `RepositoryChecks.GlobalJsonMatches`); the packages import and its marker comment |
| FG-009 | `Program.cs:11` marker and the store switch (`:31-45`) | explicit composition (mode-dependent IAP step, narrower test-auth rule) |
| FG-037 | `Dockerfile:32` marker | the test gate in the image |
| FG-038 | `Dockerfile:21` marker once the file follows the template | Auto DevOps marker lines, `/var/lib/zhpvp` paths |
| FG-039 | `ZhPvpDevToolsCheck.cs:41-47` (warning + marker), `DevToolsCheckTests.cs:101` | `ZhPvp:DevTools:*` switches and the rest of `ZhPvpDevToolsCheck` |

## Rolling deploy

- No wire or document change: old and new instances serve side by side.
- Turning `GameServer:Staging:AllowCheatModule` on or off is a restart of every Staging instance with the new value. During
  the rollout an instance without it registers no cheat module (the cheat routes answer 404 there, the old behaviour).
- `dev_command` records appear only from instances on this version.

## Deviations and decisions

| # | Item | Status |
| --- | --- | --- |
| 1 | `StoreFault`/`StoreFaultInjector` moved to LocalStore (spec US4 kept them in Testing): they are the public `InMemoryDocumentStore.Faults` seam (~75 call sites); Testing keeps `FakeClock` and `InMemoryAnalyticsSink` | applied, owner confirmation pending |
| 2 | `--check-config` runs no `IStartupCheck` (they may need the store or secrets); config content is checked by declared rules | applied, documented in environments guide §6.1 |
| 3 | `GameServerHost` always adds `AddObservability()` and `AddAnalyticsFiles()` (as SampleHost); a host that wants neither composes explicitly (§4.2) | applied |
| 4 | `GameServerHost` hooks did not receive the host mode | resolved in review r1 (m5): mode overloads of the three hooks |
| 7 | Dev endpoints are gated and limited in every environment, not only in Staging (review r1 M2): no existing contract needed Dev to pass maintenance; one rule keeps Development the place where Staging behaviour is tested | applied |
| 8 | Review r1 m9: no per-request log line for non-command Dev routes; the rule "cheats are Dev commands" is documented instead | not done (not trivial without a new logging contract) |
| 5 | Every player bearer may call Dev commands in Staging with the switch on; test auth and the GM seed stay off | owner decision (given) |
| 6 | Container guide in Vietnamese, like the environments guide and `03-deploy.html` | applied |

## Platform facts checked (VERIFY)

| Item | Result (2026-12-03) | Consequence |
| --- | --- | --- |
| Global config precedence | Removing `GameServer.Consumer.globalconfig` from the props makes `GameServer.Platform` report CA1000 ×14, CA1716 ×16, CA1848 ×104, CA1873 ×22: the global configs are what turns them off | `ConsumerBuildSettingsTests` checks the files, not only the props |
| SDK candidate `.globalconfig` items | MSBuild lists a candidate `.globalconfig` for every folder above a project (non-existent files) under `GlobalAnalyzerConfigFiles` | the drift test compares existing files only |
| xUnit v3 / MTP `--filter-not-trait Category=RequiresGit` | accepted (Fixture.Tests 44/44) | template default `TEST_FILTER` |
| SampleHost publish + `--check-config` | 13 MB publish; Dev/Beta/Uat/Live exit 0; no file written | the template's check step |
| `dev_command` outbox entry | 203 B (player) / 222 B (GM) for `cheat.grant` before relay; kit and host measure the same receipt with it (review r1) | BC-3 |
| Docker build/run, `ASPNETCORE_HTTP_PORTS=8080`, image size | **not run** (no Docker) | VERIFY in the guide |

## Manual checks

| Check | What | Status |
| --- | --- | --- |
| Container | `docker build` of a game with the template; `docker run … --check-config`; `/health/ready` on 8080 as user `app` with volumes | open (needs Docker) |
| Couchbase | `GameServer.Platform.Couchbase.IntegrationTests` and the Couchbase store path of `AddGameServerStore` on a cluster | open (no Couchbase on the build machine; those tests skip) |
| Staging switch on a real beta | QA calls a cheat with a player bearer; the `dev_command` record reaches the warehouse | open |

## Known before the tag / follow-ups

- Two timing-sensitive tests failed once each under full-suite load and passed alone three times
  (`SampleGame.Tests.AnalyticsContractTests.The_guides_rules_give_ul_per_local_month_and_active_days_per_player`,
  in-memory run; `CommandRunnerTests.Per_player_queue_overflow_is_rate_limited`, File run); not touched by this slice.
- The consumer guide header still names releases before 021; restamp at round close.
