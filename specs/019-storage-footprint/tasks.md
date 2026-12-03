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
- [ ] T051 tech-lead-reviewer pass; fix; second pass if needed
- [ ] T052 Update `AgentMemories/features/improve-r2/00_summary.md`
