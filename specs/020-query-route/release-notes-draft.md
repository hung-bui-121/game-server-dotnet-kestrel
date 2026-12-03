# Release notes draft — slice 020 query-route

Framework `0.7.0` + `main` (017 + 018, untagged) + 019 (unreleased, Couchbase gate open) + branch `020-query-route`
(unreleased). Second slice of the "Đợt tối ưu DB" round (019 storage-footprint → 020 query-route → 021 ops-devtools → 022
sdk-testkit → 023 iap); one tag at the end of the round, so this draft is an input of that round note. Written in T032
(2026-12-03). Source of the friction entries: the game's `docs/framework-feedback/FRICTION_LOG.md` (spec "Input").

**Fixed:** FG-048 (a read-only operation no longer costs a transaction and a durable receipt: queries), FG-014
(`MapPlayerQuery` replaces hand-copied read endpoints, and reads of another player can only reach client-visible
aggregates), FG-047 (c) (the Unity SDK has `SendQueryAsync`). **Breaking:** small (table below); no data migration, no
operator step.

**Unchanged:** no error code added (`PLAYER_UNAVAILABLE` 40007 is the sample's, not the framework's), no store or document
shape change, no change to commands. `core.proto` gains one message (additive, API-03). The SDK package version stays
`0.7.0` (lockstep: bumped once at the round tag, as 016 and 019 did).

## FG-048 / FG-014 — queries

- **Declare:** `QueryDescriptor(operation, reads, target = QueryTarget.Self, profile = SecurityProfile.Player)` (Core,
  `GameServer.Queries`), `IQueryHandler<TReq, TRes>.HandleAsync(IQueryContext, TReq, CancellationToken)` returning
  `QueryOutcome<TRes>.Ok(result)` / `Reject(code, details?)`, registered with
  `Query.Define<TReq, TRes>(descriptor).HandledBy<THandler>()` in the new `ModuleDescriptor.Queries`.
- **Route:** `RouteDeclaration.Query(descriptor, template)` (POST, Player, new `RouteDeclaration.Kind` = `RouteKind.Query`);
  mapped with `routes.MapPlayerQuery<TWire, TRequest, TResult>(route, toDomain, toWire)` (`GameServer.Platform.Web.Queries`).
  The answer is `QueryResponse { code, result, server_time_utc_ms, details }`; `X-Request-Id` is optional.
- **No writes:** `QueryRunner` opens no transaction and writes no receipt, outbox, claim or aggregate; it reads by key only
  (no N1QL). Asserted with a counting decorator over every store interface (SC-001).
- **What a handler may read:** only the aggregates in `Reads` (1..8). `Self` reads the caller (server-only aggregates
  included); `AnyPlayer` reads anyone, and startup refuses a server-only aggregate in its `Reads`; another player is always
  read through the new `PlayerSnapshotReader.ReadClientVisibleAsync` (SC-003). An undeclared read, a wrong state type or another
  player read by a `Self` query is `INTERNAL`.
- **Hidden members (FG-027, review r1 M1):** another player's state reaches the handler without the members its wire mapper
  declares `Hidden`: they are removed from the stored JSON before it is deserialized and come back as their defaults (`profile`:
  `Ban`, `Deleted`, `Identities`). The caller's own state is whole. The paths come from the new Platform extension point
  `IHiddenStateMembers` (web host: `WireMapperHiddenMembers`, from the registered wire mappers; nothing hidden without a mapper).
  The catalog check refuses, at serve, export and provision, a hidden member that cannot come back as a default (`required`, a
  constructor parameter of a non-nullable reference type without a default, or a non-nullable reference member whose default is null)
  on an aggregate an `AnyPlayer` query reads. A `ReplaceWireMapper` override inherits the hidden members of the mapper it replaces.
- **Handler constructor (review r1 M2):** a handler is created from the root provider, so startup refuses a constructor parameter
  that is (or, through the constructors of concrete classes or as the type argument of `IEnumerable<T>`, `Lazy<T>`, `Func<T>` or an
  array, reaches) a store, `IStoreInitializer`, a raw store access type (new marker `IRawStoreAccess`: `CouchbaseConnection`,
  `FileDocumentStore`), `PlayerSnapshotReader`, `IPlayerAggregateWriter`, `IAccountWriter`, `ClaimStore`, `ReceiptReader`, a runner,
  the outbox relay, analytics, `IServiceProvider` or `IServiceScopeFactory`: one line per parameter. An interface the game implements itself cannot be followed before DI exists.
- **Player status (FR-023):** `IQueryContext.GetPlayerStatusAsync` and `ReadAsync` give `Unavailable` for an unknown player,
  a malformed id, a pending deletion and a purged account alike. The platform asks `IPlayerStatusSource` (new extension
  point): the default without identity checks that the profile document exists; the identity module replaces it with a
  `ProfileCache`-backed source that also reads `Deleted`. Bans are not hidden. A target profile that cannot be read (broken, or
  `AGGREGATE_VERSION_AHEAD` written by a newer instance during a rolling deploy) is `Unavailable` too, since a typed error would
  reveal that the player exists (review r1 m3); during a rolling deploy such players show as unavailable on old instances until
  the deploy ends.
- **Client event codes (FR-024, review r1 m1):** a query never answers `SESSION_REPLACED`, `ACCOUNT_DELETED`,
  `ACCOUNT_SUSPENDED`, `SWITCH_ACCOUNT` (the SDK ends or locks the caller's session), `MAINTENANCE` or `UPDATE_REQUIRED` (app-wide
  events): a handler, or the route's `toDomain`, that returns or throws one gets `INTERNAL` and one Error line. The caller's own
  session errors and the gate still come from the middleware, before the query runs. A rejection with `OK` is `INTERNAL` too
  (review r1 m6).
- **Broken aggregates (FR-025):** the typed read failure (`AGGREGATE_UNREADABLE` / `AGGREGATE_VERSION_AHEAD`,
  `details.aggregate`) reaches the handler, which may map it to its own code.
- **Limits (FR-030):** a per-player query limiter separate from the command queue: `GameServer:Queries:PerPlayerConcurrency`
  (default 2, 1..8) and `GameServer:Queries:PerPlayerQueueLimit` (default 4, 0..16); beyond: 429 `RATE_LIMITED`, retry
  after 500 ms. Queued commands do not block queries; a player banned from commands may still query. The per-instance
  `gs-command` limiter is shared with commands (429 `RATE_LIMITED`, retry after 1000 ms).
- **Checks:** startup lines for the descriptor rules (name, namespace shared with commands, profile, `Reads`, client
  visibility, handler constructor, settings ranges) and the catalog rule on hidden members; the pre-serving check refuses a query route mapped as a command and the reverse; mapping the
  wrong kind throws `ArgumentException`.
- **Observability (FR-031):** `query_results_total{operation, code}`, `query_duration_seconds{operation}`, activity
  `query {operation}`; the request log shows the query's operation and code.

## FG-047 (c) — SDK

- `GameServerClient.SendQueryAsync<TResult>(route, request, parser, ct)` and `QueryResult<TResult>` (`Code`, `IsOk`, `Value`,
  `Details`, `Response`), `Runtime/Core/GameServerClient.Queries.cs` (C# 9, no UnityEngine).
- Retried like a read (`RetryMode.Idempotent`), a new request id per call, never written to the pending-command store, no
  section applied. A business code is a result; a non-200 code throws; an answer without a code or with an unreadable result
  throws `INVALID_RESPONSE`.

## Wire contract and WireGen (FR-011)

- The export gains `"kind": "command" | "query"` per route (absent for routes without an operation), written before
  `"operation"`. WireGen reads it, still reads exports without it (as commands), and writes `query <op>` in the summary of a
  query route constant. SDK, sample and fixture outputs regenerated (`CommittedOutputTests`).

## Samples, test kit, docs

- SampleGame `sample.player_card` (`POST /api/v1/sample/player-card`): another player's display name, level and stage;
  `PLAYER_UNAVAILABLE` (40007) for anyone unavailable. KestrelDemo routes regenerated (`SampleGameRoutes.SamplePlayerCard`).
- Consumer fixture `fixture.card_title` (`FIXTURE_PLAYER_UNAVAILABLE` 50003): handler test on the kit's double, client usage
  through the generated route.
- TestKit `QueryContextDouble` (wraps the runner's own context: same rules and messages, hidden members removed from other
  players, a seeded server-only aggregate of another player refused; seeds, broken aggregates, statuses for several players;
  records reads and violations; `Create` throws `ArgumentException` for a query that would fail host startup) and
  `QueryCheck.RunAsync` (the code the runner would answer, client event codes and a rejection with `OK` as violations).
- Docs: consumer guide §16, module-authoring §3.1/§5/§8, PCR platform §26 (and §1, §20), PCR unity-sdk, PCR sample-game, HTML
  page 02 §4.9 "Thêm query".
- **Measured (SC-002, in-process, in-memory, opt-in `GAMESERVER_PERF=1`):** p95 `sample.player_card` 0.267 ms against p95
  snapshot 0.244 ms (+0.023 ms, bound 1 ms).

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| BC-1 | Commands and queries share one operation namespace | A module that later adds a query named like a command | Startup exit 1: `[module X] query 'op' has the name of a command of module 'Y' …` | Rename the query |
| BC-2 | The wire-contract export writes `kind` before `operation` | Tests or tools that pin the export JSON | Golden mismatch | Update the golden; parsers that ignore unknown members are unaffected |
| BC-3 | `CommandRouteValidator.Validate` takes an optional set of query operations; `EndpointCatalogValidator` reports a command/query kind mismatch | Code calling the validators directly (none known outside the framework) | A new startup line for a route mapped with the wrong kind | Map query routes with `MapPlayerQuery` |
| BC-4 | Another player's state reaches a query handler without its hidden members (review r1 M1) | A query that shows another player's hidden member (the sample's card Name, `profile` `Ban`/`Identities`) | The member is its default (empty, null, false) | Do not hide what other players may see, or return it from a `Self` query |
| BC-5 | New startup lines: handler constructor (M2, r2 m2), hidden member without a default on an `AnyPlayer`-read aggregate (M1, r2 m3) | A handler injecting a store, reader, writer or the provider (also wrapped); a `required` or null-by-default hidden member | Startup exit 1 with the line and its Fix | Read through `IQueryContext`; give the member a default |
| BC-6 | A `ReplaceWireMapper` override inherits the replaced mapper's hidden members (r2 m1) | An override that deliberately maps a member the replaced mapper hid | `WireConformance.CheckAll` reports `HiddenMemberOnWire`; the member stays hidden from other players' queries | Stop mapping it, or show it through a new aggregate |

## zh-pvp-server migration checklist (after the round tag)

Written from the spec and the framework code; not run in a temp clone in this slice.

1. **Bump the framework, build** (0 warnings expected).
2. **`profile.view` as a query** (FG-048, the blocked item): declare
   `new QueryDescriptor("profile.view", reads: [IdentityAggregates.Profile, <the game's client-visible aggregates shown on a
   profile>], target: QueryTarget.AnyPlayer)`, a handler that reads the target with `ctx.ReadAsync<…>(targetId, …)` and rejects
   with a game code (e.g. `ZHPVP_PLAYER_UNAVAILABLE`, game band 50000–89999) when `IsAvailable` is false; register it in
   `Queries`, declare `RouteDeclaration.Query(descriptor, "/api/v1/profile/view")`, map it with `MapPlayerQuery`. Return only
   what the client shows (the hidden `profile` members `Ban`, `Deleted` and `Identities` already come back as defaults for
   another player; members the game hides on its own aggregates do too). Any hand-copied read endpoint (FG-014) that reads another player moves the same way.
3. **Do not use `ReadOneAsync` for another player** in game code: it ignores `ClientVisible` (now documented).
4. **Unit test** the handler with `QueryContextDouble` + `QueryCheck`; regenerate the Unity routes (WireGen) and call
   `client.SendQueryAsync(Routes.ProfileView, request, Result.Parser)`; drop any "discard this receipt" handling that
   existed for a read-only command (FG-047 c).
5. **Optional settings:** `GameServer:Queries:*` only if profile views burst above 2 in flight + 4 queued per player.

## Defaults applied (spec [DEFAULT])

| # | Default | Status |
| --- | --- | --- |
| 1 | `Reads` max 8; `Target` per descriptor | applied (`QueryDescriptor.MaxReads`) |
| 2 | Query limiter 2 + 4 per player per instance | applied |
| 3 | Command-banned players may query | applied (no command guard in the query path) |
| 4 | Status from `ProfileCache` | applied in the identity source; the platform default (no identity) reads the profile document by key |
| 5 | Account code from a handler → `INTERNAL` + log line | applied (returned or thrown), widened in review r1 to the six client event codes and to `toDomain` |

## Spec deltas (the code is the truth; the docs describe the code)

| Spec | As built | Why |
| --- | --- | --- |
| FR-004: `QueryResponse { code = 1; result = 2; }` | Also `server_time_utc_ms = 3` and `details = 4` | The SDK syncs the server clock from every answer (as `CommandResponse`); a business rejection carries `details` like a command's (still additive) |
| FR-012: `MapPlayerQuery<TWireReq, TWireRes, TReq, TRes>` | `MapPlayerQuery<TWire, TRequest, TResult>(route, toDomain, Func<TResult, IMessage> toWire)` | Same shape as `MapPlayerCommand`; the wire result type is not needed to encode |
| FR-022: `Self` reads another player → `INTERNAL` | Also `GetPlayerStatusAsync` of another player from a `Self` query | A `Self` query has no reason to probe other players' existence |
| FR-023: malformed id | Platform shape check (1..64 of `[A-Za-z0-9_-]`) without a lookup, plus the identity source's `PlayerIds.IsWellFormed` | The platform knows no player-id format; identity does |
| FR-011: export `kind` | Written before `operation`, absent for routes without an operation | Reads as "what kind of operation"; routes without one stay unchanged |
| T021: package version/changelog | No bump, no changelog (none exists) | Lockstep with the framework version, bumped at the round tag (016 and 019 did not bump) |
| T031: ConsumerFixture query | Added (`fixture.card_title`), next to the existing plain read route `fixture.card` (unchanged) | The fixture tests cover module patterns (handler and initializer tests); converting `fixture.card` would change its wire contract |

## Review r1 (tech-lead, CONDITIONAL → fixed)

| Finding | Change |
| --- | --- |
| M1 hidden members leaked to other players' handlers | Stripped before deserializing (`IHiddenStateMembers`); fail-closed catalog rule for members without a default; TestKit double the same (BC-4, BC-5) |
| M2 handlers could inject store/reader/writer services | Startup line per constructor parameter (`QueryHandlerDependencies`), concrete classes followed to depth 4 (BC-5) |
| m1 guard missed `SWITCH_ACCOUNT` (and the app-wide codes) | Six client event codes, `toDomain` inside the guard |
| m2 test double looser than the runner | Server-only read of another player refused; `Create` runs the startup rules (`ArgumentException`) |
| m3 broken / version-ahead target profile revealed existence | `Unavailable`; rolling-deploy behaviour documented |
| m4 zero-write assertions missing on failure paths | Counting-store assertions for unavailable, broken, rate limited, INTERNAL, event-code guard, expired cache |
| m5 no unit test for the client-visible read refusal | Added: throws, no store read |
| m6 `Reject(OK)` answered OK | `INTERNAL` + Error line; a `QueryCheck` violation |
| m7 limiter sharing undocumented | One sentence in consumer guide §16.3 and PCR platform §26 |

Verified: build 0 warnings; 3255 tests, in-memory 3122 passed / 133 skipped / 0 failed, File 3122 / 133 / 0.

## Review r2 (tech-lead, CONDITIONAL on the Couchbase gate only → minors fixed)

| Finding | Change |
| --- | --- |
| m1 `ReplaceWireMapper` dropped the replaced mapper's hidden members | The override inherits them, joined with its own `o.Hidden(…)` (BC-6) |
| m2 handler-constructor rule bypassable (wrappers, `IStoreInitializer`, `CouchbaseConnection`) | Type arguments and array elements followed (not `ILogger<T>`); `IStoreInitializer` and the new marker `IRawStoreAccess` (`CouchbaseConnection`, `FileDocumentStore`) forbidden |
| m3 hidden non-nullable member without initializer came back null silently | Startup line `is a non-nullable reference member whose default is null` (found by deserializing the declaring type from `{}`); a type whose constructor refuses defaults cannot be checked (documented) |

Verified: build 0 warnings; 3268 tests, in-memory 3135 passed / 133 skipped / 0 failed, File 3135 / 133 / 0. Open: the Couchbase
gate only.

## Couchbase verification pending

No Couchbase on the implementing machine (2026-12-03). The query path uses only key-value reads that 019's Couchbase suite
already covers (`GetAsync` through `PlayerSnapshotReader`, the profile read of `ProfileCache`); no Couchbase-specific test was
added, and the test hosts (`TestStoreKind`) run the query tests on the in-memory and File stores only. Open for the round
gate: one `sample.player_card` call against a Couchbase host (KV only, no N1QL in the query log) and the full suite with
`COUCHBASE_CONNSTR`.

## Known before the tag / follow-ups

- No `ReplaceHandler` for queries (commands have one through `ConfigureExtensions`): a game cannot swap a framework query's
  handler. No framework module declares a query yet, so nothing needs it now.
- No cap on how many players one query reads: a handler may loop over many ids (each one KV read per declared aggregate).
  Batch queries and leaderboards are out of scope (spec).
- The hidden-member default rule cannot check a type whose constructor refuses default arguments (documented): such a member
  comes back as whatever that constructor gives it.
- The handler-constructor rule follows concrete classes and wrapper type arguments only: an interface the game implements itself (e.g. a repository over
  `IKeyValueStore`) cannot be followed before DI exists. Documented in consumer guide §16.3 and PCR platform §26.
- `profile.Deleted` never reaches a handler for another player: the status check answers `Unavailable` first, and the member
  is hidden anyway.
- `ProfileCache` staleness: a deletion requested on another instance shows as `Unavailable` there after at most
  `CacheSeconds`.
