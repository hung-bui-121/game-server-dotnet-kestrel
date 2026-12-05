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
| 019 | storage-footprint (E) | FG-050, FG-051, FG-052, FG-053, FG-040, FG-017 audit part | CODE DONE, review r3 CONDITIONAL (Couchbase gate only, minors fixed `7f64d22`): spec `9a31602`; A/B/C/D + GM ledger tab/LoadTest merged; review r1 CONDITIONAL (7M+6m, fixed 4c1831f..cdecf03), r2 CONDITIONAL (1M session-token regression + 5m, fixed 247f126..43b0751: HMAC self-authenticating tokens). 3163 tests 0 fail in-memory + File. Footprint sample account 17988 B → 6276 B → 1182 B after expiry. **Gate before tag: Couchbase runs** (no Couchbase on this machine; owner installing 2026-12-03) — list in `release-notes-draft.md` + tasks.md (receipt expiry 5 tests, 12003 mapping, sessions, provisioning, EXPLAIN, footprint, full suite, LoadTest p99). Not merged to main yet |
| 020 | query-route (F) | FG-048, FG-014, FG-047c | CODE DONE on branch `020-query-route` (from 019): spec `fb2f7e2`, impl ab09cc2..bd9c2ed, review r1 CONDITIONAL (2M+7m, fixed c033b86/9464b81: hidden members stripped on other-player reads, handler ctor dependency check), r2 CONDITIONAL (Couchbase gate only; 3m fixed 277deb5/eecdd9d). 3268 tests 0 fail in-memory + File. Gate: `sample.player_card` on Couchbase + full suite |
| 021 | ops-devtools (G) | FG-039 (security), FG-037, FG-038, FG-009, FG-005, FG-008 | CODE DONE, review r2 APPROVE (minors fixed 2d6e4d4..03d7b08). r1 CONDITIONAL (2M+11m fixed 6fd6055..e1a6e2b: M1 dev_command audit lost when analytics inactive → platform `DevAuditAnalyticsRequirement`; M2 Dev endpoints got gate+timeout+limiter, BC-8). 3370 tests 0 fail in-memory + File. Branch `021-ops-devtools` from 020, spec `3e0720b`, impl 5ba9ab6..17a19aa (7 phases). 3360 tests 0 fail in-memory + File; script tests 99/99. Deviations: StoreFault moved to LocalStore; `--check-config` runs no IStartupCheck; GameServerHost always adds Observability+AnalyticsFiles; hooks now get HostMode overloads (still run in every mode; store only in Serve/Provision, documented); container guide VN; `USER $APP_UID`. Gate: Docker build of `templates/container/host.Dockerfile` (no Docker here) + Couchbase path of `AddGameServerStore` |
| 022 | sdk-testkit (H) | FG-033, FG-034, FG-032, FG-035, FG-036, FG-031 | CODE DONE, review r4 APPROVE (last minor fixed `3f63c26`). r1 CONDITIONAL (1C+2M+8m; C1 `IsDefinitelyNotCommitted` judged only the last retry attempt → `EarlierAttemptMayHaveCommitted`; M1 guide wrongly said 200 business codes never commit → `CommandResult.Committed`; M2 throwing HandlerFailed broke event batch), r2 (C1 resend path: resends start uncertain), r3 (M1 re-record reset pending age → keep first send time, refuse Expired/other-player/different bytes or route). BC-5 pending entry kept after uncertain attempt, BC-6 Commit with AGGREGATE_TOO_LARGE/COMMAND_OUTPUT_TOO_LARGE refused. 3539 tests 0 fail in-memory + File. Branch `022-sdk-testkit` from 021, spec `597c117`, impl a1199c4..bc3fa41; 3484 tests 0 fail in-memory + File. Gate: Couchbase V1–V4 (release-notes-draft) + Unity Editor manual check with zh-pvp client (null-section handlers). Defaults taken (owner may override): FG-033 removals reuse `SectionChanged` + new `SectionsReset`, events after whole login stored; FG-034 guest login auto-retries 409 (provider doesn't), `IsDefinitelyNotCommitted` helper, server finding: login 503 COMMIT_UNKNOWN_RETRY / 500 INTERNAL / 503 REQUEST_TIMEOUT may have committed (pcr/identity.md wrong), 409 not; is_new_player-until-ack out of scope. FG-035/036 → `PreviewCommit`. FG-031 → `StoreFaultInjector.InterleaveNextGetMany` |
| 023 | iap (I) | FG-042, FG-044, FG-045, FG-043, FG-041 | CODE DONE, review r2 APPROVE (nits fixed `7ce2aef`). r1 CONDITIONAL (0C+2M+6m fixed db29ea2..6f5af47; M1 never-fitting grant parked+acknowledged forever → per-resource totals + reject when can't fit from zero; M2 rollout order: client with ShouldAcknowledge + min client version before 023 server; 2 flaky = test bugs, fixed). Impl 29d9e1e..de5399c, 3700 tests 0 fail in-memory + File. Follow-ups: per-product `whenFull` flag, refund re-check at delivery, GM console page for parked. Gate: V-CB1..3, V30–V32 (real Google/Apple). Branch `023-iap` from 022, spec `7c1406d`. Design: FG-042 over-cap paid purchase → parked in new `pa_iap` section (`PURCHASE_PARKED`, `iap.deliver_parked`, GM `iap.discard_parked`, cap 20), `PRODUCT_NOT_CONFIGURED`; FG-044 public `IStoreReceiptVerifiers`, fake ctor internal; FG-045 service-account JSON (`ServiceAccountJson`/`File`, host-named keys); FG-043 read-only `IIapGrantResolver` + purchase counts; FG-041 `granted_to` on ALREADY_GRANTED, optional `Iap:AccountBinding`, transfer → K. Defaults taken (owner may override): park only (no clamp), AccountBinding Off, resolver read-only. zh-pvp must `--provision` (pa_iap) |
| 024 | iap-grant-resolver | FG-057, FG-055 (FG-043 completed; FG-044/045 rest) | CODE DONE 2026-12-04; tech-lead review r1 **SHIP WITH FIXES** → S1–S3, N1–N6 fixed on top of `0e572f2` (N3 documented, not changed; research R10, tasks T080–T089), re-review not run. Spec `db90558`; impl d7b5f05 (goldens) → 60cdcce (Core `CommandScope`/`ICommandScopeResolver`/`ScopedBy`, runner scope once per execution, `CommandScopes` public) → 7840a81 (kit `WithScope`/`WithScopeOf`) → 2a98c4a (`EconomyAggregates.TouchesFor`, static `UsesFakeVerifier`) → 3f5804c (`IIapSelfGrantingResolver`, `IapPurchaseScope`, per-product startup check) → 55dc9cc (sample `stage_packs.json` + `StagePackResolver`) → 4511bf3 (docs, guide §17.6) + release commit. 3854 tests 0 fail in-memory + File after review r1 (3843 at impl = +133; review +11). Deviations: `CommandScopes` public (+ `ConstructorDependencies`, both `[EditorBrowsable(Never)]`, review N2/N6); Core `ICommandContext.Scope` default member (review N4); `Bound` drops touched ids from Reads; goldens harness in SampleGame.Tests. Gate: G23–G28 (V-CB4..9) not run (no Couchbase). BC 024/BC-1..3. Branch `024-iap-grant-resolver` from `023-iap`. |

## 019 deviations accepted (from implementers)

- Sessions: doc keeps `playerId` (purge finds sessions by it, also old token-hash docs); login reads first and keeps a
  higher-epoch session (CAS, no blind upsert); a replaced token answers `SESSION_REPLACED` before ban/deletion checks
  (server only knows the current token hash; avoids leaking ban details).
- Receipts: GM route `economy.ledger` removed with the collection (gm-console Ledger tab + LoadTest follow-up);
  IAP ledger `externalReference` = payment transaction id (no store token in analytics); purge rewrites re-set the
  receipt expiry (`IOutboxRelay.TryRefinishAsync`); FR-012 is an options validator (serve report only);
  `ReceiptOverheadBytes` stays 1024, `MinReceiptMaxBytes` 1110; `gm.receipt` returns stored JSON.
- Tests need `DOTNET_ROOT=$HOME/.dotnet10` (WireGen/FixtureCodegen).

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

## Round state 2026-12-03 (end of day)

- All five slices CODE DONE and approved; everything on branch `023-iap` (chain 019→020→021→022→023), not merged, not pushed.
- `docs/releases/v0.8.0.md` drafted (`15fa573`): 59 BC rows, 23-step zh-pvp checklist (client first → server → deploy/provision → after), gate G1–G22. Consumer guide header restamped to v0.8.0.
- **Waiting on owner:** Couchbase install → run gate (Couchbase parts of G1–G22). Docker / real Google-Apple / Unity Editor items need another machine or are recorded as unverified — owner decides.
- Round close (after gate): bump version 0.7.0→0.8.0 (`Directory.Build.props`, Unity `package.json`, 3 gm-console packages; `VersionTests`), fix `git checkout v0.7.0`/UPM `#v0.7.0` lines, restamp remaining "unreleased" pages, merge `023-iap` into `main`, annotated tag `v0.8.0`, ask before push, tell the game session to bump (game `UPGRADE.md` §2).

## Gate run 2026-12-04 (Couchbase EE 7.6.13 local, single node)

- Owner installed CE 8.0.2 first (CE lacks fine-grained RBAC roles → reinstalled EE 7.6.13). Buckets `gameserver-it`, `gameserver-dev` (replicas 0, 1536 MB) created by me; index quota raised 512→2048 MB; `queryNodeQuota` raised 512→4096 MB (G10 hit error 5600 with the node memory counter stuck at the 400 MiB cap).
- Session gotcha: the PROCESS env `COUCHBASE_PW` of the session was stale (owner fixed the USER value later) → always reload from User scope before `start-hosts.ps1`.
- G1: first run 20 fail = 17 environment (index-catalog/query timeouts under load, pass on rerun) + 3 test bugs (JSON key order on Couchbase; analytics tests not updated for 019 receipt stripping / ledger outbox entry) fixed `93a2b61`.
- Baseline `v0.7.0` (worktree `../gs-v070`) LoadTest burst on this machine: commands p50/p95/p99 6.4/10.6/13.0 ms.
- G18 PASS (pa_iap created, ledger reported unused, second run 0 created). Release-note fix needed: G18 command must use `--launch-profile dev-couchbase` (plain `dotnet run` picks profile `local` = File store).
- G10 PASS: 17 098 v0.7.0 receipts got expiry in 2 batches (10000 + 7066), plan uses `ix_receipts_player_ref` (doc says `ix_receipts_player`). Doc: on error 5600 lower LIMIT / raise query node quota.
- **G9 FAIL → regression**: 023 burst commands p95 1026 ms (buy/end ~1000 ms flat, login ~512 ms, start 5 ms). ACC-06 PASS, verify 20/20. code-implementer investigating (suspect awaited inline relay since 019).
- Still to run: G9 rerun after fix, G11, G19, G15/G16, G2 (full suite incl. Couchbase IT), G7/G8 checks from G1 output.
- G9 root cause (`0d0fa41`): ledger is a Guaranteed analytics event since 019 → file sink fsyncs before the awaited inline relay confirms; E: is an HDD (fsync ~200 ms) and two entries were delivered sequentially (2 × 500 ms timeout). Fix: a receipt's entries delivered together, fsync only files with a Guaranteed record. Analytics folder on NVMe → commands p50/p95/p99 6.1/9.3/11.2 ms (PASS); on HDD ~515 ms. **Owner decision 2026-12-04: keep the guarantee, require SSD/block storage for the analytics folder** (no relay-after-response, no payments-only fsync).
- Review of `93a2b61` + `0d0fa41`: APPROVE, 5 minors (docs "one fsync" overstated, consumer contract, sink docs, per-file fsync test, partial-failure test).
- G11 PASS (player_card KV only: N1QL request count unchanged, control run sees GM N1QL), G19 PASS (parked → deliver on other instance once, ALREADY_GRANTED this_player, one payment record, ledger at delivery, purge removes pa_iap + anonymizes marker; purge reached by moving purgeAfterUtc), G15 PASS (409 CONCURRENT_UPDATE after 1.1 s, profile unchanged, no receipt, next login OK). G3–G8, G13, G16 PASS from G1 output (footprint 6447 B → 1312 B = R7 1182 + pa_iap 130).
- Gate findings being fixed: SDK `CommandResult.Result` null for `PURCHASE_PARKED` (parsed only on OK); error-path logs carry ASP.NET trace id not X-Request-Id; review minors.
- **Owner decision 2026-12-04: tag with G12 (Docker), G14 (real beta), G17 (Unity Editor), G20–G22 (real stores) listed as not verified at tag.**
- Remaining: release-note gate results + doc fixes (G18 `--launch-profile dev-couchbase`, G10 index name `ix_receipts_player_ref` + error 5600 advice, SSD requirement), G2 full suite with Couchbase env, then round close.
- **Owner 2026-12-04: round close ON HOLD** — more friction-log items still go into 0.8.0. Do NOT bump version / merge / tag until the owner says so; after the serial Couchbase run finishes, record G1/G2 and wait for the owner's next instruction (new slice(s) branch from `023-iap`).
- G2 (full solution, parallel) on the local single node: all non-Couchbase projects pass (3 614); the Couchbase IT project fails only in fixture index-catalog timeouts when classes provision in parallel (same as 018 T067). Final confirmation = Couchbase IT with `-- --parallel none`.
- Final G1 serial (`-- --parallel none`, HEAD `24a9374`): 168 / 165 passed / 3 skipped / 0 failed (42 min). G1/G2 recorded `f252b9a`.

## Slice 024 iap-grant-resolver (FG-057) — owner decisions 2026-12-04

Input: game spec `D:\mpsworkspace\deadgate-server\docs\framework-feedback\FG-057-iap-grant-resolver.md` (written against v0.7.0; 023's read-only resolver/parking postdate it). Branch `024-iap-grant-resolver` from `023-iap`.
- Resolver: **add a self-granting resolver mode**, keep 023's read-only resolver + parking. Self-granting path: product may be outside `iap.json`; framework verifies, claims, calls the game resolver which grants itself (GameCash.Credit / EconomyOperations); resolver Reject → rollback incl. claim (no parking on that path); framework writes `payment` after the resolver's outbox.
- Scope: **D1-a** — general Core API `ICommandScopeResolver<TRequest>` + `.ScopedBy<T>()`; runner computes the scope once per execution before the transaction (after replay/guard), checks ⊆ the descriptor's bound (≤ 4, aggregates exist), effective descriptor drives keys/context/commit; replay never runs it.
- Ledger source: **always `iap`** (framework hands `LedgerSource("iap", token, orderId)`).
- Included: startup check per product (resolver lists products, plan ⊆ bound), public resource→aggregate helper, public `UsesFakeVerifier` (FG-044/045). Deferred: resolver claim markers (Q6).
- Defaults to take unless owner overrides: Q8 product in both `iap.json` and resolver → [planner proposes]; Q9 iap.json path keeps `[wallet, inventory]` (no narrowing).

### Status 2026-12-04 (end of session)
- Implemented db90558..0e572f2 (phases 0–7); review r1 SHIP WITH FIXES → fixes 1d90cc8/53bb90b (adds public `ICommandContext.Scope` default member, public `ConstructorDependencies`); r2 SHIP → nits 7855002 (PlanVanished, kit Scope non-freezing); r3 SHIP → doc nit 63005ff.
- Couchbase gate G23–G28 all PASS (1ceaf4c); G28 needed a rerun after compaction (run 2: 6.0/9.4/11.7 ms).
- Suite after r1: 3 854 tests, 0 failed, in-memory and File. Not pushed.
- 2026-12-05 owner: "chốt đi" — [DEFAULT]s accepted as released; round closed: main fast-forwarded to 024, bump 0.8.0, CHANGELOG.md added, annotated tag `v0.8.0`. Push of main + tag awaits owner approval.
- Env: `gameserver-dev` has ~19k pending receipts from 023 HDD runs being swept (harmless "relay cancelled" warnings on host stop).
