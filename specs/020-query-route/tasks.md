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
- [ ] T041 tech-lead review; fix; re-review — r1 CONDITIONAL (fixed), r2 CONDITIONAL on the Couchbase gate only (its three minors
  fixed, below). Open only for the Couchbase gate: one `sample.player_card` call on a Couchbase host and the full suite with
  `COUCHBASE_CONNSTR` (no cluster on the implementing machine)

## Review r1 (tech-lead, CONDITIONAL) — all findings fixed

- [x] R1-M1 Another player's state carried members hidden even from its owner (`profile` `Ban`, `Deleted`, `Identities`) —
  `HiddenStateStripper` removes the hidden member paths from the stored JSON before deserializing (nested members, collection
  and dictionary elements, both state formats), so they come back as defaults; caller's own state untouched. Paths through the
  new Platform extension point `IHiddenStateMembers.For(aggregateId)` (web host `WireMapperHiddenMembers` from
  `AggregateWireMapperRegistry`; `TryAdd`; nothing hidden without a mapper). Fail closed: the catalog rule (serve, export,
  provision) refuses a `required` hidden member or a constructor parameter of a non-nullable reference type without a default on
  an aggregate an `AnyPlayer` query reads (`WireContractEntry.OtherPlayerQueries`). TestKit double does the same.
  Tests: `HiddenStateStripperTests` (4), `QueryPipelineTests.Another_players_state_comes_without_its_hidden_members_and_the_callers_own_keeps_them`,
  `QueryStartupAndLimitTests.A_hidden_member_that_cannot_come_back_as_its_default_fails_startup_when_other_players_read_it`,
  `QueryContextDoubleTests.Another_players_hidden_members_are_removed_and_the_callers_own_are_kept`; expectations that showed
  another player's hidden sample card Name now see the default. Docs: consumer guide §16.2/§16.3/§16.4, PCR platform §26,
  module-authoring §3.1, HTML 02 §4.9
- [x] R1-M2 Handlers built from root DI could inject store/reader/writer services — `QueryHandlerDependencies` in
  `ModuleRegistry.QueryFaults`: one startup line per constructor parameter assignable to a store interface, `ClaimStore`,
  `ReceiptReader`, `PlayerSnapshotReader`, `IPlayerAggregateWriter`, `IAccountWriter`, `IAccountPurgeWriter`, a runner,
  `IOutboxRelay`, analytics, `IServiceProvider`/`IServiceScopeFactory`, or a concrete class reaching one through its
  constructors (depth 4). Limit: an interface the game implements cannot be followed before DI (documented). Architecture rule
  on the purge writer allows this class (type reference only). Test: `A_query_handler_that_takes_a_store_reader_writer_or_the_provider_fails_startup_one_line_per_parameter`
- [x] R1-m1 Guard covered three codes — `QueryRunner.IsClientEventCode`: `SESSION_REPLACED`, `ACCOUNT_DELETED`,
  `ACCOUNT_SUSPENDED`, `SWITCH_ACCOUNT`, `MAINTENANCE`, `UPDATE_REQUIRED` (every code `GameServerClient.Notify` acts on; the gate
  middleware answers MAINTENANCE/UPDATE_REQUIRED before the endpoint, so the gate path is unchanged). `toDomain` now runs inside
  the guard (`QueryEndpointFactory`). Theory extended (SWITCH_ACCOUNT, MAINTENANCE thrown, UPDATE_REQUIRED, ACCOUNT_DELETED from
  toDomain); `QueryCheck` uses the same predicate. Docs list the six codes (consumer guide, PCR platform §26, PCR unity-sdk,
  module-authoring, HTML 02)
- [x] R1-m2 `QueryContextDouble` was looser than the runner — `LoadAsync` throws the reader's server-only message for another
  player's server-only aggregate; `Create` runs `ModuleRegistry.QueryFaults` and the hidden-member rule and throws
  `ArgumentException("Query 'op' would fail host startup: …")`. Test: `Create_refuses_a_query_that_would_fail_host_startup`
- [x] R1-m3 A broken or version-ahead target profile revealed existence — both status sources catch the typed read failure
  (`AggregateReadFailure.TryGet`) and answer `Unavailable` (the failure is already reported once at the read). Rolling-deploy
  case documented (players written by a newer instance show unavailable on old instances until the deploy ends). Test:
  `A_target_profile_that_cannot_be_read_is_unavailable_like_an_unknown_player(versionAhead: false|true)`
- [x] R1-m4 Zero-write assertions — `No_failing_query_path_writes_or_opens_a_transaction` (unavailable, broken aggregate,
  INTERNAL, client-event-code guard), rate-limited test now counts writes/transactions,
  `A_status_read_after_the_profile_cache_expired_fills_it_with_a_read_and_writes_nothing` (clock +61 s)
- [x] R1-m5 Unit test — `A_client_visible_read_of_a_server_only_aggregate_throws_before_any_store_read` (message from
  `PlayerSnapshotReader.ServerOnlyMessage`, 0 store reads)
- [x] R1-m6 `Reject(CoreErrorCodes.Ok)` answered OK — the runner logs `Query {Operation} of actor {ActorId} rejected with OK; the
  answer is INTERNAL. Fix: …` and answers `INTERNAL`; `QueryCheck` records it as a violation. Tests:
  `A_rejection_with_ok_is_answered_internal_with_one_error_line`, `A_rejection_with_ok_is_a_violation_and_answers_internal`
- [x] R1-m7 Consumer guide §16.3 (and PCR platform §26): queries are separate from the per-player command limiter but share
  the per-instance `gs-command` limiter (429 `RATE_LIMITED`, `retryAfterMs` 1000)
- [x] R1-V Build 0 warnings; full suite 3255 tests: in-memory 3122 passed / 133 skipped / 0 failed, File 3122 / 133 / 0 (both
  runs fully green, no reruns); Couchbase not run (no cluster)

## Review r2 (tech-lead, CONDITIONAL on the Couchbase gate only) — three minors fixed

- [x] R2-m1 `ReplaceWireMapper` dropped the replaced mapper's hidden members (an override of `profile` without `o.Hidden(…)` re-exposed
  `Ban`/`Deleted`/`Identities` to `AnyPlayer` handlers) — the override inherits the hidden members of the typed mapper it replaces,
  joined with its own; the conformance check still reports `HiddenMemberOnWire` (its Fix text now says the list is inherited). Test:
  `QueryPipelineTests.A_profile_mapper_override_without_hidden_members_keeps_the_replaced_mappers_hidden` (`Bob|ban:False|ids:0`;
  hidden list = inherited ∪ own). Docs: consumer guide §10.2, module-authoring §5.2, PCR platform (ReplaceWireMapper)
- [x] R2-m2 Handler-constructor rule bypasses — `Reaches` unwraps generic type arguments (`IEnumerable<T>`, `Lazy<T>`, `Func<T>`, any
  generic except the `ILogger<T>` category) and array element types; `IStoreInitializer` forbidden; new Platform marker
  `IRawStoreAccess` (Persistence) on the public raw-access types `CouchbaseConnection` and `FileDocumentStore` (exposes its backing
  `InMemoryDocumentStore`), forbidden. Checked the other public types of Platform.Couchbase / Platform.Testing: the stores and
  `CouchbaseProvisioner` already implement forbidden interfaces; `StoreFaultInjector`, options, `FakeClock` give no store read;
  `InMemoryAnalyticsSink` is an `IAnalyticsSink` (forbidden). Lines name the type as C# writes it (`IEnumerable<IKeyValueStore>`) with
  ", whose type argument / element type reaches X". Test:
  `A_query_handler_that_reaches_the_store_through_a_wrapper_an_initializer_or_raw_access_fails_startup`; `FineHandler` gains
  `ILogger<StoreHandler>` (category not followed). Docs: consumer guide §16.2/§16.3, PCR platform §26
- [x] R2-m3 A hidden non-nullable reference member without an initializer came back null without a startup line — the rule now
  deserializes the declaring type from `{}` (no member required) and names a non-nullable reference member that is null there
  (`is a non-nullable reference member whose default is null`); the host catalog rule and the TestKit double share it. When the
  constructor refuses default arguments the rule cannot tell: documented (consumer guide §16.3, PCR platform §26). Tests:
  `HiddenStateStripperTests.Members_that_cannot_come_back_as_a_usable_default_are_named` (10 cases),
  `A_nested_member_whose_default_is_null_is_named_and_an_unbuildable_type_is_not_guessed`, startup test extended (`qr_uninitialized`)
- [x] R2-V Build 0 warnings; full suite 3268 tests: in-memory 3135 passed / 133 skipped / 0 failed, File 3135 / 133 / 0 (both runs
  fully green, no reruns); Couchbase not run
