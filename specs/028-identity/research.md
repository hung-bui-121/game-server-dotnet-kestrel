# Research: slice 028 identity (K — identity take-over)

**Branch**: `improve-r3` (from tag `v0.8.0` @ `c4d5824`). **Date**: 2026-12-05. **Input**: friction log
`D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read only): FG-047 (l. 849), FG-054 (l. 947),
FG-064 (l. 1059), FG-041 (l. 765); round summary `AgentMemories/features/improve-r3/00_summary.md`. Line numbers below are against
`c4d5824`. Slices 025 (store/analytics envelope), 026 (aggregate evolution) and 027 (economy) are implemented **before** 028 on the same
branch and touch some of the same files (runner, `CommandContext`, outbox/analytics): task T001 re-reads every file:line of this document
on the 027 head and corrects it before code starts.

## R1 — How the game moves a Google account today (FG-047, workaround to delete)

Owner Q1 (2026-11-19) allowed one multi-document transaction **outside** the command runner (exception to CMD-05). Game files at
`ba381cc`:

| File | Lines | What it does |
| --- | --- | --- |
| `src/ZhPvp.Game.Adapters/Account/LinkTakeOverWriter.cs` | 1-247; marker `:23`, `:220` | `RunTransactionAsync` over claim `identities/{key}` + `pa_profile` A + `pa_profile` B (`:134-201`); decision re-run per attempt with `LinkTakeOverRules.Decide` (`:158-166`); claim replaced with `playerId = A`, `takenOverAtUtc` (`:188-191`); profiles rebuilt with `AggregateDocumentSerializer.BuildDocument(rev + 1)` (`:203-214`); typed store failures → `CONCURRENT_UPDATE` / `COMMIT_UNKNOWN_RETRY` / `INTERNAL` (`:70-99`); `ProfileCache.Set` for both after commit (`:113-120`); 2 `audit_account` events best effort through `IAnalyticsEmitter.TryEmit` after commit (`:222-239`, FG-064 c); test seam `BeforeCommit` (`:56`, `:195-198`) |
| `src/ZhPvp.Game.Adapters/Account/CloudSummaryReader.cs` | 1-66; marker `:19` | reads the claim document directly (`:31-32`, FG-047 b), holder's `profile` + `wallet` + `progress` with `PlayerSnapshotReader` (`:43`), purging before suspended (`:46-54`), issues the conflict token (`:63`) |
| `src/ZhPvp.Game.Adapters/Account/LinkConflictTokens.cs` | 1-65 | Data Protection purpose `zhpvp.account.link-conflict.v1`, payload A, G, B, epoch(B) (`:29-35`); unreadable / other caller / other key → null → `changed` (`:41-64`); no expiry (FG-047 k) |
| `src/ZhPvp.Game.Adapters/Account/AccountLinkMapping.cs` | 1-109; marker `:21` | own wire credential `AccountLinkCredential` (FG-047 g, `:81-91`); re-implements `VerifyLinkAsync` without `LoginRateLimits.Failed` (`:97-108`, review M2, FG-047 i); runs the reader / writer in the mapper before the runner (`:28-54`) |
| `src/ZhPvp.Game/Account/AccountLinkHandlers.cs` | 1-68; markers `:14`, `:50` | two commands that touch `profile` only to satisfy the 1..4 rule and never write it; the take-over handler only replays the adapter's outcome (`:59-67`) |
| `src/ZhPvp.Game/Account/AccountLink.cs` | 1-202 | records + pure `LinkTakeOverRules.Decide` (`:120-181`): order self → unlinked → holder ≠ token → same provider → purging → epoch → banned → move; B loses G, epoch + 1, `Deleted` = now + GraceDays unless already pending (`:172-180`) |
| `src/ZhPvp.Game.Adapters/GameModule.cs` | `:134-136`, `:178-180` | DI + routes of the two commands |
| `src/ZhPvp.Game/GameModuleDefinition.cs`, `ZhPvpRoutes.cs` | `:64-65`; `:91`, `:94` | command registrations, route declarations |
| `src/ZhPvp.Game/GameErrors.cs` | `:111-125`, `:213-215` | `LINK_NOT_CONFLICTED` 50130, `CLOUD_ACCOUNT_SUSPENDED` 50131, `CLOUD_ACCOUNT_PURGING` 50132 (game codes because core `ACCOUNT_*` would end the caller's session in the SDK, FG-047 e) |
| `src/ZhPvp.Game.Adapters/Protos/zhpvp_game.proto` | `:273-305` | `AccountLinkCredential`, `CloudSummaryRequest/Result`, `LinkTakeOverRequest/Result` |
| `tests/ZhPvp.Tests/Identity/AccountLinkTakeOverTests.cs` (384), `AccountLinkTakeOverRaceTests.cs` (313), `LinkTakeOverRulesTests.cs` (141), `Support/AccountLinkFixture.cs` | race test sets `LoginCompletion.AfterMappingRead` by reflection (`:286-310`, FG-047 j) |
| `docs/pcr/game.md` | `:667-668`, `:766-797`, `:1140`, `:1237-1239`, `:1528-1529` | routes, flow, retry contract (new code + new request id), audit row, codes, tests |

Client flow today: `identity.link` → 409 `IDENTITY_CONFLICT` → second Play Games code → `account.cloud_summary` → third code →
`account.link_take_over`. Every step that verifies a single-use code cannot be retried with the same request id (FG-047 i).

## R2 — What the runner allows today (FG-047 a)

- One player per execution: `CommandRunner.ExecuteCoreAsync` takes `actor.PlayerId` (`CommandRunner.cs:72-73`), leases that player
  (`:80`), computes the receipt id from it (`:82`), builds the keys of every aggregate for that player only (`:228-229`), loads them into
  one dictionary keyed by aggregate id (`:342-346`) and gives the context that dictionary (`:348`). The commit writes `descriptor.Touches`
  of that player (`:366-383`, `:402-412`); the receipt's `SchemaVersions` is the loaded set (`:490`); `updates` are the actor's
  client-visible writes (`:304-311`); replay reads the receipt player's aggregates (`:509-515`).
- Slice 024 added a per-request **scope** (`:85-87`, `:112`, `:132-151`; `CommandScope.cs:59-77`): it narrows the bound, it never adds a
  player. So no existing hook gives a second player's aggregates.
- `CommandContext.Set` refuses any id outside Touches (DAT-09, `CommandContext.cs:94-105`); `GetLoaded` refuses ids not loaded (DAT-11,
  `:228-243`). Claims are insert-only (`:118-186`): marker shape `{receiptId, playerId, attributes?}` (`:169-183`); an existing marker
  answers its owner (`:204-213`). `MaxClaimMarkers` 0..2 (`CommandDescriptor.cs:13-14`, `CommandContext.cs:144-148`).
- Claims and aggregates are staged after every commit rule (`CommandRunner.cs:357-430`), so a new staged write (claim replace, another
  player's aggregate) fits the same order.
- Outbox: `CommandContext.AddOutbox` (`:188-192`) → `OutboxEntry(EntryId, Kind, Payload)` (`OutboxEntry.cs:6`); delivery carries one
  `PlayerId` per **receipt** (`OutboxDelivery`, `OutboxEntry.cs:9-15`). The analytics consumer sets `userID` = `delivery.PlayerId`
  (`AnalyticsOutboxConsumer.cs:37-43`); the projection consumer (gm_audit) stores `playerId` = `delivery.PlayerId`
  (`OutboxRelay.cs:12-35`); `AddAudit` targets `Actor.PlayerId` (`Audit.cs:125-134`). So an event or audit row **about another player**
  cannot be committed with a command today (FG-047 d).

**Decision D-A (FG-047 a): a "counterparty" in the runner, not a second writer.** A command may declare at most **one other player**
(the counterparty) and 1..2 aggregates of that player it may write. The counterparty id comes from the request through a pure resolver
(`ICounterpartyResolver<TRequest>`, same lifecycle as 024's scope resolver: once per execution, after replay and guards, outside the
transaction). The runner bundle-reads the counterparty's documents in the same `GetManyAsync` as the actor's, gives the handler
`GetCounterparty` / `SetCounterparty`, stages the writes with the actor's, and never creates a counterparty document (a missing one reads
as null and may not be written: never resurrect a purged account). Receipts stay the actor's: no counterparty id and no counterparty
aggregate is stored in the receipt (privacy, purge), `SchemaVersions` and `updates` are unchanged.

Rationale: keeps CMD-05 true ("only the runner writes `pa_*` and receipts"); one transaction, one receipt, replay and idempotency for
free; every commit rule (sizes, audit, codes) applies. Rejected alternatives: (1) a "system writer" service for two-player operations —
a second runner (its own receipt, retries, typed failures, metrics), exactly the copy FG-047 complains about; (2) letting the scope add a
player — scope is a pure narrowing of a static bound (024 FR-004), widening it breaks that rule; (3) generic N-player transactions —
unbounded transaction size on Couchbase and no use case.

Risks: (a) a second player in one transaction raises write conflicts with that player's own commands — bounded: the counterparty is
not leased (`PerPlayerCommandLimiter`), conflicts resolve as today (`StaleRead` / `DocumentExists` rounds `:117-126`, Couchbase retries);
(b) a game could use it for gifting / trading — allowed and documented (the rules hold), but the counterparty's bans are not checked by
the guards (the handler decides); (c) the combination with 024 scope multiplies the test matrix → **[DEFAULT]** a command is scoped or
has a counterparty, not both (startup line).

**Decision D-B (FG-047 b): claim reassign inside a command only.** `ICommandContext.ReassignClaimAsync(collection, key,
expectedOwner, newOwner)` reads the marker in the transaction, answers `Reassigned` / `Missing` / `OtherOwner`, and stages a replace
(`playerId = newOwner`, `receiptId` = this receipt, `reassignedAtUtc`, attributes kept). Both owners must be the actor or the counterparty
(never a third id). It counts toward `MaxClaimMarkers`. **No** `ClaimStore.ReassignAsync` outside the runner **[DEFAULT]**: moving an
identity claim without the two profiles in the same transaction breaks the "never linked to two players" invariant
(`profile.Identities` would disagree with the claim). `ClaimStore` stays insert-only (`ClaimStore.cs:7-57`).

The two shapes of an identity mapping (FG-047 b "built in 2 places"): first provider login writes `{playerId, linkedAtUtc,
attributes}` (`ProviderLoginService.cs:284-289`), `identity.link` writes the claim marker `{receiptId, playerId, attributes}`
(`CommandContext.cs:169-183`, called from `ProviderIdentity.cs:132`). Readers only use `playerId` (`ProviderLoginService.cs:247`,
`AccountWriterCreation.cs:237`, purge `AccountPurgeWriter.cs:137`). **Decision:** a public read model `IdentityMapping(MappingKey,
PlayerId, LinkedAtUtc?, Attributes)` and a reader `IdentityMappings.GetAsync(mappingKey)` in the identity module that understands both
shapes; the write shapes stay (no data migration; the game resets anyway).

## R3 — The conflict ticket and the summary (FG-047 f, k)

- `identity.link` rejects with 409 `IDENTITY_CONFLICT` details `provider` (`ProviderIdentity.cs:132-137`); the runner turns a non-200
  rejection into a `GameServerException` with the details (`CommandRunner.cs:241-247`), written by `ExceptionMiddleware.cs:59`. The
  handler cannot know the holder's session epoch (it only loads the caller's profile), and a rejection writes nothing.
- A shared Data Protection key ring is registered on every host (`GameServerBuilder.cs:254`, `SharedDataProtection.cs:16-44`, key ring in
  the store, purpose isolation by name). The game already uses it for its token (`LinkConflictTokens.cs:15-27`).
- `ITimeLimitedDataProtector` uses the system clock; tests use a fake `IClock` → put `expiresAtUtc` (from `IClock`) **in** the payload and
  check it with `context.Now` / the clock.

**Decision D-C (FG-047 f/k):** the identity module seals a **conflict ticket** `{caller A, mapping key G, provider, holder B,
holder session epoch, expiresAtUtc}` (purpose `gameserver.identity.link-conflict.v1`, TTL `Identity:LinkConflict:TicketSeconds` = 300
**[DEFAULT]**, ≤ 1024 characters on the wire). It is added to the 409 `IDENTITY_CONFLICT` details of `identity.link` as
`conflict_ticket` by the link endpoint after the runner refused (committed reads of the claim and of B's profile; a stale read only
makes the later take-over answer `changed`). The summary query re-issues a fresh ticket bound to the epoch it showed (the game's review
M1 semantics). The take-over takes the ticket, **no credential**: the ticket proves A verified G at most 5 minutes ago. Consequence: no
second / third Play Games code, and the take-over is safe to resend with the same request id (no single-use proof is consumed).

**Decision D-D (summary):** `identity.link_conflict` is a query (slice 020 pipeline, no receipt). It opens the ticket, reads the claim
(KV) and B's profile fresh, answers `LINK_NOT_CONFLICTED` (`unlinked` / `self` / `changed` / `expired`), `LINK_HOLDER_PURGING`,
`LINK_HOLDER_SUSPENDED`, or OK with `pending_deletion_until_utc_ms`, the game's summary bytes and a fresh ticket. The game summary comes
from an optional `ILinkConflictSummaryProvider` (declares the aggregate ids it reads; gets B's loaded states; returns an `IMessage`)
**[DEFAULT]**. Reason for a dedicated reader: `IQueryContext.ReadAsync` answers `Unavailable` for a player pending deletion
(`IQueryContext.cs`, `PlayerStatus.Unavailable`), but the game shows the numbers of a B already pending deletion
(`CloudSummaryReader.cs:58-62`). Query handlers may not depend on `PlayerSnapshotReader` (`ConstructorDependencies.cs:36-50`): the
handler depends on an identity-internal `LinkConflictReader`; if the architecture rule refuses it, the route is a declared Player
endpoint with query semantics (no runner, no receipt) — `[VERIFY]` at T040.

## R4 — Holder state, bans, purge (FG-047 a, h)

- Access checks: `AccountChecks.CheckAccess` → `ACCOUNT_DELETED` for any `Deleted`, `ACCOUNT_SUSPENDED` for a login ban
  (`GuestCredentials.cs:112-145`). The take-over refuses a holder with **any** active ban scope (game owner Q3, `AccountLink.cs:191-195`)
  → identity code `LINK_HOLDER_SUSPENDED`, not the core code (FG-047 e).
- Bearer sessions end when `session.Epoch < profile.SessionEpoch` or the profile is deleted (`PlayerBearerAuthenticationHandler.cs:81-
  86`), read through the per-instance `ProfileCache` (≤ `Identity:CacheSeconds`, `ProfileCache.cs:15-38`). Raising B's epoch ends its
  sessions at once on the instance that refreshes the cache, within `CacheSeconds` elsewhere (same as `identity.request_deletion`,
  `IdentityModule.cs:248-260`).
- Purge: removes collection documents found **by `playerId`** and re-checks `playerId == ticket.PlayerId` inside its transaction
  (`AccountPurgeWriter.cs:137`, `:325`); identity mappings are removed last (`AccountPurgeService.cs:15-17`, `:165`). After a take-over
  the claim names A, so B's purge never removes it, even when the index is stale (FG-047 h: document it in PCR identity). Purge "begin"
  writes B's profile (`AccountPurgeWriter.cs:79-91`): it write-conflicts with a take-over that writes B's profile, so the two serialize.
- Deletion grace: `AccountDeletionPolicy(GraceDays)` (`AccountDeletion.cs:8`, DI `IdentityModule.cs:106`), request computes
  `now + GraceDays` (`AccountDeletion.cs:39`).

**Decision D-E (former holder policy):** `Identity:LinkTakeOver:FormerHolder` = `RequestDeletion` **[DEFAULT]** (zh-pvp behaviour: B
pending deletion after `GraceDays`, an earlier pending date kept) | `Keep` (B stays, loses G). Both raise B's `SessionEpoch`. Optional game
veto `ILinkTakeOverRule` (pure, in the transaction, after the framework checks, may answer a game business code) **[DEFAULT]** veto-only.

## R5 — Races: login ↔ take-over, take-over ↔ take-over, purge, ban

- Provider login reads the mapping outside any transaction (`ProviderLoginService.cs:223-228`), then `LoginCompletion.CompleteAsync`
  (`LoginCompletion.cs:98-131`): seam `AfterMappingRead` (`:86`, `:100-103`), fresh profile read + access check (`:107-112`), then the
  profile transaction `IAccountWriter.WriteLoginAsync` with a `Mutate` that re-checks access and **adds the mapping key to
  `Identities` when missing** (`:141-157`). A **returning** login does not read the anchor (`AccountWriter.cs:215-242`; only creation reads
  and rewrites it, `AccountWriterCreation.cs:47-48`, `:77-78`, `:232-243`).
- Race 1 (policy `RequestDeletion`): B's login read "G → B", take-over commits, B's login continues → fresh read sees `Deleted` →
  `ACCOUNT_DELETED` (or the late check in `Mutate`). Correct today.
- Race 2 (policy `Keep`, **new**): same interleaving, B is not deleted → `Mutate` re-adds G to B's `Identities` and B gets a session
  through G although the claim names A. The invariant breaks at the profile level. **Decision D-F:** a provider login's profile write
  reads the anchor in the same bundle read on the returning path too (`AccountLoginWrite.VerifyAnchorOnUpdate`, provider logins only)
  and refuses when it does not name the player → `CONCURRENT_UPDATE` (retryable, nothing written) with details `reason=identity_moved`
  **[DEFAULT]**; the client's new login then maps to A. Serialization is guaranteed because the take-over always writes B's profile
  (G removed, epoch + 1): B's login transaction and the take-over write the same document, so one of them re-runs and re-reads the claim
  (Couchbase: write-write conflict, reads are not conflict-detected alone — `AccountWriterCreation.cs:232-234` comment). Guest logins do
  not need it (the take-over never moves a guest mapping). Cost: one more key in the same `GetManyAsync` of a returning provider login.
- Race 3 (two take-overs of one G, or take-over vs `identity.link` of G): both write / insert the claim document → one commits; the other
  re-runs and answers `changed` (claim no longer B) or `IDENTITY_CONFLICT`.
- Race 4 (take-over vs purge begin / GM ban / B's own commands on `profile`): all write B's profile → serialized; the re-run decides on
  the new state (`LINK_HOLDER_PURGING` / `LINK_HOLDER_SUSPENDED` / `changed` for a login).
- Race 5 (take-over vs A's deletion request): both write A's profile → serialized; a take-over that reads A `Deleted` answers
  `ACCOUNT_DELETED` (the caller's own state, the SDK clears the session — correct).
- Ambiguous commit: the runner answers `COMMIT_UNKNOWN_RETRY` (`CommandRunner.cs:260-264`); the SDK resends the same bytes and id; a
  committed take-over replays its receipt, an uncommitted one runs again (no credential to re-verify). A resend with a **new** id after a
  commit answers OK `already_linked` (claim is A's).

## R6 — Analytics and audit about two players (FG-047 d, FG-064 c)

- Envelope `userID` = receipt player (`AnalyticsOutboxConsumer.cs:37-43`); payload has no player (`AnalyticsEvents.cs:76-79`).
  **Decision D-G:** `OutboxEntry` gains an optional `PlayerId` (absent = the receipt's player; serialized only when set, so every
  existing receipt stays byte-for-byte — 024 golden `tests/GameServer.Platform.Tests/Commands/CommandReceiptGoldenTests.cs`).
  `OutboxDelivery.PlayerId` = entry player ?? receipt player. New context overloads `AddOutbox(kind, payload, forPlayerId)`,
  `AddAnalyticsEvent(type, fields, forPlayerId)`, `AddAudit(..., targetPlayerId)`; `forPlayerId` must be the actor's player or the
  counterparty (else `InvalidOperationException` → `INTERNAL`). The gm_audit projection then stores the right `playerId`, so B's purge
  anonymizes B's rows (FG-047 d).
- Coordination with 025 (`specs/025-store-analytics/spec.md` FR-030: `ActorId = delivery.ActorId` unless equal to `delivery.PlayerId`):
  with an override, `delivery.PlayerId` = B and `delivery.ActorId` = A, so 025's rule would write A's id into B's event (the game's privacy
  rule forbids it, `AccountLink.cs:59-65`). 028 adds "no `actorId` when the entry names its own player" (T001 re-reads 025's final code).
- Coordination with 026 (`specs/026-aggregate-evolution/spec.md` FR-020/FR-025 split targets and FG-030 write-back in the runner):
  counterparty touches may not be split targets and are never written back lazily (spec FR-001, FR-006).
- Take-over audit: framework event `identity_link` v1 (`activeTime`), fields `{action: "take_over", role: "receiver"|"giver",
  provider, linkChangeId}` — one per player, committed with the command (at-least-once), joined by `linkChangeId = context.NewId(...)`;
  provider name only, never the subject **[DEFAULT]**.
- FG-064 c asks for at-least-once analytics from transaction adapters. With D-A the only such adapter (the take-over) disappears.
  **Decision D-H (keep it minimal, close the entry):** a small Platform API `AdapterOutbox` that writes an outbox carrier **in the
  adapter's own transaction**: a receipt-format document (no aggregates, empty result, `outboxPending = true`) with id
  `ReceiptIds.Compute("adapter", playerId, operation, batchId)` so the existing relay and sweeper deliver it (`OutboxSweeper.cs:23-39`,
  `OutboxRelay.cs:107`) and purge treats it like any receipt of that player. Insert if absent (an attempt re-run or a retried batch with
  the same id writes nothing new); entries limited to registered outbox kinds, ≤ 16 per batch, receipt size rule; inline relay after
  commit is best effort, the sweeper does the rest. "Only `GameServer.Platform` writes receipts" (`DocumentStore.cs:45`) stays true: the
  adapter passes its `ITransactionContext`, Platform writes the document. An ambiguous commit then delivers exactly when it committed.

## R7 — Errors the SDK misreads, retry with a new request id (FG-047 e, i)

- SDK `Notify` (`GameServerClient.cs:595-624`): `ACCOUNT_SUSPENDED` / `ACCOUNT_DELETED` / `SWITCH_ACCOUNT` raise `AccountBlocked`;
  `ACCOUNT_DELETED` clears the session except on the provider login route (`:600`, `:611-614`). Queries already refuse these codes from
  handlers (020 FR-024, `QueryOutcome.Reject` doc). **Decision D-I:** (1) the take-over uses identity codes (`LINK_HOLDER_*`), (2) a general
  detail `subject=target` (Core constant) that the SDK honours on **every** route: such an error neither clears the session nor raises
  `AccountBlocked`; it reaches the caller as an ordinary exception. No server sends it before 028, so nothing changes for old servers.
- Pending commands: an answer is final only if not retryable and no earlier attempt may have committed
  (`GameServerClient.PendingCommands.cs:177-186`). A command that verified a single-use proof and got `IDENTITY_PROOF_INVALID` on a resend
  keeps its pending entry today, and a later resend under the same id can never succeed.
- **Decision D-J (FG-047 i):** `GameServerException.RetryWithNewRequestId` (init bool) → `ExceptionMiddleware` adds details
  `retry=new_request` (`ExceptionMiddleware.cs:59`). The SDK exposes `GameServerError.RetryWithNewRequest`, never resends such an error
  with the same id, and treats it as a final answer for the pending store (a same-id resend reaching the mapper proves no receipt
  existed at the replay check). Identity sets it on `IDENTITY_PROOF_INVALID` of `identity.link` and provider login **[DEFAULT]**. The IP
  failure counter stays a mapper decision: `LoginRateLimits` and `IdentityProviders` are public; the take-over no longer verifies a
  credential, so the zh-pvp opt-out disappears with it.
- (g) `IdentityModule.ToDomain(Wire.ProviderCredential)` is private (`IdentityModule.cs:332-346`) → public static
  `ProviderCredentials.FromWire(Wire.ProviderCredential?)` (same rules, 400 on a bad case).

## R8 — Test seams (FG-047 j)

`LoginCompletion.AfterMappingRead` / `AfterProfileWritten` are internal (`LoginCompletion.cs:86`, `:93`); IVT only to
`GameServer.Platform.Web.Tests` and the Couchbase tests (`GameServer.Modules.Identity.Adapters.csproj:17-19`); used by framework tests
(`AccountCreationTests.cs:172`, `CouchbaseAccountCreationTests.cs:171`, `CouchbaseLeaseAndPurgeTests.cs:375`). `GameServer.TestKit`
references the identity adapters (`GameServer.TestKit.csproj:16`). **Decision:** IVT identity adapters → `GameServer.TestKit`; public
`IdentityTestSeams.PauseAfterMappingRead(IServiceProvider, Func<string, Task>) : IDisposable` (and `PauseAfterProfileWritten`) in the
kit, no configurable IVT **[DEFAULT]**. Kit double gains counterparty / reassign support (R2).

## R9 — Default display name (FG-054)

- Initializers may not touch `profile` (`AccountInitializers.cs:35`, startup `ModuleRegistryAccounts.cs:58-62`,
  `InitializerContext.cs:50-71`); `ProfileState.DisplayName` defaults to `""` (`ProfileState.cs:11`, descriptor `:76-77`). Display names
  are 2..20 graphemes (`ProfileCommands.cs:146-186`), so `""` always means "never named".
- Every login writes the profile through `LoginCompletion`'s `Mutate` (`LoginCompletion.cs:144-157`), on creation and on return.
- **Decision D-K:** `IDefaultDisplayName { string For(string playerId); }` in the identity module, registered like `IDisplayNamePolicy`
  (`TryAddSingleton`, `IdentityModule.cs:105`; default returns `""` = no change). `Mutate` fills an empty `DisplayName` with the
  normalized default (`DisplayNameRules.Normalize` + `IDisplayNamePolicy`) — on account creation **and** on a returning login with an
  empty name (repairs accounts that never ran the game's `persona.init`, zh-pvp KNOWN_LIMITATIONS) **[DEFAULT]**. An invalid default
  never fails a login: the name stays empty, one Error line per process (first occurrence) + counter. Initializers stay forbidden to
  touch `profile` (no new API surface for them).
- zh-pvp side effect: `persona.init` applies the legacy client name only when `profile.DisplayName` is empty
  (`PersonaInitHandler.cs:34-44`); with the hook the name is never empty → the game must treat "name == `DefaultDisplayName.For`" as
  "not chosen" if it still wants the legacy migration (upgrade item).

## R10 — FG-041 rest (cross-account IAP claim transfer)

`docs/releases/v0.8.0.md:77` lists it as deferred, "planned with K". The take-over moves an **identity** claim between two **live**
players whose state the framework understands (profiles). An IAP transfer needs decisions D-A/D-B do not settle: who proves the old
purchase belongs to the requester (store `obfuscatedExternalAccountId`, 023 account binding is optional), whether the entitlement moves or
is re-granted (items, `PurchaseCount`, parked purchases), and owners that no longer exist (a purged account's markers carry the anonymous
id — not a counterparty). **Decision D-L [DEFAULT]:** not in 028; FG-041 is closed as "support procedure, no framework transfer": PCR iap
documents the support path (GM `economy.adjust` grant to the new account, `granted_to` tells support whose claim it is), and the 028
primitives (counterparty, `ReassignClaimAsync`, per-entry audit player) are named as the building blocks of a future `iap.transfer`
slice if the owner wants one.

## R11 — Cross-cutting constraints

- Unity SDK: C# 9 / netstandard2.1, additive public API only, `.meta` file for every new file (`UnityPackageMetaTests`), pins in
  `tests/GameServer.Client.Tests/SdkPublicApiTests.cs`; generated wire code regenerated from `identity.proto` (WireGen, as 020 T012/T021).
- Public declaration allow-list (`tests/GameServer.Platform.Web.Tests/PublicDeclarationAllowlistTests.cs`) and architecture tests
  (`tests/GameServer.Architecture.Tests`) pin new public types.
- Couchbase: the take-over is 4 staged documents (claim replace, 2 profiles, receipt) — well inside transaction limits; the game already
  ran it on Couchbase. New Couchbase-only behaviours (VERIFY): write-write conflict on B's profile between a returning provider login
  and the take-over; adapter outbox carrier visible to `QueryPendingOutboxAsync` (receipts index).
- Error code band of identity: 14000-14006 used (`ProfileCommands.cs:20-46`) → 14007-14009 (`ErrorCodeBandTests`).
- Identity module descriptor version `0.9.0` (`IdentityModule.cs:52`) → `0.10.0` (informational).

## R12 — Re-verification on `f3a70ba` (branch `028-identity` = 026 @ `a52cad3` + `improve-r3`, 2026-12-06)

Every reference of R2–R11 and of spec FR-003..FR-085 re-read on the 027 + 026 head. Moved references (new line), everything else is
where the research says (± 2 lines):

| Reference (research) | Now | Note |
| --- | --- | --- |
| `CommandRunner.cs:72-82` player, lease, receipt id | `:72-83` | unchanged order |
| `CommandRunner.cs:85-112` scope once per execution | `:85-112` | the counterparty resolves beside it (FR-003) |
| `CommandRunner.cs:228-229` keys of the player's aggregates | `:231-236` | 026: `AggregateReadSet.Create(splits, …, Touches)` + receipt key last; counterparty keys go between them (FR-004) |
| `CommandRunner.cs:342-348` load + context | `:342-366` | 026: `set.Load`, probes dictionary, context takes the bound (024) |
| `CommandRunner.cs:366-412` commit / staging | `:375-459` | 026: `AggregateWritePlanner.Changes` + `WithWriteBacks` (FG-030) between the rules and the staging; staging `:432-457` (writes, claims, receipt) |
| `CommandRunner.cs:490` `SchemaVersions` | `:520` (`BuildReceipt`) | loaded set only (counterparty excluded, FR-004) |
| `CommandRunner.cs:241-247` non-200 rejection | `:248-254` | |
| `CommandRunner.cs:260-264` ambiguous commit | `:267-271` | |
| `CommandContext.cs:94-105` DAT-09 | `:94-105` | |
| `CommandContext.cs:118-186` claims | `:117-196` | `ClaimAsync` `:128`; `MaxClaimMarkers` check `:154` |
| `CommandContext.cs:188-192` `AddOutbox` | `:198-202` | |
| `CommandContext.cs:228-243` DAT-11 | `:238-253` | 026 added `Presence` `:111-115` |
| `AnalyticsOutboxConsumer.cs:37-43` envelope | `:37-47` | **025 final envelope:** `AnalyticsEnvelope(type, eventId, userID = delivery.PlayerId, time, receiptId, fields, operation = delivery.Operation, actorId = delivery.ActorId unless equal to delivery.PlayerId)` (`:46`). FR-015 adds "no actorId when the entry names its own player". |
| `OutboxRelay.cs:12-35` projection | `:12-35` | `playerId` `:28`, `actorId` `:29`; delivery built `:243` |
| `Audit.cs:125-134` `AddAudit` | `Audit.cs:28-36` | file is Core `Commands/Audit.cs` (37 lines) |
| `AccountWriter.cs:215-242` returning login | `:220-243` | read `:225` |
| `LoginCompletion.cs:86`, `:93`, `:98-131`, `:141-157` | `:86`, `:93`, `:97-131`, `:133-168` | |
| `ProviderLoginService.cs:223-228`, `:247` | `:54-60`, `:78` | the file shrank (132 lines) since the research count; same logic |
| `IdentityModule.cs:52`, `:105-106`, `:332-346` | `:52`, `:105-106`, `:332-346` | |
| SDK `GameServerClient.cs:595-624` `Notify` | `:596-624` | |
| SDK `GameServerClient.PendingCommands.cs:177-186` | `:179-186` | `IsFinalAnswer` |
| `ExceptionMiddleware.cs:59` | `:59` | |

Decisions made obsolete by 025–027: none. Two facts the implementation takes into account: (1) 026 split targets / write-back live in the
runner's write planner, so the counterparty's writes reuse `AggregateReadSet` + `AggregateWritePlanner.Changes` (the carry rule of a split
source holds for them) without `WithWriteBacks` (FR-006); (2) 024's `CommandScope` and the counterparty are exclusive (FR-001).
