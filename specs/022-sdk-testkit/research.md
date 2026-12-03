# Research: 022 sdk-testkit

Read on `022-sdk-testkit` @ `05216ed` (2026-12-03). Paths are relative to the framework root; the SDK package root is
`sdk/unity/com.gameserver.client/` (abbreviated `pkg/`). Friction log entries: `D:\mpsworkspace\deadgate-server\docs\
framework-feedback\FRICTION_LOG.md` FG-031 (l. 616), FG-032 (630), FG-033 (644), FG-034 (658), FG-035 (672), FG-036 (686).

## R1 — Section store events at login (FG-033, FR-001..FR-008)

**Facts.**

- `SectionStore` (`pkg/Runtime/Core/SectionStore.cs`): `SectionChanged` is raised only by `Store` (`:261-265`), which `Set`
  (`:161-169`, stores when `rev >=` current, so an identical re-store also raises) and `Apply` (`:175-198`) call.
  `AvailabilityChanged` by `MarkAvailable` (`:253-259`) and `MarkUnavailable` (`:240-251`, only for a new or changed code).
  `Clear()` is **public** and silent (`:200-205`; doc "no events", and `:68` "not raised by Clear"); `ClearExcept` is internal
  and silent (`:207-222`); `DropMarksExcept` raises per dropped mark (`:228-237`). `Raise` catches per handler and reports
  through `HandlerFailed` (`:267-287`); `GameServerClient` forwards it (`GameServerClient.cs:122`).
- `GameServerClient.ApplyLogin` (`GameServerClient.cs:262-296`): token + player id set first (`:269-270`); same player →
  `ClearExcept(keep)` (`:275-278`), other player → `ClearSections()` (`:281`, `:299-303`); then `Set` per login section in wire
  order (`:285-288`) — each raises at once, so a handler runs while later sections are still the old ones or missing — then
  `DropMarksExcept(keep)` and `MarkUnavailable` (`:291-292`). Other clears: deletion committed (`:241`, `:248`), logout
  (`:315`). `RefreshSectionsAsync` and command updates never remove (`:318-336`, `GameServerClient.PendingCommands.cs:171`).
- Consequences (FG-033): (1) a section dropped by a login raises nothing; (2) a section kept at a same-player login (listed
  unavailable) raises nothing. Docs say only which sections are kept (`consumer-guide.md:1655-1663`,
  `docs/pcr/unity-sdk.md:274-284`); the `SectionChanged` example (`consumer-guide.md:965-972`) implies the event is enough.
- Tests that pin today's order: `UnavailableSectionTests.cs:62` (same-player keep / other-player clear), `:106` (T082 M2:
  availability only for a changed mark), `:153`/`:171` (mark dropped after the copy is stored); `ClientReviewTests.cs:62`
  (throwing `SectionChanged` handler). No test or sample relies on `Clear()` being silent; the sample client does not
  subscribe to `SectionChanged`.

**Options.**

| Option | For | Against |
| --- | --- | --- |
| A. `SectionChanged` for removed + kept (invariant: every change raises) | one handler is enough; read `TryGet` | handlers that assume presence see null (BC-1) |
| B. Separate `SectionRemoved` / `Cleared` event only | no change for existing handlers | two events to wire; a read model that misses it still goes stale — the failure mode of FG-033 |
| C. Contract only ("re-read the store after every login") | no code | keeps the trap; every game repeats zh-pvp's `Load()` |

**Decision.** A as the invariant, plus a batch rule and one summary event:

1. Apply the whole login (or `Clear`) silently, then raise: `SectionChanged` per changed id (removed ordinal, then carried in
   wire order, then kept ordinal; once per id), then `AvailabilityChanged` per changed mark, then `SectionsReset` once.
   Stronger than T082 M1 (an availability handler still reads the new copy) and removes the half-applied window.
2. `SectionsReset(SectionStoreReset)` with `Removed`, `Kept`, `PlayerChanged`: the hook for whole-model read models (zh-pvp's
   `Load()`), so they need no call from the session code.
3. `Clear()` raises too (removals + dropped marks + reset). The game-visible doc of `Clear` changes; listed as BC-1.

zh-pvp compatibility (FR-007): `PlayerReadModel` drops its copies before login and calls `Load()` after
`LoginGuestAsync` returns; the new events run inside the call, before `Load()`, so `Load()` still overwrites with the store.
Only a handler that dereferences a null `Get` breaks — the exception is caught (`HandlerFailed`), the model is then fixed by
`Load()`, so even an unguarded handler does not leave stale data; the migration note asks for the guard anyway.

**Traps.** C# 9 / netstandard2.1 without `IsExternalInit`: the event args type is a class with a constructor and get-only
properties (like `UnavailableSectionState`, `SectionStore.cs:30-44`), no record / `init`. A new `.cs` in the package needs a
`.meta` (`UnityPackageMetaTests`): keep the type in `SectionStore.cs`. Re-entrancy: compute the event list before the first
handler runs; a nested `Clear`/login raises its own batch.

## R2 — Can a failed login have committed? (FG-034 part 2, FR-010)

Login = `GuestLoginService.LoginAsync` / `ProviderLoginService.LoginAsync` → `LoginCompletion.CompleteAsync`.
Route envelope: `AsPublicPlayerEndpoint` = gate + Player timeout (`gs-player`) + command limiter
(`src/GameServer.Platform.Web/Routing/ApiModules.cs:68-75`; endpoint `IdentityModule.cs:124-133`).

Write points, in order:

| # | Step | Code | Transactional |
| --- | --- | --- | --- |
| W1 | identity mapping insert (guest; first login only) | `GuestLoginService.cs:76-94` (`InsertAsync`, outside any transaction) | no (KV insert) |
| W1' | identity mapping claim (provider; first login only) | `ProviderLoginService.cs` `CreateMappingAsync` → `ClaimStore.InsertOrGetAsync` (`Persistence/ClaimStore.cs:25-56`) | own transaction |
| W2 | profile: epoch + 1 (and, first login, creation + initializers + receipt) | `LoginCompletion.cs:108` → `AccountWriter.WriteLoginAsync` (`Commands/AccountWriter.cs:110-163`, attempt `:216-242`) | one transaction |
| W3 | session document | `LoginCompletion.cs:112` → `SessionService.CreateAsync` (`SessionService.cs:97-133`, KV insert/replace, token-aware reads) | no |
| R | snapshot read | `LoginCompletion.cs:113` → `PlayerSnapshotReader.ReadAvailableAsync` (`PlayerSnapshotReader.cs:72-76`, broken aggregates listed, store exceptions propagate) | read |

Where each code comes from:

| Code | Thrown at | W2 committed? |
| --- | --- | --- |
| `RATE_LIMITED` | limiter `OnRejected` (`GameServerBuilder.cs:361-363`), `LoginRateLimits` (`LoginCompletion.cs:44-60`), per-localId (`GuestLoginService.cs:60-63`) — before W1 | no |
| `BAD_REQUEST`, `UNAUTHENTICATED`, `IDENTITY_PROOF_INVALID`, `PROVIDER_UNAVAILABLE` | before W1 or right after the mapping read (`GuestLoginService.cs:55-58, 97-103`) | no |
| `ACCOUNT_SUSPENDED` / `ACCOUNT_DELETED` / `SWITCH_ACCOUNT` | before W2 (`LoginCompletion.cs:100-105`), or inside the W2 attempt (late check `:136-139`, anchor missing `:151-156`) → rolled back | no |
| `AGGREGATE_VERSION_AHEAD` / `AGGREGATE_UNREADABLE` (profile) | `ProfileCache.ReadFreshAsync` before W2, or `serializer.Load` inside the attempt (`AccountWriter.cs:233`) → rolled back. The post-commit snapshot lists instead of throwing (`PlayerSnapshotReader.cs:86-102`) | no |
| `CONCURRENT_UPDATE` (409) | W2 expired (`AccountWriter.cs:188-200`), W2 lost 3 race rounds (`:149-161`), guest mapping vanished (`GuestLoginService.cs:93-94`), W1' race/expired (`ClaimStore.cs:48-55`) | **no** (W1 may exist; idempotent) |
| `COMMIT_UNKNOWN_RETRY` (503) | W2 ambiguous (`AccountWriter.cs:175-187`) | **unknown** (the local store fakes both: `InMemoryDocumentStore.cs:214-215, 233-236`) |
| `INTERNAL` (500) | W2 failed (`AccountWriter.cs:201-205`, no commit); initializer failed (`:137-141`, no commit); **after W2**: W3 `InvalidOperationException` (`SessionService.cs:131-132`), a store exception in W3 or R (unhandled → `ExceptionMiddleware.cs:57-61`); W1' ambiguous/failed (`ClaimStore` does not catch them) | **unknown** |
| `REQUEST_TIMEOUT` (503) | Player timeout policy (`GameServerBuilder.cs:367-372`). W2 ignores the request token (`AccountWriter.cs:123-124`, transaction without token); W3 and R take it (`LoginCompletion.cs:112-113`), so a timeout during or after W2 answers 503 with W2 committed | **unknown** |
| no answer (`NETWORK_ERROR`), `INVALID_RESPONSE` | — | unknown |

**Findings.** `docs/pcr/identity.md:224` ("Không ghi gì trong mọi trường hợp") is wrong for `COMMIT_UNKNOWN_RETRY` (its own
name says so), for `INTERNAL` after W2 and for `REQUEST_TIMEOUT`, and it ignores W1 (written for every first login before
W2, whatever the outcome). Correct for 409. The SDK says nothing (`GameServerError.cs:18-19`); `consumer-guide.md:1526-1528`
and `docs/releases/v0.7.0.md:178` (released, not edited) only say "retry".

**Effect on `is_new_player`.** 409 (and every "no" row): W2 not committed → the retry creates the player and answers `true`.
`COMMIT_UNKNOWN_RETRY` / `INTERNAL` after W2 / `REQUEST_TIMEOUT`: the creation may be committed → the retry answers `false`.

**Couchbase note (gate).** `CbTransactionExpired` → `TransactionConflictExpiredException` (`CouchbaseDocumentStore.cs:75-78`):
Couchbase documents an expired transaction as not having reached its commit point (an expiry after it is reported as
ambiguous or as success with unstaging pending). Code-derived; joins the round gate (T062), not testable here.

**Tests today.** `AccountCreationTests.cs:130-147` covers `FailBeforeCommit` (500, nothing) and `AmbiguousBeforeCommit` (503,
nothing); `AccountWriterTests.cs:174-175` the writer mapping. Missing: `AmbiguousAfterCommit` (503 with W2 committed), an
expired W2 (409), `INTERNAL` after W2 (needs a seam after W2 — `AfterMappingRead` at `LoginCompletion.cs:86, 93-96` is the
pattern). `REQUEST_TIMEOUT` after W2 is not reproducible in-memory (the in-memory reads ignore the token, the login finishes
with 200) — classified by code reading only.

## R3 — SDK retry and the per-code classification (FG-034, FR-011..FR-014)

- Login uses `RetryMode.RejectedOnly` (`GameServerClient.cs:130-135`; calls `:195`, `:210`): no retry without an answer
  (`:438-447`), only `RATE_LIMITED` when answered (`:480`). Reason (review M1): login is not deduplicated and revokes older
  sessions, so a late duplicate of a lost attempt could revoke the session the client keeps. An **answered** 409 has no late
  duplicate and W2 did not commit → retrying it is as safe as `RATE_LIMITED`. Provider login: the proof was already verified
  (`ProviderLoginService.cs:42-52`); a Play Games code is single use (`GameServerClient.cs:204-205`), so a retry would answer
  `IDENTITY_PROOF_INVALID` — no auto-retry there.
- Commands (for the same classification): runner `CONCURRENT_UPDATE` = expired or 3 lost races (`CommandRunner.cs:120, 236-240`),
  `COMMIT_UNKNOWN_RETRY` (`:231-235`), `INTERNAL` = failed transaction (`:241-244`) or anything unhandled, possibly after the
  commit. Commands are deduplicated by request id, so their retry is always safe; the helper is informative for them.
- Allow-list rule: "not committed" only for codes whose throw sites are all before or inside a rolled-back attempt; every
  other code (incl. codes a newer server adds) is unknown. Non-200 module codes on player routes: Identity
  `IDENTITY_PROOF_INVALID`, `PROVIDER_UNAVAILABLE` (`ProfileCommands.cs:31-37`); IAP `STORE_UNAVAILABLE`
  (`IapModel.cs:68`, thrown by receipt verifiers `GooglePlayReceiptVerifier.cs:59`, `FakeStoreReceiptVerifier.cs:22` —
  **VERIFY** in T024 that verification runs before the runner); GM-only codes (`STAFF_*`, `DELETION_*`, `CSRF_FAILED`) never
  reach the SDK but are classified for the guard. `SdkPublicApiTests` only refuses removals (additions free).
- `ErrorCodes` has no `INTERNAL`, `FORBIDDEN`, `NOT_FOUND`, `METHOD_NOT_ALLOWED`, `PAYLOAD_TOO_LARGE`,
  `UNSUPPORTED_MEDIA_TYPE`, `IDEMPOTENCY_PAYLOAD_MISMATCH` constants (`GameServerError.cs:9-48`; server
  `CoreErrorCodes.cs:8-50`).

## R4 — Keep `is_new_player` until acknowledged? (FG-034 part 1, FR-015)

Cost: a persisted marker on `profile` (`ProfileState`, `src/GameServer.Modules.Identity/ProfileState.cs:9-21`, Identity
module), a new ack command + route + WireGen regen, a semantic change of `LoginResponse.is_new_player` (field 8) that diverges
from analytics `isNewUser` (`LoginCompletion.cs:118`, which must stay "created by this login"), SDK API, docs, zh-pvp change.
Benefit: only covers a lost first response / crash before use, which the guide already tells games to design for
(`consumer-guide.md:1486-1493`, onboarding in game state) and which zh-pvp handles (P2 does not use the flag). R2 also shrinks
the gap: after a 409 the flag survives the retry. **Decision:** out of scope; docs list which failures keep it.

## R5 — Folder-name rule (FG-032, FR-020..FR-022)

`PersistentConfigCache.FolderNameProblem(string)` and `(string, string)` are internal (`pkg/Runtime/Core/
PersistentConfigCache.cs:197-218`); `IsValidFolderName`/`IsWindowsDeviceName` private (`:220-253`); `MaxFolderNameLength`
private const (`:27`). Callers: `UnityConfigCache.Create` (`pkg/Runtime/Unity/UnityConfigCache.cs:31-35`, message kind
"config cache") and `UnityPendingCommandStore.Create` (`UnityPendingCommandStore.cs:32-36`, kind "pending command store").
Both Unity files are under `#if UNITY_5_3_OR_NEWER` (not compiled by `sdk/GameServer.Client`), so the public rule must live on
Core types: `PersistentConfigCache` and `PersistentPendingCommandStore` (`pkg/Runtime/Core/PendingCommandStore.cs:129`).
Tests: `tests/GameServer.Client.Tests/ConfigCacheNameTests.cs:43-68` (via `InternalsVisibleTo`, `AssemblyInfo.cs:4`).

## R6 — Kit measure and committed view (FG-035, FG-036, FR-030..FR-036)

- `CheckCommit(outcome, resultBytes)` (`src/GameServer.TestKit/CommandContextDouble.cs:309-347`): returns `[]` for a rejection
  (`:313-316`); computes `CheckResultSize` from `bytes.Length` (`:322`), per written aggregate `CommitRules.CheckAggregateSize`
  (which builds the document and measures it, `src/GameServer.Platform/Commands/CommitRules.cs:85-111` — size not returned),
  and the receipt via `MeasureReceipt` (`AccountCreationCheck.cs:139-167`, runner's `ReceiptBuilder` + `ReceiptDocument.SizeOf`)
  with the Dev `dev_command` entry on a copy (`CommandContextDouble.cs:333-340`, 021 review r2 m2). Only violation lines leave.
- `CheckAccountCreation()` (`AccountCreationCheck.cs:106-131`): same pattern, receipt only when something was written/claimed/
  queued (`:125-129`).
- `ReceiptParityTests` (`tests/GameServer.Platform.Web.Tests/ReceiptParityTests.cs`): forces `ReceiptMaxBytes = 1` (`:232`)
  and parses the number out of the line (`MeasuredBytes`, `:258-267`) in all six cases (`:36-175`).
- `Writes` = handler buffer (`CommandContextDouble.cs:114-119, 220-247`): a `Set` before a later `Reject` stays. The runner
  throws `CommandRejectedException` inside the attempt → rollback, nothing staged (`CommandRunner.cs:212-229`). Guide §5.1
  (`consumer-guide.md:384-446`) says "`Writes` holds what the runner would write" and shows `context.Writes.ShouldBeEmpty()`
  for a rejection — true in the fixture only because `SaveNoteHandler` rejects before writing.
- TestKit may use only allow-listed Platform internals (`tests/GameServer.Architecture.Tests/TestKitArchitectureTests.cs:30-70`;
  `CommitRules`, `ReceiptBuilder`, `ReceiptInputs`, `CommitViolation` are there). A size helper must stay inside `CommitRules`
  (e.g. `AggregateDocumentBytes(before, json, now)`), not call `AggregateDocumentSerializer.BuildDocument` from the kit.
- 020 consistency: `QueryCheck.RunAsync` returns a report record (`QueryCheck.cs:19-28`); `CommitPreview` follows that shape
  (record, `Commits` like `IsOk`, `Violations`).

**Decision.** One `PreviewCommit` API answers both entries; `CheckCommit`/`CheckAccountCreation` become thin wrappers over it
(one measuring path, so parity holds by construction). Alternative (`MeasureCommit` + `CommittedWrites(outcome)`) rejected:
two calls compute the same state, and `CommittedWrites(outcome)` without the encoder could not see result/receipt violations.

## R7 — Interleaved multi-key reads (FG-031, FR-040..FR-042)

- In-memory: `GetManyAsync` reads every key under `_lock` (`src/GameServer.Platform.LocalStore/InMemoryDocumentStore.cs:322-331`);
  the transactional `Attempt.GetManyAsync` is separate (`:654-660`). File store = an `InMemoryDocumentStore` loaded from the
  folder (`FileStore/FileDocumentStore.cs:11, 36-40`).
- Couchbase: `Task.WhenAll` of KV gets (`src/GameServer.Platform.Couchbase/CouchbaseDocumentStore.cs:92-93`), each document
  consistent at its own CAS; contract "concurrently" (`Persistence/DocumentStore.cs:60`), snapshot doc "no cross-aggregate
  consistency" (`PlayerSnapshotReader.cs:10-13`, PCR platform §4 `docs/pcr/platform.md:96-100`).
- Non-transactional multi-key readers: snapshot + login (`PlayerSnapshotReader.cs:116-117`), replay refresh
  (`CommandRunner.cs:484-486`), account purge (`Privacy/AccountPurgeService.cs:228`). Tests reach the store as
  `TestHost.Store.Faults` (`src/GameServer.TestKit/TestHost.cs:47`; 16 test files enqueue faults).
- `StoreFaultInjector` (`src/GameServer.Platform.LocalStore/StoreFaultInjector.cs:3-90`): transaction faults only, plus
  `Unavailable`.
- SDK effect of a skewed snapshot: `Set` never moves back (`SectionStore.cs:161-169`); a later command update overwrites.

**Decision.** A deterministic one-shot hook (`InterleaveNextGetMany(afterKeys, action, collection)`) instead of a global
"read keys separately" mode: a test can place the commit exactly between two keys; no timing. Docs state the difference in the
places a game reads about the local store and snapshots.

## R8 — Cross-cutting traps

- New SDK members only (no removal) → `SdkPublicApiTests` passes without a baseline update; the TestKit has no public-API
  snapshot but has the internal-type allow-list (R6).
- No WireGen regeneration: no route, proto or section change (`ErrorCodes` is hand-written, `GameServerError.cs:9`).
- `UnityPackageMetaTests` (`tests/GameServer.Architecture.Tests/UnityPackageMetaTests.cs`): no new package file planned.
- Couchbase-only facts (R2 expiry semantic, R7 parallel reads) → round gate task; no Couchbase on this machine.
- Test commands: `DOTNET_ROOT=$HOME/.dotnet10` (bash); suite on in-memory and File (`TestStores.Default`, `TestStores.cs:25`).
