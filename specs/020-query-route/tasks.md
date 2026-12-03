# Tasks: 020 query-route

Plan in brief (files): Core — `Queries/QueryDescriptor.cs`, `IQueryHandler.cs`, `IQueryContext.cs`, `QueryRegistration.cs`,
`ModuleDescriptor.Queries`, `RouteDeclaration.Query` + `Kind`; Platform — `Queries/QueryRunner.cs`, `QueryContext.cs`,
`PerPlayerQueryLimiter.cs`, `GameServerOptions.Queries`, `ModuleRegistry` validation, metrics, `PlayerSnapshotReader`
client-visible read; Platform.Web — `Queries/QueryEndpointFactory.cs` (`MapPlayerQuery`), endpoint metadata + catalog check,
wire export `kind`; proto `core.proto` `QueryResponse`; WireGen `CatalogSource`/`RouteRenderer`; SDK `SendQueryAsync`,
`QueryResult<T>`; TestKit `QueryContextDouble`, `QueryCheck`; SampleGame `sample.player_card`; docs.

## Phase 1 — Core and runner (US1, US2)

- [ ] T001 `QueryDescriptor`, `Query.Define…HandledBy`, `IQueryHandler`, `QueryOutcome`, `IQueryContext`, `PlayerStatus` (Core)
- [ ] T002 `ModuleDescriptor.Queries`; registry: unique operation across commands+queries, `Reads` 1..8 known ids, AnyPlayer ⇒ all ClientVisible (startup faults)
- [ ] T003 `QueryRunner` + `QueryContext`: declared reads only, Target rule, player status (ProfileCache), typed read failures, target-account-code guard (FR-024), no writes
- [ ] T004 `PlayerSnapshotReader.ReadClientVisibleAsync`; `ReadOneAsync` doc warning
- [ ] T005 `PerPlayerQueryLimiter` + `GameServer:Queries` options + validation; metrics + activity
- [ ] T006 Counting store decorator test: zero writes / transactions (SC-001)

## Phase 2 — HTTP, catalog, wire (US1)

- [ ] T010 `QueryResponse` in `core.proto` (additive)
- [ ] T011 `RouteDeclaration.Query` + `Kind`; `MapPlayerQuery`; endpoint metadata; pre-serving check both directions
- [ ] T012 Wire-contract export `kind`; WireGen parse (tolerant) + "query <op>" summary; WireGen tests + golden files
- [ ] T013 Request log shows queries (operation, code, duration)

## Phase 3 — SDK (US4)

- [ ] T020 `QueryResult<T>`, `SendQueryAsync` (Idempotent retry, no pending store, no section updates), SDK tests
- [ ] T021 Regenerate SDK `Runtime/Generated` framework routes if WireGen output changes; UPM package version/changelog per repo convention

## Phase 4 — Sample, TestKit, docs (US5)

- [ ] T030 SampleGame `sample.player_card` query (another player's display name + level; unavailable → game code) + HTTP tests
- [ ] T031 TestKit `QueryContextDouble`, `QueryCheck` + tests; ConsumerFixture example query
- [ ] T032 Docs: consumer guide "Add a query", module-authoring, PCR platform/unity-sdk/sample-game, HTML 02 short section, `release-notes-draft.md`

## Phase 5 — Verify

- [ ] T040 Build 0 warnings; full suite in-memory + File
- [ ] T041 tech-lead review; fix; re-review
