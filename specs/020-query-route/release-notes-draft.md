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
- **Player status (FR-023):** `IQueryContext.GetPlayerStatusAsync` and `ReadAsync` give `Unavailable` for an unknown player,
  a malformed id, a pending deletion and a purged account alike. The platform asks `IPlayerStatusSource` (new extension
  point): the default without identity checks that the profile document exists; the identity module replaces it with a
  `ProfileCache`-backed source that also reads `Deleted`. Bans are not hidden.
- **Account codes (FR-024):** a query never answers `ACCOUNT_DELETED`, `ACCOUNT_SUSPENDED` or `SESSION_REPLACED`: a handler
  that returns or throws one gets `INTERNAL` and one Error line, so the SDK never ends the caller's session over another
  player.
- **Broken aggregates (FR-025):** the typed read failure (`AGGREGATE_UNREADABLE` / `AGGREGATE_VERSION_AHEAD`,
  `details.aggregate`) reaches the handler, which may map it to its own code.
- **Limits (FR-030):** a per-player query limiter separate from the command queue: `GameServer:Queries:PerPlayerConcurrency`
  (default 2, 1..8) and `GameServer:Queries:PerPlayerQueueLimit` (default 4, 0..16); beyond: 429 `RATE_LIMITED`, retry
  after 500 ms. Queued commands do not block queries; a player banned from commands may still query.
- **Checks:** startup lines for the descriptor rules (name, namespace shared with commands, profile, `Reads`, client
  visibility, settings ranges); the pre-serving check refuses a query route mapped as a command and the reverse; mapping the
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
- TestKit `QueryContextDouble` (wraps the runner's own context: same rules and messages; seeds, broken aggregates, statuses
  for several players; records reads and violations) and `QueryCheck.RunAsync` (the code the runner would answer).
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

## zh-pvp-server migration checklist (after the round tag)

Written from the spec and the framework code; not run in a temp clone in this slice.

1. **Bump the framework, build** (0 warnings expected).
2. **`profile.view` as a query** (FG-048, the blocked item): declare
   `new QueryDescriptor("profile.view", reads: [IdentityAggregates.Profile, <the game's client-visible aggregates shown on a
   profile>], target: QueryTarget.AnyPlayer)`, a handler that reads the target with `ctx.ReadAsync<…>(targetId, …)` and rejects
   with a game code (e.g. `ZHPVP_PLAYER_UNAVAILABLE`, game band 50000–89999) when `IsAvailable` is false; register it in
   `Queries`, declare `RouteDeclaration.Query(descriptor, "/api/v1/profile/view")`, map it with `MapPlayerQuery`. Return only
   what the client shows (the handler sees the whole `ProfileState`: ban, deletion and identities must not go into the
   result). Any hand-copied read endpoint (FG-014) that reads another player moves the same way.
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
| 5 | Account code from a handler → `INTERNAL` + log line | applied (returned or thrown) |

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
- A handler reading another player's `profile` sees its whole server-side state (`Ban`, `Deleted`, `Identities`); only what
  the handler returns leaves the server. Hidden members (FG-027) apply to sections, not to query results.
- `ProfileCache` staleness: a deletion requested on another instance shows as `Unavailable` there after at most
  `CacheSeconds`.
