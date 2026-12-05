# RESUME: Improvement round 3 (deadgate-server / zh-pvp friction log, "clear every outstanding item")

**Started:** 2026-12-05. Branch `improve-r3` from `main` @ `c4d5824` (tag `v0.8.0`, pushed). Input: friction log
`D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read only; never edit the game repo).
Game coordinator session: `deadgate-client-e0` (cross-session messages; it relays to the owner).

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
| 026 | aggregate-evolution | FG-062 (seed a new aggregate from another / Exists), FG-063 (section alias / seeded sections), FG-030 (lazy upgrade write-back, metric split, docs) | IMPLEMENTING in worktree `../gs-026`, branch `026-aggregate-evolution` from `5d39850` (merge into `improve-r3` after review); gate ids V-CB13+ |
| 027 | economy (J) | FG-049 (lifetime / no-ledger counters), FG-017 visibility + floor/clamp, FG-056 (retired resources) | IMPLEMENTING in worktree `../gs-027`, branch `027-economy` from `c58e9f8`; gate ids V-CB20+ |
| 028 | identity (K) | FG-047 rest (take-over command, claim reassign, audit for system writer, target codes, conflict ticket, public credential mapping, retry-with-new-id, test seams), FG-064 c (at-least-once analytics outside the runner), FG-054 (default display name hook) | spec |

Order of implementation: 025 → 026 → 027 → 028 (sequential on `improve-r3`), then round close (bump 0.8.1, CHANGELOG,
`docs/releases/v0.8.1.md` with the combined v0.7.0 → v0.8.1 zh-pvp checklist, tag, push).

## Specs

All four specs committed `60006b6` (planners, defaults listed in each spec). Spec 028 changes 025's actorId rule
(no actorId when an outbox entry names its own player) — apply in 028. Spec 026 names `SplitFrom` (not SeedFrom).
