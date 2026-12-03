# Feature Specification: Read-only query routes (slice 020)

**Feature Branch**: `020-query-route` (from `019-storage-footprint`; 019 waits on its Couchbase gate)

**Created**: 2026-12-03

**Status**: Draft

**Input**: Improvement round 2 (owner, 2026-12-02), friction log of `D:\mpsworkspace\deadgate-server`:

- **FG-048** (framework-candidate; blocks the game's `profile.view`): the only way a client runs game logic is a command,
  which always opens a transaction and stores a receipt, even when it writes nothing. Viewing another player's profile would
  cost one transaction + one durable receipt per view; the owner refused that and forbids N1QL/scans on read paths.
- **FG-014**: no `MapPlayerQuery` helper; a game read endpoint copies `CoreEndpoints.MapPlayer` by hand, and
  `PlayerSnapshotReader.ReadOneAsync` does not check `ClientVisible`, so a copied endpoint can leak a server-only aggregate.
- **FG-047 (c)**: the Unity SDK has only `SendCommandAsync` for game routes, so a pure read must be a command, get a receipt
  and be listed for discard.

Decisions taken by default are marked **[DEFAULT]** and listed under Assumptions.

## Scope note

Verified on `020-query-route` @ `048ecdb`+ (research 2026-12-03):

- Commands: `MapPlayerCommand` (`CommandEndpointFactory.cs:28-209`) reads the body (≤ `Limits.PlayerBodyBytes`), requires a
  client UUID `X-Request-Id`, parses protobuf, builds the actor from claims, replays or runs `CommandRunner`, writes
  `CommandResponse` (code, result, receipt, section updates). `AsPlayerEndpoint` adds Player profile, protobuf, gate, 10 s
  timeout and the per-instance `gs-command` concurrency limiter. The **per-player** limiter (`PerPlayerCommandLimiter`, 1 in
  flight + `PerPlayerQueueLimit` queued, `RATE_LIMITED` 500 ms) is acquired inside `CommandRunner` only.
- Route catalog (014): `RouteDeclaration` (name, methods, template, profile, surface, operation, permission, condition) with
  `Command(descriptor, template)`; modules list routes in `ModuleDescriptor.Routes`; the endpoint↔catalog check runs before
  serving; `--export-wire-contract` feeds WireGen, which emits Unity route constants (summary "command <op>") and section tables.
- Reads: `PlayerSnapshotReader.ReadAsync/ReadAvailableAsync` filter `ClientVisible`; `ReadOneAsync` does not. No cache except
  `ProfileCache`. No profile privacy flag; `AccountChecks.CheckAccess` is applied only to the caller.
- SDK: `SendAsync<T>` with `RetryMode.Idempotent` (as `RefreshSectionsAsync` uses) is reusable; `Notify` clears the caller's
  session on `SESSION_REPLACED` / `ACCOUNT_DELETED` — a query about another player must never answer those codes.
- Errors: core codes 0–999 (last used 25), `NOT_FOUND` exists; games 50000–89999.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A game declares a read-only query and maps it in one line (Priority: P1) — FG-048, FG-014

A module author declares `Query.Define<TReq, TRes>(descriptor).HandledBy<THandler>()` next to its commands, declares its route
with `RouteDeclaration.Query(descriptor, template)`, and maps it with `routes.MapPlayerQuery(route, toDomain, toWire)`. The
handler reads aggregates through `IQueryContext` and returns a result or a rejection code. Nothing is written: no transaction,
no receipt, no outbox, no request-id requirement.

**Independent Test**: SampleGame `sample.player_card` (another player's display name + progression level) answers with the
right data; the store sees only KV gets (no insert/replace/transaction); sending it twice gives two answers and no receipt.

**Acceptance Scenarios**:

1. **Given** a registered query, **When** a player calls it, **Then** the answer is `QueryResponse { code = "OK", result }`
   (HTTP 200) and the store recorded no write and no transaction (FR-001, FR-003).
2. **Given** a handler that returns a rejection code, **When** it runs, **Then** the answer is `QueryResponse { code }` with
   HTTP 200 for business codes and the error envelope for non-200 codes, as commands do (FR-004).
3. **Given** a query route declared in the catalog but not mapped (or mapped with another operation), **When** the host
   starts, **Then** the pre-serving check reports it like a command route (FR-010).
4. **Given** the wire contract export, **When** WireGen runs, **Then** the Unity route constant's summary says
   `query <op>` (FR-011).

### User Story 2 - A query can read another player's client-visible state, never more (Priority: P1) — FG-048, FG-014

**Independent Test**: a query reads player B's `progression` (client-visible) for caller A; asking for a server-only aggregate
of B fails at startup (declaration) or with INTERNAL at run time (undeclared read); a deleted/purged/unknown B answers the
game's "unavailable" rejection, never `ACCOUNT_DELETED`.

**Acceptance Scenarios**:

1. **Given** a descriptor with `Reads = [profile, progression]` and `Target = AnyPlayer`, **When** the handler calls
   `ctx.ReadAsync<ProgressionState>(otherId, "progression")`, **Then** it gets B's state (default state when B never wrote it).
2. **Given** a descriptor that lists a server-only aggregate in `Reads` with `Target = AnyPlayer`, **When** the host starts,
   **Then** startup fails naming the query and the aggregate (FR-021).
3. **Given** a handler that reads an aggregate not in `Reads`, **When** it runs, **Then** the query fails `INTERNAL`
   (module bug, like an undeclared command touch) (FR-022).
4. **Given** target B is deleted, purged, never existed or the id is malformed, **When** the handler asks
   `ctx.GetPlayerStatusAsync(otherId)`, **Then** it gets `Unavailable` (one value for all four, no existence leak) and
   `ReadAsync` of B returns the same status instead of data (FR-023); the framework never answers `ACCOUNT_DELETED` /
   `ACCOUNT_SUSPENDED` / `SESSION_REPLACED` about a target (FR-024).
5. **Given** B's aggregate is broken (FG-029), **When** it is read, **Then** the handler gets a typed failure it can map to its
   own code; unhandled → `AGGREGATE_UNREADABLE` (FR-025).
6. **Given** `Target = Self`, **When** the handler reads another player, **Then** the query fails `INTERNAL` (FR-022).

### User Story 3 - Queries are rate limited per player (Priority: P2)

**Acceptance Scenarios**:

1. **Given** `GameServer:Queries:PerPlayerConcurrency` = 2 and `PerPlayerQueueLimit` = 4 **[DEFAULT]**, **When** a player has
   2 queries in flight and 4 queued, **Then** the next one answers `RATE_LIMITED` with a retry delay (FR-030).
2. **Given** a player's commands are queued, **When** they send a query, **Then** the query is not blocked by the command
   limiter (separate limiter) (FR-031).

### User Story 4 - The Unity SDK sends queries with safe retries (Priority: P2) — FG-047c

**Acceptance Scenarios**:

1. **Given** a generated query route, **When** the game calls `client.SendQueryAsync(route, request, Result.Parser)`, **Then**
   the SDK posts it with the session token, retries transport failures and retryable codes (`RetryMode.Idempotent`), never
   records it in the pending-command store and applies no section update (FR-040).
2. **Given** a rejection code, **When** the answer arrives, **Then** the SDK returns it as a typed result
   (`QueryResult<T>`: code + value) without throwing, like `SendCommandAsync` does for business codes (FR-041).

### User Story 5 - Tests and docs (Priority: P3)

1. TestKit `QueryContextDouble` (seed aggregates of several players, statuses, config, clock; records reads; reports
   undeclared reads) (FR-050).
2. `PlayerSnapshotReader.ReadOneAsync` gains a client-visible-only variant used by the query context; doc of the old method
   says it ignores `ClientVisible` (FR-051).
3. Consumer guide "Add a query" section, module-authoring, PCR platform (query pipeline), PCR unity-sdk, HTML page 02 gets a
   short "Thêm query" section, release-note draft (FR-052).

### Edge Cases

- Body larger than `Limits.PlayerBodyBytes` → `PAYLOAD_TOO_LARGE` as for commands.
- No `X-Request-Id`: allowed; one is generated for correlation only.
- A query handler throwing → `INTERNAL`, logged with operation and actor; nothing to roll back.
- Caller banned from commands but not from login (`BanCommandGuard`): queries are allowed **[DEFAULT]** (reads change nothing).
- The gate (maintenance/version gate) applies to queries as to commands (same `AsPlayerEndpoint`).
- Request log (013) shows queries with `operation`, code and duration like commands.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001** `QueryDescriptor(Operation, Reads, Target = Self|AnyPlayer, Profile = Player)` in `GameServer.Core`;
  `Query.Define<TReq,TRes>(d).HandledBy<H>()`; `ModuleDescriptor.Queries`. Operation names share the command namespace
  (unique across commands and queries); `Reads` 1..8 **[DEFAULT]** aggregate ids.
- **FR-002** `IQueryHandler<TReq,TRes>.HandleAsync(IQueryContext, TReq, CancellationToken) → ValueTask<QueryOutcome<TRes>>`
  (`Ok(result)` / `Reject(code)`); handler resolved per call like command handlers.
- **FR-003** `QueryRunner`: no transaction, no receipt, no outbox, no claims; reads through the document store by key only
  (KV gets; no N1QL).
- **FR-004** Wire: additive `QueryResponse { string code = 1; bytes result = 2; }` in `core.proto`; codes reuse the error
  catalog (codes with HTTP 200 inside `QueryResponse`, others through the error envelope).
- **FR-010** `RouteDeclaration.Query(descriptor, template)` (POST, Player profile, `Operation` set, new `Kind = Query`);
  endpoint metadata + pre-serving check: a query route maps to a registered query with the same operation, a command route
  to a command; mismatch → startup fault.
- **FR-011** Wire-contract export adds `kind` (`command` | `query` | absent) per route, additive; WireGen reads it (old exports
  without it still parse) and writes "query <op>" summaries.
- **FR-012** `routes.MapPlayerQuery<TWireReq, TWireRes, TReq, TRes>(route, toDomain, toWire)` in Platform.Web applies
  `AsPlayerEndpoint`, body limit, parse, actor, runner, response.
- **FR-020** `IQueryContext`: `Actor`, `Now`, `Config`, `ReadAsync<TState>(playerId, aggregateId)`,
  `GetPlayerStatusAsync(playerId)`.
- **FR-021** Startup: with `Target = AnyPlayer`, every aggregate in `Reads` must be `ClientVisible`; unknown aggregate ids fail.
- **FR-022** Reading an aggregate outside `Reads`, or another player with `Target = Self` → `INTERNAL` (module bug).
- **FR-023** Player status: `Active` or `Unavailable` (deleted, purge pending/done, no profile, malformed id); reads of an
  unavailable player return the status, no data. Status comes from the profile (cached through `ProfileCache` **[DEFAULT]**).
- **FR-024** The query pipeline never emits `ACCOUNT_DELETED`, `ACCOUNT_SUSPENDED` or `SESSION_REPLACED` for a target;
  a framework guard maps any such code returned by a handler about a target to `INTERNAL` with a log line **[DEFAULT]**.
- **FR-025** A broken aggregate of any player → typed read failure the handler can catch; unhandled → `AGGREGATE_UNREADABLE`
  (existing code).
- **FR-030** `GameServer:Queries:{PerPlayerConcurrency (1..8, default 2), PerPlayerQueueLimit (0..16, default 4)}`;
  `PerPlayerQueryLimiter` separate from the command limiter.
- **FR-031** Metrics: `query_results_total{operation, code}`, duration histogram; activity per query like commands.
- **FR-040** SDK `SendQueryAsync<TResult>(string route, IMessage request, MessageParser<TResult> parser, CancellationToken)`
  over `SendAsync` with `RetryMode.Idempotent`, new request id per call, no pending store, no section updates; C# 9 /
  `netstandard2.1`, no UnityEngine in `Runtime/Core`.
- **FR-041** Returns `QueryResult<TResult>` (`Code`, `IsOk`, `Value`); transport/non-200 errors throw `GameServerException`
  as today.
- **FR-050** TestKit `QueryContextDouble` (no unit-test framework dependency) + `QueryCheck` that runs a handler and reports
  undeclared reads.
- **FR-051** `PlayerSnapshotReader.ReadClientVisibleAsync(playerId, aggregateId)`; `ReadOneAsync` XML doc warns.
- **FR-052** Docs as in US5; SampleGame `sample.player_card` query + KestrelDemo route regenerated by WireGen if the sample
  client consumes generated routes (no Unity run required).

### Key Entities

- **QueryDescriptor**, **IQueryContext**, **QueryOutcome<T>**, **QueryResponse** (wire), **QueryResult<T>** (SDK),
  **PlayerStatus** (`Active` | `Unavailable`).

## Success Criteria

- **SC-001** A query answers with zero store writes and zero transactions (asserted through a counting store decorator).
- **SC-002** p95 latency of `sample.player_card` in-process ≤ snapshot read latency + 1 ms on the in-memory store.
- **SC-003** No path of the query pipeline can return a server-only aggregate of another player (startup + runtime tests).
- **SC-004** Full suite green on in-memory and File; Couchbase run joins the round gate.

## Assumptions

- [DEFAULT] `Reads` max 8; `Target` per descriptor, not per call.
- [DEFAULT] Query limiter 2 concurrent + 4 queued per player per instance.
- [DEFAULT] Banned-from-commands players may still query.
- [DEFAULT] Player status from `ProfileCache` (≤ `CacheSeconds` stale).
- [DEFAULT] Handler returning an account code about a target → `INTERNAL`.
- No GM query profile in this slice (GM has its own read API).

## Out of Scope

Caching of query results, batch queries, leaderboards/search (scans), GM queries, the identity take-over (FG-047 a/b/d–k),
SDK/test kit items of 022.
