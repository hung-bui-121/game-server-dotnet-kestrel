# Release notes draft — slice 028 identity

Framework `0.8.0` + slices 025–028 (unreleased; the version is not bumped by this slice). Input of the round note
`docs/releases/v0.8.1.md` (task T084), written like the 024 draft (cross-slice ids `028/BC-n`). Branch `028-identity` from 026 @
`a52cad3` with improve-r3 (025, 027) merged at `f3a70ba`; improve-r3 merged again at `248a04c` (`b24395f`) and `620c7ba` (`401c716`,
r3 close verify). **Status: implemented** (T080, 2026-12-06; tech-lead review r1 fixed the same day, review r2 APPROVE, see
"Implementation"): the names below are the shipped ones; commits, deviations and test totals are in "Implementation" and
"Verification". Dead Gate facts were re-read (read-only, `git show`) at `deadgate-server` `ba381cc` (HEAD of `develop` when read,
2026-12-06): every cited file exists; the moved lines are corrected in the checklist below (T082).

**Fixed:** FG-047 a (two-player operations are runner commands with one counterparty; the identity take-over is the framework command
`identity.take_over_link`), b (claim reassign inside a command, public `IdentityMappings` reader), d (an outbox entry names the player it
is about: analytics `userID` and purge per player), e (`subject=target` error details: the SDK does not lock the caller's session for an
error about another player), f (the 409 `IDENTITY_CONFLICT` of `identity.link` carries a sealed `conflict_ticket`; the summary and the
take-over take the ticket, not a new Play Games code), g (`ProviderCredentials.FromWire` is public), h (recorded: the purge of the former
holder keeps the moved claim — tested), i (`IDENTITY_PROOF_INVALID` carries `retry=new_request`; the take-over takes no credential, so
the same request id is safe), j (kit `IdentityTestSeams` instead of reflection on `LoginCompletion`), k (the ticket is sealed by the
framework with the shared Data Protection key ring); FG-064 c (`AdapterOutbox`: at-least-once analytics / outbox entries from a game
adapter's own transaction); FG-054 (`IDefaultDisplayName`: the starting name is written at login). FG-041 remainder **closed** as a
support procedure, no framework transfer (D-L, PCR iap). FG-047 c shipped in 020. **Breaking:** 028/BC-1 to BC-7 (table below; BC-7 is
the 025 `actorId` rule change, FR-015).

**Unchanged:** receipts and transaction read keys of every command without a counterparty (024 `CommandReceiptGoldenTests` and IAP
goldens green, byte-identical); guest first and returning login (keys and stored `pa_profile` bytes, T003 golden (a)(b)); a provider
returning login reads one more key, the mapping (golden (c), the only fixture change); `identity.link` success path and
`PROVIDER_ALREADY_LINKED`; account creation and the account initializer rules (`profile` still not writable by an initializer); purge
(the carrier of `AdapterOutbox` is a receipt of its player); collections, indexes and `--provision` (nothing new); `ClaimStore`
(insert-only). The identity module descriptor version is `0.10.0` (informational).

## Implementation

Commits on `028-identity`:

| Commit | Phase | Content |
| --- | --- | --- |
| `938490c` | 0 | login golden pins before 028: guest first / guest returning / provider returning, read keys + stored `pa_profile` (T001–T004) |
| `87973a0` | 1 | counterparty commands (`CounterpartyTouches`, `ICounterpartyResolver<T>`, `WithCounterparty`), `ReassignClaimAsync`, per-entry outbox player, kit double counterparty, golden `receipt-golden-counterparty` |
| `509f241` | 2 | `AdapterOutbox` / `AdapterOutboxBatch`, architecture rule "only the runner, the account writer, the stores and the adapter outbox write receipts" |
| `921c7dc` | 3 | `IdentityMappings`, `ProviderCredentials.FromWire`, login anchor check (`identity_moved`), `IDefaultDisplayName`, kit `IdentityTestSeams`, codes 14007–14009, options |
| `248a04c` | merge | improve-r3 @ `b24395f` (round summary, Couchbase fixture fix) merged |
| `b4c5d57` | 4 | wire + routes, `LinkConflictTickets`, ticket on the 409, `LinkTakeOverRules`, `identity.take_over_link`, summary endpoint `identity.link_conflict`, race tests |
| `98b3b62` | 5 | Core `ErrorDetails`, `GameServerException.RetryWithNewRequestId`, SDK `GetLinkConflictAsync` / `TakeOverLinkAsync` / `LinkConflicts`, `subject` / `retry` rules |
| `3d87c69` | 6 | sample `SampleLinkConflictSummary`, `SampleDefaultDisplayName`, sample HTTP test, KestrelDemo regenerated |
| `ac520a0` | 7 | PCR identity / platform / unity-sdk / iap / sample-game, consumer guide §18.3 and §21, module-authoring §3.2, analytics guide |
| `620c7ba` | merge | improve-r3 @ `401c716` (r3 close verify) merged |
| `b690b5f` | 8 | Couchbase V-CB30..V-CB34 tests, this draft, `tasks.md` T080–T084, round summary row (review r1 M2) |
| `f203417` | review r1 M1 | the ticket keeps the expiry set at the link; the summary re-binds the epoch only; purpose `.v2` |
| `d360064` | review r1 m1 | `GameServerException.AboutTarget` → `subject=target` |
| `f97065e` · `2b26455` · `03f99d6` · `5ae8579` · `e5c3679` | review r1 m3 m4 m5 m2 m6 | docs: `retry=new_request` wording, BC-5, unfiltered `GetCounterparty`, no take-over audit row, purged id in pending receipts |
| `2efe92a` | review r1 m7 | `AdapterOutboxBatch` validates the player id |
| `0d31350` | review r1 nit | no counterparty allocations for one-player commands |
| `9fda4d9` | merge | improve-r3 @ `e9a6654` merged |
| `fb2bacc` | review r1 | `tasks.md` "Review r1", this draft updated |

Deviations from the spec / tasks (each recorded in `tasks.md`):

- `ClaimReassignment` has a fourth value `AlreadyNewOwner` (FR-010 listed `Reassigned`, `Missing`, `OtherOwner`): the take-over tells
  "already the caller's" (`already_linked`, self-heal) from "a third holder" without a second read.
- The take-over route uses a new `MapPlayerCommand` overload with a synchronous mapper that sees `HttpContext` plus an after-commit hook;
  the mapper runs before the replay lookup (also on a replay) so the hook knows the holder id for the cache refresh. It opens the ticket
  only (no I/O, no credential, no counter); the replay answer is unchanged. FR-041 described the mapper as running on new requests.
- FR-034 `[VERIFY]` result: the summary cannot be a 020 query (the query context answers `Unavailable` for a player pending deletion, and
  the query route validator needs a registered query). Fallback taken: declared Post endpoint `identity.link_conflict`
  (`RouteDeclaration.Post` + `MapDeclared(...).AsPlayerEndpoint()`) answering the same `QueryResponse`, no runner, no receipt.
- SDK `GetLinkConflictAsync` returns `QueryResult<LinkConflictResult>` (FR-085 said `LinkConflictResult`): `LINK_NOT_CONFLICTED`,
  `LINK_HOLDER_SUSPENDED`, `LINK_HOLDER_PURGING` are business answers (HTTP 200 in the `QueryResponse`) and reach the game like
  `SendQueryAsync` results instead of an exception.
- Game take-over rule (FR-046): only "HTTP 200" of "a registered HTTP 200 code" is enforced (else `InvalidOperationException` →
  `INTERNAL`). The pure decision cannot see the error catalog and the runner checks the catalog on commits only, so an uncatalogued rule
  code reaches the client by name like any `CommandOutcome.Reject`; the consumer guide says to list it in the game's `ErrorCodeSet`.
- Metric `identity_link_take_over_total{result}` counts `moved` and `already_linked` only; refusals are business codes already counted
  by the runner's `command_results_total{operation, code}`.
- Summary of another player's aggregates (coordinator rule for paths that show other players' state): client-visible aggregates go
  through `OtherPlayerStates` (027 client state filters + hidden members stripped, as a 020 query of another player sees them); a
  **server-only** aggregate listed in the provider's `Reads` is passed whole — listing it is the game's explicit opt-in, the game
  chooses what of it goes into its summary message. The response never carries the holder's id, name or ban.
- The 025 `actorId` change (FR-015) is release item 028/BC-7: the spec's BC table stopped at BC-6.
- Counterparty registration tests live in `tests/GameServer.Platform.Tests/Registry/CounterpartyValidationTests.cs` beside the startup
  rule tests (T010 named a separate file).

## Counterparty commands, claim reassign, per-entry outbox player (FR-001..FR-016)

- `new CommandDescriptor(..., counterpartyTouches: [id])` (0..2 ids, actor + counterparty touches ≤ 4) with
  `CommandRegistration.WithCounterparty<TResolver>()`; `ICounterpartyResolver<in TRequest> { string? Resolve(TRequest request); }` is
  resolved once per execution (never on a replay); null = no counterparty. Startup rules: one line per fault (count, total, unknown id,
  026 split target, touches ⇔ resolver, scoped + counterparty, resolver type, store dependency).
- Context: `CounterpartyPlayerId`, `GetCounterparty<TState>(id)` (null for a missing document), `SetCounterparty(id, state)`;
  the counterparty keys are bundle-read after the actor's and before the receipt; writes commit with the actor's or not at all. The
  receipt stores no counterparty id. Limiter, guards and session checks apply to the actor only (PCR platform §28).
- `ReassignClaimAsync(collection, key, expectedOwner, newOwner)` → `ClaimReassignment` `Reassigned` / `AlreadyNewOwner` / `Missing` /
  `OtherOwner`; owners in {actor, counterparty}; counts toward `MaxClaimMarkers`; the claim keeps its fields and gains
  `reassignedAtUtc` + the new `receiptId`.
- `AddOutbox(kind, payload, forPlayerId)`, `AddAnalyticsEvent(type, fields, forPlayerId)`, `AddAudit(..., targetPlayerId)`: the entry
  gets `playerId` (JSON, written only when set); `OutboxDelivery.PlayerId` = entry ?? receipt player; analytics `userID` = that player
  and no `actorId` (BC-7); `gm_audit` stores `playerId` = that player (purged with it) and keeps `actorId`.
- Kit: `CommandContextDouble.WithCounterparty`, `SeedCounterparty`, `WrittenCounterparty`, `ReassignedClaims`, `Outbox[i].PlayerId`
  (the double drives the real `CommandContext`: same texts as the runner).

## Adapter outbox (FR-060..FR-064, FG-064 c)

- `AdapterOutbox.StageAsync(tx, batch)` inside the adapter's own transaction inserts a receipt-format carrier
  (`rcpt::` + `ReceiptIds.Compute("adapter", playerId, operation, batchId)`) unless it exists; `RelayAsync(batch)` after the commit,
  best effort; the sweeper delivers anything left (crash, ambiguous commit). `AdapterOutboxBatch(playerId, operation, batchId)` takes
  1..16 entries (`AddOutbox`, `AddAnalyticsEvent`), batch player only; operation `<module>.<name>` and not a registered command. Each
  violation throws before any read or write; a batch player that is not a player id (`^[A-Za-z0-9_-]{1,64}$`) throws
  `ArgumentException` in the constructor (review r1 m7).
- Use a command first; `AdapterOutbox` is for code that must run its own transaction (analytics guide, consumer guide §21.5).

## Identity take-over (FR-020..FR-053)

- **Ticket:** 409 `IDENTITY_CONFLICT` of `identity.link` gains details `conflict_ticket` (next to `provider`): Data Protection purpose
  `gameserver.identity.link-conflict.v2`, application name `gameserver:{GameId}:{EnvironmentId}`, ≤ 1024 characters, expiry inside the
  payload, `Identity:LinkConflict:TicketSeconds` (default 300, 60..1800). The expiry is set once, at the 409, and is never extended:
  the summary re-binds the ticket to the holder's current epoch with the same expiry, so a ticket chain lives at most `TicketSeconds`
  (review r1 M1; `.v1` tickets of a pre-release build no longer open → `LINK_NOT_CONFLICTED` `state=changed`, link again). The holder's id never appears in the envelope.
- **Summary** `POST /api/v1/identity/link-conflict` (`identity.link_conflict`, Player, no receipt): `LinkConflictRequest{conflict_ticket}`
  → `QueryResponse` with `LinkConflictResult{pending_deletion_until_utc_ms, summary, conflict_ticket}` (the ticket re-bound to the
  holder's current epoch, same expiry as the one sent). Game hook `ILinkConflictSummaryProvider { Reads; IMessage? Summarize(LinkConflictHolder) }` (optional; ≤ 4096 bytes;
  unknown `Reads` id → one startup line).
- **Take-over** `POST /api/v1/identity/link-take-over` (`identity.take_over_link`, Player command, touches `profile`,
  counterparty `profile`, `maxClaimMarkers: 1`): `TakeOverLinkRequest{conflict_ticket}` → `TakeOverLinkResult{provider, already_linked,
  former_holder_purge_after_utc_ms}`. One transaction: claim reassigned to the caller, caller's profile gains the key, holder's profile
  loses it with `SessionEpoch + 1` and, by `Identity:LinkTakeOver:FormerHolder` (`RequestDeletion` default | `Keep`), a deletion request
  (`Identity:Deletion:GraceDays`). Decision `LinkTakeOverRules.Decide` (public, pure, re-run each attempt); game veto
  `ILinkTakeOverRule`. Resend with the same request id replays; a new request id after the move → `already_linked = true`.
- **Codes:** `LINK_NOT_CONFLICTED` 14007 (details `state` = `unlinked` | `self` | `changed` | `expired`), `LINK_HOLDER_SUSPENDED` 14008
  (holder has any active ban), `LINK_HOLDER_PURGING` 14009; all HTTP 200, nothing written, no receipt.
- **Analytics** `identity_link` v1 (`activeTime`): `{action = "take_over", role = receiver | giver, provider, linkChangeId}`, one record
  per player with its own `userID`, committed with the receipt; never the provider subject or the other player's id. Log line
  `Link take-over: {Provider} identity moved from player {HolderId} to player {CallerId}; policy {Policy}.`; metric
  `identity_link_take_over_total{result}`.
- **Races:** a move always writes the former holder's profile, so a concurrent login, purge, ban or take-over of that player meets a
  write-write conflict and re-runs on the other's result. A returning provider login bundle-reads its mapping with the profile and
  answers 409 `CONCURRENT_UPDATE` `reason=identity_moved` (metric `login{result="identity_moved"}`) when the mapping moved;
  `ACCOUNT_DELETED` under `RequestDeletion`. The purge of the former holder deletes mappings by `playerId`, so the moved claim survives.

## Default display name (FR-070..FR-074, FG-054)

`IDefaultDisplayName { string For(string playerId); }` (`TryAddSingleton`, default `NoDefaultDisplayName` = `""`). Every login of an
account with an empty name stores `For(playerId)` when it passes `DisplayNameRules` and `IDisplayNamePolicy`; otherwise the name stays
empty, the login succeeds, one Error line per process and `identity_default_display_name_rejected_total`. No registration → the login
transaction is byte-identical (golden).

## Errors and Unity SDK (FR-080..FR-085)

- Core `ErrorDetails.Subject` / `SubjectTarget` (`subject=target`: the error is about another player) and `Retry` / `RetryNewRequest`
  (`retry=new_request`: **this attempt** committed nothing; an earlier attempt of the same id may have); `GameServerException
  .RetryWithNewRequestId` / `.AboutTarget` → `ExceptionMiddleware` merges `retry=new_request` / `subject=target` into the details (review
  r1 m1). Identity sets `retry` on `IDENTITY_PROOF_INVALID` of `identity.link` and provider login; the framework sets `subject=target`
  nowhere (the take-over's holder codes are HTTP 200 business answers): it is for game errors about another player.
- SDK: `Notify` ignores an error with `subject=target` (no session clear, no `AccountBlocked`, every route);
  `GameServerError.RetryWithNewRequest`; the retry loop never resends it, the pending entry is dropped (`IsFinalAnswer`), and
  `EarlierAttemptMayHaveCommitted` stays true when an earlier attempt may have committed — the game then refreshes its state before
  reporting a failure (review r1 m3).
- SDK additive API: `GetLinkConflictAsync(ticket, ct)` → `QueryResult<LinkConflictResult>`, `TakeOverLinkAsync(ticket, requestId?, ct)` →
  `CommandResult<TakeOverLinkResult>`, `LinkConflicts.TicketOf(error)` / `TicketDetail`, `ErrorCodes.LinkNotConflicted` /
  `LinkHolderSuspended` / `LinkHolderPurging`, `FrameworkRoutes.IdentityLinkConflict` / `IdentityTakeOverLink` (pinned by
  `SdkPublicApiTests.The_slice_028_additions_are_public`; baseline file unchanged).
- Kit: `IdentityTestSeams.PauseAfterMappingRead` / `PauseAfterProfileWritten` (IVT identity adapters → `GameServer.TestKit`).

## Sample game (FR-090)

`SampleLinkConflictSummary` (reads progression + wallet → `samplegame.v1.SampleLinkSummary{level, stage, gold, gem}`) and
`SampleDefaultDisplayName` (`HERO_` + 6 digits from SHA-256 of the player id) registered by `SampleGameModule`; SampleHost
`appsettings.json` shows both identity options commented with their defaults; `tests/SampleGame.Tests/LinkTakeOverSampleTests.cs` runs
link → 409 ticket → summary → take-over → provider login enters the caller (SC-002). KestrelDemo `Generated/SampleGame.cs` regenerated.

## Config keys, routes, codes

| Kind | Name | Default / value |
| --- | --- | --- |
| config | `Identity:LinkConflict:TicketSeconds` | 300 (60..1800, checked at startup) |
| config | `Identity:LinkTakeOver:FormerHolder` | `RequestDeletion` (`Keep`) |
| route | `identity.link_conflict` · `POST /api/v1/identity/link-conflict` | Player, declared endpoint, `QueryResponse` |
| route | `identity.take_over_link` · `POST /api/v1/identity/link-take-over` | Player command |
| code | `LINK_NOT_CONFLICTED` / `LINK_HOLDER_SUSPENDED` / `LINK_HOLDER_PURGING` | 14007 / 14008 / 14009, HTTP 200 |
| details | `conflict_ticket` (409 `IDENTITY_CONFLICT`), `reason=identity_moved` (409 `CONCURRENT_UPDATE`), `subject=target`, `retry=new_request` | — |
| analytics | `identity_link` v1 | `activeTime` |
| metrics | `identity_link_take_over_total{result}`, `login{result="identity_moved"}`, `identity_default_display_name_rejected_total` | — |

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| 028/BC-1 | A returning **provider** login reads its mapping in the profile transaction and answers `CONCURRENT_UPDATE` `reason=identity_moved` when the mapping no longer names the player (FR-050, FR-051) | only logins racing a take-over | a retryable code the provider login does not auto-retry (single-use code) | client: on `CONCURRENT_UPDATE` from provider login, ask a new code and log in again (already the SDK contract) |
| 028/BC-2 | `IDENTITY_PROOF_INVALID` of `identity.link` / provider login carries details `retry=new_request`; the new SDK drops the pending entry (FR-081, FR-082) | clients with the new SDK that resent a link under the same id after restart | no resend | request a new credential and a new request id (the documented contract) |
| 028/BC-3 | `OutboxDelivery.PlayerId` is the entry's player when the entry names one (FR-013) | custom `IOutboxConsumer`s that receive entries of counterparty commands | another player id than the receipt's | none for commands without a counterparty; read `delivery.PlayerId` as "the player this entry is about" |
| 028/BC-4 | `identity.link` 409 details gain `conflict_ticket` (FR-021) | clients that treat the details map as closed (none known) | an extra key | ignore unknown keys |
| 028/BC-5 | `OutboxEntry` and `AccountLoginWrite` gain members (record shape); `CommandDescriptor` constructor gains an optional parameter (binary); `LoginCompletion` constructor gains a `DefaultDisplayNames` parameter and `LoginCompletion.CompleteAsync` a last optional `bool verifyMapping = false` (review r1 m4) | code compiled against `v0.8.0` that constructs them or calls `CompleteAsync` without recompiling; code that builds `LoginCompletion` by hand (DI builds it) | `MissingMethodException`; a compile error for a hand-built `LoginCompletion` | recompile (source compatible); resolve `LoginCompletion` from DI or pass `DefaultDisplayNames` |
| 028/BC-6 (zh-pvp) | The framework owns the take-over: game routes `/api/v1/account/cloud-summary`, `/api/v1/account/link-take-over` and game codes 50130–50132 are replaced by `/api/v1/identity/link-conflict`, `/api/v1/identity/link-take-over` and identity codes 14007–14009; analytics `audit_account` of the take-over becomes framework `identity_link` | zh-pvp server and client, BI | checklist below | checklist below; databases are reset at the bump |
| 028/BC-7 | 025 `actorId` rule (FR-015): an analytics record of an entry that names its own player (`forPlayerId`) has `userID` = that player and **no** `actorId` (025 wrote `actorId` whenever it differed from `userID`); `operation` stays | BI joining another player's record to the actor; analytics file readers expecting `actorId` on such records | the field is absent | join the two records by an id in the fields (e.g. `linkChangeId`); commands without `forPlayerId` are unchanged |

Additive (no break): `ICounterpartyResolver<T>`, `CommandDescriptor.CounterpartyTouches`, `CommandRegistration.WithCounterparty` /
`CounterpartyResolverType` / `ResolveCounterparty`, `ICommandContext` default members (`CounterpartyPlayerId`, `GetCounterparty`,
`SetCounterparty`, `ReassignClaimAsync`, `AddOutbox(..., forPlayerId)`), `ClaimReassignment`, `AddAnalyticsEvent` / `AddAudit` overloads,
`AdapterOutbox` / `AdapterOutboxBatch`, `IdentityMapping` / `IdentityMappings`, `ILinkConflictSummaryProvider` / `LinkConflictHolder`,
`ILinkTakeOverRule` / `LinkTakeOverFacts`, `LinkTakeOverRules`, `IDefaultDisplayName`, `ProviderCredentials.FromWire`,
`GameServerException.RetryWithNewRequestId` / `AboutTarget`, `ErrorDetails`, `MapPlayerCommand` overload (sync mapper + after hook), kit
`IdentityTestSeams` and double counterparty members, the SDK members above, options, codes, routes, analytics type.

## Dead Gate (zh-pvp) upgrade items — after the `v0.8.1` tag

Read against `deadgate-server` `ba381cc` (no edit there). zh-pvp resets its databases at the bump, so no data migration. "Replaces"
names the current game lines each item retires. Spec line numbers corrected at T082: item 1 route mappings, item 2 declarations, item 5
proto range, item 9 `LoginPause`.

Server:

1. **Delete** `src/ZhPvp.Game.Adapters/Account/LinkTakeOverWriter.cs` (247 lines; FRAMEWORK-GAP markers `:23` FG-047, `:220` FG-064),
   `CloudSummaryReader.cs` (66 lines; marker `:19`), `LinkConflictTokens.cs` (65 lines), `AccountLinkMapping.cs` (109 lines; marker
   `:21`); their DI lines `src/ZhPvp.Game.Adapters/GameModule.cs:132-136` (comment + 3 `AddSingleton`) and route mappings
   `GameModule.cs:181-184` (spec said `:178-180`). Replaced by: framework `identity.take_over_link` (transaction, epoch check, claim
   reassign, cache refresh), `LinkConflictTickets` (the `conflict_token`), `IdentityMappings` (direct claim read),
   `ProviderCredentials.FromWire` (game `AccountLinkCredential`).
2. **Delete** `src/ZhPvp.Game/Account/AccountLinkHandlers.cs` (68 lines; markers `:14`, `:50`), registrations
   `src/ZhPvp.Game/GameModuleDefinition.cs:63-65`, route declarations `src/ZhPvp.Game/ZhPvpRoutes.cs:90-94` (properties
   `AccountCloudSummary`, `AccountLinkTakeOver`), templates `:40-41`, and the two names in the `All` list `:123`. Replaced by:
   framework routes `identity.link_conflict` / `identity.take_over_link` (identity module, `DependsOn` already).
3. `src/ZhPvp.Game/Account/AccountLink.cs` (202 lines): delete `LinkOwnerState` (`:7-16`), `CloudSummaryCommand` (`:24-31`),
   `CloudSummaryResult` (`:33-34`), `LinkConflictExpectation` (`:36-40`), `LinkTakeOverOutcome` / `Command` / `Result` / `Audit` / `Decision`
   (`:42-88`), `LinkTakeOverRules` (`:90-202`; framework `LinkTakeOverRules`, same order, owner Q3 = any ban). Keep `CloudSummary` (`:22`)
   as the game summary (GOLD, CASH, trophies) built by a new `ILinkConflictSummaryProvider` (`Reads` = `wallet`, `progress`; logic of
   `CloudSummaryReader.cs:56-62`), registered in `GameModule.ConfigureServices`. Its `PendingDeletionUntil` goes (framework field
   `pending_deletion_until_utc_ms`).
4. `src/ZhPvp.Game/GameErrors.cs:107-125`, `:213-215`: retire `LINK_NOT_CONFLICTED` 50130, `CLOUD_ACCOUNT_SUSPENDED` 50131,
   `CLOUD_ACCOUNT_PURGING` 50132 (identity 14007–14009 replace them, same `state` details plus `expired`; keep the numbers reserved).
5. `src/ZhPvp.Game.Adapters/Protos/zhpvp_game.proto:270-306` (section comment `:270`, messages `:273-306`; spec said `:273-305`):
   delete `AccountLinkCredential`, `CloudSummaryRequest`, `LinkTakeOverRequest`, `LinkTakeOverResult`; `CloudSummaryResult` loses
   `conflict_token` and `pending_deletion_until_utc_ms` (framework fields) and becomes the summary message carried in
   `LinkConflictResult.summary`.
6. Optional config: `Identity:LinkTakeOver:FormerHolder = RequestDeletion` (default) keeps today's behaviour (former holder marked for
   deletion with `GraceDays`); `Identity:LinkConflict:TicketSeconds` default 300.
7. **FG-054:** register `IDefaultDisplayName` → `DefaultDisplayName.For` (`src/ZhPvp.Game/Persona/DefaultDisplayName.cs`, 28 lines; the
   `PLAYER_nnnnnn` rule stays game code). In `src/ZhPvp.Game/Persona/PersonaInitHandler.cs:34-44` remove the default-name branch and its
   marker `:41`; to keep the legacy-name migration, treat `profile.DisplayName == DefaultDisplayName.For(playerId)` as "not chosen" (game
   decision). `src/ZhPvp.Game/Matching/GhostOwnerIdentity.cs:21` fallback becomes dead for accounts that logged in once (may stay).
   Remove the `docs/KNOWN_LIMITATIONS.md:111` row ("tên mặc định đặt ở `persona.init`…", FG-054).
8. **FG-064 c:** nothing left in the game: the take-over's events are committed by the framework with its receipt. The
   `analytics.TryEmit(GameAudit.Account, …)` call (`LinkTakeOverWriter.cs:231`) goes with item 1; `src/ZhPvp.Game/GameAudit.cs:15`
   doc sentence about the best-effort take-over events goes. BI maps `identity_link` (`action = take_over`, `role`, `provider`,
   `linkChangeId`; `receiptId` present) instead of `audit_account` (`takeOverId`, `requestId`; `docs/pcr/game.md:1140`).
9. **Tests: delete** `tests/ZhPvp.Tests/Identity/AccountLinkTakeOverTests.cs` (384 lines), `AccountLinkTakeOverRaceTests.cs` (312
   lines, including the reflection helper `LoginPause` `:284-311`; spec said `:286-310`), `LinkTakeOverRulesTests.cs` (141 lines), and
   the take-over parts of `tests/ZhPvp.Tests/Support/AccountLinkFixture.cs` (173 lines; e.g. the `LinkTakeOverHandler.Operation` audit
   reader `:126`). Add a kit test of the summary provider and one HTTP test of the whole flow on the framework routes; any remaining
   login-race test uses `IdentityTestSeams.PauseAfterMappingRead` (framework race coverage: `LinkTakeOverRaceTests`, Couchbase
   V-CB30/V-CB31).
10. **Docs** `docs/pcr/game.md:667-668` (route rows), `:766-797` (flow, token, retry contract), `:1140` (audit row), `:1237-1239`
    (codes 50130–50132), `:1528-1529` (test rows), plus mentions `:191`, `:639`, `:1085`, `:1445`: point to PCR identity; retry
    contract simplified (same request id is safe for the take-over). `docs/framework-feedback/FRICTION_LOG.md` FG-047 (`:849`), FG-054
    (`:947`), FG-064 c (`:1059`) → `fixed-in-v0.8.1` → `workaround-removed` after items 1–9.

Client (Unity, outside this repo):

11. Conflict: on `LinkProviderAsync` → `GameServerException` `IDENTITY_CONFLICT`, read `LinkConflicts.TicketOf(error)`; call
    `GetLinkConflictAsync(ticket)` (no second Play Games code); on `IsSuccess` parse `Value.Summary` with the game's
    `CloudSummaryResult`; USE LOCAL → `TakeOverLinkAsync(result.ConflictTicket)` (no third code); handle `LINK_NOT_CONFLICTED`
    (`state`), `LINK_HOLDER_SUSPENDED`, `LINK_HOLDER_PURGING`, `PROVIDER_ALREADY_LINKED`. USE CLOUD unchanged (`login/provider`
    `switch_account = true`). Replaces the calls to `/api/v1/account/cloud-summary` and `/api/v1/account/link-take-over` and the
    `DiscardRoutes` entry of the summary command.
12. Retry: the take-over may be resent with the same request id (no credential); `already_linked = true` = success. Drop the "new code
    + new request id" rule for these two calls; keep it for `identity.link` / provider login (`GameServerError.RetryWithNewRequest`).
13. Default name: the client may stop computing `DefaultDisplayName` before `persona.init` (the login snapshot has the name).

## Decisions taken without the owner ([DEFAULT])

- D-A: two-player operations are runner commands with **one counterparty** (≤ 2 aggregates, total touches ≤ 4), not a system writer;
  scoped and counterparty are exclusive. The receipt stores no counterparty id / aggregates.
- D-B: claim reassign only inside a command; `ClaimStore` stays insert-only; a reassign counts toward `MaxClaimMarkers`.
- D-C: conflict ticket TTL **300 s** from the 409, never extended by a summary (review r1 M1), sealed with the shared Data Protection key
  ring, expiry inside the payload; the take-over takes the ticket and **no credential**.
- D-D: summary content from an optional game provider returning a game protobuf message in `bytes summary` (≤ 4 KiB); server-only
  aggregates in its `Reads` are passed whole (explicit opt-in), client-visible ones filtered as for another player.
- D-E: former holder policy **`RequestDeletion`** (zh-pvp behaviour) with `Keep` as the alternative; both raise the epoch; the game hook
  is veto-only.
- Holder with **any** active ban scope → `LINK_HOLDER_SUSPENDED` (zh-pvp owner Q3).
- Identity codes keep zh-pvp's names and details (`LINK_NOT_CONFLICTED` `state`), plus `state=expired`.
- D-F: a racing provider login answers `CONCURRENT_UPDATE` `reason=identity_moved`.
- D-G: per-entry outbox player limited to actor / counterparty; the 025 `actorId` is omitted on overridden entries (BC-7).
- Take-over analytics `identity_link` v1 / `activeTime`, provider name only, `linkChangeId` join.
- D-H: FG-064 c closed with the minimal `AdapterOutbox` (receipt-format carrier, ≤ 16 entries, batch player only).
- D-I: SDK rule **`subject=target`** honoured on every route; such an error raises no `AccountBlocked` and clears no session.
- D-J: identity marks `IDENTITY_PROOF_INVALID` with `retry=new_request`; the pending store drops such entries.
- FG-047 j: TestKit seams + IVT to the kit, no configurable `InternalsVisibleTo`.
- D-K: default display name applied at every login with an empty name, also for existing accounts; an invalid default never fails a
  login.
- D-L: FG-041 remainder closed as "support procedure, no framework transfer" (PCR iap "FG-041: quy trình support").
- Implementation choices recorded under "Deviations": `AlreadyNewOwner`, mapper on replay, `QueryResult` wrapper, declared-endpoint
  summary, HTTP-200-only rule check, refusal-free take-over metric.

## Verification

- Baseline (T002, at `f3a70ba`): Release build `--no-incremental` 0 warnings; full suite **4 250
  tests: in-memory 4 088 passed / 162 skipped / 0 failed; File 4 088 / 162 / 0**.
- Final (T080, at `620c7ba`): Release build `--no-incremental` 0 warnings / 0 errors; full suite **4 445 tests: in-memory 4 283 passed
  / 162 skipped / 0 failed; File 4 283 / 162 / 0** (+195 tests, same skips; the two later improve-r3 merges brought a few of them). No flaky
  rerun needed. Goldens: `CommandReceiptGoldenTests`, IAP receipt goldens, login goldens (a)(b) unchanged; (c) differs by the one T032
  key (`identities/golden:golden-subject-0028` in the provider login's bundle read). SDK public API baseline unchanged; 028 additions
  pinned. Race tests (T046): 42 tests of the race / HTTP / query / conflict / ticket classes, 20 consecutive runs in-memory and 20 on
  File, 0 failures.
- Phase 8 adds Couchbase tests only (8, skipped without a cluster).
- After review r1 (at `9fda4d9`): Release build `--no-incremental` 0 warnings / 0 errors; full suite **4 459 tests: in-memory 4 289 passed / 170 skipped / 0 failed**; **File 4 289 / 170 / 0** (+14 tests since T080: 8 Couchbase-only, skipped here, and 6 review tests). Goldens unchanged since
  T080. Couchbase: `CouchbaseLinkTakeOverTests` (V-CB30..V-CB34) 8 / 8 pass (2026-12-06, 170 s, after the merge); the full Couchbase project was not re-run (its one run, before review r1, is in the VERIFY table). Allocation of a one-player command: 22 464–22 472 B vs 22 416 B on improve-r3 (review r1 nit).

### VERIFY (T081; local Couchbase EE 7.6.13, `docs/guides/local-real-env-testing.md` §2, `-- --parallel none`)

Class `tests/GameServer.Platform.Couchbase.IntegrationTests/CouchbaseLinkTakeOverTests.cs` (full sample game host on Couchbase).

| # | What | Test | Expected | Result |
| --- | --- | --- | --- | --- |
| V-CB30 | Login ↔ take-over write conflict on the holder's profile | `V_CB30_a_holder_login_paused_after_its_mapping_read_never_regains_the_identity` (`RequestDeletion`, `Keep`); `V_CB30_a_holder_login_committing_between_the_take_overs_read_and_commit_conflicts_and_the_take_over_answers_changed` | paused login → `ACCOUNT_DELETED` / `CONCURRENT_UPDATE identity_moved`, the holder never regains G, next login enters the caller; a login committed inside the take-over's attempt → the take-over re-runs (`txn_retries_total{operation=identity.take_over_link}` ≥ 1) and answers `changed`, nothing moved | **pass** (2026-12-06, 3 / 3) |
| V-CB31 | Parallel take-overs | `V_CB31_two_callers_taking_over_from_the_same_holder_state_move_the_identity_once`; `V_CB31_the_same_request_id_twice_in_parallel_moves_once_with_one_receipt` (5 rounds each) | one move, loser `changed` and not marked for deletion, holder epoch 2; same id → one receipt, one replay | **pass** (2026-12-06, 2 / 2) |
| V-CB32 | Adapter outbox carrier picked by the sweeper | `V_CB32_an_adapter_outbox_carrier_committed_without_its_inline_relay_is_delivered_by_the_sweeper` | carrier committed, no inline relay ("crash"); `QueryPendingOutboxAsync` (receipts index) returns it, the record is delivered once, the carrier is finished | **pass** (2026-12-06) |
| V-CB33 | Take-over transaction (claim, both profiles, receipt) commit + replay | `V_CB33_the_take_over_commits_the_claim_both_profiles_and_the_receipt_and_its_resend_replays` | claim → caller, caller gains G, holder loses G with epoch 2 and `Deleted`, receipt stored, two `identity_link` records with their own `userID`; resend same id → replay, same receipt and result bytes, nothing moved | **pass** (2026-12-06) |
| V-CB34 | Provider returning login reads the anchor key in one bundle read | `V_CB34_a_returning_provider_login_reads_its_mapping_with_the_profile_in_one_bundle_read` | a transaction `GetManyAsync` of exactly `[pa_profile/{player}, identities/pgs:{id}]` | **pass** (2026-12-06) |
| — | Couchbase integration project, serial | `dotnet test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none` | 0 failed | 205 tests: 198 passed / 5 skipped (opt-in TLS, perf) / **2 failed** (2026-12-06, 1 h 16 min): `SampleHostFlavorTests.Dev_is_ready_with_development_tools_on` and `Staging_flavors_…(Beta)` answer 500 on the GM CSRF route (`Master key 'k1' is not configured`). **Pre-existing**, order-dependent: they fail the same way on improve-r3 `e9a6654` when the class runs alone (see "Known limitations"); not caused by 028 |

## Known limitations and follow-ups

- The counterparty is not leased: the runner's per-player limiter, guards and session checks apply to the actor only; the counterparty's
  own commands serialize with it through write-write conflicts (PCR platform §28).
- A giver record (`identity_link`, `role = giver`) still pending in the outbox when the former holder's purge runs is delivered later
  with the holder's real id (the purge anonymizes stored documents, not records already in flight) — accepted (spec edge case).
- FG-041 (moving a purchase between players) stays a support procedure; a framework `iap.transfer` is a future slice built on the 028
  blocks (counterparty, reassign, per-entry outbox player).
- Game take-over rule codes are not checked against the error catalog (see "Deviations").
- Other instances see the former holder's session end within `Identity:CacheSeconds` (the serving instance refreshes at once).
- No `gm_audit` row for a take-over (review r1 m2): SEC-14 lets only GM commands write audit and the take-over is a Player command. The
  lasting trail is the `identity_link` records (`role = giver` with the former holder's `userID`, joined by `linkChangeId`), the claim's
  `reassignedAtUtc` + `receiptId`, and the Information log line (PCR identity).
- A receipt still pending or dead-lettered when the former holder is purged keeps `outbox[].playerId` = the holder (review r1 m6): the
  purge rewrites receipts whose own `playerId` is the purged player; finding other players' receipts by entry needs a new index. Relayed
  receipts expire (slice 019) and take the id with them (PCR platform §28).
- A provider's **first** login (no profile yet) reads the mapping key twice inside the login transaction: in the bundle with the
  profile (FR-050, `VerifyAnchorOnUpdate`) and again in the creation read (`[anchor, account keys]`, 010 R9). Returning logins read it
  once in the transaction (V-CB34). Left as is: one extra key read per new account (review r1 nit).
- Couchbase test isolation (pre-existing, not 028): `SampleHostFlavorTests` and `CouchbaseProvisioningTests` share one provisioned scope
  and its one `dataprotection/keyring` document. When a Staging host (random `StagingSecrets` master key, id `k1`) writes the first key,
  later hosts with another or no master key cannot decrypt it and every antiforgery call answers 500. It passes when a Development host
  writes the first key (the order of the 027 run). Follow-up: give each staging host of the shared scope the same master key, or reset
  the key ring between those tests.

## Hand-off to round close (T084)

**`docs/releases/v0.8.1.md` — 028 section (proposal):**

> **Identity take-over (slice 028).** The framework owns the "keep this account, take the Google account from the other one" flow:
> 409 `IDENTITY_CONFLICT` of `identity.link` carries a `conflict_ticket` (300 s, never extended); `POST /api/v1/identity/link-conflict` shows a game
> summary of the holder; `POST /api/v1/identity/link-take-over` (command `identity.take_over_link`, no credential, safe to resend) moves
> the identity in one transaction and marks the former holder for deletion (`Identity:LinkTakeOver:FormerHolder`). New codes 14007–14009.
> Commands may change one other player (`counterpartyTouches`, `ReassignClaimAsync`, `forPlayerId` outbox entries); game adapters get
> at-least-once outbox entries with `AdapterOutbox`; `IDefaultDisplayName` sets the starting name at login; errors gain `subject=target` and
> `retry=new_request` details honoured by the SDK. Fixed: FG-047 (a, b, d–k), FG-064 c, FG-054; FG-041 closed as a support procedure.
> Breaking: 028/BC-1..BC-7 (BC-7: no `actorId` on a record that names its own player). zh-pvp: delete the game take-over (items 1–13
> above).

**Round summary row:** written by T084 in `AgentMemories/features/improve-r3/00_summary.md` (row 028).
