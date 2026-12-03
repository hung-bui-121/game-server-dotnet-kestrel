# Tasks: 020 query-route

Plan in brief (files): Core — `Queries/QueryDescriptor.cs`, `IQueryHandler.cs`, `IQueryContext.cs`, `QueryRegistration.cs`,
`ModuleDescriptor.Queries`, `RouteDeclaration.Query` + `Kind`; Platform — `Queries/QueryRunner.cs`, `QueryContext.cs`,
`PerPlayerQueryLimiter.cs`, `GameServerOptions.Queries`, `ModuleRegistry` validation, metrics, `PlayerSnapshotReader`
client-visible read; Platform.Web — `Queries/QueryEndpointFactory.cs` (`MapPlayerQuery`), endpoint metadata + catalog check,
wire export `kind`; proto `core.proto` `QueryResponse`; WireGen `CatalogSource`/`RouteRenderer`; SDK `SendQueryAsync`,
`QueryResult<T>`; TestKit `QueryContextDouble`, `QueryCheck`; SampleGame `sample.player_card`; docs.

## Phase 1 — Core and runner (US1, US2)

- [x] T001 `QueryDescriptor`, `Query.Define…HandledBy`, `IQueryHandler`, `QueryOutcome`, `IQueryContext`, `PlayerStatus` (Core) — `Queries/QueryDescriptor.cs`, `IQueryHandler.cs`, `IQueryContext.cs` (`QueryRead<T>`), `QueryRegistration.cs`
- [x] T002 `ModuleDescriptor.Queries`; registry: unique operation across commands+queries, `Reads` 1..8 known ids, AnyPlayer ⇒ all ClientVisible (startup faults) — `ModuleRegistryQueries.cs`; also profile Player only and lowercase `<module>.<query>` names
- [x] T003 `QueryRunner` + `QueryContext`: declared reads only, Target rule, player status (ProfileCache), typed read failures, target-account-code guard (FR-024), no writes — status through the new `IPlayerStatusSource` (platform default: profile document exists; identity replaces it with a `ProfileCache` + `Deleted` source); account codes returned or thrown → `INTERNAL` + one Error line. Deviation: a `Self` query may not ask another player's status either; malformed id = platform shape check + identity `PlayerIds.IsWellFormed`
- [x] T004 `PlayerSnapshotReader.ReadClientVisibleAsync`; `ReadOneAsync` doc warning
- [x] T005 `PerPlayerQueryLimiter` + `GameServer:Queries` options + validation; metrics + activity — `query_results_total{operation,code}`, `query_duration_seconds{operation}`, activity `query {op}`
- [x] T006 Counting store decorator test: zero writes / transactions (SC-001) — `CountingStore` decorates all four store interfaces; `QueryPipelineTests` (20), `QueryStartupAndLimitTests` (14)

## Phase 2 — HTTP, catalog, wire (US1)

- [x] T010 `QueryResponse` in `core.proto` (additive) — deviation: also `server_time_utc_ms = 3` and `details = 4` (clock sync, business-rejection details)
- [x] T011 `RouteDeclaration.Query` + `Kind`; `MapPlayerQuery`; endpoint metadata; pre-serving check both directions — deviation: `MapPlayerQuery<TWire, TRequest, TResult>` (3 type parameters, `toWire` returns `IMessage`, like `MapPlayerCommand`); mapping the wrong kind throws `ArgumentException`
- [x] T012 Wire-contract export `kind`; WireGen parse (tolerant) + "query <op>" summary; WireGen tests + golden files — `kind` written before `operation`, absent for routes without an operation; sdk, sample and fixture outputs regenerated
- [x] T013 Request log shows queries (operation, code, duration) — `RequestLogMiddleware` falls back to `QueryOperationMetadata`; the endpoint sets the outcome code

## Phase 3 — SDK (US4)

- [x] T020 `QueryResult<T>`, `SendQueryAsync` (Idempotent retry, no pending store, no section updates), SDK tests — `GameServerClient.Queries.cs` (+ `.meta`), `QueryClientTests` (7, incl. one against the sample host)
- [x] T021 Regenerate SDK `Runtime/Generated` framework routes if WireGen output changes; UPM package version/changelog per repo convention — `Core.cs` regenerated; no version bump and no changelog: the package version is lockstep with the framework and bumped at the round tag (016, 019 did not bump), and the package has no CHANGELOG

## Phase 4 — Sample, TestKit, docs (US5)

- [x] T030 SampleGame `sample.player_card` query (another player's display name + level; unavailable → game code) + HTTP tests — `PlayerCardHandler.cs`, `PLAYER_UNAVAILABLE` 40007, KestrelDemo regenerated; `PlayerCardQueryTests` (6) + opt-in `PlayerCardQueryPerformanceTests` (SC-002: p95 +0.023 ms); architecture rule extended to query handlers
- [x] T031 TestKit `QueryContextDouble`, `QueryCheck` + tests; ConsumerFixture example query — `QueryContextDouble` wraps the runner's `QueryContext` (allowlisted in `TestKitArchitectureTests`); `QueryContextDoubleTests` (15); fixture `fixture.card_title` + `CardTitleHandlerTests` + `FixtureClientUsage.CardTitleAsync` (the fixture tests cover module patterns)
- [x] T032 Docs: consumer guide "Add a query", module-authoring, PCR platform/unity-sdk/sample-game, HTML 02 short section, `release-notes-draft.md` — consumer guide §16, module-authoring §3.1/§5/§8, PCR platform §26 (+ §1, §20; config-key test covers §26), PCR unity-sdk, PCR sample-game, HTML 02 §4.9

## Phase 5 — Verify

- [x] T040 Build 0 warnings; full suite in-memory + File — 0 warnings; 3233 tests, in-memory 3100 passed / 133 skipped / 0 failed, File 3100 / 133 / 0 (one run each fully green; two timing tests failed once under full-suite load and pass alone and on rerun: `AnalyticsContractTests.The_guides_rules_give_ul_per_local_month_and_active_days_per_player` in-memory, `TelemetryTests.A_command_is_one_trace_from_http_to_the_runner_with_the_request_id` File); Couchbase not run (no cluster)
- [ ] T041 tech-lead review; fix; re-review — not run in this pass: handed to the pipeline's reviewer
