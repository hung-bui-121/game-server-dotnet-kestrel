# Release notes draft — slice 022 sdk-testkit

Framework `0.7.0` + slice 022 (unreleased; the version is not bumped by this slice). Input of the next round note
(`docs/releases/v0.X.Y.md`), written like the 016 and 021 drafts (cross-slice ids `022/BC-n`). Branch `022-sdk-testkit`,
commits `a1199c4` (baseline) … phase 6; started 2026-12-03 from `597c117`. The tag, the date and the restamp of pages are a
round-close step, not part of this slice.

**Fixed:** FG-033 (the Unity SDK's section store raises an event for every change of a section at login, logout, deletion and
`Clear()`, removals included, and one `SectionsReset` per batch), FG-034 (login commit semantics per error code: pinned by
server tests, documented per code, `IsDefinitelyNotCommitted` in the SDK, guest login retries `CONCURRENT_UPDATE` at most twice), FG-032 (the
SDK's folder-name rule for the config cache and the pending-command store is public), FG-035 (the test kit returns the sizes the
runner would store: `PreviewCommit(...).ReceiptBytes`, `ResultBytes`, `Aggregates`), FG-036 (the kit says what the runner would
commit: `PreviewCommit(...).Commits`, and a rejection's buffer is documented as a buffer), FG-031 (the local store can
reproduce a snapshot whose sections come from two commits: `StoreFaultInjector.InterleaveNextGetMany`). **Breaking:** BC-1 to
BC-6 (table below): BC-1 to BC-5 in the Unity SDK or in documented contracts; BC-6 is the one server change (a commit can no
longer carry `AGGREGATE_TOO_LARGE` / `COMMAND_OUTPUT_TOO_LARGE`, review r1 m8). Review r1 (2026-12-03) fixes are folded into the
sections below and listed in "Review r1".

**Unchanged:** no route, wire message, proto field, error code number or persisted document shape changes; no WireGen output
or golden file changed; server login behaviour is unchanged (FG-034 only pins and documents it); the kit's `CheckCommit` /
`CheckAccountCreation` lines are the same text; the Unity package and `GameServerFrameworkVersion` stay `0.7.0`; the SDK stays
C# 9 / netstandard2.1 with additive public API only (`SdkPublicApiTests` unchanged baseline: new members only).

## FG-033 — section store events (US1)

- `SectionStore` applies a login and a clear as **one batch**: it removes, stores and marks first, then raises the events, so
  every handler reads the complete new state. Order: `SectionChanged` per removed id (ordinal), per carried id (wire order),
  per kept id (ordinal); then `AvailabilityChanged` per changed mark (ordinal); then `SectionsReset` once.
- `SectionChanged` is now raised for a **removed** section too (`TryGet` false, `Get` null in the handler): at logout, after a
  committed account deletion, at another player's login, at `Clear()`, and when a same-player login drops a section.
- A same-player login raises `SectionChanged` for every section it carries and for every kept section (a section the login
  lists as unavailable keeps its last copy and still gets one event). A section the login lists as unavailable that the store
  never held gets no `SectionChanged`, only the mark's `AvailabilityChanged`. A carried copy older than the kept one is not
  stored (the `Set` rule) and is reported as kept.
- New `SectionStoreReset` (`Removed`, `Kept`, `PlayerChanged`) and event `SectionsReset`, raised last by every login and
  `Clear()` (an empty store included). `PlayerChanged` is true for `Clear()` and another player's login.
- `Clear()` (public) raises `SectionChanged` per removed id and `AvailabilityChanged` per dropped mark (before: nothing).
- A failed login raises nothing and leaves the store as it was. A throwing handler → `HandlerFailed`; other handlers and later
  events still run. A nested `Clear()` / login from a handler raises its own batch at once.
- Tests: `SectionStoreEventTests` (12), `UnavailableSectionTests` (Clear now raises the dropped mark: 6 events). Docs: XML doc
  of `SectionStore`, login/logout/deletion; consumer guide §10.5 (example with the `Absent` case), §13.1, §13.3; PCR unity-sdk
  "Sự kiện của section store".

## FG-034 — login commit semantics per error code (US2)

- **No server behaviour change.** A seam for tests only (`LoginCompletion.AfterProfileWritten`, internal, null in production)
  makes "500 after the profile committed" reproducible.
- Write order of a login: W1 identity mapping (guest: KV insert **outside** any transaction, first login only; provider:
  claim in its own transaction), W2 one profile transaction (epoch + 1; first login: account creation, initializers, receipt),
  W3 session document, then the section read. Per code (same table in PCR identity "Login thất bại: đã ghi gì", PCR unity-sdk
  Login, consumer guide §9 and §13.1):

  | Code (HTTP) | What the login wrote | Retry of a first login | SDK retries the login |
  | --- | --- | --- | --- |
  | `RATE_LIMITED` (429), `BAD_REQUEST` (400), `UNAUTHENTICATED` (401), `IDENTITY_PROOF_INVALID` (401), `PROVIDER_UNAVAILABLE` (503) | nothing | `is_new_player = true` unless another login of the same identity committed in between | `RATE_LIMITED` (guest and provider) |
  | `ACCOUNT_SUSPENDED` (403), `ACCOUNT_DELETED` (401), `SWITCH_ACCOUNT` (409) | nothing (before W2 or rolled back) | — | no |
  | `AGGREGATE_VERSION_AHEAD` (503), `AGGREGATE_UNREADABLE` (500) | of `profile`: nothing; at a first login, an initializer's aggregate that cannot be read (`AccountWriter.cs:142-147`): **mapping only** | — ; first login: `is_new_player = true` unless another login of the same identity committed in between | no |
  | `CONCURRENT_UPDATE` (409) | **mapping only** (first login): W2 expired or lost 3 race rounds, guest mapping vanished, provider claim raced/expired | `is_new_player = true` unless another login of the same identity committed in between | **guest: yes** (same bytes and request id, `retry_after_ms`, at most 2 retries within `MaxRetries`; each counts against the login rate limit); provider: no (one-use auth code) |
  | `COMMIT_UNKNOWN_RETRY` (503) | **may have committed** W2 | may be `false` | no |
  | `INTERNAL` (500) | W2 failed, an initializer failed, or an ambiguous/failed provider claim (W1', before W2): mapping only at most; **after** W2 (session write, section read): W2 **may have committed** | may be `false` | no |
  | `REQUEST_TIMEOUT` (503) | **may have committed**: W2 ignores the request token, W3 and the read take it | may be `false` | no |
  | `NETWORK_ERROR`, `INVALID_RESPONSE` (SDK) | unknown | may be `false` | no (the game calls again) |

- SDK: `ErrorCodes.IsDefinitelyNotCommitted(string code)`: true only for codes whose attempt never commits (the FR-012
  allow-list, plus `AGGREGATE_TOO_LARGE` and `COMMAND_OUTPUT_TOO_LARGE`, runner rejections); false for `OK`, unknown outcomes,
  client codes, GM-only codes and any unknown future code. It describes **one attempt**.
- `GameServerError.IsDefinitelyNotCommitted` describes the **whole SDK call** (review r1 C1): true only when the code is on the list
  **and** no earlier attempt of the call (same request id) got no answer or an unknown-outcome answer (`COMMIT_UNKNOWN_RETRY`,
  `REQUEST_TIMEOUT`, a proxy's 502). `GameServerError.EarlierAttemptMayHaveCommitted` (new) says which. Example: a command's first
  attempt commits and its answer is lost, the retry answers `MAINTENANCE` → `IsDefinitelyNotCommitted` false, and the pending
  entry is kept (BC-5). `ResendPendingAsync`, and `SendCommandAsync` with a caller-owned id still in the pending store, start
  uncertain (review r2 C1): the entry exists because an earlier call — maybe in an earlier app run — left its outcome unknown.
  Logins never resend an uncertain attempt, so for a login the code's meaning is the call's. A call the game made earlier whose
  id is no longer in the pending store is not covered (a deletion answered `ACCOUNT_DELETED` because a previous call committed it).
- `CommandResult<T>.Committed` (review r1 M1) = non-empty `ReceiptId`: true for `OK` and for a business code a handler committed
  with (`CommandOutcome<T>.Commit(result, code)`, e.g. `BATTLE_EXPIRED`), false when this answer was a rejection. A business code
  (HTTP 200) is not "never committed": the earlier sentence in consumer guide §9 was wrong and is replaced.
  `CommandResult<T>.EarlierAttemptMayHaveCommitted` (review r2 m1) says an earlier attempt or call with the same id may still have
  committed (do not resend with a new id).
- A throwing `HandlerFailed` subscriber (client or `Sections`) is ignored (review r1 M2): before, it cut the section batch short
  and escaped `ApplyLogin` (after the token was stored) or a command's section apply (after the commit).
- `STORE_UNAVAILABLE` is allow-listed because it is thrown only by `IapModule.VerifyAsync` (`IapModule.cs:61-63`), the
  endpoint's `toDomainAsync`, awaited in `CommandEndpointFactory.MapCommand` (`:194-197`) before `runner.ExecuteAsync`
  (`:198`); with `replayFirst` a committed retry is replayed before verification.
- New `ErrorCodes` constants: `Forbidden`, `NotFound`, `MethodNotAllowed`, `PayloadTooLarge`, `UnsupportedMediaType`,
  `IdempotencyPayloadMismatch`, `Internal`, `CsrfFailed`, `StoreUnavailable`, `AggregateTooLarge`; every constant has a
  `<summary>` (HTTP, retryable, commit meaning).
- Guest login retries `CONCURRENT_UPDATE` like `RATE_LIMITED` (BC-3), but at most `GameServerClient.MaxLoginConflictRetries` (2)
  times per call whatever `MaxRetries` is (review r1 m3): every attempt counts against the server's per-device login rate limit
  (`Identity:LoginPerLocalIdPerMinute`, 10 by default; `GuestLoginService.cs:65-66`). Provider login is unchanged.
- Tests: `LoginCommitStateTests` (Platform.Web, 8, in-memory and File), `LoginCommitSemanticsTests` (Client: allow-list,
  guard over every server catalog code — a new server code fails the guard with its name; since review r1 m8 the code sets are
  discovered by reflection (every `public static ErrorCodeSet All` of a `GameServer.*` assembly next to the tests), with a check
  that the five framework sets are found —, constant docs, guest 409 retry and its cap, provider 409), `AccountWriterTests.Exhausted_race_rounds_are_concurrent_update_and_write_nothing` (3 lost race rounds).

### Correction of the `v0.7.0` note (016/BC-10)

`docs/releases/v0.7.0.md` row 016/BC-10 is right about the codes but its consequence is incomplete: a login answered
`COMMIT_UNKNOWN_RETRY`, `INTERNAL` or `REQUEST_TIMEOUT` **may have committed** the profile transaction (epoch + 1 and, on a first
login, the account with its initializers and receipt), so the old session may be replaced and `is_new_player` may be `false`
on the retry; only `CONCURRENT_UPDATE` (and the codes in the table above marked "nothing") is "nothing written" (the mapping
of a first guest login excepted, which is idempotent). The round note should carry this text instead of editing `v0.7.0.md`.

## FG-032 — public folder-name rule (US3)

- `PersistentConfigCache.FolderNameProblem(string name)` and `PersistentPendingCommandStore.FolderNameProblem(string name)`
  (public, null when valid, else the message passed to the factory's `ArgumentException` — its `Message` also appends the
  parameter name, review r1 m5), `PersistentConfigCache.MaxFolderNameLength` (64).
- Unity: `UnityConfigCache.NameProblem(string environmentName)` / `UnityPendingCommandStore.NameProblem(string environmentName)`
  forward to them; `Create` checks with the same call, so an Editor `OnValidate` check and the runtime agree. Messages are
  unchanged.
- Tests: `ConfigCacheNameTests` (pending-store message and accept theories, `MaxFolderNameLength`, a source test that both Unity
  files call the public rule). Docs: consumer guide §12.8 (`OnValidate` example), §13.5; PCR unity-sdk cache paragraph.

## FG-035, FG-036 — commit preview in the kit (US4, US5)

- `CommandContextDouble.PreviewCommit(outcome)` / `PreviewCommit(outcome, encodeResult)` return a `CommitPreview`:
  `Commits`, `Violations` (= `CheckCommit` of the same overload), the `Writes`, `Outbox` and `Claims` that commit (empty unless
  `Commits`), `ResultBytes`, `ReceiptBytes` (with the encoder) and `Aggregates` (`AggregateSizePreview`: `AggregateId`,
  `DocumentBytes`, `WarnBytes`, `HardBytes` of every written aggregate), and `OutputLimitsChecked` (review r1 m4). Sizes are
  reported even when a rule is broken; a rejection has none. Without the encoder the result and receipt limits are not checked:
  `OutputLimitsChecked` is false and `Commits` can be true for a command the runner refuses with `COMMAND_OUTPUT_TOO_LARGE`
  (`PreviewAccountCreation()` always checks its receipt limit: true).
- `PreviewAccountCreation()` on the initializer double (`ResultBytes` 0; `ReceiptBytes` null when the creation writes, claims
  and queues nothing).
- `CheckCommit` and `CheckAccountCreation` are built on the preview: one measure, the same lines as before.
- A Dev command's `dev_command` outbox entry is measured on a copy: the preview's `Outbox` ends with it; the double's own
  `Outbox` never gets it.
- `Writes`, `Written<T>`, `Outbox` and `Claims` are documented as the **handler's buffer**: a handler that writes and then
  rejects keeps its writes there; the runner discards the attempt (FG-036). Ask "what commits" of the preview.
- Measured parity: `ReceiptParityTests` reads `PreviewCommit(...).ReceiptBytes` / `PreviewAccountCreation().ReceiptBytes` in
  all six cases (equal to the stored receipt, 0 bytes difference) and checks every `Aggregates` size against the stored document;
  only the Dev case still parses the line, as the one cross-check. Tests: `CommitPreviewTests` (6), ConsumerFixture
  `SaveNoteHandlerTests` (the rejection asserts on the preview) and `FixtureReceiptSizeTests` (sizes). Docs: consumer guide
  §5.1 (buffer paragraph, table, rejection example), §13.2, §13.4.

## FG-031 — interleaved multi-key reads on the local store (US6)

- `StoreFaultInjector.InterleaveNextGetMany(int afterKeys, Func<Task> action, string? collection = null)`: the next
  non-transactional `GetManyAsync` of more than `afterKeys` keys (with a key in `collection` when it is set) reads its first
  `afterKeys` keys under the lock, releases it, awaits `action` (for example a command that commits), then reads the rest.
  One-shot, in order (only the oldest entry is checked; one that does not match stays queued); transactional reads and
  `GetAsync` never take one; a read inside `action` does not take the same entry. `Pending` counts entries; `Clear()` drops
  them. `afterKeys` ≥ 1. File store: same (it is the in-memory store). The second half checks the store again (open, not
  `Unavailable`) after `action` (review r1 m6).
- Without an entry nothing changes: the local store reads every key of one call atomically; Couchbase reads them in parallel,
  each document consistent at its own CAS. The SDK never moves a section back (`Set` stores only `rev` ≥ the local one), so a
  skewed snapshot and the command's update end at the newest revisions in either order.
- Tests: `InterleavedReadTests` (9), `SnapshotInterleaveTests` (Platform: `counter` | `probe` around `probe.grow` → revs 1 / 2),
  `SnapshotInterleaveHttpTests` (HTTP, in-memory and File: `inventory` | `wallet` around a shop buy), `ClientTests` (SDK, both
  orders). Docs: environments guide §4.2 row, PCR platform §4 and §17 row, module-authoring §8, consumer guide §5.3 example,
  PCR unity-sdk Section bullet.

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| BC-1 | `SectionChanged` is raised for removed sections (`Get` returns null, `TryGet` false) and for kept sections at a same-player login; `Clear()` raises `SectionChanged` and `AvailabilityChanged` (FR-001, FR-004) | Unity handlers that assume a section is present when its event fires; code that relied on `Clear()` raising nothing | A `NullReferenceException` in a handler that dereferences `Get(...)` at logout, deletion, another player's login or `Clear()`; a screen redrawn with "no data" at logout | Treat a null `Get` as "no copy"; optionally refill a read model on `SectionsReset` instead of after the login call |
| BC-2 | Login events are raised after the whole login is stored, all `SectionChanged` before all `AvailabilityChanged` (was: interleaved per section, raised while the store was being filled) (FR-002, FR-003) | Handlers that relied on the per-section order | A handler now sees every section of the login, never a half-applied store; the order of its calls changes | None expected; re-run the client boot and RETRY flows |
| BC-3 | Guest login retries `CONCURRENT_UPDATE` (409) before throwing, with the same bytes and request id, honouring `retry_after_ms`, up to `MaxRetries` (FR-013) | Games that count or show 409 popups on guest login; tests that expect one 409 | Fewer 409s reach the game; a first login retried after a 409 still answers `is_new_player = true` unless another login of the same identity committed in between; at most 2 such retries per call (review r1 m3), each counted by the server's per-device login rate limit (`Identity:LoginPerLocalIdPerMinute`, default 10) | None; the game's RETRY path still covers the exhausted case |
| BC-4 | Documented contract: a login answered `INTERNAL`, `REQUEST_TIMEOUT` or `COMMIT_UNKNOWN_RETRY` **may have committed** (was "nothing written", `v0.7.0` 016/BC-10) (FR-010, FR-014) | Games that relied on the old sentence (for example to keep `is_new_player` across a retry) | No code change; `is_new_player` can be `false` on the retry after these three codes | Decide first-login work from game state, not from `is_new_player` alone after an unknown outcome |
| BC-5 | A command whose earlier attempt got no answer or an unknown-outcome answer keeps its pending entry even when the last attempt is a final answer (`UPDATE_REQUIRED`, `FORBIDDEN`, `BAD_REQUEST`, …) (review r1 C1; was: removed). The same holds for `ResendPendingAsync` and for `SendCommandAsync` with a caller-owned id still in the store (review r2 C1): they start uncertain, so a final answer to a resend never removes the entry | Games with a pending-command store | `PendingCommands` lists the entry after such a call; a resend with the same request id replays the earlier commit or gets the same answer. An entry whose resend keeps getting the same final answer stays until it is older than `PendingCommandMaxAge` (`StatusOf` → `Expired`), when the game discards it (`DiscardPendingCommand`); re-recording through `SendCommandAsync` keeps the first send's time (review r3 M1), and an `Expired` or other-player id is refused there with `InvalidOperationException` before any request (an `Expired` resend may run the command again: the server's replay window is just above `PendingCommandMaxAge`); the same id with other bytes or another route is refused with `ArgumentException` (review r3 m1) | Resend it after the gate is passed, or discard it from game state (an `Expired` entry), as for any unknown outcome |
| BC-6 | The runner (and the kit's `CheckCommit`/`PreviewCommit`) refuses `CommandOutcome.Commit(result, code)` with `AGGREGATE_TOO_LARGE` or `COMMAND_OUTPUT_TOO_LARGE` (review r1 m8): clients read these codes as "nothing committed". They are the only HTTP 200 codes of the SDK's not-committed list; the non-200 ones (`CONCURRENT_UPDATE`, `RATE_LIMITED`, …) were already refused by the HTTP 200 rule | A handler that commits with one of these two codes (none in the framework, its samples or zh-pvp `103a88a`; zh-pvp throws `AGGREGATE_TOO_LARGE` in `LinkTakeOverWriter`, a rejection, unaffected) | `INTERNAL` (500), nothing committed, log line `Command '…' committed with error code AGGREGATE_TOO_LARGE(14), which the runner answers only when it refuses a commit; clients read it as nothing committed. Fix: …` | `CommandOutcome.Reject` with it, or commit with a module code |

Additive (no break): `SectionStoreReset` / `SectionsReset`, `ErrorCodes.IsDefinitelyNotCommitted`,
`GameServerError.IsDefinitelyNotCommitted`, `GameServerError.EarlierAttemptMayHaveCommitted`, `CommandResult<T>.Committed`,
`CommandResult<T>.EarlierAttemptMayHaveCommitted`, ten
`ErrorCodes` constants, the public folder-name rule and `MaxFolderNameLength`,
`UnityConfigCache.NameProblem` / `UnityPendingCommandStore.NameProblem`, `CommitPreview` / `AggregateSizePreview`,
`PreviewCommit`, `PreviewAccountCreation`, `CommitPreview.OutputLimitsChecked`, `GameServerClient.MaxLoginConflictRetries`,
`StoreFaultInjector.InterleaveNextGetMany`. `StoreFaultInjector.Pending` counts the interleaved reads too (no existing caller
queues one).

## zh-pvp migration checklist

Read (not run) against zh-pvp-server `103a88a` (framework submodule `v0.7.0`, `eeb8e83`) and zh-pvp-client `97d0bc2fc`; file:line
references are those commits. Not verified in a temp clone in this slice: the first bump records the real compile and test
results here.

0. **Bump** the framework submodule (server) and the UPM reference (client); regenerate nothing (no wire change; WireGen
   `verify` stays 0).
1. **Section events (FG-033, BC-1, BC-2) — client.**
   - `Assets/MadProject/Scripts/Online/PlayerReadModel.cs`: `Read<T>` (`:323-335`) already returns null when the store lacks the
     section, and `OnSectionChanged` (`:346-357`) refreshes the field from `Read`, so a removal now sets the field to null and
     raises `Changed`. Check every `PlayerReadModel.Changed` subscriber (screens) for a null `Wallet`/`Inventory`/`Chests`/…
     after logout and after a RETRY boot of another player; guard any `!`/dereference.
   - `PlayerReadModel.Load()` (`:254-265`, called after login at `OnlineSession.cs:594`) keeps working; its comment ("A login of
     the same player refills the store without SectionChanged") is now wrong — every login raises `SectionChanged` for every
     section it carries or keeps, after the whole login is stored. `Load()` may stay (harmless double refresh) or be replaced by
     a `SectionsReset` handler (optional, later). The FG-033 workaround in `OnlineSessionGuard` (boot again → `Load()`) can stay.
2. **Login retry and commit (FG-034, BC-3, BC-4) — client.**
   - The SDK now retries guest `CONCURRENT_UPDATE` itself. `OnlineSession.LoginAsync` (`:781-806`) retries only on
     `IsNoAnswer` (`:516-524`: `NETWORK_ERROR` or the step timeout), which stays correct.
   - Optional: the login RETRY popup may use `GameServerError.IsDefinitelyNotCommitted` to say "nothing was saved"; do not
     auto-retry `COMMIT_UNKNOWN_RETRY` / `INTERNAL` / `REQUEST_TIMEOUT` silently (they may have committed and replaced the
     session). For a command, never resend with a **new** request id on `IsDefinitelyNotCommitted` alone unless the property is
     the whole-call one (`GameServerError.IsDefinitelyNotCommitted`, review r1 C1); prefer resending the pending entry (same id).
   - Business codes: read `CommandResult.Committed` instead of assuming an HTTP 200 code committed nothing (zh-pvp commits
     `BATTLE_EXPIRED` and `SURVIVOR_CHEST_NOT_READY` with `CommandOutcome.Commit(result, code)`).
   - P2 does not use `is_new_player` (friction log FG-034), so BC-4 needs no code change; update the FG-034 entry.
3. **Folder-name rule (FG-032) — client.** `Assets/MadProject/Scripts/Online/OnlineSettings.cs:277-300` is a private copy of the
   SDK rule (`FolderNameProblem`, with `MaxEnvironmentNameLength = 64` at `:53`). Replace its body with
   `UnityPendingCommandStore.NameProblem(name)` (or `UnityConfigCache.NameProblem(name)`; same rule, the pending-store message
   names the store) and `MaxEnvironmentNameLength` with `PersistentConfigCache.MaxFolderNameLength`. Keep the call with the
   Editor suffix (`:325`, `environment.Name + GuestCredentialStore.EditorProjectSuffix`) and `EnvironmentProblem`
   (`:188-195`, runtime safety net in `OnlineSession.cs:125`): only the copied rule goes. The friction log names the copy
   `EnvironmentNameProblem`; in the code it is `FolderNameProblem` used by `EnvironmentProblem`.
4. **Commit sizes (FG-035) — server tests.** `tests/ZhPvp.Tests/Support/CommitSizes.cs` (used by 21 test files at `103a88a`) measures the
   receipt by running the handler twice and parsing `" receipt would be N bytes;"` out of a `ReceiptMaxBytes = 0` violation
   line (FG-035 marker at `:16`). It still works unchanged (the line text is the same), and can be replaced by one run:
   `var preview = context.PreviewCommit(outcome, encode); preview.Commits.ShouldBeTrue(); (preview.ResultBytes, preview.ReceiptBytes)`
   — then delete the file, its regex and the marker. The recorded numbers (`docs/pcr/game.md:821`) do not change (same builder).
5. **Rejection buffer (FG-036) — server tests.** `tests/ZhPvp.Tests/Game/ChestHandlerTests.cs:205-218`
   (`A_reward_over_the_gold_cap_is_QUANTITY_LIMIT_EXCEEDED_and_the_chest_stays_in_its_slot`) asserts per aggregate because the
   CASH grant stays in the buffer; it may assert `context.PreviewCommit(outcome)` → `Commits` false, `Writes`/`Outbox` empty,
   and drop the comment that sends the reader to `ChestHttpTests` (which stays: it checks the runner over HTTP). The other
   `context.Writes.ShouldBeEmpty()` rejection asserts (`:79`, `:196`, `:247`, `:319`, …) stay valid (those handlers write nothing
   before rejecting) and may move to the preview for one rule. Design note `03_design_p2.md:285` (C1-6) can point to the preview.
6. **Snapshots (FG-031).** No code change: the client already relies on command `updates` and never derives one section from
   another (`03_design_p2.md:849`). Optional: an HTTP test with `host.Store.Faults.InterleaveNextGetMany` for the `chests`
   refresh after a lost answer (`RefreshChestsAsync`), and drop the "Local does not reproduce" caveat from the risk table.
7. **Records.** Update `docs/framework-feedback/FRICTION_LOG.md` (FG-031…FG-036 → fixed / workaround removed, with the removed
   markers) and `AgentMemories/features/client-migration` notes in the game repositories.

### Removable vs stays

| FG | Removable after this slice | Stays (game choice) |
| --- | --- | --- |
| FG-031 | the "Local does not reproduce" caveat (`03_design_p2.md:849`) | relying on `updates` instead of cross-section snapshot reads |
| FG-032 | `OnlineSettings.FolderNameProblem` body and `MaxEnvironmentNameLength` (client) | `EnvironmentProblem` (https and Editor-only checks), the Editor suffix |
| FG-033 | — (the workaround is harmless) | `PlayerReadModel.Load()` after login, `OnlineSessionGuard` boot again |
| FG-034 | — | `IsNoAnswer` login loop; optional `IsDefinitelyNotCommitted` use |
| FG-035 | `tests/ZhPvp.Tests/Support/CommitSizes.cs` and its marker | the measured numbers in `docs/pcr/game.md` |
| FG-036 | the per-aggregate workaround in the gold-cap chest test | `ChestHttpTests` (runner-level check) |

## Rolling deploy

- No wire or document change: old and new instances serve side by side. The one server behaviour change (BC-6) only refuses a
  commit no framework or zh-pvp handler makes.
- Client: the SDK changes (events, guest 409 retry) ship with a client build; old clients keep the old behaviour against the
  same server.

## Deviations and decisions

| # | Item | Status |
| --- | --- | --- |
| 1 | FG-033 owner defaults: reuse `SectionChanged` for removals and add `SectionsReset`; events after the whole login is stored | applied (owner default) |
| 2 | FG-034 owner default: guest login retries `CONCURRENT_UPDATE`, provider login does not | applied (owner default) |
| 3 | `IsDefinitelyNotCommitted` also holds `AGGREGATE_TOO_LARGE` and `COMMAND_OUTPUT_TOO_LARGE` (HTTP 200 runner rejections, nothing commits); GM-only codes stay "unknown" (no player route answers them) | applied (T023, T024) |
| 4 | The "3 lost race rounds" 409 is not reproduced over HTTP (the in-memory store cannot fake an insert race without a wrapper); pinned by `AccountWriterTests` | applied (T021) |
| 5 | `UnavailableSectionTests` expected "Clear raises nothing" (5 events); now 6 (the FR-004 change itself) | applied (T011) |
| 6 | Changed marks raised in ordinal order (removed and added marks merged; the spec fixes no order) | applied (T010) |
| 7 | `CommitRules`: the byte[] command overload of `CheckAggregateSize` replaced by a size-based check plus `AggregateDocumentBytes` (internal; the kit measures once) | applied (T040) |
| 8 | `CommandContextDoubleTests.ReceiptBytesAsync` (a test helper) parsed a 1-byte-limit line; it reads `ReceiptBytes` now | applied (T040) |
| 9 | `AccountWriterCreationTests` still parses the server's log line: it checks the writer, not a kit size | kept (T041) |
| 10 | FG-031 tests in a new `InterleavedReadTests` class next to `InMemoryDocumentStoreTests`; Platform reproduction uses `counter`/`probe` (the runner harness has no `wallet`), HTTP and SDK use `inventory`/`wallet` | applied (T050, T051) |
| 11 | `InterleaveNextGetMany` checks only the oldest entry; `afterKeys` must be ≥ 1 | applied (T050) |

## Verification

| Item | Result (2026-12-03) |
| --- | --- |
| Release build `--no-incremental` (after review r4) | 0 warnings, 0 errors |
| Full suite, in-memory (after review r4) | 3539 total, 3406 passed, 0 failed, 133 skipped (after r3: 3538 / 3405; after r2: 3533 / 3400; after r1: 3523 / 3390; before r1: 3484 / 3351; baseline 3370 / 3237; 133 skipped throughout) |
| Full suite, `GAMESERVER_TEST_STORE=File` (after review r4) | 3539 total, 3406 passed, 0 failed, 133 skipped |
| `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests (before r1, `b7d0df4`) | 99 / 99 passed; not re-run after r1 (no script or architecture input changed; the regular Architecture.Tests run 99 / 89 / 10) |
| Unity-define compile check of the changed Unity files (C# 9, netstandard2.1, `UNITY_5_3_OR_NEWER`, stub `UnityEngine`) | OK (phase 3, re-run after review r1, r2 and r4; not part of the suite) |

## Review r1–r4 (2026-12-03; r1–r3 CONDITIONAL, r4 APPROVE with one minor → fixed in `401716a`, `c406f8c`, `9da69b7`, `e450244` and the r4 commit)

| Finding | Fix |
| --- | --- |
| C1 `IsDefinitelyNotCommitted` described the last attempt only | whole-call meaning: `GameServerError.EarlierAttemptMayHaveCommitted`; pending entry kept after an uncertain attempt (BC-5); `WholeCallCommitTests` |
| M1 "business codes never commit" | sentence replaced; `CommandResult<T>.Committed` (non-empty `ReceiptId`); unit + sample-game `BATTLE_EXPIRED` test |
| M2 throwing `HandlerFailed` subscriber broke the batch and escaped | each subscriber guarded in `SectionStore` and `GameServerClient`; login and committed-command tests |
| m1 "a retried first login stays new" | "…unless another login of the same identity committed in between", XML and every table copy |
| m2 login table rows | unreadable initializer aggregate = mapping only; provider claim failure = mapping only |
| m3 guest 409 retries used up the login rate budget | at most `MaxLoginConflictRetries` (2) per call; BC-3 updated; tests |
| m4 `PreviewCommit(outcome)` without encoder | `CommitPreview.OutputLimitsChecked` |
| m5 "exactly the factory's exception message" | "the message passed to the `ArgumentException`" |
| m6 second half of an interleaved read | rechecks open / unavailable; test |
| m7 release draft counts and example | 21 test files; `STORE_UNAVAILABLE` login example dropped |
| r2 C1 the resend path started certain | `ResendPendingAsync` and a caller-owned id still pending start uncertain (`9da69b7`); BC-5 extended |
| r2 m1 `Committed` false after an uncertain attempt | `CommandResult<T>.EarlierAttemptMayHaveCommitted` |
| r2 m2 cancellation after the first attempt | `SendCommandAsync` XML: unknown outcome, resend the pending entry |
| r2 m3 code-set discovery scanned test assemblies | skips `*.Tests` and `GameServer.Tests.Shared` |
| r3 M1 re-recording a pending id reset its age (a command could run twice past the replay window) | re-record keeps the first time; `Expired` / other-player ids refused before any request (BC-5) |
| r3 m1 a pending id reused with other bytes | `ArgumentException` before recording or sending (also another route) |
| r4 m1 a pending id sent before login got `IsDefinitelyNotCommitted` true | pending lookup before the session check; the client `UNAUTHENTICATED` reports the earlier call; entry untouched |
| m8 guard list hand-written; committable "not committed" codes | code sets discovered by reflection (+ non-vacuous check); `AGGREGATE_TOO_LARGE` / `COMMAND_OUTPUT_TOO_LARGE` refused at commit (BC-6) |

### VERIFY on Couchbase (round gate, T062 — not run: no Couchbase or Docker on the build machine)

Environment as in `docs/guides/local-real-env-testing.md` §2 (PowerShell):

```powershell
$env:COUCHBASE_CONNSTR="couchbase://localhost"; $env:COUCHBASE_USERNAME="Administrator"
$env:COUCHBASE_PASSWORD=[Environment]::GetEnvironmentVariable('COUCHBASE_PW','User'); $env:COUCHBASE_BUCKET="gameserver-it"
```

| # | What | Command / procedure | Expected |
| --- | --- | --- | --- |
| V1 | Couchbase integration suite unchanged by this slice | `& "$HOME\.dotnet10\dotnet.exe" test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release --output Detailed` | 0 failed (≈ 16 min) |
| V2 | An expired login transaction never committed (research R2: the `CONCURRENT_UPDATE` row "mapping only") | SampleHost on `dev-couchbase` with `GameServer__Transactions__ExpirationSeconds=1`; hold the profile document of a guest that has its mapping (a parallel transaction on `pa_profile/<playerId>` kept open past the expiry, or a breakpoint in `AccountWriter.WriteLoginAsync`); log in that guest | 409 `CONCURRENT_UPDATE`; profile document and `epoch` unchanged; no creation receipt; the next login succeeds with `is_new_player` as before. Any committed state after a `CbTransactionExpired` = the PCR identity row is wrong (record it) |
| V3 | `COMMIT_UNKNOWN_RETRY` on Couchbase is ambiguous, not "nothing" | covered by the existing ambiguity experiments (`Tst04TransactionExperiments`); no new run unless V2 shows a difference | as documented |
| V4 | Local ↔ Couchbase multi-key read statement (research R7, PCR platform §4) | Read `CouchbaseDocumentStore.GetManyAsync` (`Task.WhenAll` of KV gets) and run `Tst04TransactionExperiments.V23_T1_parallel_get_and_get_multi_timing` (in V1); optionally a load run where one player sends commands while another client calls snapshot in a loop and logs any snapshot whose `wallet`/`inventory` revisions do not match the same commit | the gets run concurrently; a mixed snapshot may be observed (it is allowed); never a section older than an `updates` copy the client already holds after `Set` |

## Manual checks

| Check | What | Status |
| --- | --- | --- |
| Couchbase | V1, V2, V4 above | open (T062) |
| Unity Editor | zh-pvp client after the bump: logout → login of another guest, RETRY after `SESSION_REPLACED`; no `NullReferenceException` from `PlayerReadModel.Changed` subscribers | open (game repository) |
| Tech-lead review | T063 | open (left to the user) |

## Known before the tag / follow-ups

- No flaky test was seen in this slice: both full-suite runs passed the first time, and no existing test failed in any project run.
- The consumer guide header still reads "v0.7.0 + branches 017, 018"; restamp at round close.
