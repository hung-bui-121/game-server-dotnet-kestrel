# Tasks: 021 ops-devtools

## Phase 1 — Staging cheat switch (US1, FG-039)

- [x] T001 `GameServer:Staging:AllowCheatModule` option + `AllowsDevProfile` extension + validation (fault outside Staging; ignored in Dev/Test)
  — `StagingSettings` + `GameServerOptions.IsStaging`/`ValidateStaging()` (run by `ModuleRegistry.ValidateOptions`, so every host mode); `AllowsDevelopmentTools` untouched.
- [x] T002 Startup Warning; error texts mention the switch; registry/endpoint/middleware/runner paths covered by tests in Staging on/off and Production
  — warning via `GameServerOptions.StagingCheatWarning()` in the host warnings of `UseGameServer`; SampleHost registers `CheatModule` on `AllowsDevProfile`. Tests: `DevProfileDecisionTests`, `DevProfileMiddlewareTests`, `DevProfileRunnerTests`, `DevProfileFlavorMatrixTests`, `StagingCheatSwitchTests` (SampleHost Beta + switch, player bearer grants; Live + switch exit).
- [x] T003 Prove test auth, GM seed, GM OpenAPI UI, fake IAP, dev pepper, dev-only stores stay off in Staging + switch
  — `StagingCheatSwitchTests` (also the dev master key and the local GM login route).
- [x] T004 Analytics event `dev_command` v1 for committed Dev commands
  — `DevCommandAnalytics` (Core); time field `commandTime`; fields `operation`, `actorType`, `actorId` (only when not the player, like `ledger`). Adds ~150 B to a Dev receipt.
- [x] T005 Docs: PCR platform §17, environments guide, consumer guide; `DocumentedConfigurationKeysTests`
  — also PCR §18 + analytics guide (`dev_command`); `NotProvidedKeys` now empty, new test pins the key in the three docs.

## Phase 2 — `--check-config` (US2, FG-037)

- [x] T010 `HostMode.CheckConfig` parsing (+ path, exclusivity, misspellings)
  — `GameServerCommandLine.CheckConfigPath`; the path is made absolute against the current directory and appended as `--GameServer:ConfigPath=` (last, wins).
- [x] T011 Runner: config + rules + catalogs + bundle size, no store/secrets/options/endpoints/hosted services; summary/fault lines; exit 0/1
  — `ConfigCheckRunner` = `DeploymentIdentityCheck` + `ConfigStartup.Run` (the config phase of `UseGameServer`, unchanged). Deviation: no `IStartupCheck` runs (they may need the store or secrets, e.g. `CouchbaseSettingsCheck`); documented.
- [x] T012 Tests: clean config, faulty config (several faults one run), missing manifest, no Couchbase/no secrets, timing (SC-002)
  — `ConfigCheckModeTests` (parser + runner, store/hosted-service probe, < 5 s in-process) and `SampleHostCheckConfigTests` (SampleHost.dll process, Beta/Live with no Couchbase settings or secrets: exit 0 in 0.5–1.5 s; faulty path: exit 1). Docs: environments guide §6/§6.1, PCR §17.

## Phase 3 — LocalStore assembly (US4, FG-005)

- [x] T020 Create `GameServer.Platform.LocalStore`; move in-memory + File stores and DI extensions; namespace change
  — `git mv` (history kept). Deviation: `StoreFault`/`StoreFaultInjector` moved too — they are the in-memory store's own public seam (`InMemoryDocumentStore.Faults`, ~75 call sites); keeping them in Testing would need a cycle or a breaking `Faults()` API. Testing keeps `FakeClock` and `InMemoryAnalyticsSink`.
- [x] T021 `Platform.Testing` keeps test doubles, references LocalStore; update every reference (src, samples C# projects, TestKit, ConsumerFixture, tests)
  — 52 C# files, SampleHost + Fixture.Host reference LocalStore only, TestKit and Platform.Tests both, `GameServer.slnx`; no tool referenced Testing. Docs: README, module-authoring, PCR §17, ADR 0001 note, consumer guide §3/§4, HTML 01/02.
- [x] T022 Architecture tests updated (FR-031)
  — `Only_the_local_store_assembly_knows_the_file_store` (renamed, Testing now also refused), transaction rule exempts LocalStore instead of Testing; new `LocalStoreArchitectureTests` (LocalStore → Core + Platform only, Testing exports test doubles only, host projects/binary never reference Testing).

## Phase 4 — Hosting helpers (US3, FG-009)

- [x] T030 `GameServer.Hosting`: `AddGameServerStore`, `AddDevelopmentTools`, run helper with hooks
  — `GameServerHostingExtensions.AddGameServerStore()` / `AddDevelopmentTools(devModules)` on `GameServerBuilder`; run helper `GameServerHost.Create(args).AddDevelopmentTools(...).AddModules(...).ConfigureApp(...).MapEndpoints(...).RunAsync()` (deferred composition, the SampleHost order: store, test auth, modules, Dev modules, build, hooks). Always adds `AddObservability` + `AddAnalyticsFiles` like SampleHost; other needs → explicit composition (guide §4.2). Tests: `HostingHelperTests`.
- [x] T031 Migrate SampleHost and Fixture.Host; their tests unchanged and green; SC-003
  — SampleHost `Program.cs` 23 lines; Fixture.Host keeps its outcome middleware via `ConfigureApp`. Both csproj reference `GameServer.Hosting` (transitively LocalStore); `LocalStoreArchitectureTests` now checks the hosts' `deps.json` closure (no Testing, no TestKit).
- [x] T032 Docs: consumer guide §3/§4/§11, README, HTML 01/02 excerpts, template README
  — guide §4 split into 4.1 short form / 4.2 explicit composition / 4.3 rules; HTML 02 Dev troubleshooting row uses the new Fix text.

## Phase 5 — Consumer build settings (US5, FG-008)

- [x] T040 `build/GameServer.Consumer.props` (+ targets) + `GameServer.Consumer.globalconfig`; framework settings sourced from the same files or checked equal
  — both: the root `Directory.Build.props` keeps only the version and the path-based test rule and imports the consumer props;
  `.editorconfig` lost its severity sections (now `build/GameServer.Consumer.globalconfig` + `GameServer.Consumer.Tests.globalconfig`,
  disjoint keys). No `.targets` needed. `ConsumerBuildSettingsTests` evaluates Core vs Fixture.Game and Platform.Tests vs Fixture.Tests
  (every property of the props file, existing global configs, Xunit using, banned-API package and file) and rejects a
  `dotnet_diagnostic` line in an `.editorconfig`; `BuildSealingTests` copies the `build/` files and asserts the global configs.
- [x] T041 ConsumerFixture imports them; 0 warnings — the fixture props keep `GameServerRoot` (same expression, FixtureCodegenTests)
  and the `.Tests` name rule, then import; Fixture.Game/Host needed no change after losing the `[tests/**.cs]` relaxations.
- [x] T042 TestKit `RepositoryChecks.GlobalJsonMatches`; consumer guide §2 rewritten — every framework value must be equal in the
  game's file (game-only keys allowed, comments accepted); `RepositoryChecksTests` (Web.Tests); the fixture got a `global.json`
  copy and `FixtureRepositoryTests` calls the check as a game does. Guide: layout, §2 tables + props/test excerpts, §11 step 3.

## Phase 6 — Container (US6, FG-038)

- [x] T050 `templates/container/host.Dockerfile`, `templates/container/dockerignore`, `docs/guides/container.md` — ARGs for
  solution/host project/assembly/flavors/test filter; test stage filters `Category=RequiresGit` (no `.git`); publish without
  `--no-build` (MSB3030); `--check-config` per flavor in the build stage (logs/analytics to /tmp, removed); `aspnet:10.0`,
  `/var/lib/gameserver/{logs,analytics}` owned by `app` (1654), 8080, `exec` entrypoint so modes run from the image. VERIFY: no
  Docker here — RUN commands run outside Docker on SampleHost (publish 13 MB, check-config Dev/Beta/Uat/Live exit 0, no file
  written) and the not-trait filter switch checked. Guide in Vietnamese like the environments guide.
- [x] T051 Repository tests (no `Dockerfile` in first 3 levels; template SDK = global.json) — `ContainerTemplateTests`: level
  walk (no recursion, any case, `.git` skipped) + its own fixture, SDK ARG, the measured traps, dockerignore keeps framework
  build/src/proto/sdk/tools and root files.
- [x] T052 Repoint `docs/html/03-deploy.html` container references; environments guide §7.2 link — 7 container "→ 015" marks
  (TOC, §2.3, publish row, diagram 2 + its text, open-items row split into image/guide VERIFY + real manifest, OBS-04); §7.2
  link added in phase 2; README points at the guide.

## Phase 7 — Release and verify

- [x] T060 `release-notes-draft.md` (breaking changes, zh-pvp migration) — BC-1..BC-6; zh-pvp list read against `c800188`
  (not run in a temp clone). Deviation: zh-pvp keeps the explicit composition (its IAP step needs the host mode, and
  `AddDevelopmentTools()` would turn test auth on in its shared `dev`), and only the FG-039 part of `ZhPvpDevToolsCheck` goes.
  `dev_command` entry measured: 203 B / 222 B (player / GM) before relay.
- [x] T061 Build 0 warnings; full suite in-memory + File — `--no-incremental` Release build 0 warnings; 3360 total, 3227 passed,
  133 skipped (Couchbase, opt-in) in both stores; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99/99 (run-local with the new
  SampleHost `Program.cs`).
- [ ] T062 tech-lead review; fix; re-review

## Review r1 (2026-12-03, CONDITIONAL: 2 Major, 11 minor)

- [x] R1-M1 Staging switch + inactive analytics (Enabled=false or no sink) fails startup: `DevAuditAnalyticsRequirement`
  (platform `IValidateOptions<AnalyticsOptions>`, registered with the analytics core, so it holds without the economy module);
  `--check-config` runs the same rule on the bound section (it validates no options). Tests: `StagingCheatSwitchTests`
  (disabled analytics, no sink; Identity only), `SampleHostCheckConfigTests` (exit 1 / exit 0 with analytics on).
- [x] R1-M2 `AsDevEndpoint()` adds `GateMetadata`, `WithRequestTimeout(gs-player)`, `RequireRateLimiting(gs-command)` in every
  environment (no contract needed Dev to bypass maintenance). Gate comment, PCR §15 scope and §17 table updated. Tests:
  `DevEndpointEnvelopeTests` (metadata of every Dev endpoint; cheat route during maintenance → 503 `MAINTENANCE` before auth).
  The limiter is checked by metadata (concurrency limiter, no deterministic behavioural test).
- [x] R1-m1 WireGen Dev summary names the Staging switch; `FrameworkRoutes.cs` regenerated (`generate --config
  sdk/GameServer.Client/wiregen.json`: 1 written, 5 unchanged) and the golden updated; sample/fixture outputs have no Dev route.
- [x] R1-m2 `CommandContextDouble.CheckCommit` adds the `dev_command` entry (once) for a Dev command before measuring;
  `ReceiptParityTests` cheat case: kit = stored, limit = stored passes, stored − 1 reported.
- [x] R1-m3 PCR §18 size 203–222 B; analytics guide §3 `event` list, `{time}` = `commandTime`, `receiptId` on dev_command.
- [x] R1-m4 `--check-config key=value` keeps the argument as configuration; test + environments guide §6.1.
- [x] R1-m5 `AddModules` / `ConfigureApp` / `MapEndpoints` overloads with `HostMode`; hooks still run in every mode (documented
  store rule); test `The_hooks_receive_the_host_mode`. Chosen over skipping hooks in check-config: the export mode needs the
  endpoint hooks, one rule for all modes.
- [x] R1-m6 `AddTestAuthenticationWhereAllowed` / `AddDevModulesWhereAllowed` public; consumer guide §4.2 sample in host order.
- [x] R1-m7 `USER $APP_UID`; `ContainerTemplateTests`, guide §2.
- [x] R1-m8 template header + guide §2: `appsettings.Local.json` `CopyToPublishDirectory="Never"`; published flavor files hold no
  real secret. SampleHost itself still publishes Local (documented in `03-deploy.html` §2.1; not changed here).
- [x] R1-m9 consumer guide §4.3: only `MapDevCommand` cheats are audited. Optional per-request log line not done.
- [x] R1-m10 release notes BC-7 (`HostMode.CheckConfig`, CS8509) and BC-8 (Dev envelope).
- [x] R1-m11 ADR 0001 names Platform.LocalStore.
- [x] Container guide VERIFY table (docker build/run, `sdk:10.0.403` tag, BuildKit `--mount` with fallback, `--filter-not-trait`
  through `--solution`, `ASPNETCORE_HTTP_PORTS`).
- [x] Build 0 warnings (`--no-incremental`); in-memory 3369 / 3236 passed / 133 skipped (second run; the first run had two
  `TelemetryTests` misses on an OK cheat answer — the command returned 200, the shared activity/metric capture missed it, passes
  3/3 alone); File 3369 / 3236 / 133.

## Review r2 (2026-12-03, APPROVE: 3 minor + 1 hardening)

- [x] R2-m1 `--check-config` reads analytics only when the deployment is Staging and `AllowCheatModule` is on; it applies the
  host's `IConfigureOptions` / `IPostConfigureOptions<AnalyticsOptions>` as the options factory does, without validators (so
  `Configure<AnalyticsOptions>` in code counts), and a value that does not bind is one `[analytics] GameServer:Analytics does
  not bind: …` line (exit 1) instead of an unhandled `InvalidOperationException`. Test: `ConfigCheckModeTests`
  (`Enabled=maybe` + switch → exit 1 + the line); SampleHost repro: switch off → `OK`, switch on → exit 1 with the line.
  PCR §17 audit row updated.
- [x] R2-m2 `CommandContextDouble.CheckCommit` measures the `dev_command` entry on a copy (`[.. Outbox, entry]`); `Outbox` keeps
  what the handler added and `_devAuditAdded` is gone. `ReceiptParityTests` cheat case: `Outbox` unchanged after the check, a
  second check measures the same, kit size = stored size.
- [x] R2-m3 release notes BC-8: `503 REQUEST_TIMEOUT` when a Dev command runs past `GameServer:Limits:PlayerTimeoutSeconds`
  (slow bulk cheats such as zh-pvp ghost seeding); split the cheat or raise the timeout. zh-pvp migration step names it too.
- [x] R2-hardening `ObservedHost` captures into `TelemetryCapture<T>` (locked `ICollection<T>`, tests read snapshots);
  `TelemetryTests` waits up to 2 s for the server request span (`ActivitiesOnceAsync`) and for the expected metrics
  (`FlushMetricsAsync`, flush + poll) before asserting. `TelemetryTests` 5/5 runs green alone.
- [x] Build 0 warnings (`--no-incremental`); in-memory 3370 / 3237 passed / 133 skipped; File 3370 / 3237 / 133 (first run each,
  no flake).
