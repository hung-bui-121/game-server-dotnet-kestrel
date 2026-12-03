# Tasks: 019 storage-footprint

Legend: `[P]` parallel-safe with the other stream. Stream letters match `plan.md`.

## Phase 1 — Stream A: receipts (US1, FG-051, FG-040)

- [x] T001 A `ReceiptRetentionHours` setting + validation + cross rule with base64url length (`GameServerOptions.cs`), tests
- [x] T002 A Receipt shape: `[JsonIgnore] CommittedAt`, no `gameId`/`environmentId` written, `correlationId` only when ≠ requestId, nulls omitted; reader tolerant of both shapes (`ReceiptDocument.cs`), tests on old JSON fixtures
- [x] T003 A base64url result + dual-alphabet decode (`ReceiptBuilder.cs`, replay path), worst-case escaping test (FG-040)
- [x] T004 A Every receipt committed pending; relay finishes zero-entry receipts (`ReceiptBuilder`, `OutboxRelay`, `AccountWriter`)
- [x] T005 A `MarkOutboxRelayedAsync(key, expiresAt)`: strip outbox + relay + legacy fields, set expiry — Couchbase (MutateIn + Expiry) and in-memory/File; dead letters untouched
- [ ] T006 A VERIFY R1 on Couchbase: transaction-committed receipt mutated with Remove + Expiry, gone after expiry (test with short retention) — test written (`CouchbaseReceiptExpiryTests`), not yet run: no Couchbase on the implementing machine
- [x] T007 A Replay inside window works after strip; replay after expiry runs as new command (in-memory with fake clock)
- [x] T008 A `CommitRules.CheckReceiptSize`, TestKit `CheckCommit`/`AccountCreationCheck` on the new shape; update pinned byte counts
- [x] T009 A GM receipts: summary tolerant of slim shape; OpenAPI/route descriptions mention retention (FR-007); GM OpenAPI snapshot updated

## Phase 2 — Stream A: ledger (US2, FG-052)

- [x] T010 A `EconomyAnalytics.Ledger` (`ledger` v1, `changeTime`); `EconomyOperations.Apply` → `AddAnalyticsEvent` with FR-010 fields
- [x] T011 A Remove ledger projection, `ledger` CollectionSpec + `ix_ledger_player`, purge treatment; registry/deletion tests updated
- [x] T012 A `LegacyLedgerOutboxConsumer` (kind `ledger` → analytics event), test with an old pending receipt
- [x] T013 A Startup fault FR-012 (economy + inactive analytics outside Development/Test), report test
- [x] T014 A `economy.adjust` audit before/after (FR-013), `Audit.cs` doc, GM audit test
- [x] T015 A Provision report lists an existing `ledger` collection as unused (FR-014), Couchbase test — report format covered in process; the Couchbase test is written, not yet run (no Couchbase on the implementing machine)
- [x] T016 A Samples/fixture/template: anything reading `ledger` or asserting ledger documents moves to analytics files

## Phase 3 — Stream B: sessions (US5, FG-053) [P]

- [x] T020 B Store upsert with expiry if missing (`IKeyValueStore`, in-memory, Couchbase) — not needed (login writes with an epoch guard over Insert/CAS Replace); added CAS `RemoveAsync(StoredDocument)` for FR-043 instead
- [x] T021 B `SessionService`: token `{playerId}.{secret}`, key = player id, `tokenHash`, upsert on create, validate → valid / replaced / missing, touch on the player doc
- [x] T022 B Bearer handler: replaced ⇒ `SESSION_REPLACED` (+ metric), malformed/old ⇒ `UNAUTHENTICATED`; epoch check unchanged
- [x] T023 B Logout removes only on hash match (CAS)
- [ ] T024 B Tests: 5 logins ⇒ 1 document; old tokens replaced; ban/delete/takeover unchanged; v0.7.0 token ⇒ UNAUTHENTICATED; Couchbase run — in-memory + File done; Couchbase test written (`CouchbaseSessionTests`), run pending (no local cluster on the stream-B machine)
- [x] T025 B SDK/KestrelDemo: confirm UNAUTHENTICATED ⇒ re-login path; no SDK code change expected (note in release draft)

## Phase 4 — Stream C: envelope + compact state (US3, US4, FG-050)

- [x] T030 C Envelope `{schemaVersion, rev, updatedAtUtc, state}`; drop `CreatedAtUtc` from `LoadedAggregate` and callers; old-document load test — R3 missed one reader: the GM display-name search ordered by the envelope `playerId`; it now orders by `state.displayName` (then the key) on the new index `ix_profile_display_name_key` (the v0.7.0 `ix_profile_display_name` is left in place); measured saving 146 B per document (game `test`, env `dev`)
- [x] T031 C `CommitRules`/TestKit measure the new envelope; pinned sizes updated — no pinned aggregate size needed a change (tests compute it); new pin: envelope overhead 78 B, v0.7.0 − new = 146 B (`AggregateEnvelopeTests`)
- [x] T032 C `StateFormat.Compact` on `PlayerAggregateDescriptor`; `GameServerJson` compact options + Unix-ms converter (read number or ISO) — one converter covers `DateTimeOffset?` (STJ nullable wrapping), tested
- [x] T033 C Serializer/canonical compare per format; non-compact bytes unchanged (golden test)
- [x] T034 C Startup fault: compact aggregate with `required` member — `ModuleRegistry.Validate` line (nested types included)
- [x] T035 C TestKit `StorageConformance.Check<TState>()` (initializer/ctor-default trap, required members), tests incl. a failing type
- [x] T036 C Framework aggregates: opt in where the kit check passes (profile, wallet, inventory, SampleGame aggregates) or record why not — wallet, inventory and ConsumerFixture notes/card compact; profile passes the check but stays standard (purge due query compares `state.deleted.purgeAfterUtc` as an ISO string); SampleGame progression (Level/Stage = 1) and battle (`required` members) stay standard

## Phase 5 — Stream D: measurement, docs, release notes (US6)

- [x] T040 D `StorageFootprintMeasurement` (Couchbase) — run on `v0.7.0` worktree and on this branch; numbers in `research.md` — done in-memory and File ("R7 results"; `v0.7.0` measured in-memory with a throwaway copy in a `git archive` export); one helper, two tests (`tests/SampleGame.Tests` default store, Couchbase project); Couchbase run pending: no Couchbase on this machine (2026-12-03)
- [x] T041 D PCR platform / identity / economy; consumer guide; analytics + deletion guide; HTML pages — also PCR gm, iap, sample-game, README, guides module-authoring, environments-and-local-run, gm-console, local-real-env-testing (deletion handling: analytics guide §8; no separate deletion guide exists)
- [x] T042 D `release-notes-draft.md`: FG ids, breaking changes, first-consumer migration, optional operator statement for receipts relayed before the upgrade — statement untested on Couchbase; spec deltas listed there

## Phase 6 — Verify

- [ ] T050 Full build 0 warnings; full suite in-memory + File + Couchbase green
- [ ] T051 tech-lead-reviewer pass; fix; second pass if needed — r1 and r2 fixed (sections below); r3 pending
- [ ] T052 Update `AgentMemories/features/improve-r2/00_summary.md`

## Review r1 (tech-lead, 2026-12-03)

Every finding fixed on the branch (after `bd49458`); the code was checked against each claim first. Build 0 warnings; full
suite in-memory and File: 3144 tests, 3013 passed, 131 skipped (Couchbase), 0 failed. Couchbase runs pending (release note).

- [x] R1-M1 Late `MarkOutboxFailedAsync` marks only while `outboxPending` (both stores); `ReceiptMarkOutcome`; test: finish, then a failure mark leaves the receipt unchanged — `4c1831f`
- [x] R1-M2 Explicit no expiry on the failure and pending paths (Couchbase expiry 0 + `PreserveTtl(false)`); a commit over a finished receipt clears an inherited expiry right after the commit (`IOutboxRelay.KeepPendingAsync` → `ClearPendingReceiptExpiryAsync`); `CouchbaseReceiptExpiryTests` assert (5 tests); residual window (crash between commit and clear) documented — `4c1831f`
- [x] R1-M3 `previousTokenHash`; `SESSION_REPLACED` only for that hash (constant-time), any other token `UNAUTHENTICATED`; tests, PCR identity, release note — `bc9d1cd`
- [x] R1-M4 Retired deletion entry `(ledger, Anonymize)` with its verify step (`RetiredCollections`, `RetiredDeletionPlan()`); never provisioned; missing collection = `CollectionNotProvisionedException` (Couchbase 12003, in-memory/File undeclared) and the step is skipped — `f5cde4e`
- [x] R1-M5 `DurabilityLevel.None` for the finish of a pending receipt; checked for the expiry (same mutation) and `TryRefinishAsync` (keeps `Majority`: nothing repeats it). Open: Couchbase p99 with `tools/GameServer.LoadTest` before the tag — `4c1831f`
- [x] R1-M6 Compact round trip (`CompactStorageCheck`, moved to `GameServer.Platform` with `StateMembers`/`SampleStates`) at startup for every compact aggregate, one line per member with a Fix; unsampleable types are a line, never a crash; per-type cache; kit delegates — `945934b`
- [x] R1-M7 `DueTimeFormat.UnixMilliseconds` (numbers, then legacy ISO strings); the maintenance store refuses a `state.*` field of a `pa_*` collection in the wrong format (`IStateFormatAwareStore`, wired at startup; refusal at the job's run: queries are built at run time). Correction: the old effect was "never due", not "everything due" (`IS_STRING` guard) — `453a367`
- [x] R1-m1 Retention must be > `ReplayWindowHours` and ≤ 8760 — `fdfad9e`
- [x] R1-m2 A finish skips a receipt whose `committedAtUtc` differs from the relayed one — `4c1831f`
- [x] R1-m3 CAS-less `TouchAsync` replaced by a CAS `MutateIn` rewriting `committedAtUtc` (not-found = `Missing`); `TryRefinishAsync` logs each outcome — `4c1831f`
- [x] R1-m4 GM player view serializes the loaded state with `GameServerJson.Options` (GM OpenAPI unchanged: `state` stays a JSON node) — `d8b0f00`
- [x] R1-m5 Release note: summary item removed, batched `LIMIT 10000` operator statement; guide §7.3 re-drive also matches `ledger` entries — docs commit
- [x] R1-m6 `InMemoryDocumentStore` removes expired entries (once per store minute, on a write; File persists it); fake-clock tests — `4c1831f`

## Review r2 (tech-lead, 2026-12-03)

Every claim checked against the code at `cdecf03` first; all held. Build 0 warnings; full suite in-memory and File: 3163 tests,
3031 passed, 132 skipped (Couchbase), 0 failed each. Couchbase runs still pending (release note).

- [x] R2-M1 Self-authenticating session tokens (`{playerId}.{43 base64url}` kept; 32 bytes = 16 B nonce + 16 B truncated
  HMAC-SHA256 over `playerId.base64url(nonce)`); hash ≠ stored ⇒ `Replaced` iff the MAC verifies (constant-time), else `Unknown`;
  key HKDF-derived from `DataProtection:MasterKey` (`DataProtectionSettings.DerivePurposeKeys`, purpose
  `GameServer.Identity.SessionToken.v1`, sign with current, verify with current + `PreviousMasterKeys`; development material in
  Development/Test, no new config); `previousTokenHash` no longer written, ignored when read; tests (idle device after 3 newer
  logins, forged secret and moved secret, concurrent loser, late older write, rotation, no key outside Development, v0.7.0
  token); PCR identity/platform, spec FR-040/FR-041, consumer guide, release note — `247f126`
- [x] R2-m1 Format rule only for a `DateTimeOffset`/`DateTimeOffset?` member of the state type (JSON path via
  `StateMembers.ResolveJson`); `IStateFormatAwareStore.UseAggregateStates(AggregateStateStorage)`, `ModuleRegistry.AggregateStates()`;
  tests: string member any format, nested/nullable/collection time members checked, undeclared path not checked — `a15cfe3`
- [x] R2-m2 `PlayerAggregateDescriptor.CompactSample` (`Func<object>?`, init) used by `CompactStateRules.CheckRegistration`;
  factory throw / wrong type = own line; Fix text names it; `SampleStates` covers `DateOnly`, `TimeOnly`, `char`, `Int128`,
  `UInt128`, `Uri` (sample + perturbation); tests (unsampleable `Half`, sample passes, sample still catches an initializer) — `a0e975e`
- [x] R2-m3 `KeepPendingAsync` logs `Missing` at Warning; test with a capturing logger — `b60d1a2`
- [x] R2-m4 `DueQuery.LegacyStringShare` = `max(1, Limit / 10)`: strings' share first, numbers up to the rest, strings fill the
  room (Couchbase: strings / numbers / strings again; in-memory the same passes); conformance test; PCR platform §25 bound;
  Couchbase fixture gains the `msDueAt`/`shareDueAt` partial indexes the Unix-ms conformance tests need — `923924c`
- [x] R2-m5 `ModuleRegistry.KnownCollections()` = required + retired, given to `ICollectionAwareStore`; File store test with a
  hand-written `v0.7.0` `ledger` file anonymized on disk by the purge; r1 purge test no longer declares `ledger` by hand
  (both fail without the fix) — `e56347e`

## Review r3 (tech-lead, 2026-12-03) — CONDITIONAL (Couchbase gate only)

- [x] m1 Due query string pass bounded below by `""` (`CouchbaseDocumentStore.DueStatement`); EXPLAIN check added to the Couchbase gate
- [x] m2 Two-step master-key rotation documented (`docs/pcr/identity.md`, release note)
