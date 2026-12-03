# Tasks: 022 sdk-testkit

Spec: `spec.md`; research with file:line: `research.md`. Owner order: FG-033, FG-034, FG-032, FG-035, FG-036, FG-031.
Phases 1–2 are sequential (both touch `GameServerClient.cs`); phases 3, 4 and 5 touch disjoint files and may run in parallel
after phase 2. Each phase ends with a commit and a green run of the projects it touches (checkpoint). Tests:
`DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File (`TestStores`).

## Phase 0 — Baseline

- [x] T001 Record the baseline: `--no-incremental` Release build 0 warnings; full suite totals on in-memory and File (021 end:
  3370 / 3237 passed / 133 skipped). Done when: numbers written under this task.
  — `597c117`: build 0 warnings / 0 errors; in-memory 3370 / 3237 passed / 133 skipped; File 3370 / 3237 / 133 (first run each).

## Phase 1 — Section store events (US1, FG-033)

- [x] T010 `SectionStore` batch apply: an internal entry point that applies a login (sections, unavailable list, same player or
  not) or a clear with no event, computes the net change per id (removed, carried, kept-and-present) and the changed marks,
  then raises `SectionChanged` (removed ordinal → carried wire order → kept ordinal, once per id), `AvailabilityChanged`,
  `SectionsReset` (FR-001..FR-003). `ClearExcept`/`DropMarksExcept` folded in or removed. Done when: the store has one code
  path for login/clear and no event is raised before the last mutation (test T014-c).
  — internal `SectionStore.ApplyLogin(sections, unavailable, samePlayer)` and `Clear()` share one private `ApplyBatch` (mutate,
  compute, raise); `ClearExcept`/`DropMarksExcept` removed. Changed marks are raised in ordinal order (removed and added marks
  merged; the spec fixes no order between them). A carried section older than a kept copy is not stored (rule of `Set`) and is
  reported as kept.
- [x] T011 `Clear()` (public) uses the batch: `SectionChanged` per removed id, `AvailabilityChanged` per dropped mark,
  `SectionsReset` (FR-001, FR-004). Done when: T014-d green.
  — an empty store still raises the reset. Deviation: `UnavailableSectionTests.The_store_marks_…` asserted "Clear raises nothing"
  (5 events); now 6 (the dropped mark) — the FR-004 change itself, not a T082 test.
- [x] T012 `SectionStoreReset` (class, ctor + get-only `Removed`, `Kept`, `PlayerChanged`; C# 9, no record/`init`) and event
  `SectionsReset`, both in `SectionStore.cs` (no new package file) (FR-005). Done when: `UnityPackageMetaTests` and
  `SdkPublicApiTests` green.
  — `SectionStoreReset(IReadOnlyList<string> removed, IReadOnlyList<string> kept, bool playerChanged)`; `Raise<T>` generic.
- [x] T013 `GameServerClient.ApplyLogin` and `ClearSections()` (logout, deletion) call the batch; token and player id set before
  it (FR-003). Done when: existing `UnavailableSectionTests` (T082 M1/M2) and `ClientReviewTests` green unchanged.
  — `ClearSections()` forgets the player id before clearing; logout and deletion clear the session first (unchanged).
- [x] T014 Tests (`tests/GameServer.Client.Tests/SectionStoreEventTests.cs`, new): (a) same-player login drops a section →
  one `SectionChanged`, `TryGet` false in the handler; (b) kept unavailable section → one `SectionChanged` with the old copy;
  a listed section never held → none; (c) every handler of a login sees the complete login (a handler of the first event reads
  the last section and the marks); (d) logout, deletion, other-player login, `Clear()` → removals + dropped marks + one
  `SectionsReset` with the right lists; (e) throwing handler → `HandlerFailed`, other handlers and later events still run;
  (f) failed login (409 after retries, `NETWORK_ERROR`) → no event, store unchanged; (g) re-entrant `Clear()` from a handler;
  (h) FR-007: pure-event read model and zh-pvp pattern (drop before login, `Load()` after) both equal the store after every
  case of (a)–(d) (SC-001).
  — 12 tests: (a)–(e), (g) and the back-in-time rule on the store (`ApplyLogin` via `InternalsVisibleTo`); logout, deletion,
  failed login (409, `NETWORK_ERROR`) and (h) on the sample host. Client.Tests 253 / 251 passed / 2 skipped.
- [x] T015 Docs (FR-008): XML doc of `SectionStore` (class, events, `Clear`), `LoginGuestAsync`, `LoginWithProviderAsync`,
  `LogoutAsync`, `RequestAccountDeletionAsync`; consumer guide §10.5 example (`Absent` case) and §13.1/§13.3; `pcr/unity-sdk.md`
  new "Sự kiện của section store" + fix the `Clear()` sentence (`:279`). Done when: no doc says `Clear` raises nothing; grep
  `"not raised by"` in the package is empty.
  — guide §10.5 (example + events paragraph), §13.1, §13.3; PCR unity-sdk events list, section line, typed-accessor `Clear()`,
  unavailable section rules and the new subsection. grep "not raised by" / "no events": empty.

Checkpoint 1: commit `feat(sdk): section store events at login and clear (FG-033)`; Client.Tests green.

## Phase 2 — Login commit semantics (US2, FG-034)

- [x] T020 Server seam `LoginCompletion.AfterProfileWritten` (internal `Func<string, Task>?`, null in production, like
  `AfterMappingRead`) awaited between W2 and W3 (research R2). Done when: no production path sets it (grep) and
  `InternalsVisibleTo` already covers the test project or is added.
  — awaited after `profiles.Set` (W2 committed) and before `SessionService.CreateAsync`; only tests set it (grep);
  `InternalsVisibleTo` for Platform.Web.Tests already in the Identity.Adapters csproj.
- [x] T021 Server tests (`AccountCreationTests` or new `LoginCommitStateTests`, Platform.Web.Tests) (FR-010, SC-002): 409 from
  an expired W2 (`ExpirationSeconds` small + `ConflictOnce` until expiry) → profile/session unchanged, retry `IsNewPlayer`
  true; 503 with `AmbiguousAfterCommit` on the profile collection → profile created + epoch 1, retry `IsNewPlayer` false,
  creation receipt once; 500 `FailBeforeCommit` → nothing (exists, keep); 500 after W2 via the seam → epoch + 1 and a returning
  player's old token answers `SESSION_REPLACED`; the guest mapping exists after each failed first login. Done when: 5 cases
  green on in-memory and File.
  — new `LoginCommitStateTests` (Platform.Web), 4 theories × {first, returning} = 8 tests, green on in-memory and File: 409
  (`ExpirationSeconds = 0` + one `ConflictOnce`: the first conflict expires the transaction), 500 `FailBeforeCommit`, 503
  `AmbiguousAfterCommit`, 500 via the seam. Each first login checks the mapping, the retry's `IsNewPlayer` and the creation
  counts (receipt once); each returning login checks the epoch and the old token (OK / `SESSION_REPLACED`). Deviation: the "3 lost
  races" 409 is not repeated over HTTP (the in-memory store cannot fake an insert race without a store wrapper); it stays pinned
  by `AccountWriterTests.Exhausted_race_rounds_are_concurrent_update_and_write_nothing` (profile count 0). The existing
  `AccountCreationTests` 500/503-before-commit theory is kept.
- [x] T022 SDK `ErrorCodes`: new constants (`Internal`, `Forbidden`, `NotFound`, `MethodNotAllowed`, `PayloadTooLarge`,
  `UnsupportedMediaType`, `IdempotencyPayloadMismatch`, `CsrfFailed`, `StoreUnavailable`); XML doc on every constant (HTTP,
  retryable, commit meaning, login specifics) (FR-014). Done when: every public const of `ErrorCodes` has a `<summary>`
  (reflection/XML-doc test or analyzer) and values equal the server catalog names.
  — also `AggregateTooLarge` (HTTP 200 core code, needed by the guard). Check = source test (the SDK builds no XML doc file):
  every literal of `ErrorCodes` is preceded by a `</summary>` line; every value is a server code name or a client-side code.
- [x] T023 `ErrorCodes.IsDefinitelyNotCommitted(string)` + `GameServerError.IsDefinitelyNotCommitted` with the FR-012
  allow-list; unknown and client codes false (FR-011, FR-012). Done when: unit test over every allow-listed and unknown code
  (incl. an unknown future code) green.
  — `LoginCommitSemanticsTests` (theories over both lists, empty and future code false). Deviation: the allow-list also holds the
  two HTTP 200 core rejections `AGGREGATE_TOO_LARGE` and `COMMAND_OUTPUT_TOO_LARGE` (runner rejections, nothing commits): the
  guard covers every core code and they are not commits. `OK` is false (it committed).
- [x] T024 Guard test (Client.Tests, references the server catalogs): every code of `CoreErrorCodes` and every non-200 code of
  Identity, Iap, Economy and Gm code sets is in the SDK allow-list or in an explicit SDK "unknown" list (FR-012). Verify
  `STORE_UNAVAILABLE` is thrown before the runner (IAP verify) before allow-listing it; record the throw site under this task.
  Done when: adding a fake code to a set makes the test fail with a line naming it.
  — `Every_server_code_is_classified_by_the_sdk` + `A_new_server_code_fails_the_guard_with_its_name` (line `SOME_NEW_CODE (998,
  HTTP 503): add it to …`); the "unknown" list is internal `ErrorCodes.MayHaveCommitted` (`OK`, the unknown outcomes, the client
  codes and the GM-only `DELETION_*`, `STAFF_EXISTS`, `LAST_STAFF_MANAGER`, `PERMISSION_NOT_GRANTABLE`, kept unknown because no player
  route answers them). **STORE_UNAVAILABLE verified**: thrown only by `IapModule.VerifyAsync` (`IapModule.cs:61-63`, wrapping the
  verifiers' `StoreUnavailableException`), which is the endpoint's `toDomainAsync`, awaited in `CommandEndpointFactory.MapCommand`
  (`CommandEndpointFactory.cs:194-197`) before `runner.ExecuteAsync` (`:198`); with `replayFirst` a committed retry is replayed
  before verification. So the attempt answered `STORE_UNAVAILABLE` never ran the command → allow-listed.
- [x] T025 Guest login retries `CONCURRENT_UPDATE` (same bytes and request id, `retry_after_ms`, `MaxRetries`,
  `MaxRetryAfter`); provider login unchanged (FR-013). Tests (Client.Tests, transport stub + TestServer): 409 then OK → one
  `LoginResponse`, `IsNewPlayer` true on a first login; 409 × (MaxRetries + 1) → `GameServerException` 409; provider 409 →
  thrown at once; no retry for 503 `COMMIT_UNKNOWN_RETRY` / 500 / no answer. Done when: green; `RetryMode` XML doc updated.
  — new `RetryMode.GuestLogin` (`RATE_LIMITED` + `CONCURRENT_UPDATE`); provider keeps `RejectedOnly`. Tests in
  `LoginCommitSemanticsTests`: 409 then OK (2 requests, same body and `X-Request-Id`, delay ≥ `retry_after_ms`, `IsNewPlayer`
  true), 409 × 5 → thrown, `retry_after_ms` over `MaxRetryAfter` → 1 request, 503/500/`REQUEST_TIMEOUT` and no answer → 1 request,
  provider 409 → 1 request. Client.Tests 299 / 297 / 2.
- [x] T026 Docs (FR-014): `pcr/identity.md:224` per-code table (W1 outside the transaction, which codes may have committed,
  `is_new_player` after retry); `pcr/unity-sdk.md` Login (`:210-216`) + Retry (`:38-40`); consumer guide §9 (commit column for
  framework codes) and §13.1 (`:1526-1528` replaced; which failures keep `is_new_player`). Done when: no doc says login writes
  nothing on `COMMIT_UNKNOWN_RETRY`/`INTERNAL`/`REQUEST_TIMEOUT`; the three docs give the same table.
  — PCR identity: BC-10 row points to the new subsection "Login thất bại: đã ghi gì" (write order W1..W3 + table); PCR unity-sdk:
  login retry rule, new "Commit theo mã" bullet, Login table; guide §9 code table with the commit column, §13.1 table (same rows,
  English). `v0.7.0.md` not edited (correction goes to the release-notes draft).

Checkpoint 2: commit `feat(sdk): login commit semantics per error code (FG-034)`; Client.Tests + Platform.Web.Tests green.

## Phase 3 — Folder-name rule (US3, FG-032) — parallel with phases 4, 5

- [x] T030 `PersistentConfigCache.FolderNameProblem(string)` public (message unchanged), `MaxFolderNameLength` public const,
  `PersistentPendingCommandStore.FolderNameProblem(string)` public (pending-store message); two-argument overload internal
  (FR-020). Done when: `ConfigCacheNameTests` green without `InternalsVisibleTo` use for these calls.
  — the two kinds are internal constants (`ConfigCacheKind`, `PendingStoreKind`) shared by both public methods; crefs name the
  one-argument overload (no ambiguous cref).
- [x] T031 Unity forwards `UnityConfigCache.NameProblem` / `UnityPendingCommandStore.NameProblem`; factories throw with the
  same calls (FR-021). Source test (Architecture or Client tests): both Unity files call exactly the matching public method in
  `Create` and in `NameProblem`. Done when: test green; pending-store message test added.
  — `Create` calls `NameProblem(environmentName)`, which forwards to the Core rule (the only `FolderNameProblem(environmentName`
  call in each file). `ConfigCacheNameTests`: source theory, pending-store message/accept theories, `MaxFolderNameLength`.
  Client.Tests 327 / 325 / 2. Extra check (not in the suite): both Unity files compiled with `UNITY_5_3_OR_NEWER`, C# 9,
  netstandard2.1, warnings as errors, against a `UnityEngine.Application` stub and the built SDK — OK.
- [x] T032 Docs (FR-022): factory XML doc `<seealso>`, consumer guide §12 cache paragraph (`:1440`) and §13.5 (`:1764`),
  `pcr/unity-sdk.md` (`:83`, `:255`). Done when: each names the public method for an Editor `OnValidate` check.
  — factories: `<seealso>` + exception text points to `NameProblem`; guide §12.8 paragraph + `OnValidate` example, §13.5 store
  bullet; PCR unity-sdk cache paragraph (was "internal") and a new pending-section bullet.

## Phase 4 — Kit commit preview (US4, US5, FG-035, FG-036) — parallel with phases 3, 5

- [x] T040 `CommitPreview` record (TestKit) + `CommandContextDouble.PreviewCommit(outcome)` / `PreviewCommit(outcome,
  encodeResult)`; `CommitRules` returns the aggregate document size (helper inside `CommitRules`, research R6); `CheckCommit`
  both overloads rewritten over the preview (FR-030, FR-032, FR-034). Done when: existing `CommandContextDouble` tests green
  unchanged; the double's `Outbox` is unchanged after a preview of a Dev command.
  — `CommitPreview` + `AggregateSizePreview` records in `src/GameServer.TestKit/CommitPreview.cs`. `CommitRules`:
  `AggregateDocumentBytes(before, json, now)` (the runner's `BuildDocument` size) and `CheckAggregateSize` /
  `CheckCreationAggregateSize` over a measured size; the byte[] command overload is gone (the double measures once and checks
  the number). `CheckCommit(...)` = `PreviewCommit(...).Violations`. The Dev `dev_command` entry is added to a copy
  (`[.. Outbox, entry]`) for every Dev command, so the preview's `Outbox` ends with it while the double's never does. No new
  internal outside `CommitRules`, so the TestKit allow-list is unchanged. Deviation: one existing test helper changed —
  `CommandContextDoubleTests.ReceiptBytesAsync` read the size by parsing a 1-byte-limit line; it now reads
  `PreviewCommit(...).ReceiptBytes` (same assertions, all green).
- [x] T041 `PreviewAccountCreation()` on the initializer double; `CheckAccountCreation()` over it (FR-031). Done when: existing
  account-creation kit tests green unchanged.
  — `ResultBytes` 0 (the writer stores no result), `ReceiptBytes` null when the creation writes, claims and queues nothing (no
  receipt), `Aggregates` per written aggregate. Calling the wrong preview names both calls in the error.
  `AccountWriterCreationTests` still parses the server's log line: it checks the writer, not a kit size, so it stays.
- [x] T042 Kit tests (FR-034): grant-then-reject handler → `Commits` false, empty lists, `context.Writes` not empty; OK over
  `HardBytes` / result / receipt limit → `Commits` false, sizes present, lines = `CheckCommit`; Dev command → `Outbox` of the
  preview ends with `dev_command`; rejection → no sizes. Done when: green.
  — `CommitPreviewTests` (6): grant-then-reject via `SeedClaim` on the kit probe, OK with every size, over `HardBytes`
  (`KitSizeModule`), over result / receipt limit, audit-rule violation, wrong-preview error. The Dev case is in
  `ReceiptParityTests` (it needs the cheat module and the host's stored receipt).
- [x] T043 `ReceiptParityTests` read `ReceiptBytes` in all six cases; one test cross-checks it against the parsed line
  (FR-033, SC-003). Done when: green on in-memory and File; `MeasuredBytes` used once.
  — the double is no longer forced to `ReceiptMaxBytes = 1`; the command cases also check `ResultBytes` and that every
  `Aggregates` size equals the document the host stored; the creation cases use `PreviewAccountCreation()`. The Dev case is the
  one cross-check (line = `ReceiptBytes`) and checks the preview's last outbox entry is `dev_command` and its outbox count
  equals the stored receipt's. 6 / 6 on in-memory and on `GAMESERVER_TEST_STORE=File`.
- [ ] T044 XML doc of `Writes`, `Written<T>`, `Outbox`, `Claims` (FR-035); consumer guide §5.1 table + rejection example,
  §13.2 (`:1637-1639`) and §13.4 (`:1693`, `:1706`) use the preview; ConsumerFixture `SaveNoteHandlerTests` rejection test
  asserts on the preview; TestKit allow-list updated only if a new internal is used (FR-036). Done when: fixture tests and
  `TestKitArchitectureTests` green; guide no longer says a rejection's `Writes` is empty.
  — XML docs say `Writes`/`Written<T>`/`Outbox`/`Claims` are the handler's buffer and point to `PreviewCommit`. Guide §5.1:
  buffer paragraph, `PreviewCommit` fields, table size column, rejection example (renamed
  `A_note_that_is_too_long_is_rejected_and_commits_nothing`, asserts on the preview); §13.2 `PreviewAccountCreation`; §13.4
  measure with `PreviewCommit(...).ReceiptBytes`, example extended with the sizes (`FixtureReceiptSizeTests`). Allow-list
  unchanged. Fixture.Tests 44 / 44, Architecture.Tests 99 / 89 / 10, Platform.Web.Tests 1133 / 1129 / 4, Platform.Tests
  844 / 841 / 3, SampleGame.Tests 312 / 305 / 7.

## Phase 5 — Interleaved snapshot reads (US6, FG-031) — parallel with phases 3, 4

- [x] T050 `StoreFaultInjector.InterleaveNextGetMany(afterKeys, action, collection = null)`, `Pending`/`Clear` include it;
  `InMemoryDocumentStore.GetManyAsync` splits the read around `action` outside the lock; transactional reads and `GetAsync`
  never consume (FR-040, FR-041). Done when: `InMemoryDocumentStoreTests` cover consume/skip rules (fewer keys, collection
  filter, transactional read, nested `GetManyAsync` inside `action`).
  — internal `InterleavedRead` record; `TakeInterleavedRead(keys)` checks only the oldest entry (one that does not match stays
  and blocks later ones: "in order"); `afterKeys` must be ≥ 1 (0 would not split anything), `action` not null. The store reads
  `[0, afterKeys)` under the lock, awaits `action` with no lock held, reads the rest under the lock. Deviation: the tests are a
  new class `InterleavedReadTests` (9) next to `InMemoryDocumentStoreTests` in `tests/GameServer.Platform.Tests/Persistence/`
  rather than inside it: split, atomic without entry, fewer keys, collection filter, oldest only, transactional + `GetAsync`,
  nested read, `Clear`, argument guards.
- [x] T051 Reproduction tests (SC-004): Platform test — snapshot of a player while a command commits between `profile` and
  `wallet` keys → mixed revisions; HTTP test on `TestHost` (snapshot route) on in-memory and File; SDK test — skewed snapshot
  then the command's update: store ends at the newest rev and never goes back. Done when: green.
  — Deviation (keys): the runner harness has no `wallet` and the identity profile is not changed by any harness command, so
  `SnapshotInterleaveTests` (Platform) splits `counter` | `probe` around `probe.grow` (revs 1 / 2), and the HTTP and SDK tests
  split `inventory` | `wallet` around a shop buy (both change on a buy). `SnapshotInterleaveHttpTests` is a theory over
  `TestStoreKind.InMemory` and `File`. SDK: `ClientTests.A_skewed_snapshot_arriving_after_the_command_s_update_…` (end to end:
  the buy runs inside the snapshot read from the same client, the late inventory copy is not stored) and
  `A_skewed_snapshot_followed_by_the_command_s_update_…` (store-level, the other order).
- [x] T052 Docs (FR-042): environments guide §4.2 row, PCR platform §4 (`:96-100`) and §17 local store row (`:738`),
  module-authoring test section (`:540`), consumer guide §5 example, `pcr/unity-sdk.md` snapshot sentence. Done when: each
  states Local = atomic multi-key read, Couchbase = parallel reads, and names the hook.
  — consumer guide §5.3 paragraph + example (from `SnapshotInterleaveHttpTests`); PCR platform §4 paragraph (rules of the hook)
  and §17 "Đọc nhiều key" row; environments §4.2 row; module-authoring §8 paragraph; PCR unity-sdk Section bullet. Tests:
  Platform.Tests 854 / 851 / 3, Client.Tests 329 / 327 / 2, Architecture.Tests 99 / 89 / 10, Platform.Web.Tests
  1135 / 1131 / 4.

Checkpoint 3: one commit per phase 3/4/5 (`feat(sdk): public folder-name rule (FG-032)`, `feat(testkit): commit preview
(FG-035, FG-036)`, `feat(localstore): interleaved multi-key reads (FG-031)`); touched projects green.

## Phase 6 — Release and verify

- [x] T060 `release-notes-draft.md` (like 021): fixed list, BC-1..BC-4 with zh-pvp migration (handler null guard; `Load()`
  kept, `SectionsReset` optional; delete `CommitSizes.cs` + FG-035 marker; replace the Editor copy of the folder rule; switch
  `ChestHandlerTests` to the preview; optional auto-retry with `IsDefinitelyNotCommitted`), correction of `v0.7.0` 016/BC-10
  text, "unchanged" list (no route/wire/proto/document change, versions stay `0.7.0`). zh-pvp list read against the game repo
  (read-only). Done when: every BC of the spec has a row and a migration line.
  — read against zh-pvp-server `103a88a` and zh-pvp-client `97d0bc2fc` (both read-only). Facts found: `PlayerReadModel.Read`
  already returns null and `OnSectionChanged` refreshes from it (the risk is in `Changed` subscribers); the folder-rule copy is
  the private `OnlineSettings.FolderNameProblem` (the friction log calls it `EnvironmentNameProblem`); `CommitSizes.cs` parses a
  `ReceiptMaxBytes = 0` line and keeps working until it is replaced (21 test files use it; review r1 m7); `OnlineSession.LoginAsync` retries only
  no-answer. `v0.7.0.md` not edited: the 016/BC-10 correction is a section of the draft.
- [x] T061 `--no-incremental` Release build 0 warnings; full suite in-memory and File; `GAMESERVER_SCRIPT_TESTS=1`
  Architecture.Tests. Done when: totals recorded here (expected: baseline + new tests, 0 failed).
  — at `b7d0df4`: build 0 warnings / 0 errors; in-memory 3484 / 3351 passed / 0 failed / 133 skipped; File 3484 / 3351 / 0 /
  133 (baseline 3370 / 3237 / 133: +114 tests, same skips); `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99. First run
  each; no flaky test seen in any run of the slice.
- [ ] T062 Round gate (Couchbase, not run here): Couchbase integration suite; VERIFY an expired transaction never committed
  (research R2) and that the docs' Local ↔ Couchbase read statement holds (R7). Done when: listed in the release notes VERIFY
  table with the command to run.
  — open: no Couchbase or Docker on this machine. What must run is in the release-notes draft, "VERIFY on Couchbase" (V1
  integration suite, V2 expired login transaction leaves profile/epoch unchanged, V3 ambiguity as documented, V4 parallel
  multi-key reads).
- [x] T063 tech-lead review; fix; re-review. Review r1–r4 (r1–r3 CONDITIONAL, r4 APPROVE with one minor); every finding fixed,
  the last (r4 m1) in the Review r4 commit. Sections below.

## Review r1 (2026-12-03: CONDITIONAL — 1 Critical, 2 Major, 8 minor)

- [x] C1 `IsDefinitelyNotCommitted` covers the whole SDK call. `SendAsync` tracks `earlierAttemptMayHaveCommitted` (set when a
  transport failure is retried, and when a retried answer's code is not on the not-committed list: `COMMIT_UNKNOWN_RETRY`,
  `REQUEST_TIMEOUT`, a proxy's 502) and marks every error it throws (and raises) through internal
  `GameServerError.AfterAttempts(bool)`; new public `GameServerError.EarlierAttemptMayHaveCommitted`;
  `IsDefinitelyNotCommitted => !EarlierAttemptMayHaveCommitted && ErrorCodes.IsDefinitelyNotCommitted(Code)`. Pre-existing bug fixed
  with it: `IsFinalAnswer` keeps the pending entry when `EarlierAttemptMayHaveCommitted` (BC-5). Tests `WholeCallCommitTests`:
  {no response, `COMMIT_UNKNOWN_RETRY`, `REQUEST_TIMEOUT`, proxy 502} × {`MAINTENANCE`, `UPDATE_REQUIRED`, `FORBIDDEN`,
  `SESSION_REPLACED`, `ACCOUNT_SUSPENDED`, `RATE_LIMITED` over `MaxRetryAfter`} → false + entry kept + the gate event carries the
  flag; `RATE_LIMITED` then `UPDATE_REQUIRED` → true + entry removed; first-attempt answer unchanged; all attempts lost → unknown;
  guest login after 409 retries → still true. Docs: XML (`ErrorCodes.IsDefinitelyNotCommitted`, `GameServerError`), consumer guide
  §9 and §13.1, PCR unity-sdk "Commit theo mã", release draft (FG-034 bullets, BC-5, command half of the migration hint corrected).
- [x] M1 Consumer guide §9: "A game's business codes (HTTP 200) never commit" replaced (a business code may be committed with
  `CommandOutcome.Commit(result, code)`; non-empty `ReceiptId` = committed, empty = rejected). New `CommandResult<T>.Committed`;
  tests: unit (`OK`/committed code/rejection) and end to end on the sample game (`BATTLE_EXPIRED` committed, `NO_ACTIVE_BATTLE`
  rejected). Same claim fixed in PCR unity-sdk and the release draft (no other copy found: grep "never commit").
- [x] M2 `SectionStore` and `GameServerClient` report a handler failure to each `HandlerFailed` subscriber on its own, ignoring a
  throwing one (CA1031 pragma, like `GameServerClient.Raise`); the client forwards the store's failures through the same guarded
  path. Tests: a throwing `SectionChanged` handler plus throwing client and store `HandlerFailed` subscribers during a login (every
  `SectionChanged` and the reset still fire, the session is set, the login returns) and during a committed grant (`OK`, wallet
  event fired); store-level `Clear()` with a throwing `HandlerFailed`. Docs: XML of both events, consumer guide §10.5, PCR
  unity-sdk.
- [x] m1 "A retried first login stays new" now reads "…`IsNewPlayer = true` unless another login of the same identity committed in
  between": `RetryMode.GuestLogin` XML (`GameServerClient.cs`), `ErrorCodes.ConcurrentUpdate` XML, and the "nothing" and
  `CONCURRENT_UPDATE` rows of the login table in every copy (PCR identity, PCR unity-sdk, consumer guide §13.1 with its lead-in
  sentence, release draft table and BC-3). Both rows, not only 409: the "nothing" row has the same caveat.
- [x] m2 Login table, every copy: `AGGREGATE_VERSION_AHEAD`/`AGGREGATE_UNREADABLE` row adds "at a first login, an initializer's
  aggregate that cannot be read (`AccountWriter.cs:142-147`): only the mapping; the retry is a new player"; `INTERNAL` row: an
  ambiguous/failed provider claim runs before the profile transaction, so it can only have committed the mapping.
- [x] m3 Guest login retries `CONCURRENT_UPDATE` at most `GameServerClient.MaxLoginConflictRetries` (2, public const) per call,
  separately from `RATE_LIMITED` and within `MaxRetries` (each attempt counts in `GuestLoginService.cs:65-66`). Tests:
  `LoginCommitSemanticsTests` 409 on every attempt → 3 requests (was `MaxRetries + 1` = 5), and 2 × 429 + 2 × 409 then OK → 5
  requests, new player. Docs: XML (`LoginGuestAsync`, `RetryMode`, `ErrorCodes.ConcurrentUpdate`), login table rows, BC-3.
- [x] m4 `CommitPreview.OutputLimitsChecked` (last positional member): true with the encoder and for `PreviewAccountCreation()`,
  false without the encoder and for a rejection; `Commits` and `PreviewCommit(outcome)` XML say the result/receipt limits are not
  checked without it. Tests: `CommitPreviewTests` (an over-limit result previewed without the encoder → `Commits` true,
  `OutputLimitsChecked` false), `ReceiptParityTests` (creation → true). Guide §5.1.
- [x] m5 FG-032 wording: "the message passed to the factory's `ArgumentException` (its `Message` also appends the parameter name)"
  in consumer guide §12.8, PCR unity-sdk, the XML of both `FolderNameProblem` and both `NameProblem` (and the factories'
  `<exception>` lines).
- [x] m6 The interleaved read calls `EnsureOpen()` and `Faults.ThrowIfUnavailable()` again before its second half. Test:
  `InterleavedReadTests.A_store_made_unavailable_by_the_action_fails_the_second_half`.
- [x] m7 Release draft: `CommitSizes.cs` is used by 21 test files at `103a88a` (`git grep -l` gives 22 with the file itself; T060
  note fixed too); the `STORE_UNAVAILABLE` login-loop example was dropped in the C1 commit.
- [x] m8 (a) `LoginCommitSemanticsTests.ServerCodes()` discovers every `public static ErrorCodeSet All` of the `GameServer.*`
  assemblies in the test output (core: every code; others: non-200), plus `The_guard_discovers_every_framework_code_set` (core,
  identity, iap, economy, gm must be found). Limit: a module assembly the Client.Tests project does not reference is not scanned.
  (b) `CommitRules.CheckCode` refuses a commit with `AGGREGATE_TOO_LARGE` / `COMMAND_OUTPUT_TOO_LARGE`. Checked the rest of the
  not-committed list: every other code is non-200 (`CONCURRENT_UPDATE` 409, `RATE_LIMITED` 429, …) and already refused by the
  HTTP 200 rule, so only these two needed a new rule. Tests: `CommandRunnerTests.Commit_with_a_runner_rejection_code_…` (both codes,
  nothing written) and the kit's `CommandContextDoubleTests.Check_commit_refuses_a_commit_with_a_runner_rejection_code`. BC-6 in
  the release draft (no known caller); docs: PCR platform §3 row, module-authoring, consumer guide §9.
- [x] Review r1 verification: Release `--no-incremental` build 0 warnings / 0 errors at `c406f8c`; full suite in-memory 3523 / 3390
  passed / 0 failed / 133 skipped, File 3523 / 3390 / 0 / 133 (first run each; +39 tests over phase 6). Unity-define compile check
  of the Unity files re-run: OK. No flaky test. Re-review (T063) left to the owner.

## Review r2 (2026-12-03: CONDITIONAL — C1 open on the resend path, 3 minor)

- [x] C1 (resend path) `SendAsync` is now a wrapper over `SendTrackedAsync(…, bool earlierCallMayHaveCommitted, …)`, which starts its
  flag from that value and also returns it with the message. `ResendPendingAsync` passes true; `SendCommandAsync` passes true when
  the caller-owned id is already in the pending store (checked before `Record`). So a resend answered `UPDATE_REQUIRED`,
  `MAINTENANCE` or `FORBIDDEN` is not definitely-not-committed and keeps its entry. XML: `SendCommandAsync` says a caller-owned id is
  covered only while it is still in the store; `GameServerError.EarlierAttemptMayHaveCommitted` names the resend case. BC-5: an entry
  whose resend keeps getting the same final answer stays until it is older than `PendingCommandMaxAge` (`StatusOf` → `Expired`) and
  the game discards it. Tests (`WholeCallCommitTests`): resend × {`UPDATE_REQUIRED`, `MAINTENANCE`, `FORBIDDEN`}, caller-owned id
  already pending × the same three, and a new caller-owned id answered `UPDATE_REQUIRED` (still true, entry removed).
- [x] m1 `CommandResult<T>.EarlierAttemptMayHaveCommitted` (set by an internal constructor from `SendTrackedAsync`, resend starting
  value included; false through the public constructors). `Committed` XML: false = this answer was a rejection; check the flag.
  Test: a rejection result on the first answer (false), after a lost attempt (true) and on a resend (true).
- [x] m2 `SendCommandAsync` XML: an `OperationCanceledException` after the first attempt was sent = unknown outcome; resend the
  pending entry (same id), never a new id.
- [x] m3 `LoginCommitSemanticsTests.FrameworkCodeSets` skips assemblies named `*.Tests` and `GameServer.Tests.Shared`; the presence
  check of the five framework sets stays.
- [x] Review r2 verification: Release `--no-incremental` build 0 warnings / 0 errors at `9da69b7`; full suite in-memory 3533 / 3400
  passed / 0 failed / 133 skipped, File 3533 / 3400 / 0 / 133 (first run each); Unity-define compile check OK. No flaky test.

## Review r3 (2026-12-03: CONDITIONAL — 1 Major, 1 minor)

- [x] M1 `SendCommandAsync` with an id already in the pending store: `EnsureResendable(existing)` refuses an `Expired` entry
  (`InvalidOperationException`: "Pending command {id} is Expired: a resend may run it again on the server. Discard it
  (DiscardPendingCommand).") and an `OtherPlayer` entry (another player's, or no session; never overwritten), before any request or
  disk write; a re-record keeps `existing.RecordedAtServerUtc`. Tests (`WholeCallCommitTests`): entry recorded `MaxAge` + 1 h ago →
  refused, no request, entry untouched; two sends 10 h apart keep the first time and the entry turns `Expired` on schedule (then
  refused); another player's entry → refused, `PlayerId` unchanged. Docs: XML of `SendCommandAsync`, consumer guide §13.5 (new
  bullet), PCR unity-sdk, BC-5.
- [x] m1 The same id with other body bytes → `ArgumentException` (param `requestId`) before recording or sending. Also another
  route (same broken-entry defect: the stored route would not match the resend). Test: theory over both.
- [x] Review r3 verification: Release `--no-incremental` build 0 warnings / 0 errors at `e450244`; full suite in-memory 3538 / 3405
  passed / 0 failed / 133 skipped, File 3538 / 3405 / 0 / 133 (first run each). No flaky test.

## Review r4 (2026-12-03: APPROVE — 1 minor)

- [x] m1 `SendCommandAsync` checked the session before the pending lookup, so a pending id sent before login got a client
  `UNAUTHENTICATED` with `IsDefinitelyNotCommitted` true. Now: look up the entry, then `RequireToken(earlierCallMayHaveCommitted:
  existing != null)` (the client error carries `AfterAttempts(true)` for a pending id), then `EnsureResendable` and the bytes check.
  Test (`WholeCallCommitTests`): pending entry, session cleared → `UNAUTHENTICATED`, `EarlierAttemptMayHaveCommitted` true,
  `IsDefinitelyNotCommitted` false, no request, entry unchanged (time, player, bytes); a new id without a session stays definitely
  not committed. Docs: XML of `SendCommandAsync`, consumer guide §13.5, PCR unity-sdk.
- [x] Review r4 verification: Release `--no-incremental` build 0 warnings / 0 errors (working tree of the r4 commit); full suite
  in-memory 3539 / 3406 passed / 0 failed / 133 skipped, File 3539 / 3406 / 0 / 133 (first run each); Unity-define compile check
  OK. No flaky test.
