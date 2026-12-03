# Feature Specification: SDK and TestKit fixes — section store events at login, login commit semantics per error code, public folder-name rule, commit measure and preview in the kit, interleaved snapshot reads on the local store (slice 022)

**Feature Branch**: `022-sdk-testkit` (from `021-ops-devtools` @ `05216ed`)

**Created**: 2026-12-03

**Status**: Draft

**Input**: Improvement round 2 (owner, 2026-12-02), friction log of `D:\mpsworkspace\deadgate-server` (zh-pvp): FG-033, FG-034,
FG-032, FG-035, FG-036, FG-031 — in that priority order (owner). Research with file:line: `research.md`.

## Scope note (verified on `022-sdk-testkit` @ `05216ed`, research 2026-12-03)

- SDK section store: `SectionStore.Set`/`Apply` raise `SectionChanged` per stored copy; `Clear()` (public) and `ClearExcept()`
  (internal) remove sections and marks **without any event** (`SectionStore.cs:200-222`). `GameServerClient.ApplyLogin`
  (`GameServerClient.cs:262-296`) clears (other player) or clears-except-unavailable (same player), then `Set`s each login
  section one by one, so handlers run while the login is half applied. Logout and a committed deletion call `ClearSections()`
  (`:241, :248, :315`). zh-pvp works around it with `PlayerReadModel.Load()` after every login (FG-033).
- Login commit semantics (server, R2): the identity mapping is written **outside** and **before** the profile transaction
  (`GuestLoginService.cs:87`, `ProviderLoginService.cs` via `ClaimStore`); the profile/epoch/creation commit is one transaction
  (`AccountWriter.cs:110-213`); after it the session write and the snapshot read can still fail (`LoginCompletion.cs:112-113`).
  So 409 `CONCURRENT_UPDATE` never committed the profile, 503 `COMMIT_UNKNOWN_RETRY` may have, and 500 `INTERNAL` /
  503 `REQUEST_TIMEOUT` may have. `docs/pcr/identity.md:224` ("Không ghi gì trong mọi trường hợp") is wrong for the last three.
- SDK login retry: `RetryMode.RejectedOnly` retries only `RATE_LIMITED` (`GameServerClient.cs:480`); `ErrorCodes` constants have
  no commit meaning and there is no `INTERNAL` constant (`GameServerError.cs:9-48`).
- Folder-name rule: `PersistentConfigCache.FolderNameProblem` is `internal` (`PersistentConfigCache.cs:204-218`); the Unity
  factories are compiled only in Unity (`#if UNITY_5_3_OR_NEWER`).
- Kit: `CommandContextDouble.CheckCommit` computes result/receipt/aggregate sizes but returns only violation lines
  (`CommandContextDouble.cs:297-347`, `AccountCreationCheck.cs:106-131`); the framework's own `ReceiptParityTests` parses
  the size out of the violation line (`ReceiptParityTests.cs:232, 258-267`). `Writes`/`Outbox`/`Claims` are the handler's
  buffer and are kept when the outcome is a rejection (`CommandContextDouble.cs:114-125, 220-247`); consumer guide §5.1
  (`consumer-guide.md:432-446`) teaches `context.Writes.ShouldBeEmpty()` for a rejection.
- Local store: `InMemoryDocumentStore.GetManyAsync` reads every key under one lock (`InMemoryDocumentStore.cs:322-331`);
  Couchbase reads the keys in parallel (`CouchbaseDocumentStore.cs:92-93`). Used by the snapshot/login read
  (`PlayerSnapshotReader.cs:116-117`) and the replay refresh (`CommandRunner.cs:484`). `StoreFaultInjector` has no read fault.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A read model kept by `SectionChanged` is right after every login, logout and deletion (Priority: P1) — FG-033

A game keeps parsed copies of sections, updated only from `SectionChanged`. After a same-player login (rolling deploy, session
error retry), another player's login, a logout or a deletion, its copies must equal the store without an extra "reload".

**Acceptance Scenarios**:

1. **Given** the store holds `wallet` and `chests` of player P, **When** P logs in again and the login carries `wallet` but not
   `chests` (and does not list `chests` as unavailable), **Then** `SectionChanged("chests")` is raised and `TryGet("chests")` is
   false inside the handler (FR-001).
2. **Given** the same store, **When** P logs in again and the login lists `chests` as unavailable, **Then**
   `SectionChanged("chests")` is raised once with the kept copy in the store (FR-002).
3. **Given** any login, **When** its first event is raised, **Then** the store already holds the whole login result (every
   section stored, every removal done, every mark set): a handler reading another section sees the new login (FR-003).
4. **Given** a logout, a committed account deletion, another player's login or a game call of `Sections.Clear()`, **Then** every
   removed section raises `SectionChanged`, every dropped mark raises `AvailabilityChanged`, and `SectionsReset` is raised once
   last (FR-004, FR-005).
5. **Given** a handler that throws, **Then** `HandlerFailed` gets the exception, the other handlers and the remaining events
   still run, and the store state is unchanged by the failure (FR-006).
6. **Given** zh-pvp's pattern (drop copies before login, `PlayerReadModel.Load()` right after it), **Then** it still ends
   with the same copies (FR-007).

### User Story 2 - A game knows whether a failed login (or request) may have committed (Priority: P1) — FG-034

**Acceptance Scenarios**:

1. **Given** any `GameServerException`, **When** the game reads `ex.Error.IsDefinitelyNotCommitted`, **Then** it is true only
   for codes whose server paths answer before or instead of any commit for that attempt (table in FR-012), false (unknown)
   otherwise, including codes the SDK does not know (FR-011, FR-012).
2. **Given** a guest login answered 409 `CONCURRENT_UPDATE`, **When** retries are left, **Then** the SDK retries it with the same
   bytes after `retry_after_ms`, and a first login that succeeds on retry still reports `IsNewPlayer = true` (FR-013).
3. **Given** a provider login answered 409, **Then** the SDK does not retry (single-use Play Games codes) and the XML doc says
   so (FR-013).
4. **Given** the server, **When** a login fails with `COMMIT_UNKNOWN_RETRY` after the commit, or with `INTERNAL` after the
   profile commit, **Then** tests show the profile was written (epoch + 1, creation) and the retry reports
   `IsNewPlayer = false`; for 409 and for `INTERNAL` of a failed transaction they show nothing written but the mapping (FR-010).
5. **Given** the docs, **Then** `pcr/identity.md`, `pcr/unity-sdk.md`, the consumer guide §9/§13.1 and the XML doc of every
   `ErrorCodes` constant state the same per-code commit meaning (FR-014).

### User Story 3 - The Editor validates the folder name with the SDK's own rule (Priority: P2) — FG-032

1. **Given** a name, **When** the game calls `PersistentConfigCache.FolderNameProblem(name)` /
   `PersistentPendingCommandStore.FolderNameProblem(name)` (or the Unity forwards `UnityConfigCache.NameProblem` /
   `UnityPendingCommandStore.NameProblem`), **Then** it gets null for a valid name, else exactly the message the matching
   factory puts in its `ArgumentException` (FR-020, FR-021).

### User Story 4 - A handler test reads the sizes the runner would store (Priority: P2) — FG-035

1. **Given** an OK outcome and the endpoint's result encoder, **When** the test calls
   `context.PreviewCommit(outcome, encodeResult)`, **Then** it gets `ResultBytes`, `ReceiptBytes` and the stored document size
   of every written aggregate, equal byte for byte to what the host stores for the same inputs (Dev commands included, with
   their `dev_command` entry) (FR-030, FR-032).
2. **Given** an account initializer double, **When** the test calls `PreviewAccountCreation()`, **Then** it gets the same
   measures for the creation (FR-031).
3. **Given** `ReceiptParityTests`, **Then** they read `ReceiptBytes` instead of parsing a violation line (FR-033).

### User Story 5 - A handler test asserts "a rejection commits nothing" correctly (Priority: P2) — FG-036

1. **Given** a handler that grants CASH (writes `wallet`) and then rejects, **When** the test calls
   `context.PreviewCommit(outcome)`, **Then** `Commits` is false and `Writes`, `Outbox`, `Claims` are empty, while
   `context.Writes` still shows the handler's buffer (FR-034, FR-035).
2. **Given** an OK outcome that breaks a commit rule (aggregate over `HardBytes`, result/receipt over limit, audit rule),
   **Then** `Commits` is false, `Violations` lists the runner lines, and the sizes are still reported (FR-034).
3. **Given** the consumer guide §5.1, **Then** the rejection example asserts on the preview and the text says what `Writes` is
   (FR-036).

### User Story 6 - A test reproduces a snapshot whose sections come from different commits (Priority: P3) — FG-031

1. **Given** a test host on the in-memory (or File) store, **When** the test registers
   `store.Faults.InterleaveNextGetMany(afterKeys, action)` and the next multi-key non-transactional read runs (snapshot,
   login, replay refresh), **Then** the first `afterKeys` keys are read, `action` runs (e.g. a command commits), the remaining
   keys are read after it, and the answer mixes the two states (FR-040, FR-041).
2. **Given** the docs, **Then** the environments guide §4.2, PCR platform §4 and §17, and the module-authoring/consumer test
   sections state that Local reads all keys of one snapshot atomically while Couchbase does not, and show the hook (FR-042).

### Edge Cases

- A section the login lists as unavailable that the store never held: nothing kept, no `SectionChanged` for it (only the
  mark's `AvailabilityChanged`).
- A section removed and stored again by the same login (another player's login carrying the same id): one `SectionChanged`,
  not two (net change per id).
- A handler that calls `Sections.Clear()` or a login during a batch: the nested operation raises its own batch at once; the
  outer batch continues with its remaining ids, and handlers always read the current store.
- A failed login (any exception) raises nothing and leaves the store as it was (it still holds the previous session's copies).
- `SESSION_REPLACED` clears the token but not the sections (unchanged; not a store change).
- `IsDefinitelyNotCommitted` describes **this attempt**: a retried `RequestAccountDeletionAsync` answered `ACCOUNT_DELETED`
  wrote nothing itself, but the deletion was committed by an earlier attempt (existing XML doc).
- Guest login retry of 409 with `retry_after_ms` above `MaxRetryAfter`: not retried, thrown (existing rule).
- `InterleaveNextGetMany` with fewer keys than `afterKeys`, or a transactional read: not consumed (stays queued).
- The interleaved `action` itself reads with `GetManyAsync`: it does not consume the same entry (dequeued before it runs).

## Requirements *(mandatory)*

### SDK section store (FG-033)

- **FR-001** Every change of a section's presence or content in `SectionStore` raises `SectionChanged(id)`, removal included
  (`TryGet` false, `Get` null in the handler). Applies to `Clear()`, the same-player and other-player login, logout and the
  deletion clear.
- **FR-002** A same-player login raises `SectionChanged` for every section it keeps because it is listed unavailable and present
  in the store (copy unchanged), in addition to the sections it carries (today: already raised).
- **FR-003** A login (and `Clear()`) is applied as one batch: all removals, stores and marks first, with no event; then
  `SectionChanged` per changed id (removed ids in ordinal order, then the login's sections in wire order, then kept ids in
  ordinal order; one event per id), then `AvailabilityChanged` per changed mark (T082 rule kept: only a changed mark raises),
  then `SectionsReset` once. `PlayerId`/token are already the new ones when the first event runs.
- **FR-004** `Clear()` raises `AvailabilityChanged` for every dropped mark (today: none, `SectionStore.cs:68`).
- **FR-005** New event `SectionStore.SectionsReset` (`Action<SectionStoreReset>`) raised once at the end of every `Clear()` and
  every login application, with `Removed` and `Kept` id lists and `PlayerChanged` (false only for a same-player login)
  **[DEFAULT: include; one hook for read models that reload as a whole, replacing zh-pvp's call after login]**. The new type lives
  in `SectionStore.cs` (no new package file, no `.meta`).
- **FR-006** Handler exceptions: unchanged rule (`Raise` catches per handler, `HandlerFailed`); a failing handler never stops
  the batch. Events are computed before the first handler runs.
- **FR-007** Compatibility test that reproduces zh-pvp's pattern (drop before login, `Load()` after) and a pure
  `SectionChanged` read model; both equal the store after: same-player login with removed and kept sections, other-player
  login, logout, deletion.
- **FR-008** Docs: XML doc of `SectionStore` (class, `SectionChanged`, `AvailabilityChanged`, `SectionsReset`, `Clear`),
  `LoginGuestAsync`, `LoginWithProviderAsync`, `LogoutAsync`, `RequestAccountDeletionAsync`; consumer guide §10.5 example (add
  the `Absent` case) and §13.1/§13.3; `pcr/unity-sdk.md` new subsection "Sự kiện của section store" and the §"Section không
  đọc được" sentence "`Clear()` xoá mọi dấu".

### Login commit semantics (FG-034)

- **FR-010** Server tests pin the commit state per login code (guest login, in-memory store): 409 from an expired transaction
  (repeated `ConflictOnce` past `ExpirationSeconds`) and from 3 lost races → profile and session unchanged, a retry of a first
  login reports `IsNewPlayer = true`; 503 `COMMIT_UNKNOWN_RETRY` with `AmbiguousAfterCommit` → profile created / epoch + 1, the
  retry reports `false`; 500 `INTERNAL` with `FailBeforeCommit` → nothing; 500 `INTERNAL` after the profile commit (new internal
  test seam `LoginCompletion.AfterProfileWritten`, like `AfterMappingRead`) → epoch + 1. No server behaviour change.
- **FR-011** SDK `GameServerError.IsDefinitelyNotCommitted` (bool) and `ErrorCodes.IsDefinitelyNotCommitted(string code)`:
  true = the server answered this attempt before or instead of any commit for it (it may still have written an idempotent
  identity mapping, which a retry reuses); false = unknown.
- **FR-012** Not committed (allow-list): `BAD_REQUEST`, `UNAUTHENTICATED`, `FORBIDDEN`, `NOT_FOUND`, `METHOD_NOT_ALLOWED`,
  `PAYLOAD_TOO_LARGE`, `UNSUPPORTED_MEDIA_TYPE`, `RATE_LIMITED`, `MAINTENANCE`, `UPDATE_REQUIRED`,
  `IDEMPOTENCY_PAYLOAD_MISMATCH`, `CONCURRENT_UPDATE`, `ACCOUNT_SUSPENDED`, `ACCOUNT_DELETED`, `SESSION_REPLACED`,
  `IDENTITY_CONFLICT`, `SWITCH_ACCOUNT`, `CSRF_FAILED`, `IDENTITY_PROOF_INVALID`, `PROVIDER_UNAVAILABLE`,
  `AGGREGATE_VERSION_AHEAD`, `AGGREGATE_UNREADABLE`, and IAP `STORE_UNAVAILABLE` **[VERIFY in T024: thrown by receipt
  verification before the runner]**. Unknown: `COMMIT_UNKNOWN_RETRY`, `INTERNAL`, `REQUEST_TIMEOUT`, `NETWORK_ERROR`, `INVALID_RESPONSE`
  and every other code. Each allow-listed code is backed by its throw sites (research R2/R3); a guard test fails when a code of
  `CoreErrorCodes` or a non-200 code of a framework module (Identity, Iap, Economy, Gm) is in neither list.
- **FR-013** Guest login retries `CONCURRENT_UPDATE` like `RATE_LIMITED` (same bytes, `retry_after_ms`, `MaxRetries`,
  `MaxRetryAfter`) **[DEFAULT: yes — the server answered, so no late duplicate can revoke the kept session; nothing was
  written]**. Provider login keeps `RATE_LIMITED` only. No other code is auto-retried for login.
- **FR-014** Docs: XML doc on every `ErrorCodes` constant (HTTP status, retryable, commit meaning; login specifics for
  `CONCURRENT_UPDATE`, `COMMIT_UNKNOWN_RETRY`, `INTERNAL`, `REQUEST_TIMEOUT`); new constants `Internal`, `Forbidden`, `NotFound`,
  `MethodNotAllowed`, `PayloadTooLarge`, `UnsupportedMediaType`, `IdempotencyPayloadMismatch`; `pcr/identity.md:224` rewritten
  as a per-code table (mapping outside the transaction stated); `pcr/unity-sdk.md` Login + Retry; consumer guide §9 (commit
  column) and §13.1 (which failures keep `is_new_player` on retry). `docs/releases/v0.7.0.md` is not edited; the correction is in
  the release-notes draft.
- **FR-015** FG-034 part (1) — keeping `is_new_player` until acknowledged — is **out of scope** (research R4).

### SDK folder-name rule (FG-032)

- **FR-020** `public static string? PersistentConfigCache.FolderNameProblem(string name)` (was internal; message unchanged) and
  `public static string? PersistentPendingCommandStore.FolderNameProblem(string name)` (pending-store message); the two-argument
  overload stays internal. `public const int MaxFolderNameLength = 64` on `PersistentConfigCache`.
- **FR-021** Unity forwards `UnityConfigCache.NameProblem(string)` and `UnityPendingCommandStore.NameProblem(string)`; both
  factories build their `ArgumentException` from the same calls (source test, the files are Unity-only).
- **FR-022** Docs: XML doc of both factories' parameter points to the methods; consumer guide §12 cache paragraph and §13.5;
  `pcr/unity-sdk.md` cache and pending sections.

### Kit commit preview (FG-035, FG-036)

- **FR-030** `CommitPreview CommandContextDouble.PreviewCommit(ICommandOutcome outcome)` and
  `PreviewCommit(ICommandOutcome outcome, Func<object, byte[]> encodeResult)`. `CommitPreview`: `Commits` (outcome OK and no
  violation), `Violations` (= `CheckCommit` of the same overload), `Writes`/`Outbox`/`Claims` (what the runner would commit:
  empty unless `Commits`; `Outbox` includes the `dev_command` entry of a Dev command), `ResultBytes` and `ReceiptBytes` (null
  without the encoder or for a rejection), `Aggregates` (`AggregateId`, `DocumentBytes`, `WarnBytes`, `HardBytes` of every
  written aggregate, Touches order; empty for a rejection).
- **FR-031** `CommitPreview CommandContextDouble.PreviewAccountCreation()` on an initializer double: same shape, result empty,
  `ReceiptBytes` null when the run creates no receipt; `Violations` = `CheckAccountCreation()`.
- **FR-032** Measures come from the code that computes today's checks (one path: `CheckCommit`/`CheckAccountCreation` are
  rewritten on top of the preview); the double's own `Outbox` is never changed by a preview (021 review r2 m2).
- **FR-033** `ReceiptParityTests` read `ReceiptBytes` for every case (shop buy, battle end, creation, starting-gold creation,
  Dev command, longer config version); one test keeps the line parse and asserts it equals `ReceiptBytes`.
- **FR-034** A rejected outcome: `Commits` false, all lists empty, no sizes. An OK outcome with violations: `Commits` false,
  lists empty, sizes present.
- **FR-035** XML doc of `Writes`, `Written<T>`, `Outbox`, `Claims`: "the handler's buffer for this attempt; the runner commits it
  only for an OK outcome without violations — use `PreviewCommit`".
- **FR-036** Consumer guide §5.1 (table + rejection example), §13.2 and §13.4 measure text use the preview; the ConsumerFixture
  `SaveNoteHandlerTests` rejection test asserts on the preview; TestKit internal-type allow-list updated if needed.

### Local store interleaved reads (FG-031)

- **FR-040** `StoreFaultInjector.InterleaveNextGetMany(int afterKeys, Func<Task> action, string? collection = null)`: one-shot
  entries consumed in order by the next non-transactional `GetManyAsync` of more than `afterKeys` keys (and, when `collection`
  is set, whose keys include that collection). The store reads the first `afterKeys` keys under the lock, releases it, awaits
  `action`, then reads the rest under the lock. `Pending` counts them; `Clear()` drops them.
- **FR-041** Transactional reads (`Attempt.GetManyAsync`) and `GetAsync` never consume an entry; behaviour without an entry is
  unchanged (atomic multi-key read). File store: same (it is the in-memory store).
- **FR-042** Docs: environments guide §4.2 new row (multi-key reads), PCR platform §4 (Local vs Couchbase) and §17 local store
  row, module-authoring test section, consumer guide §5 (one example), `pcr/unity-sdk.md` (the client must not assume
  cross-section consistency of a snapshot; `Set` never goes back in time).

### Release

- **FR-060** Release-notes draft: breaking changes with zh-pvp migration (below), FG-034 correction of `v0.7.0` BC-10 text,
  sizes unchanged (no wire, proto, route or document change).

## Breaking Changes

| Id | Change | Who notices | zh-pvp migration |
| --- | --- | --- | --- |
| BC-1 | `SectionChanged` is raised for removed sections (`Get` returns null, `TryGet` false) and for kept sections at a same-player login; `Clear()` raises `SectionChanged` and `AvailabilityChanged` | handlers that assume a section is present | `PlayerReadModel` handlers: treat a null `Get` as "no copy" (guard any `!`); `Load()` after login keeps working and may be replaced by `SectionsReset` (optional, later) |
| BC-2 | Login events are raised after the whole login is stored, all `SectionChanged` before all `AvailabilityChanged` (was: interleaved per section) | handlers that relied on the per-section order | none known; re-run the client boot/RETRY flow (`OnlineSessionGuard`) |
| BC-3 | Guest login retries `CONCURRENT_UPDATE` before throwing (up to `MaxRetries`) | games that counted 409 popups | none; the RETRY popup still covers the exhausted case. Optional: use `IsDefinitelyNotCommitted` in `OnlineSession` to auto-retry |
| BC-4 | Doc contract: login `INTERNAL` / `REQUEST_TIMEOUT` / `COMMIT_UNKNOWN_RETRY` may have committed (was "nothing written") | games that relied on the old sentence | none in code; `is_new_player` may be lost after these three (already designed for) |

Additive (no break): `IsDefinitelyNotCommitted`, new `ErrorCodes` constants, public folder-name rule, `PreviewCommit` /
`PreviewAccountCreation`, `InterleaveNextGetMany`. zh-pvp can delete `tests/ZhPvp.Tests/Support/CommitSizes.cs` (FG-035
marker), its Editor copy of the folder rule (FG-032) and switch `ChestHandlerTests` to the preview (FG-036).

## Success Criteria

- **SC-001** A pure `SectionChanged` read model equals the store after each of: same-player login (removed + kept + carried),
  other-player login, logout, deletion (test, US1).
- **SC-002** Login commit table pinned by server tests (5 cases) and SDK tests (helper over the whole allow-list, guest 409
  retry → `IsNewPlayer = true`).
- **SC-003** `PreviewCommit(...).ReceiptBytes` equals the stored receipt size in all 6 parity cases; no framework test parses a
  size from a violation line except the one cross-check.
- **SC-004** An in-memory test reproduces a snapshot with `wallet` at the new revision and another section at the old one.
- **SC-005** Build 0 warnings; full suite green on in-memory and File; Couchbase joins the round gate.

## Assumptions

- [DEFAULT] `SectionsReset` included (FR-005); event order of FR-003.
- [DEFAULT] Guest-only auto-retry of 409 (FR-013).
- [DEFAULT] `PreviewCommit` (one API for FG-035 and FG-036) instead of separate `MeasureCommit` + `CommittedWrites`.
- [DEFAULT] No server behaviour change for FG-034: post-commit login failures keep `INTERNAL` (classified unknown).
- Unity package version and `GameServerFrameworkVersion` stay `0.7.0` (round-close step).
- No Couchbase here: Couchbase claims (expired transaction = not committed; parallel reads) are code/doc-derived and join the
  round gate.

## Out of Scope

`is_new_player` kept until acknowledged (FG-034 part 1, research R4); cross-aggregate consistent snapshots on Couchbase; a
persistent "read keys separately" store mode; Couchbase transaction read-set validation; auto-resend of pending commands;
server changes to the login error codes.
