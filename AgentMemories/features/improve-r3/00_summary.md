# RESUME: Improvement round 3 (deadgate-server / zh-pvp friction log, "clear every outstanding item")

**Started:** 2026-12-05. Branch `improve-r3` from `main` @ `c4d5824` (tag `v0.8.0`, pushed). Input: friction log
`D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read only; never edit the game repo).
Game coordinator session: `deadgate-client-e0` (cross-session messages; it relays to the owner).

**STATUS 2026-12-06: ROUND CLOSED, released `v0.8.1`.** All four slices merged; round-close bug/perf review + verification review
fixed; bump `6ad329f`; full suite 4 459 (4 289 / 170 / 0) in-memory = File; Couchbase serial 205 / 200 / 5 / 0; V-CB11 ~115k keys/s;
V-CB18 burst 6.0/9.1/11.1 and 5.9/9.0/11.0 ms. `main` fast-forwarded, annotated tag `v0.8.1` (tag object `a1198e6` → `785215a`); the owner pushed `main` + tag 2026-12-06
(agent shells cannot push: Git Credential Manager sign-in). Coordinator told; zh-pvp bump DG-493 is green on v0.8.1 (2193/2193
tests, `--check-config` 5 flavors, run-local ready).
After the tag (docs only, tag not moved): `cfb9977` checklist item 028-0 (a game keeping its own take-over must drop its
`LINK_NOT_CONFLICTED` at the bump — ARC-07 — and alias `LinkTakeOverRules` / `LinkTakeOverDecision`), found by DG-493; plus this
status commit. **Pending: owner pushes `main`** (`git push origin main`).
Next round input: the game's further checklist mismatches (coordinator sends item id + file:line), owner answers on the [DEFAULT] list.
Open for the owner: the [DEFAULT] list in `docs/releases/v0.8.1.md` "Decisions applied" (notably r3 close M2: wallet/inventory
schemaVersion 2 instead of a deploy-rule-only fix). Follow-ups: Known limitations there (n3/n4, Data Protection startup check, m6).

## Owner decisions 2026-12-05

- Owner (Hưng): "phải xử lý xong các điểm còn nợ, không đợi" — every outstanding friction-log item goes into this round; the
  framework must then stay stable for a long period. Slice set confirmed in this session: **everything** (FG-054, FG-060,
  FG-064 a/b/d, J = FG-049 + FG-017 visibility/floor, K = FG-047 rest + FG-064 c, FG-056, FG-061, FG-062/063, FG-030).
  FG-020 stays game-only. FG-064 e (fsync per event type) stays as decided 2026-12-04 (keep guarantee, require SSD).
- Tag: `v0.8.0` is already pushed, so it is NOT moved. Target **`v0.8.1`** (owner allowed 0.8.1 as fallback). Nobody consumed
  0.8.0; the game bumps v0.7.0 → v0.8.1 directly with one combined checklist.
- Game will reset its databases (drop + re-provision) at the bump: breaking changes are acceptable; no migration of game data.
  Game takes option (a) for schema: aggregates back to SchemaVersion 1, upgraders deleted (no framework change).
- Process: per slice Spec Kit (spec/research/tasks/release-notes-draft, 024 format) → implement → tech-lead review → fixes.
  After all slices: thorough bug + performance pass, then **push (owner approved push for this round)**, then tell the game
  orchestrator (`deadgate-client-e0`) the tag and the per-slice zh-pvp upgrade items (game file:line).
- Defaults: where a spec needs a choice, take a documented [DEFAULT] (as in r2) and list it for the owner.

## Slice map

| # | Slice | FG | Status |
| --- | --- | --- | --- |
| 025 | store-analytics | FG-060 (KV touch), FG-061 (key scan), FG-064 a/b/d (analytics envelope operation/actor, skip defaults, retention across instance ids) | CODE DONE `06002ed..5d39850` on `improve-r3`; 3 936 tests 0 fail in-memory + File; Couchbase gate V-CB10..12 53/53. Orchestrator decision: scan = one unordered streamed pass (`IAsyncEnumerable<string>`), Couchbase reads the on-disk snapshot (recent writes may be missing). Review r1 CONDITIONAL (M1 retention across deployments → `.deployment` marker guard; m1-m6, N1-N4) fixed `40a16ec..c58e9f8`; r2 APPROVE, minors fixed `693672d`. 3 944 tests 0 fail. zh-pvp items sent to game coordinator |
| 026 | aggregate-evolution | FG-062 (seed a new aggregate from another / Exists), FG-063 (section alias / seeded sections), FG-030 (lazy upgrade write-back, metric split, docs) | MERGED into `improve-r3` @ `bd035f5` (branch `026-aggregate-evolution`, worktree `../gs-026`). `SplitFrom` + split-aware reads, `Presence`, write-back on touch, census/upgrade host modes (exit 3/4/5/6), torn-read re-read bounded to `TornWindow`, BC-1..BC-6 (BC-6: `Transactions:ExpirationSeconds` ≤ 60). Review r1/r2 CONDITIONAL fixed, r3 APPROVE + minors `b20d67a`. Gate V-CB13..19, V-CB24. zh-pvp items sent to game coordinator |
| 027 | economy (J) | FG-049 (lifetime / no-ledger counters), FG-017 visibility + floor/clamp, FG-056 (retired resources) | MERGED into `improve-r3` @ `59ec01d` (branch `027-economy`, worktree `../gs-027`). Review M1/M2 fixed, APPROVE. Gate V-CB20..23. zh-pvp items sent to game coordinator |
| 028 | identity (K) | FG-047 rest (take-over command, claim reassign, audit for system writer, target codes, conflict ticket, public credential mapping, retry-with-new-id, test seams), FG-064 c (at-least-once analytics outside the runner), FG-054 (default display name hook) | CODE DONE on `028-identity` (worktree `../gs-028`, not merged): `938490c` pins, `87973a0` counterparty, `509f241` adapter outbox, `921c7dc` identity foundations, `b4c5d57` take-over, `98b3b62` SDK, `3d87c69` sample, `ac520a0` docs, phase 8 Couchbase tests + `specs/028-identity/release-notes-draft.md`; improve-r3 merged at `248a04c`, `620c7ba` (`401c716`). 4 445 tests 0 fail in-memory + File; Couchbase V-CB30..34 pass. BC-1..BC-7 (BC-7 = 025 actorId rule). `%TEMP%\x.json` was not a test: the 028 session's phase-0 scratch copy. Review r1 (CONDITIONAL) fixed 2026-12-06: `b690b5f` M2, `f203417` M1, `d360064` m1, `f97065e` m3, `2b26455` m4, `03f99d6` m5, `5ae8579` m2, `e5c3679` m6, `2efe92a` m7, `0d31350` nits, merge `9fda4d9`; 4 459 tests mem / File 0 failed, V-CB30..34 8/8. Review r2 APPROVE, doc items `55bf160`. MERGED into `improve-r3` @ `90d5617`. zh-pvp items sent to game coordinator |

Also on `improve-r3`: `bedb0d6` Couchbase fixture waits for collection drop/create to reach the data service (test race, not a regression).
Known flaky (pass on rerun): `TelemetryTests.A_command_is_one_trace…`, `AnalyticsFileHostTests.An_unwritable_analytics_directory_…`,
Couchbase key-scan visibility lag in gate tests.

Order of implementation: 025 → 026 → 027 → 028 (sequential on `improve-r3`), then round close (bump 0.8.1, CHANGELOG,
`docs/releases/v0.8.1.md` with the combined v0.7.0 → v0.8.1 zh-pvp checklist, tag, push).

## Specs

All four specs committed `60006b6` (planners, defaults listed in each spec). Spec 028 changes 025's actorId rule
(no actorId when an outbox entry names its own player) — apply in 028. Spec 026 names `SplitFrom` (not SeedFrom).

## r3 close review (2026-12-06, over `v0.8.0..improve-r3`: 025, 026, 027)

Fixed on `improve-r3` (main worktree; `../gs-028` untouched, 028 merges `improve-r3` later):

| Finding | Fix | Commit |
| --- | --- | --- |
| M1 player receipt leaks outbox payloads (hidden `ledger` resource/delta/balanceAfter while undelivered) | `OutboxEntryView.payload_json` left empty on `GET /api/v1/player/receipts/{id}`; field kept (no proto/SDK change); GM receipt view keeps payloads; 027/BC-14 | `4a8816b` |
| M2 hidden members added at schema 1 (v0.8.0 pod erases them past VERSION_AHEAD) | `wallet` / `inventory` → `schemaVersion: 2`, identity upgraders 1→2; IAP receipt goldens `schemaVersions` 2; pins "identical except schemaVersion"; 027/BC-13 | `e551577` |
| M2 split interaction | split from a source with a client state filter refused at startup, every host mode (`ClientStateFilters.CheckSplitSources`) | `5f12f9d` |
| m1 planner on every command once a split exists | `MayWriteBack` per touched aggregate; `Changes` builds the written set only for a changed source | `72afa40` |
| m2 SIGTERM unseen inside a page | token checked per document and at the top of `AggregateUpgradePacer.WaitAsync`; exit 6, no torn transaction | `a889c88` |
| n1 rewritten stored targets uncounted | `upgrade` line field `rewritten {target}={n}`, counted as written | `abd1e4e` |
| n2 receipt built 3× with a write-back | fit-check receipt committed as is | `42c38f8` |
| n3 query reads source twice, n4 scan pause | not fixed: `docs/releases/v0.8.1.md` known limitations | — |

Docs: PCR platform (receipt lookup, split rule, upgrade line), PCR economy (schema 2, BC-13/14), consumer guide §19.1 / §20.2,
environments guide §6.2, 027 draft (BC-13, BC-14, zh-pvp items 8–9, [DEFAULT]), 027 spec SC-006/FR-018, 027 tasks T099–T106,
026 spec FR-065, `docs/releases/v0.8.1.md` (summary bullet, BC rows, zh-pvp 027-9/027-10, compatibility, decisions, limitations).

**[DEFAULT] for the owner (round orchestrator, M2):** bump `wallet` / `inventory` to `schemaVersion: 2` with identity upgraders so old
pods refuse 027 documents with `AGGREGATE_VERSION_AHEAD` and 026 write-back rewrites them lazily. Implementation choices beside it: the
split rule is strict (refused even if the target has its own filter); M1 keeps `payload_json` in the proto and leaves it empty.

zh-pvp at `ba381cc`: nothing hard-codes the wallet/inventory schemaVersion (`StoreIapPurchaseHttpTests.cs:184-189` builds via
`BuildDocument`, writes v2 by itself); no `SplitFrom`; no `ReceiptView.Outbox` read in the server repo (check the Unity client).

Verification at `42c38f8` + docs: `--no-incremental` Release build 0 warnings / 0 errors. In-memory and File
(`GAMESERVER_TEST_STORE=File`), identical: Platform 1 082 (1 078 / 4 skipped), Platform.Web 1 236 (1 232 / 4), SampleGame 640 (633 / 7),
Gm 353 (352 / 1), Observability 82 (82 / 0), Architecture 100 (90 / 10) — **3 493 tests, 3 467 passed, 26 skipped, 0 failed** each.
Couchbase integration tests not run (orchestrator runs them at the end; new code touches no Couchbase path).

**Couchbase flavor test isolation** (on `90d5617`, test-only). Symptom: `SampleHostFlavorTests` Dev/Beta answered 500 on the GM CSRF
route (`Master key 'k1' is not configured`).
- Cause: the flavor and provisioning tests share one scope and its one `dataprotection/keyring`. Each Staging host had its own random
  master key and Dev hosts had none, so the host that wrote the first key decided who could decrypt it.
- Why it looked random: xUnit 4.0.2 orders the tests by unique IDs, which hash the assembly path, so the same commit passes in one folder
  and fails in a copy.
- Fix: `ProvisionedSampleScope.ServingHostSettings` / `StagingHostSettings` give every serving host the scope's master key; provisioning
  runs still get none.
- Production is unaffected: the ring is per bucket + game, with one bucket per environment (DAT-01).
- Follow-up (not built): a startup check that the active key decrypts with the configured master keys. Today a wrong master key passes
  readiness (200) and every GM cookie or antiforgery call answers 500.
