# Feature Specification: identity take-over, counterparty commands, default display name (slice 028, "K")

**Feature Branch**: `improve-r3` (from tag `v0.8.0` @ `c4d5824`; implemented after slices 025, 026, 027 on the same branch)

**Created**: 2026-12-05

**Status**: Draft

**Input**: Improvement round 3 (`AgentMemories/features/improve-r3/00_summary.md`, owner 2026-12-05: "every outstanding friction-log item
now, then a long stable period"; breaking changes acceptable, zh-pvp resets its databases at the bump, target tag `v0.8.1`). Friction log
`D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read only): FG-047 except (c) (shipped in 020),
FG-064 (c), FG-054, and the FG-041 remainder. Research with file:line: `research.md`.

## Scope note (verified at `c4d5824`, research 2026-12-05)

- zh-pvp moves a Google account from player B to player A ("USE LOCAL") with **one transaction outside the runner** (owner-approved CMD-05
  exception): `LinkTakeOverWriter.cs` (247 lines) + `CloudSummaryReader.cs` + `LinkConflictTokens.cs` + `AccountLinkMapping.cs` + two
  placeholder commands; audit is best effort after commit (research R1).
- The runner works on one player (`CommandRunner.cs:72-82`, `:228-229`); claims are insert-only (`CommandContext.cs:118-186`); outbox
  delivery has one player per receipt (`OutboxEntry.cs:9-15`) (research R2, R6).
- `identity.link` answers 409 `IDENTITY_CONFLICT` with only `provider` (`ProviderIdentity.cs:132-137`); every later step needs a fresh
  single-use Play Games code (research R3, R7).
- A returning provider login never reads its mapping inside the profile transaction (`AccountWriter.cs:215-242`): a take-over that keeps
  the former holder alive would let a racing login re-add the moved key (research R5, race 2).
- Account initializers may not write `profile`; new accounts get `DisplayName = ""` (`AccountInitializers.cs:35`, `ProfileState.cs:11`)
  (research R9).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A player keeps the current account and takes the Google account from the cloud account (Priority: P1) — FG-047 a, f, k

Player A (guest, playing) links Google G, which player B holds. The client shows what B has, the player chooses "keep this account"; G
moves to A in one atomic command, B's sessions end and B is put on the deletion path. The player authenticates with Google **once**.

**Acceptance Scenarios**:

1. **Given** G held by B, **When** A calls `identity.link` with G, **Then** 409 `IDENTITY_CONFLICT` with details `provider` and
   `conflict_ticket` (opaque, ≤ 1024 characters) (FR-020, FR-021).
2. **Given** that ticket, **When** A calls the query `identity.link_conflict`, **Then** OK with `pending_deletion_until_utc_ms` (0 when B
   is not pending deletion), the game summary bytes from `ILinkConflictSummaryProvider` (empty without a provider) and the ticket re-bound
   to B's current epoch with the same expiry (review r1 M1); no receipt; no credential sent (FR-030..FR-034).
3. **Given** a ticket, **When** A calls the command `identity.take_over_link`, **Then** in one transaction: claim `identities/G` names A
   (`reassignedAtUtc` set, attributes kept), A's `Identities` gains G, B's `Identities` loses G, B's `SessionEpoch` + 1, B `Deleted` with
   `purgeAfter = now + GraceDays` (an earlier pending date kept), two `identity_link` analytics events (A `receiver`, B `giver`, each under
   its own `userID`, same `linkChangeId`) committed with the receipt; the result is `{provider, already_linked = false,
   former_holder_purge_after_utc_ms}` (FR-040..FR-048).
4. **Given** that commit, **Then** B's sessions answer `ACCOUNT_DELETED` (details `purgeAfter`) at once on the instance that ran the
   command and within `Identity:CacheSeconds` elsewhere; a provider login with G enters A (FR-049).
5. **Given** the same request id resent, **Then** the receipt replays; **given** a new request id after the commit, **Then** OK
   `already_linked = true` and nothing written except a missing key on A's profile (self-heal) (FR-044).
6. **Given** a commit that answered `COMMIT_UNKNOWN_RETRY`, **When** the SDK resends the same bytes and id, **Then** either the replay or a
   normal run; never `IDENTITY_PROOF_INVALID` (no credential in the request) (FR-041, SC-004).

### User Story 2 - The take-over refuses every unsafe case with a code the client understands (Priority: P1) — FG-047 a, e

**Acceptance Scenarios** (checked in this order, inside the transaction, on what the attempt read):

1. Claim already A's → OK `already_linked` (A's profile gains G if missing).
2. Claim missing → `LINK_NOT_CONFLICTED` `state=unlinked`; ticket expired, forged, edited or issued to another caller or key →
   `LINK_NOT_CONFLICTED` `state=expired` resp. `changed`; claim held by someone other than the ticket's holder → `changed`.
3. A already has another identity of the same provider → `PROVIDER_ALREADY_LINKED`.
4. B's profile missing or B's purge started → `LINK_HOLDER_PURGING`.
5. B's session epoch differs from the ticket's (B logged in, was taken over, ...) → `LINK_NOT_CONFLICTED` `state=changed`. This is a
   stale-view guard, not a veto for B: A reads the summary again with the same ticket (re-bound to B's current epoch, original expiry
   kept) and may take over within the ticket's lifetime (review r2 m2).
6. B has an active ban of any scope → `LINK_HOLDER_SUSPENDED`.
7. A's own profile `Deleted` (a concurrent deletion request committed first) → `ACCOUNT_DELETED` (the caller's state).
8. A game rule (`ILinkTakeOverRule`) answers a game code → that code.
Every refusal writes nothing and has no receipt; none of them is a core `ACCOUNT_*` code about B (FR-042, FR-043).

### User Story 3 - Concurrent logins, take-overs, purges and bans never link one Google account to two players (Priority: P1) — FG-047 a

**Acceptance Scenarios**:

1. **Given** B's provider login paused after its mapping read, **When** a take-over commits and the login continues, **Then** the login
   answers `ACCOUNT_DELETED` (policy `RequestDeletion`) or `CONCURRENT_UPDATE` `reason=identity_moved` (policy `Keep`), B's profile never
   regains G, no session is issued (FR-050, FR-051).
2. **Given** B's login commits while a take-over transaction runs, **Then** the take-over re-runs and answers `changed` (FR-043).
3. **Given** two take-overs of G by A1 and A2 from the same summary, **Then** exactly one moves G; the other answers `changed`; the loser
   is not marked for deletion (FR-045).
4. **Given** two requests with one request id in parallel, **Then** one move, the same receipt for both (FR-041).
5. **Given** B's purge begins, or a GM bans B, concurrently with the take-over, **Then** the two serialize: the take-over answers
   `LINK_HOLDER_PURGING` / `LINK_HOLDER_SUSPENDED` or commits first and the purge / ban applies to B without G (FR-052).
6. **Given** a committed take-over, **When** B is purged later (real job), **Then** the claim of G (now A's) stays (FG-047 h, FR-053).

### User Story 4 - A module author writes a command that changes another player atomically (Priority: P2) — FG-047 a, b, d

**Acceptance Scenarios**:

1. **Given** `Command.Define<TReq, TRes>(new CommandDescriptor(op, touches: [...], counterpartyTouches: [x])).HandledBy<H>()
   .WithCounterparty<R>()`, **When** it runs, **Then** the runner resolves the counterparty once per execution (after replay and guards),
   bundle-reads the counterparty's `x` with the actor's documents, and commits `SetCounterparty` writes with the actor's (FR-001..FR-008).
2. **Given** a counterparty document that does not exist, **Then** `GetCounterparty` returns null and `SetCounterparty` of it answers 500
   `INTERNAL`, nothing committed (FR-005).
3. **Given** `ReassignClaimAsync(collection, key, expectedOwner, newOwner)` with owners in {actor, counterparty}, **Then** `Reassigned` /
   `Missing` / `OtherOwner`; a third owner id is `INTERNAL` (FR-010, FR-011).
4. **Given** `AddAnalyticsEvent(type, fields, forPlayerId: counterparty)` or `AddAudit(..., targetPlayerId: counterparty)`, **Then** the
   delivered record carries the counterparty's id; the actor id is not in the counterparty's analytics envelope (FR-012..FR-015).
5. **Given** a command without a counterparty, **Then** its receipt and transaction read keys are byte-for-byte those of `v0.8.0` + 025..027
   (golden, FR-009, SC-001).
6. **Given** the kit double `.WithCounterparty(id).SeedCounterparty(...)`, **Then** handlers are testable without a host, with the runner's
   rules (FR-016).

### User Story 5 - A game adapter commits analytics at least once from its own transaction (Priority: P3) — FG-064 c

1. **Given** an adapter transaction that stages an `AdapterOutbox` batch and commits, **Then** every entry is delivered at least once
   (inline relay, else the sweeper), with the batch's player or the per-entry player; **given** the transaction rolls back, **Then**
   nothing is delivered; **given** an ambiguous commit, **Then** delivery happens exactly when the commit happened (FR-060..FR-064).

### User Story 6 - A new account has the game's default name from its first login (Priority: P2) — FG-054

1. **Given** a game `IDefaultDisplayName` returning `PLAYER_123456` for a player, **When** the player's first login creates the account,
   **Then** the login snapshot's `profile.display_name` is `PLAYER_123456` (FR-070, FR-071).
2. **Given** an existing account with an empty name, **When** it logs in, **Then** the name is filled the same way (FR-071).
3. **Given** a default that fails the format rules or the game policy, **Then** the login succeeds with an empty name, one Error line per
   process, counter `identity_default_display_name_rejected_total` + 1 (FR-072).
4. **Given** no registration, **Then** every login is byte-for-byte as before (FR-073).

### User Story 7 - The client and the game's tests use public seams (Priority: P3) — FG-047 e, g, i, j

1. **Given** an error envelope with details `subject=target` on any route, **Then** the SDK keeps the session and raises no
   `AccountBlocked` (FR-080).
2. **Given** an error with details `retry=new_request`, **Then** the SDK does not resend it with the same request id and the pending store
   drops the entry; `GameServerError.RetryWithNewRequest` is true (FR-081, FR-082).
3. **Given** a game mapper, **Then** `ProviderCredentials.FromWire(...)` maps the framework wire credential (FR-083).
4. **Given** a game test, **Then** `IdentityTestSeams.PauseAfterMappingRead(services, pause)` replaces the reflection on
   `LoginCompletion.AfterMappingRead` (FR-084).

### Edge Cases

- Ticket issued while B was pending deletion → the summary shows the pending date; the take-over keeps B's earlier `purgeAfter`.
- B cancelled its deletion (GM) between summary and take-over → B's profile was written but its epoch did not change → the take-over
  proceeds (B is put back on the deletion path); documented.
- B is purged completely between conflict and take-over (no profile, claim removed by the purge) → `unlinked` (claim gone) or
  `LINK_HOLDER_PURGING` (claim still there, profile gone).
- Ticket for holder B but the claim now names A (A's earlier take-over committed, response lost) → OK `already_linked` (rule 1 before the
  ticket check).
- `ILinkConflictSummaryProvider` throws or returns a message over 4 KiB → the query answers 500 `INTERNAL` (module bug, logged once).
- Policy `Keep`: B can still log in by guest and continues without G; B may link G again → `IDENTITY_CONFLICT` → take-over back (allowed;
  each move is audited).
- The counterparty is the actor itself, or not a valid player id → 500 `INTERNAL` (resolver bug), nothing read in the transaction.
- A counterparty command whose counterparty resolver returns null → runs without a counterparty (`CounterpartyPlayerId` null,
  `GetCounterparty` throws `InvalidOperationException` → `INTERNAL`). The take-over maps a missing / unreadable ticket to a request with no
  holder and the handler answers `changed` before any counterparty access.
- B's analytics `giver` event is still pending in A's receipt when B is purged (sweeper backlog longer than `GraceDays`) → delivered with
  B's real id after the purge; documented as accepted (grace ≥ 1 day vs relay seconds).
- `ReassignClaimAsync` on a key also inserted by `TryClaimAsync` in the same command → `InvalidOperationException` (one operation per
  key per command).
- `AdapterOutbox` batch id reused with different entries → the first committed batch wins (insert-if-absent), documented like request ids.
- `IDefaultDisplayName.For` throws → treated as an invalid default (FR-072), the login succeeds.
- An old SDK (`v0.8.0`) against the new server: `subject=target` and `retry=new_request` are unknown details; behaviour as today.

## Requirements *(mandatory)*

### Counterparty commands (Core + Platform, FG-047 a — decision D-A)

- **FR-001** Core `CommandDescriptor` gains an optional constructor parameter `IReadOnlyList<string>? counterpartyTouches = null` and
  property `CounterpartyTouches` (empty = no counterparty). Rules (startup, `ModuleRegistry.ValidateCommands`): 0..2 distinct registered
  aggregate ids; `Touches.Count + CounterpartyTouches.Count ≤ CommandDescriptor.MaxTouches` (4); non-empty requires a counterparty resolver
  and vice versa; a command is not both scoped (024 `ScopedBy`) and counterparty **[DEFAULT]**; a counterparty touch is not a split target
  of slice 026 (no seeding from another aggregate of another player) **[DEFAULT]**. One line per violation with `Fix:`.
- **FR-002** Core `ICounterpartyResolver<in TRequest> { string? Resolve(TRequest request); }` (new file
  `src/GameServer.Core/Commands/Counterparty.cs`), XML doc: pure over the request, no store / clock / I/O, constructor follows the
  query-handler dependency rule (`ConstructorDependencies`, as 024 FR-009); `CommandRegistration.CounterpartyResolverType`, virtual
  `ResolveCounterparty(object resolver, object request)`, fluent `WithCounterparty<TResolver>()`; `WithHandler` keeps the type
  (`ReplaceHandler` keeps the counterparty).
- **FR-003** Runner: the counterparty id is resolved **once per execution**, at the first round past the fast replay check and the guards
  (the place of 024's scope, `CommandRunner.cs:85-112`), reused by every round and attempt; never on any replay path. A resolver
  `GameServerException` is answered as is; any other exception, an id equal to the actor's player id, or an id that is not a valid player
  id → one Error line on `GameServer.Commands` + `ReportedFailure.Mark(INTERNAL)`, nothing read.
- **FR-004** The counterparty's `CounterpartyTouches` keys are appended to the bundle read **after** the actor's aggregate keys and
  **before** the receipt key (one `GetManyAsync`); loaded into a separate dictionary (never the actor's `loaded`), so the receipt's
  `SchemaVersions`, `updates` and the replay are unchanged. The counterparty is not leased by `PerPlayerCommandLimiter` and not checked by
  the command guards.
- **FR-005** `ICommandContext` default members (no break for other implementers): `string? CounterpartyPlayerId => null`,
  `TState? GetCounterparty<TState>(string aggregateId)` (null when the document does not exist), `void SetCounterparty<TState>(string
  aggregateId, TState state)`. Defaults throw `NotSupportedException`. `CommandContext`: access outside `CounterpartyTouches` →
  `InvalidOperationException` (DAT-09/DAT-11 wording with "counterparty"); no counterparty → `InvalidOperationException`;
  `SetCounterparty` of a document that does not exist → `InvalidOperationException` (never create another player's data).
- **FR-006** Commit: counterparty writes pass the same rules as the actor's (changed-state check, `HardBytes` → `AGGREGATE_TOO_LARGE`,
  rev + 1) and are staged right after the actor's writes; metrics `AggregateWritten` for them too. A counterparty document is written only
  when `SetCounterparty` changed it: no lazy schema write-back (slice 026 FG-030) for counterparty documents **[DEFAULT]**. The receipt stores no counterparty id
  and no counterparty aggregate **[DEFAULT]** (privacy; B's purge must not need to rewrite A's receipts).
- **FR-007** `InitializerContext` and account creation never have a counterparty (defaults); queries unchanged.
- **FR-008** `CommandRunner` keeps one transaction per execution; DAT-04 document count per transaction ≤ actor Touches + counterparty
  Touches + `MaxClaimMarkers` + 1 receipt ≤ 7.
- **FR-009** Golden: the 024 golden receipt + read keys (`CommandReceiptGoldenTests`) stay green unchanged; a new golden pins a
  counterparty command (receipt JSON + read keys) at the end of phase 1.

### Claim reassign (FG-047 b — decision D-B)

- **FR-010** `ICommandContext.ReassignClaimAsync(string collection, string claimKey, string expectedOwnerPlayerId, string
  newOwnerPlayerId)` → `ValueTask<ClaimReassignment>` (`Reassigned`, `Missing`, `OtherOwner`) default member (throws
  `NotSupportedException`). `CommandContext`: same collection rules as `ClaimAsync` (`CommandContext.cs:120-135`); both owners ∈
  {actor player, counterparty} and distinct, else `InvalidOperationException`; counts toward `MaxClaimMarkers`; reads the marker in the
  transaction; `Reassigned` stages a replace of the stored document: `playerId = newOwner`, `receiptId` = this receipt,
  `reassignedAtUtc` = attempt time, every other field kept (attributes, `linkedAtUtc` of a login mapping).
- **FR-011** No reassign outside a command: `ClaimStore` stays insert-only **[DEFAULT]** (research R2).
- **FR-012** Identity read model: public `IdentityMapping(string MappingKey, string PlayerId, DateTimeOffset? LinkedAtUtc,
  IReadOnlyDictionary<string, string> Attributes)` and `IdentityMappings.GetAsync(mappingKey, ct)` (KV read, understands the login shape
  `{playerId, linkedAtUtc, attributes}` and the claim shape `{receiptId, playerId, attributes, reassignedAtUtc?}`); internal readers of
  the identity module use it (`ProviderLoginService.PlayerOf`, the take-over, the summary).

### Per-entry outbox player (FG-047 d, FG-064 — decision D-G)

- **FR-013** `OutboxEntry` gains an optional `string? PlayerId` (JSON `playerId`, written only when set); `OutboxDelivery.PlayerId` =
  entry player ?? receipt player. Receipts without it are byte-for-byte unchanged (FR-009).
- **FR-014** Context overloads: `AddOutbox(kind, payload, forPlayerId)` (default member forwarding to `AddOutbox(kind, payload)` when
  `forPlayerId` is the actor's player, else `NotSupportedException`), `AnalyticsOutbox.AddAnalyticsEvent(context, type, fields,
  forPlayerId)`, `AuditExtensions.AddAudit(context, permission, action, reason, before, after, targetPlayerId)` (`AuditEntry.TargetPlayerId`
  = that id). `forPlayerId` must be the actor's player or the counterparty, else `InvalidOperationException` → `INTERNAL`.
- **FR-015** Analytics envelope of an entry with a `PlayerId` override: `userID` = that id, and **no `actorId`**: 025 FR-030 writes
  `actorId = delivery.ActorId` whenever it differs from `delivery.PlayerId`, which for B's entry would be A's id — 028 changes that rule to
  "omitted when the entry names its own player" (`operation` stays). The gm_audit projection stores `playerId` = that id (so the purge of
  that player anonymizes it) and keeps `actorId` (GM audit needs the actor; it is not an analytics file).
- **FR-016** Kit: `CommandContextDouble.WithCounterparty(playerId)`, `SeedCounterparty<TState>(aggregateId, state)`,
  `WrittenCounterparty<TState>(aggregateId)`, `ReassignedClaims` (key, from, to), `SeedClaim(collection, key, playerId)` already exists;
  `CheckCommit` / `PreviewCommit` include counterparty sizes; the double enforces FR-005 / FR-010 / FR-014 with the runner's messages;
  `Outbox` entries expose `PlayerId`.

### Conflict ticket (FG-047 f, k — decision D-C)

- **FR-020** Internal `LinkConflictTickets` (identity adapters): seals `{callerId, mappingKey, provider, holderId, holderSessionEpoch,
  expiresAtUtc}` with the shared Data Protection key ring, purpose `gameserver.identity.link-conflict.v2` (v1 until review r1 M1);
  `expiresAtUtc = clock.UtcNow + Identity:LinkConflict:TicketSeconds` set **once**, when `identity.link` seals the ticket (default 300,
  range 60..1800, options validation) **[DEFAULT]**; opening returns null for a
  forged / edited / unreadable payload or one sealed for another caller or mapping key; expiry is checked by the caller with its clock.
- **FR-021** `identity.link`: when the runner answers 409 `IDENTITY_CONFLICT`, the link endpoint reads the claim (`IdentityMappings`) and the
  holder's profile (fresh) and rethrows with details `provider` + `conflict_ticket` (`holderSessionEpoch` = 0 when the profile is
  missing). Reads fail → the 409 without a ticket (logged Warning). The ticket carries no readable id (authenticated encryption).
- **FR-022** Wire: `identity.proto` comment of `LinkIdentityRequest` documents `conflict_ticket`; max length 1024 is enforced on input
  (400 `BAD_REQUEST` above it, before any work).

### Summary query `identity.link_conflict` (FG-047 f — decision D-D)

- **FR-030** Route `POST /api/v1/identity/link-conflict`, `RouteDeclaration.Query`, Player, query `identity.link_conflict`; request
  `LinkConflictRequest { string conflict_ticket = 1; }`, result `LinkConflictResult { int64 pending_deletion_until_utc_ms = 1; bytes
  summary = 2; string conflict_ticket = 3; }`. No receipt, no request id requirement (020 query rules).
- **FR-031** Order (the claim before the expiry, as the take-over, FR-042): ticket unreadable / other caller → `LINK_NOT_CONFLICTED`
  `state=changed`; claim missing → `unlinked`; claim is the caller's → `self`; expired → `state=expired`; claim holder ≠ ticket holder →
  `changed`; orphan mapping (holder profile missing and the ticket sealed with epoch 0: a first login that never created its account) →
  OK with the summary over default states, no pending date and the ticket still at epoch 0; holder profile missing otherwise or purge
  started → `LINK_HOLDER_PURGING`; holder active ban (any scope) → `LINK_HOLDER_SUSPENDED`; else OK. Business codes are HTTP 200 in
  `QueryResponse` (020). The holder's id, name and ban never reach the client.
- **FR-032** OK carries a re-bound ticket (same caller, key, holder; the holder's **current** epoch; the **same** `expiresAtUtc` as the
  ticket sent — review r1 M1): the take-over then refuses only changes after what the player saw, and the proof of the credential lasts
  at most `TicketSeconds` after its verification however often the summary is read.
- **FR-033** Game hook `ILinkConflictSummaryProvider { IReadOnlyList<string> Reads { get; } IMessage? Summarize(LinkConflictHolder
  holder); }` (identity module), optional, registered with `services.AddSingleton<ILinkConflictSummaryProvider, T>()`.
  `LinkConflictHolder`: `PendingDeletionUntilUtc`, `Get<TState>(aggregateId)` over the declared `Reads` loaded in one bundle read (any
  registered aggregate, including hidden ones; default state when absent). Startup: unknown aggregate id in `Reads` → one line. The
  serialized summary is ≤ 4096 bytes, else `INTERNAL` logged once.
- **FR-034** Implementation per research D-D: a 020 query whose handler depends on an identity-internal `LinkConflictReader`; if the
  architecture / dependency rule refuses it, a declared Player endpoint with query semantics (same wire, no runner, no receipt) `[VERIFY]`.

### Take-over command `identity.take_over_link` (FG-047 a — decisions D-A, D-E)

- **FR-040** Route `POST /api/v1/identity/link-take-over`, `RouteDeclaration.Command`, Player command `identity.take_over_link`,
  descriptor `touches: [profile]`, `counterpartyTouches: [profile]`, `maxClaimMarkers: 1`, `.WithCounterparty<TakeOverCounterparty>()`
  (holder from the opened ticket). Request `TakeOverLinkRequest { string conflict_ticket = 1; }`, result `TakeOverLinkResult { string
  provider = 1; bool already_linked = 2; int64 former_holder_purge_after_utc_ms = 3; }` (0 when nothing was moved, for an orphan mapping,
  or under policy `Keep` unless the holder was left without any identity, FR-045).
- **FR-041** The mapper opens the ticket (no outbound I/O, no credential, no IP / link rate counter) and builds
  `TakeOverLinkCommand(Ticket?)`; an unreadable ticket → `Ticket = null` (the handler answers `changed`), > 1024 characters → 400. Replay of
  a committed request id runs before the mapper (endpoint order unchanged).
- **FR-042** Handler order = US2 (claim A's → already linked; unlinked; expired / changed ticket; holder ≠ ticket holder; same provider;
  holder purging; holder epoch; holder banned; caller deleted; game rule; move). An orphan mapping (claim on the ticket holder, no holder
  profile, ticket epoch 0) is not a purging holder: after "same provider" only "caller deleted" is checked, the game rules are skipped
  (they need a holder profile) and the move writes the claim and A's profile only, with the receiver's `identity_link` event alone. A
  missing holder profile with a non-zero ticket epoch stays `LINK_HOLDER_PURGING`. Codes: new identity codes `LINK_NOT_CONFLICTED` 14007
  (200, details `state` ∈ `unlinked`, `self`, `changed`, `expired`), `LINK_HOLDER_SUSPENDED` 14008 (200), `LINK_HOLDER_PURGING` 14009 (200);
  existing `PROVIDER_ALREADY_LINKED`, `ACCOUNT_DELETED` (caller only). Expiry uses `context.Now`.
- **FR-043** The decision is a public pure function `LinkTakeOverRules.Decide(...)` (identity module) over the claim owner, both profiles,
  the ticket, `now`, the policy and `GraceDays`, re-run by every attempt on what it read (unit-testable without a store).
- **FR-044** Move = `ReassignClaimAsync(identities, G, holder, caller)` + `Set(profile)` of A (G added) + `SetCounterparty(profile)` of B
  (G removed, `SessionEpoch + 1`, `Deleted` per policy). `already_linked` with A missing G → only A's profile written (self-heal).
- **FR-045** Policy `Identity:LinkTakeOver:FormerHolder` = `RequestDeletion` (default) | `Keep` **[DEFAULT]**: `RequestDeletion` sets
  `Deleted { RequestedAtUtc = now, PurgeAfterUtc = now + GraceDays }` unless B already has one (kept); `Keep` leaves `Deleted` unchanged, except when the move
  leaves B without any identity: nobody could log in to B again, so B gets the same deletion request (an earlier one is kept) and
  `former_holder_purge_after_utc_ms` carries its purge date. That exception applies only when B's profile listed G (G was its last
  listed identity); a profile whose list lacked G is incomplete and is kept as `Keep` says. Both raise B's epoch.
- **FR-046** Optional game veto `ILinkTakeOverRule { ErrorCode? Check(LinkTakeOverFacts facts); }` (pure; facts = caller and holder
  profiles, provider, now); a returned code must be a registered HTTP 200 business code (else `INTERNAL`) **[DEFAULT]**.
- **FR-047** Analytics: event type `identity_link` v1, time field `activeTime`, fields `{action = "take_over", role, provider,
  linkChangeId}`; `role = receiver` for the caller (`AddAnalyticsEvent`), `giver` for the holder (`AddAnalyticsEvent(..., forPlayerId:
  holder)`); `linkChangeId = context.NewId("identity.take_over_link")`; never the provider subject, never the other player's id
  **[DEFAULT]**. Committed with the receipt (at-least-once).
- **FR-048** Log one Information line per committed move (`Link take-over: {Provider} identity moved from player {HolderId} to player
  {CallerId}; policy {Policy}.`); metric `identity_link_take_over_total{result}`.
- **FR-049** After-execute hook (also on replay): `ProfileCache.ReadFreshAsync` of the caller and of the holder (id kept in
  `HttpContext.Items` by the mapper) so B's sessions end at once on this instance.

### Login ↔ take-over (FG-047 a — decision D-F)

- **FR-050** `AccountLoginWrite` gains `bool VerifyAnchorOnUpdate` (default false). When true, the returning-login attempt reads the
  anchor with the profile in one `GetManyAsync` and throws `AggregateAnchorMovedException` (nothing staged) when it is missing or names
  another player. Provider logins set it; guest logins do not.
- **FR-051** `LoginCompletion` maps it to `CONCURRENT_UPDATE` (retryable, `RetryAfterMs` 200) with details `reason=identity_moved`
  **[DEFAULT]**; metric `login{result="identity_moved"}`. The returning-login read keys of a guest login are unchanged (golden, T002).
- **FR-052** Serialization relies on the take-over writing B's profile in every move (FR-044): documented in PCR identity as an
  invariant of the take-over ("a move always writes the former holder's profile"). Exception: an orphan mapping has no holder profile
  to write. The mapping document, which the account creation rewrites (010 R9) and the take-over replaces, orders that move and the
  orphan's first login only from the take-over's claim read on: a first login that commits between the attempt's bundle read (no
  holder profile) and its claim read leaves the mapping as the claim read sees it, and neither store validates a read at commit.
  So the runner, for every commit that moves a claim, re-reads after staging the move the counterparty documents its bundle read
  found missing and re-runs the command when one exists now (review r2 C1; the order argument for the local stores and Couchbase is
  on `CommandRunner.EnsureMissingCounterpartyDocumentsAsync`; the Couchbase part rests on the transactions protocol — a staged
  write blocks other transactions, a transactional read returns the content of a committed attempt before it is unstaged — and was
  not run on a cluster). Outcomes: the take-over commits first → a first login in flight answers `ACCOUNT_DELETED` (its creation
  anchor names another player) and the next login enters the new holder; the login commits first → the take-over re-runs, reads a
  profile whose epoch is not the ticket's and answers `changed`.
- **FR-053** PCR identity states (FG-047 h): the purge removes identity mappings by their `playerId`; a moved claim names its new
  owner and survives the former holder's purge.

### Adapter outbox (FG-064 c — decision D-H)

- **FR-060** Public Platform `AdapterOutbox` (DI singleton) with `Task StageAsync(ITransactionContext tx, AdapterOutboxBatch batch)` and
  `Task RelayAsync(AdapterOutboxBatch batch, CancellationToken ct)`; `AdapterOutboxBatch(string playerId, string operation, string
  batchId)` with `AddOutbox(kind, payload, forPlayerId?)` and `AddAnalyticsEvent(type, fields, forPlayerId?)` (same field rules as
  `AnalyticsOutbox.AddAnalyticsEvent`).
- **FR-061** `StageAsync` reads the carrier key in the transaction and inserts a receipt-format document only if absent: id
  `ReceiptIds.Compute("adapter", playerId, operation, batchId)`, `actorType = System`, `resultCode = OK`, empty result, no aggregates,
  `outboxPending = true`, entry ids `<receiptId>:<n>`. Rules: `operation` matches `<module>.<name>` and is not a registered command;
  1..16 entries; kinds registered with the relay; carrier size ≤ `Commands:ReceiptMaxBytes`; `forPlayerId` ∈ {batch player} (no
  counterparty outside the runner) — violations throw `InvalidOperationException` before any write.
- **FR-062** `RelayAsync` = inline relay of the carrier after the adapter's commit, best effort (failures leave it to the sweeper); never
  throws for a relay failure.
- **FR-063** Purge and expiry treat the carrier like any receipt of `playerId` (relay finishes it and sets its expiry, slice 019).
- **FR-064** Docs: analytics guide + consumer guide "durable analytics outside a command": prefer a command; else `AdapterOutbox`;
  `IAnalyticsEmitter.TryEmit` stays best effort.

### Default display name (FG-054 — decision D-K)

- **FR-070** Identity `IDefaultDisplayName { string For(string playerId); }`, registered with `TryAddSingleton` (default
  `NoDefaultDisplayName` returns `""`).
- **FR-071** `LoginCompletion`'s `Mutate` sets `DisplayName = Normalize(default.For(playerId))` when the stored (or new) name is empty and
  the normalized default passes `IDisplayNamePolicy`; creation and returning logins alike.
- **FR-072** Invalid default (null, fails `DisplayNameRules.Normalize`, refused by the policy, or `For` throws) → name stays empty, login
  succeeds, one Error line per process (first time, names the provider type, never the player's name) + counter
  `identity_default_display_name_rejected_total`.
- **FR-073** Without a registration the login transaction is byte-for-byte unchanged (golden keys + stored profile).
- **FR-074** Account initializers keep "never `profile`" (`AccountInitializers.cs:35`); the doc points to `IDefaultDisplayName`.

### Errors and SDK (FG-047 e, g, i, j)

- **FR-080** Core constant `ErrorDetails.Subject = "subject"`, `ErrorDetails.SubjectTarget = "target"`. SDK `Notify`: an error whose details
  have `subject=target` returns false at once (no session clear, no `AccountBlocked`, normal exception) on every route.
- **FR-081** Core `GameServerException.RetryWithNewRequestId` (init bool); `ExceptionMiddleware` adds details `retry=new_request`
  (constants `ErrorDetails.Retry`, `ErrorDetails.RetryNewRequest`) to the envelope; command responses unchanged.
- **FR-082** SDK: `GameServerError.RetryWithNewRequest` (bool); the retry loop never resends such an error with the same id; the pending
  store treats it as a final answer (entry removed) even after an earlier attempt that may have committed (research D-J). Identity sets
  `RetryWithNewRequestId` on `IDENTITY_PROOF_INVALID` of `identity.link` and of provider login **[DEFAULT]**.
- **FR-083** Public static `ProviderCredentials.FromWire(Wire.ProviderCredential?) → IdentityCredential` (identity adapters), the rules of
  today's private `ToDomain` (`IdentityModule.cs:332-346`), used by the module itself.
- **FR-084** Kit `IdentityTestSeams` (public, `GameServer.TestKit`): `PauseAfterMappingRead(IServiceProvider, Func<string, Task>)` and
  `PauseAfterProfileWritten(...)` returning `IDisposable` (clears the seam); IVT identity adapters → `GameServer.TestKit`.
- **FR-085** SDK additive API: `GetLinkConflictAsync(string conflictTicket, CancellationToken)` → `LinkConflictResult` (query),
  `TakeOverLinkAsync(string conflictTicket, string? requestId = null, CancellationToken)` → `CommandResult<TakeOverLinkResult>`,
  `LinkConflicts.TicketOf(GameServerError) → string?`, constants `ErrorCodes.LinkNotConflicted`, `LinkHolderSuspended`,
  `LinkHolderPurging`; `.meta` files; pins in `SdkPublicApiTests`.

### Sample, docs, release

- **FR-090** Sample game: `SampleLinkConflictSummary` (reads `wallet` + its progression aggregate, returns a sample proto message),
  `SampleDefaultDisplayName` (`HERO_` + 6 digits from SHA-256), HTTP tests of link conflict → summary → take-over with the test identity
  provider; KestrelDemo / wire export regenerated.
- **FR-091** Docs: PCR identity (take-over, ticket, codes, policy, races, purge contract, default name, retry details), PCR platform
  (counterparty, reassign, per-entry outbox player, adapter outbox, `retry` / `subject` details), PCR unity-sdk, consumer guide,
  module-authoring, analytics guide (event `identity_link`), PCR iap (FG-041 support path).
- **FR-092** `release-notes-draft.md` (024 format): fixed list, BC table, zh-pvp checklist, defaults, VERIFY table.

## Breaking Changes

Cross-slice ids `028/BC-n` (round note `docs/releases/v0.8.1.md`).

| Id | Change | Who notices | Migration |
| --- | --- | --- | --- |
| 028/BC-1 | A returning **provider** login reads its mapping in the profile transaction and answers `CONCURRENT_UPDATE` `reason=identity_moved` when the mapping no longer names the player (FR-050, FR-051) | only logins racing a take-over; clients see a retryable code the provider login does not auto-retry (single-use code) | none; client: on `CONCURRENT_UPDATE` from provider login, ask a new code and log in again (already the SDK contract) |
| 028/BC-2 | `IDENTITY_PROOF_INVALID` of `identity.link` / provider login carries details `retry=new_request`; the new SDK drops the pending entry of such a command (FR-081, FR-082) | clients with the new SDK that resent a link under the same id after restart | request a new credential and a new request id (the documented contract) |
| 028/BC-3 | `OutboxDelivery.PlayerId` is the entry's player when the entry names one (FR-013) | custom `IOutboxConsumer`s of a game that receive entries of counterparty commands | none for commands without a counterparty; read `delivery.PlayerId` as "the player this entry is about" |
| 028/BC-4 | `identity.link` 409 details gain `conflict_ticket` (FR-021) | clients that treat the details map as closed (none known) | ignore unknown keys |
| 028/BC-5 | `OutboxEntry` and `AccountLoginWrite` gain members (record shape); `CommandDescriptor` constructor gains an optional parameter (binary); `LoginCompletion` constructor gains a `DefaultDisplayNames` parameter and `LoginCompletion.CompleteAsync` a last optional `bool verifyMapping = false` (review r1 m4) | code compiled against `v0.8.0` that constructs them or calls `CompleteAsync` without recompiling; code that constructs `LoginCompletion` by hand (DI builds it) | recompile (source compatible except a hand-built `LoginCompletion`: resolve it from DI or pass `DefaultDisplayNames`) |
| 028/BC-6 (zh-pvp) | The framework owns the take-over: game routes `/api/v1/account/cloud-summary`, `/api/v1/account/link-take-over` and game codes 50130-50132 are replaced by `/api/v1/identity/link-conflict`, `/api/v1/identity/link-take-over` and identity codes 14007-14009; analytics `audit_account` of the take-over becomes framework `identity_link` | zh-pvp server and client, BI | checklist below; databases are reset at the bump |

Additive (no break): `ICounterpartyResolver<T>`, `CommandDescriptor.CounterpartyTouches`, `CommandRegistration.WithCounterparty` /
`CounterpartyResolverType` / `ResolveCounterparty`, `ICommandContext` default members (`CounterpartyPlayerId`, `GetCounterparty`,
`SetCounterparty`, `ReassignClaimAsync`, `AddOutbox(..., forPlayerId)`), `ClaimReassignment`, `AddAnalyticsEvent` / `AddAudit` overloads,
`AdapterOutbox` / `AdapterOutboxBatch`, `IdentityMapping` / `IdentityMappings`, `ILinkConflictSummaryProvider` / `LinkConflictHolder`,
`ILinkTakeOverRule` / `LinkTakeOverFacts`, `LinkTakeOverRules`, `IDefaultDisplayName`, `ProviderCredentials.FromWire`,
`GameServerException.RetryWithNewRequestId`, `ErrorDetails`, kit `IdentityTestSeams` and double counterparty members, SDK
`GetLinkConflictAsync` / `TakeOverLinkAsync` / `LinkConflicts` / `GameServerError.RetryWithNewRequest` / three code constants, options
`Identity:LinkConflict:TicketSeconds` and `Identity:LinkTakeOver:FormerHolder`, identity codes 14007-14009, routes
`identity.link_conflict` and `identity.take_over_link`, analytics type `identity_link`. Unchanged: every command without a counterparty
(golden), guest login, `identity.link` success path, account creation, initializers' rules, purge, collections (nothing new to provision).

## zh-pvp upgrade items (game files at `deadgate-server` `ba381cc`, read only)

Server (delete / move to framework APIs):

1. Delete `src/ZhPvp.Game.Adapters/Account/LinkTakeOverWriter.cs` (markers `:23`, `:220`), `CloudSummaryReader.cs` (marker `:19`),
   `LinkConflictTokens.cs`, `AccountLinkMapping.cs` (marker `:21`) and their DI lines `src/ZhPvp.Game.Adapters/GameModule.cs:134-136`, route
   mappings `:178-180`.
2. Delete `src/ZhPvp.Game/Account/AccountLinkHandlers.cs` (markers `:14`, `:50`), registrations `src/ZhPvp.Game/GameModuleDefinition.cs:64-65`,
   route declarations `src/ZhPvp.Game/ZhPvpRoutes.cs:91`, `:94` (and their templates).
3. `src/ZhPvp.Game/Account/AccountLink.cs`: delete `LinkOwnerState`, `CloudSummaryCommand/Result`, `LinkConflictExpectation`,
   `LinkTakeOverOutcome/Command/Result/Audit/Decision`, `LinkTakeOverRules` (framework `LinkTakeOverRules`, same order, owner Q3 = any
   ban); keep `CloudSummary` as the game summary (GOLD, CASH, trophies) built by a new `ILinkConflictSummaryProvider` (reads `wallet`,
   `progress`; logic of `CloudSummaryReader.cs:56-62`), registered in `GameModule.ConfigureServices`.
4. `src/ZhPvp.Game/GameErrors.cs:111-125`, `:213-215`: retire `LINK_NOT_CONFLICTED` 50130, `CLOUD_ACCOUNT_SUSPENDED` 50131,
   `CLOUD_ACCOUNT_PURGING` 50132 (identity 14007-14009 replace them; keep the numbers reserved).
5. `src/ZhPvp.Game.Adapters/Protos/zhpvp_game.proto:273-305`: delete `AccountLinkCredential`, `CloudSummaryRequest`, `LinkTakeOverRequest`,
   `LinkTakeOverResult`; `CloudSummaryResult` loses `conflict_token` and `pending_deletion_until_utc_ms` (framework fields) and becomes the
   summary message carried in `LinkConflictResult.summary`.
6. Optional: `Identity:LinkTakeOver:FormerHolder = RequestDeletion` (default) keeps today's behaviour; `Identity:LinkConflict:TicketSeconds`
   default 300.
7. FG-054: register `IDefaultDisplayName` → `DefaultDisplayName.For` (`src/ZhPvp.Game/Persona/DefaultDisplayName.cs`); in
   `src/ZhPvp.Game/Persona/PersonaInitHandler.cs:34-44` remove the default-name branch and its marker `:41`; to keep the legacy-name migration,
   treat `profile.DisplayName == DefaultDisplayName.For(playerId)` as "not chosen" (game decision). `src/ZhPvp.Game/Matching/
   GhostOwnerIdentity.cs:21` fallback becomes dead for accounts that logged in once (may stay). Remove the KNOWN_LIMITATIONS entry about
   old clients with an empty name.
8. FG-064 c: nothing left in the game (the take-over's events are committed by the framework); `GameAudit.Account` rows of the take-over
   disappear; BI maps `identity_link` (`action = take_over`, `role`, `provider`, `linkChangeId`) instead of `audit_account` (`takeOverId`).
9. Tests: delete `tests/ZhPvp.Tests/Identity/AccountLinkTakeOverTests.cs`, `AccountLinkTakeOverRaceTests.cs` (and the reflection `LoginPause`
   `:286-310`), `LinkTakeOverRulesTests.cs`, take-over parts of `Support/AccountLinkFixture.cs`; add a kit test of the summary provider and
   one HTTP test of the whole flow with the framework routes; any remaining login-race test uses `IdentityTestSeams`.
10. Docs `docs/pcr/game.md:667-668`, `:766-797`, `:1140`, `:1237-1239`, `:1528-1529`: point to PCR identity; retry contract simplified
    (same request id is safe for the take-over); FRICTION_LOG FG-047 / FG-054 / FG-064 c → fixed-in-v0.8.1.

Client:

11. Conflict: on `LinkProviderAsync` → `GameServerException` `IDENTITY_CONFLICT`, read `LinkConflicts.TicketOf(error)`; call
    `GetLinkConflictAsync(ticket)` (no second Play Games code), parse `summary` with the game's `CloudSummaryResult`; USE LOCAL →
    `TakeOverLinkAsync(result.ConflictTicket)` (no third code); handle `LINK_NOT_CONFLICTED` (`state`), `LINK_HOLDER_SUSPENDED`,
    `LINK_HOLDER_PURGING`, `PROVIDER_ALREADY_LINKED`. USE CLOUD unchanged (`login/provider` `switch_account = true`).
12. Retry: the take-over may be resent with the same request id (no credential); `already_linked = true` = success. Drop the
    "new code + new request id" rule for these two calls; keep it for `identity.link` / provider login (`RetryWithNewRequest`).
13. Default name: the client may stop computing `DefaultDisplayName` before `persona.init` (the login snapshot has the name).

## Success Criteria

- **SC-001** Every command without a counterparty commits byte-for-byte as before 028 (024 golden receipt + read keys); a guest login and a
  login without `IDefaultDisplayName` read and write the same keys and bytes (golden); full suite green on in-memory and File.
- **SC-002** The sample runs link conflict → summary → take-over over HTTP (in-memory and File) with one credential verification, and a
  provider login with that identity then enters the caller.
- **SC-003** The race tests of US3 pass on in-memory and File; on Couchbase the VERIFY rows (login ↔ take-over write conflict, parallel
  take-overs, adapter outbox carrier picked by the sweeper) pass on the gate machine.
- **SC-004** No take-over request carries a credential; a take-over resent with the same request id after `COMMIT_UNKNOWN_RETRY` never
  answers `IDENTITY_PROOF_INVALID`.
- **SC-005** zh-pvp can delete `LinkTakeOverWriter`, `CloudSummaryReader`, `LinkConflictTokens`, `AccountLinkMapping`, the two placeholder
  commands, their markers (FG-047, FG-064 c) and the `persona.init` default-name marker (FG-054), with no copy of a framework rule left
  (checklist read against the game repo at the bump).
- **SC-006** Release build 0 warnings; architecture tests, public declaration allow-list and `SdkPublicApiTests` updated and green.

## Assumptions and defaults applied (owner may override)

- [DEFAULT] D-A: two-player operations are runner commands with **one counterparty** (≤ 2 aggregates), not a system writer; scoped and
  counterparty are exclusive (FR-001).
- [DEFAULT] The receipt stores no counterparty id / aggregates (FR-006).
- [DEFAULT] D-B: claim reassign only inside a command; no `ClaimStore.ReassignAsync` (FR-010, FR-011); reassign counts toward
  `MaxClaimMarkers`.
- [DEFAULT] D-C: conflict ticket TTL 300 s from the link's verification, never extended by the summary (review r1 M1), sealed with the
  shared Data Protection key ring, expiry inside the payload (FR-020, FR-032); the take-over takes the ticket and **no credential**
  (FR-041).
- [DEFAULT] D-D: summary content comes from an optional game provider returning a game protobuf message in `bytes summary` (≤ 4 KiB)
  (FR-033).
- [DEFAULT] D-E: former holder policy `RequestDeletion` (zh-pvp behaviour) with `Keep` as the alternative; both raise the epoch; game hook
  is veto-only (FR-045, FR-046).
- [DEFAULT] Holder with **any** active ban scope → `LINK_HOLDER_SUSPENDED` (zh-pvp owner Q3) (FR-042).
- [DEFAULT] Identity codes keep zh-pvp's names and details (`LINK_NOT_CONFLICTED` `state`), plus `state=expired` (FR-042).
- [DEFAULT] D-F: racing login answers `CONCURRENT_UPDATE` `reason=identity_moved` (FR-051).
- [DEFAULT] D-G: per-entry outbox player limited to actor / counterparty; the 025 actor field is omitted on overridden entries (FR-014,
  FR-015).
- [DEFAULT] Take-over analytics `identity_link` v1 / `activeTime`, provider name only, `linkChangeId` join (FR-047).
- [DEFAULT] D-H: FG-064 c closed with the minimal `AdapterOutbox` (receipt-format carrier, ≤ 16 entries, batch player only) (FR-060..FR-063).
- [DEFAULT] D-I: `subject=target` honoured by the SDK on every route; such an error raises no `AccountBlocked` (FR-080).
- [DEFAULT] D-J: identity marks `IDENTITY_PROOF_INVALID` with `retry=new_request`; the pending store drops such entries (FR-082).
- [DEFAULT] FG-047 j: TestKit seams + IVT to the kit, no configurable `InternalsVisibleTo` (FR-084).
- [DEFAULT] D-K: default display name applied at every login with an empty name, also for existing accounts; invalid default never fails a
  login (FR-071, FR-072).
- [DEFAULT] D-L: FG-041 remainder closed as "support procedure, no framework transfer" (Out of Scope).
- Identity module descriptor version `0.10.0` (informational); framework / Unity package versions are bumped at round close (`0.8.1`).

## Questions blocking implementation

None. Every choice above has a default; the owner may override any [DEFAULT] before phase 3 starts (the take-over and the ticket are the
ones with visible client behaviour: D-C, D-E, D-I).

## Out of Scope

- FG-041 remainder (moving an IAP purchase claim / entitlement between accounts): needs owner decisions the take-over does not settle —
  store-side proof of ownership (023 account binding is optional), move vs re-grant of items and purchase counts, owners already purged
  (anonymous ids are not counterparties). Closed as a documented support procedure (PCR iap: `granted_to` + GM `economy.adjust`); the 028
  primitives (counterparty, `ReassignClaimAsync`, per-entry audit player) are the building blocks of a future `iap.transfer` if wanted.
- FG-047 c (queries in the SDK) — shipped in 020.
- More than one counterparty, counterparty Reads, counterparty on account initializers or queries.
- A "system writer" API for two-player writes outside the runner; `ClaimStore.ReassignAsync`.
- Merging two accounts' progress; moving guest mappings; USE CLOUD changes (`switch_account` exists).
- Configurable `InternalsVisibleTo` for game test assemblies.
- FG-064 a / b / d / e (slice 025 / decided 2026-12-04).
