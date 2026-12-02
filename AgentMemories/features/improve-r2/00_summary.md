# RESUME: Improvement round 2 (deadgate-server / zh-pvp friction log)

**Started:** 2026-12-02. Input: `D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` (FG-001..FG-053;
the game repo moved from `E:\ProjGits\zh-pvp-server`, the game is still called zh-pvp in code). Do not edit the game repo
from here; the game session owns it. Its `UPGRADE.md` §2 is the bump procedure.

GM tool work (CP-1 `gm-token-auth`, `features/gm-tool/00_summary.md`) is paused while this round runs. `main` already
holds 017 + 018 (GM) without a tag: the round's tag carries them too.

## Owner decisions 2026-12-02

- Slices in this round, in order: **E storage-footprint → F query-route → G ops-devtools → H sdk-testkit → I iap**.
  Deferred: J economy (FG-049, FG-017 visibility/floor), K identity take-over (FG-047 except c). Not taken: FG-020,
  FG-046 (game-only), FG-030 (low).
- FG-051: receipts expire after `ReplayWindowHours` (+ safety margin); a dead-letter receipt is kept until handled.
  GM can no longer read old receipts.
- FG-052: ledger → analytics sink is the **new default** (breaking; no game has launched): drop the `ledger`
  collection, its indexes and its purge; `OutboxProjection` may target a sink so games move their audit too.
  `gm_audit` (staff actions) stays in the DB.
- One annotated tag at the end of the round (proposal `v0.8.0`), as in round 1. Ask before push.

## Slice map

| # | Slice | FG | Status |
| --- | --- | --- | --- |
| 019 | storage-footprint (E) | FG-050, FG-051, FG-052, FG-053, FG-040, FG-017 audit part | NOT STARTED |
| 020 | query-route (F) | FG-048, FG-014, FG-047c | — |
| 021 | ops-devtools (G) | FG-039 (security), FG-037, FG-038, FG-009, FG-005, FG-008 | — |
| 022 | sdk-testkit (H) | FG-033, FG-034, FG-032, FG-035, FG-036, FG-031 | — |
| 023 | iap (I) | FG-042, FG-044, FG-045, FG-043, FG-041 | — |

## Notes for later slices

- FG-038 (G): the game's GitLab Auto DevOps builds **every `Dockerfile` in the first 3 levels** of the repo, framework
  submodule included (game `UPGRADE.md` §2 checks `git -C framework ls-files Dockerfile ':(glob)*/Dockerfile'` is empty).
  A reference Dockerfile in the framework must not be named `Dockerfile` within 3 levels of the framework root (use e.g.
  `Dockerfile.consumer` / a template file under `templates/`).
- FG-052 ↔ J: once the ledger is a sink, FG-049's "resource without ledger" becomes a per-resource sink switch; design J
  after E.
- F before K: K's cloud summary uses a query route.
- Couchbase transactions cannot set a document expiry: receipt TTL (FG-051) needs either collection `maxTTL` or an
  expiry set outside the transaction (e.g. when the relay updates the receipt). Decide in 019 research.
