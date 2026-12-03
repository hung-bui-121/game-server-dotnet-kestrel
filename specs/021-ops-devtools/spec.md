# Feature Specification: Ops and dev tools — Staging cheat switch, config check mode, reference container, reusable host composition, local store assembly, consumer build settings (slice 021)

**Feature Branch**: `021-ops-devtools` (from `020-query-route`)

**Created**: 2026-12-03

**Status**: Draft

**Input**: Improvement round 2 (owner, 2026-12-02), friction log of `D:\mpsworkspace\deadgate-server` (zh-pvp): FG-039
(security), FG-037, FG-038, FG-009, FG-005, FG-008. Owner decision 2026-12-03: with the Staging switch on, **every player** of
that deployment may call Dev-profile (cheat) commands; test authentication and the GM dev seed stay off in Staging; every
Dev command is audited.

## Scope note (verified on `021-ops-devtools` @ start, research 2026-12-03)

- Dev profile: `GameServerOptions.AllowsDevProfile => AllowsDevelopmentTools` (Development/Test), read-only; read by
  `ModuleRegistry` (startup, :349), `EndpointSecurityValidator` (:86), `ProfileEnforcementMiddleware` (403, :64) and
  `CommandRunner` (`FORBIDDEN`, :174). PCR platform §17 lists `GameServer:Staging:AllowCheatModule` as "not provided (R13)";
  `DocumentedConfigurationKeysTests.NotProvidedKeys` pins it. Test auth (SEC-16), GM seed, GM OpenAPI UI, fake IAP, dev
  pepper and dev-only stores stay on `AllowsDevelopmentTools`.
- Host modes: `GameServerCommandLine` has `--provision` and `--export-wire-contract`; exit codes 0/1/2. Config startup
  (`ConfigStartup`) loads config, runs registry + declared rules + catalogs, publishes `GameConfigStatus`.
- Composition: `samples/SampleHost/Program.cs` (store switch, test auth + cheat under `AllowsDevelopmentTools`, startup
  exception → exit 1, `RunGameServerAsync(mode)`); `tests/ConsumerFixture/src/Fixture.Host/Program.cs` is a copy; the
  consumer guide §4 says "reusable composition deferred (FG-009)".
- Local stores (`AddFileDocumentStore`, `AddInMemoryDocumentStore`, `FileDocumentStore`, `InMemoryDocumentStore`) live in
  `GameServer.Platform.Testing` with `FakeClock`, `InMemoryAnalyticsSink`, `StoreFaultInjector`; architecture tests pin it.
- Build: `Directory.Build.props/targets` seal the framework; consumers copy `global.json`, `.editorconfig`, mirror props
  (consumer guide §2); only `Directory.Packages.props` is importable.
- Containers: nothing in the repo; `docs/html/03-deploy.html` §2.3 and the gap table point to "015" (stale). A reference
  Dockerfile must not be named `Dockerfile` within 3 directory levels of the framework root (the game's Auto DevOps builds
  every `Dockerfile` in the first 3 levels, submodule included).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - QA uses cheats on beta/uat when the operator turns the switch on (Priority: P1) — FG-039

**Acceptance Scenarios**:

1. **Given** `DeploymentEnvironment = Staging` and `GameServer:Staging:AllowCheatModule = true`, **When** the host starts with
   a Dev-profile module, **Then** startup passes, logs one Warning naming the switch, and any player bearer can call Dev
   commands (FR-001, FR-002).
2. **Given** the switch on in Production (or any non-Staging deployment other than Development/Test), **When** the host
   starts, **Then** startup fails with one line (FR-003).
3. **Given** Staging with the switch on, **When** the host starts with test authentication or a GM bootstrap seed, **Then**
   they are refused exactly as today (FR-004).
4. **Given** Staging with the switch off (default), **When** a Dev module is registered, **Then** behaviour is unchanged from
   `v0.7.0` (startup fault) (FR-005).
5. **Given** any Dev command commits (any environment), **When** it relays, **Then** an analytics event `dev_command` with
   operation, actor and deployment is written (FR-006).

### User Story 2 - DevOps checks config inside the image without store, ports or secrets (Priority: P1) — FG-037

1. **Given** the published host, **When** run with `--check-config` (optionally `--check-config <path>`), **Then** it loads the
   manifest, runs every module's config rules and catalogs, prints each fault on one line in the startup-report format, and
   exits 0 (clean) or 1 (faults) without opening a store, binding a port, starting hosted services or needing secrets
   (FR-010..FR-012).
2. **Given** `--check-config` combined with another mode switch, **Then** exit 1 with one line (FR-013).

### User Story 3 - A game writes a short Program.cs (Priority: P2) — FG-009

1. **Given** a new `GameServer.Hosting` package, **When** a game writes
   `var host = GameServerHost.Create(args); host.AddModules(...); return await host.RunAsync();` (shape decided in plan),
   **Then** store selection (Couchbase/File/InMemory), development tools (test auth + Dev modules, fail-closed through
   `AllowsDevProfile` / `AllowsDevelopmentTools`), command-line modes and startup-exception exit codes behave exactly like
   SampleHost (FR-020..FR-023).
2. **Given** SampleHost and the ConsumerFixture host, **When** migrated to the helpers, **Then** their tests pass unchanged and
   the fixture keeps its post-build middleware hook (FR-024).

### User Story 4 - Production hosts don't ship a "Testing" assembly (Priority: P2) — FG-005

1. **Given** a host using the File or InMemory store, **When** built, **Then** it references `GameServer.Platform.LocalStore`
   (new) and not `GameServer.Platform.Testing`; `Platform.Testing` keeps only test doubles (`FakeClock`,
   `InMemoryAnalyticsSink`, `StoreFaultInjector`) (FR-030, FR-031).

### User Story 5 - Consumers import the framework's build settings (Priority: P3) — FG-008

1. **Given** a game's `Directory.Build.props` that imports `framework/build/GameServer.Consumer.props`, **When** it builds,
   **Then** it gets the framework's target framework, nullable, warnings-as-errors, analyzers, banned API list and analyzer
   severities (through a `.globalconfig`), with a test-project block driven by the consumer's own rule (FR-040, FR-041).
2. `global.json` cannot be imported: the TestKit offers a repository check the game calls from a test to compare its
   `global.json` with the framework's (FR-042).

### User Story 6 - Reference container image and container guide (Priority: P2) — FG-038

1. `templates/container/host.Dockerfile` (multi-stage, SDK from `global.json`, submodule-aware context, test stage, Release
   publish of the host project only, `aspnet:10.0` with tzdata, non-root `app` user, port 8080, writable log/analytics
   folders), `templates/container/dockerignore`, and `docs/guides/container.md` (env by flavor, volumes, provisioning job,
   `--check-config` step, probes, grace ≥ 35 s, image size notes). Never named `Dockerfile` (FR-050).
2. A repository test pins: no file named `Dockerfile` in the first 3 levels; the template's SDK version equals `global.json`
   (FR-051). Docker build itself is **not run** here (no Docker on this machine) — marked VERIFY.

### Edge Cases

- `--check-config` on a host whose module options need secrets: module option validation is skipped (it is not config
  content); only config rules/catalogs run.
- `--check-config` when the manifest is missing → one fault line, exit 1.
- Staging switch + a Dev endpoint that is not a command (`MapDeclared` Dev route): same treatment as commands.
- `Store = Couchbase` without Couchbase settings in the helper → the existing startup fault.

## Requirements *(mandatory)*

- **FR-001** `GameServer:Staging:AllowCheatModule` (bool, default false). `AllowsDevProfile = AllowsDevelopmentTools ||
  (IsStaging && AllowCheatModule)`.
- **FR-002** In Staging with the switch on, Dev endpoints/commands accept a Player bearer (no GM requirement; owner decision
  2026-12-03). One startup Warning: `[security] Dev-profile commands are enabled in Staging by GameServer:Staging:AllowCheatModule`.
- **FR-003** Switch true outside Staging (Production, or any deployment that is not Development/Test/Staging) → startup fault.
  In Development/Test the switch is ignored with no fault.
- **FR-004** Test auth, GM seed, GM OpenAPI UI, fake IAP verifier, dev pepper, dev-only stores remain gated on
  `AllowsDevelopmentTools` (tests prove each in Staging + switch).
- **FR-005** Error texts that say "(GameServerOptions.AllowsDevelopmentTools: Development/Test, flavors local and dev)" mention
  the switch.
- **FR-006** Analytics event `dev_command` v1 (`operation`, `actorType`) recorded by the runner for every committed Dev command
  **[DEFAULT: all environments; cheap, uniform]**.
- **FR-007** Docs: PCR platform §17 (switch moves from "not provided" to provided), environments guide, consumer guide;
  `DocumentedConfigurationKeysTests` updated.
- **FR-010** `--check-config [<path>]` → `HostMode.CheckConfig`; the path overrides `GameServer:ConfigPath`.
- **FR-011** Runs: registry rules with config, required-file check, declared config rules, catalogs, bundle size check;
  prints `Config check: OK (<label>, <n> files, <r> rules, <c> catalogs)` or the fault lines; exit 0/1.
- **FR-012** Skips: store services, secrets validation, module options validation, endpoint mapping, hosted services,
  ports. Works with no Couchbase settings and no secrets (test).
- **FR-013** Mutual exclusion with `--provision` / `--export-wire-contract`; misspellings refused like the others.
- **FR-020** New assembly `GameServer.Hosting` (references Platform.Web, Platform.Couchbase, Platform.LocalStore,
  Platform.Observability) with: `AddGameServerStore()` (switch on `Store`), `AddDevelopmentTools(Action<...>)` (test auth when
  `AllowsDevelopmentTools`; Dev modules when `AllowsDevProfile`), and a run helper that parses modes, builds, maps, catches
  `GameServerStartupException` and returns the exit code.
- **FR-021** Helpers are optional: the explicit SampleHost-style composition keeps working (no breaking change).
- **FR-022** The run helper exposes hooks for post-build middleware (fixture) and for extra endpoint mapping.
- **FR-023** Exit codes unchanged (0/1/2; check-config uses 0/1).
- **FR-024** SampleHost and Fixture.Host use the helpers; template/README/consumer guide §4 show the short form.
- **FR-030** New assembly `GameServer.Platform.LocalStore` (namespace `GameServer.Platform.LocalStore`) holds the in-memory and
  File stores and their DI extensions; `Platform.Testing` references it and keeps test doubles only. Breaking: namespace and
  package reference change (release note gives the edit).
- **FR-031** Architecture tests updated: only LocalStore knows the file store; LocalStore depends on Platform only; host
  projects may reference LocalStore; TestKit references both as needed.
- **FR-040** `build/GameServer.Consumer.props` (+ `build/GameServer.Consumer.targets` if needed) and
  `build/GameServer.Consumer.globalconfig`; the framework's own `Directory.Build.props` and `.editorconfig` produce the same
  settings (no drift: a test compares effective analyzer severities of framework and consumer config).
- **FR-041** ConsumerFixture imports the consumer props instead of mirroring them; its build stays 0 warnings.
- **FR-042** TestKit `RepositoryChecks.GlobalJsonMatches(frameworkRoot, gameRoot)` (returns problems, no test framework).
- **FR-050** Container template + guide as in US6; `docs/html/03-deploy.html` "→ 015" container references repointed to the
  guide.
- **FR-051** Repository tests for the Dockerfile name rule and SDK version.
- **FR-060** Release-note draft with breaking changes (LocalStore namespace/reference; optional helpers; Staging switch) and
  zh-pvp migration (drop `ZhPvpDevToolsCheck` FG-039 workaround, switch to `--check-config` in the image, replace copied
  Program.cs, import consumer props, swap Platform.Testing reference).

## Success Criteria

- **SC-001** Staging + switch: a player bearer calls `economy.cheat_grant` → OK; Production + switch → exit 1; Staging + test
  auth → still refused.
- **SC-002** `--check-config` exits 0/1 within 5 s on SampleHost config with no store reachable and no secrets.
- **SC-003** SampleHost `Program.cs` ≤ 25 lines with the helpers; all host tests green.
- **SC-004** No production host project references `GameServer.Platform.Testing`.
- **SC-005** Full suite green on in-memory and File; Couchbase joins the round gate; Docker build joins the round gate.

## Assumptions

- [DEFAULT] `dev_command` analytics in every environment.
- [DEFAULT] New assemblies `GameServer.Hosting`, `GameServer.Platform.LocalStore`.
- [DEFAULT] No type forwarding from `Platform.Testing` (pre-1.0, consumers edit one using line).
- Docker not available on this machine: container template is reviewed, not built.

## Out of Scope

NuGet packaging (still submodule), Helm/compose for production, GM permission for Dev commands, hot reload (FG-020).
