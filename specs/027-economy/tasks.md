# Tasks: 027 economy

Spec: `spec.md`; research with file:line: `research.md`. Round decisions 2026-12-05 (`AgentMemories/features/improve-r3/00_summary.md`).
027 runs **after 025 and 026 are merged** on `improve-r3`; phases run in order (phases 1–3 all touch `EconomyModel.cs` /
`EconomyOperations.cs`; phase 6 docs may run in parallel with phase 5 once phase 4 is committed). Each phase ends with a commit and a
green run of the projects it touches (checkpoint). Tests: `DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File
(`GAMESERVER_TEST_STORE=File`). Couchbase items: T053, T072 (gate machine; local Couchbase EE 7.6.13 if still available, else they join
the round gate list). No production code outside the files named; no change to `proto/`, `sdk/` or `gm-console/`.

## Phase 0 — Baseline and pins (before any production change)

- [x] T001 Baseline on the `improve-r3` commit after 026 (+ this spec commit): `--no-incremental` Release build 0 warnings; full suite
  totals on in-memory and File. Re-read every file:line of `research.md` R1/R2/R7 against that commit and note moved lines under this
  task (025 may have changed `EconomyAnalytics` / `LedgerFields`, 026 the descriptor or compact check). Done when: totals and the line
  delta list are written under this task. Effort S.
  — Worktree `../gs-027`, branch `027-economy` from `improve-r3` @ `c58e9f8` (025 + its review fixes; **026 is not merged**: it is
  implemented in parallel in `../gs-026`, so 027 touches no 026 file). `--no-incremental` Release build 0 warnings / 0 errors. Full suite
  in-memory 3944 / 3791 passed / 153 skipped / 0 failed; File 3944 / 3791 / 153 / 0 (one earlier in-memory run had
  `TelemetryTests.Exported_spans_and_metrics_carry_service_version_and_the_framework_version` fail once, green on the rerun: timing).
  Line delta against research R1/R2/R7: `EconomyAnalytics.Fields` is now `(source, resource, delta, balanceAfter)` and the envelope
  writes `operation` / `actorId` (025 FR-034); every other R1/R2/R7 line is where research says (± 2 lines).
- [x] T002 Storage and section pins (SC-006, FR-018), new `tests/SampleGame.Tests/EconomyStatePinTests.cs` (the project that references the economy adapters and the Platform.Tests golden harness): (a) compact
  serialization (`AggregateDocumentSerializer`, the descriptor of `EconomyAggregates.WalletDescriptor` / `InventoryDescriptor`) of
  `WalletState { Balances = {gold: 5, gem: 2} }`, an empty `WalletState`, `InventoryState { Items = {potion: 3} }`, an empty
  `InventoryState` equals fixtures `tests/SampleGame.Tests/Fixtures/economy-state-v080.*.json` byte for byte; (b) the `wallet` / `inventory` section payload bytes
  from the registered mappers equal `Fixtures/economy-section-v080.*.bin`. Fixtures generated **at this commit** with `UPDATE_GOLDEN=1`
  (`Infrastructure/GoldenFiles.cs` pattern of 024 T002) and committed. Done when: green on unmodified code; a one-byte fixture change
  fails the test (checked once, reverted); the 024 goldens (`CommandReceiptGoldenTests`, `IapReceiptGoldenTests`) are green. Effort S.
  — `f35e0c3`: `tests/SampleGame.Tests/EconomyStatePinTests.cs` (8 cases: wallet / empty wallet / inventory / empty inventory, state
  and section). **Deviation (format):** section payloads are pinned as lowercase hex text `Fixtures/economy-section-v080.*.hex` (the
  golden harness compares text), not `.bin`. Fixtures generated on `c58e9f8` with every production change stashed. A one-byte change of
  two fixtures failed exactly those two cases; restored.

Checkpoint 0: commit `test(economy): pin stored wallet/inventory state and sections before 027 (T001-T002)`.

## Phase 1 — Resource flags and config rules (US5, FR-001..FR-005, FR-040)

- [x] T010 `ResourceDefinition` init-only `ClientVisible` (= true), `Ledger` (= true), `Retired` (= false) with XML doc
  (`src/GameServer.Modules.Economy/EconomyModel.cs:26`); module version `0.3.0` (`EconomyModuleDefinition.cs:16`). Done when: tests in
  new `tests/SampleGame.Tests/ResourceCatalogFlagsTests.cs` — a row without the flags loads `true/true/false`; `clientVisible: false`,
  `ledger: false`, `retired: true` load as written; `ClientVisible` spelled `ClientVisible` also loads (case-insensitive catalog,
  documented); the 4-argument constructor still compiles in every existing test (no edit needed). Effort S.
  — `ResourceDefinition` gains init-only `ClientVisible` (true), `Ledger` (true), `Retired` (false) with XML doc; module version
  `0.3.0`. Tests `tests/SampleGame.Tests/ResourceCatalogFlagsTests.cs` (defaults, as written, other case loads). Every existing
  4-argument construction compiles unchanged. `EconomyErrors.ResourceRetired` (T033's constant) landed in this commit.
- [x] T011 `ConfigJson.OptionalBoolean(owner, property, at, problems, fix)` in `src/GameServer.Core/Config/ConfigJson.cs` (absent → null,
  no problem; true/false → value; null, string, number, object, array → `'{p}' must be a boolean, found {kind}` with the fix). Done when:
  `tests/GameServer.Platform.Tests/Config/ConfigJsonTests.cs` covers each kind; Core references nothing new (Architecture.Tests green).
  Effort S.
  — `ConfigJson.OptionalBoolean` (default fix `set '{p}' to true or false`). `ConfigJsonTests`: true/false, absent, null / string /
  number / object / array. Architecture.Tests green.
- [x] T012 Rule `economy.resources` (`src/GameServer.Modules.Economy/EconomyConfigRules.cs:17-44`): the three optional booleans (FR-002
  lines, fixes `(FG-017)` / `(FG-056)`), no cross-flag rule (FR-003). Done when: `tests/GameServer.Platform.Web.Tests/EconomyConfigRulesTests.cs`
  — one exact line per wrong flag (string, number, null), all three wrong in one row → three lines, valid combinations (retired+visible,
  unledgered+visible, hidden+ledgered) → no line; `tests/GameServer.Platform.Tests/Config/ConfigReportLinesTests.cs` still green. Effort S.
  — `EconomyConfigRules`: three `OptionalBoolean` calls (fixes `FlagFix` / `RetiredFix`). `EconomyConfigRulesTests`: 9 wrong-flag rows,
  three wrong flags in one row → three lines, every combination valid (catalog reads the flags).
- [x] T013 `ResourceReferences.IsRetired` and `CheckLine(…, string? retiredFix = null)` (`ResourceReferences.cs:12-102`, the lenient read
  records `retired: true` of well-formed rows only); `IapConfigRules` grant lines pass `retiredFix` (`src/GameServer.Modules.Iap/IapConfigRules.cs:74`,
  FR-040). Done when: tests — `ResourceReferences` unit (retired grant line with fix → line `resource '{id}' is retired in resources.json`;
  without fix → none; non-boolean `retired` → not retired, the economy rule reports it once); `tests/GameServer.Platform.Web.Tests/IapConfigRulesTests.cs`
  gains "`iap.json` grant of a retired resource → one line naming product, grant index and resource"; existing IAP rule tests unchanged.
  Effort S.
  — `ResourceReferences.IsRetired` (first well-formed row, JSON `true` only) and `CheckLine(…, string? retiredFix = null)` (the unknown
  line wins over the retired one); `IapConfigRules` grant lines pass the FR-040 fix. Tests: `ResourceCatalogFlagsTests` (probe rule:
  `IsRetired`, grant with fix → line, price without fix → none, non-boolean → not retired), `IapConfigRulesTests` retired grant line.

Checkpoint 1: commit `feat(economy): resource flags clientVisible, ledger, retired in resources.json (027 T010-T013)`; Platform,
Platform.Web, SampleGame tests green in-memory and File.

## Phase 2 — Hidden resources (US2, FR-010..FR-018)

- [x] T020 State members `WalletState.HiddenBalances`, `InventoryState.HiddenItems` (nullable, ordinal, XML doc FR-010) and
  `WalletState.BalanceOf`, `InventoryState.QuantityOf` (FR-012; checked sum; 0 when absent). Done when:
  `tests/GameServer.Platform.Web.Tests/StorageConformanceTests.cs` passes for both states with the members set; the host's compact startup
  round trip has no line for `wallet` / `inventory`; T002 pins green unchanged (a null member is not written); unit tests of
  `BalanceOf` / `QuantityOf` (visible only, hidden only, both, overflow of the sum → `OverflowException`). Effort S.
  — `WalletState.HiddenBalances` / `InventoryState.HiddenItems` (nullable, no initializer) and `BalanceOf` / `QuantityOf` (checked sum).
  `StorageConformanceTests` gains a case with the members set; T002 pins green unchanged; reader unit tests in
  `EconomyPlacementTests` (visible, hidden, both, absent, overflow → `OverflowException`).
- [x] T021 Placement and normalization (FR-011, FR-013): internal `EconomyStates.With(...)` (new file
  `src/GameServer.Modules.Economy/EconomyStates.cs`) used by `Apply` (`EconomyOperations.cs:130-139`); `Balance` and `Fits` read through
  `BalanceOf` / `QuantityOf` (`:36-42`, `:108`). Done when: new `tests/SampleGame.Tests/EconomyPlacementTests.cs` (kit
  `CommandContextDouble`, test catalog) — grant of a hidden currency lands in `HiddenBalances`, of a hidden item in `HiddenItems`; 0 removes
  the key and an empty hidden member becomes null; a visible key of a now-hidden resource moves on the next write of **another** resource
  of that aggregate (balance unchanged, ledger count = 1 for the written resource only); hidden → visible moves back; an unknown key is never
  moved; a key in both members is merged; a merge overflow throws `InvalidOperationException` naming the resource; a state needing no move
  is written with equal dictionaries (T002 pins and every existing economy test green). Effort M. Depends on T010, T020.
  — `src/GameServer.Modules.Economy/EconomyStates.cs` (`With(wallet|inventory, catalog, resource, value)`): no move needed → the pre-027
  write (copy of the holding member, the other member kept); else copy both, move misplaced catalog keys (checked merge →
  `InvalidOperationException` naming the key), set the resource, empty hidden → null. `Apply`, `Balance` (and so `Fits`) go through it.
  `tests/SampleGame.Tests/EconomyPlacementTests.cs`: 14 cases incl. flips both ways, unknown key, key in both, merge overflow.
- [x] T022 Wire mappers declare the hidden members (`src/GameServer.Modules.Economy.Adapters/EconomyModule.cs:65-76`, FR-014). Done when:
  `tests/GameServer.Platform.Web.Tests/WireConformanceTests.cs` and `WireMapperRegistrationTests.cs` green with the hidden paths; a
  `TestHost` test (new `tests/SampleGame.Tests/EconomyHiddenSectionTests.cs`, theory in-memory + File, test config with a hidden currency
  `stat` and a visible `gold`) — command `updates`, login sections and a replayed response carry `gold` and never `stat`; the `wallet`
  section is still in `updates` when only `stat` changed (FR-017). Effort M. Depends on T021.
  — `EconomyModule` mappers declare `Hidden(nameof(…HiddenBalances / HiddenItems))`. `WireConformanceTests`: the four probes that reuse
  `WalletState` declare the same hidden member (else they report `HiddenBalances` as not on the wire). `WireMapperRegistrationTests`:
  `ReplaceWireMapper` carries `HiddenBalances` over next to the replacement's own hidden member (the carry-over case).
  `tests/SampleGame.Tests/EconomyHiddenSectionTests.cs` (in-memory + File): command `updates`, replay, re-login and snapshot carry
  `gold` only; the `wallet` section is in `updates` when only `stat` changed.
- [x] T023 Wire catalog export: `hiddenMembers` for `wallet` (`HiddenBalances`) and `inventory` (`HiddenItems`) (BC-8). Done when:
  `tests/GameServer.Platform.Web.Tests/WireContractExportTests.cs` / `WireCatalogTests.cs` snapshots refreshed and reviewed (only these
  two entries change); `sdk/unity/com.gameserver.client/Runtime/Generated/*` byte-identical after the WireGen verify step
  (`tests/GameServer.WireGen.Tests` green; no proto change); consumer fixture (`tests/ConsumerFixture`) build green. Effort S.
  Depends on T022.
  — `WireCatalogTests.The_sample_host_export_lists_the_declared_hidden_members`: `wallet` → `["HiddenBalances"]`, `inventory` →
  `["HiddenItems"]` (only these two entries changed; there is no committed export JSON). WireGen and Client tests green; no file under
  `sdk/` or `proto/` changed; `tests/ConsumerFixture` builds in the solution.
- [x] T024 Other-player query strip (FR-015): test module in `tests/GameServer.Platform.Web.Tests/` (beside `QueryProbe.cs`) with an
  `AnyPlayer` query reading `wallet`; the startup hidden-member check (`WireCatalogRules.cs:196-205`) has no line; over HTTP (TestHost,
  in-memory + File) the handler of player B reading player A sees `HiddenBalances == null` and A's visible balances; A reading itself sees
  both; `QueryContextDouble` gives the same (`QueryContextDoubleTests.cs`). Done when: those tests green. Effort M. Depends on T022.
  — `tests/GameServer.Platform.Web.Tests/EconomyHiddenQueryTests.cs`: probe module (`eprobe.wallet`, AnyPlayer, reads `wallet`); the
  host starts (no hidden-member line); over HTTP (in-memory + File) B reading A sees `hidden:null`, A reading itself sees
  `stat=7`; `QueryContextDouble` gives the same. **Deviation (place):** the probe lives in the test file, not in `QueryProbe.cs`.
- [x] T025 GM view (FR-016): `tests/GameServer.Gm.Tests/GmCompactStateViewTests.cs` gains "a player with a hidden currency → the view's
  `wallet` state has `hiddenBalances`". Done when: green. Effort S. Depends on T021.
  — `GmCompactStateViewTests.A_wallet_with_a_hidden_currency_shows_its_hidden_balances` (seeded compact wallet → view state
  `{"balances":{"gold":3},"hiddenBalances":{"stat":7}}`).

Checkpoint 2: commit `feat(economy): hidden resources stored in a hidden state member, off the wire (027 T020-T025)`; Platform.Web,
SampleGame, Gm, WireGen tests green in-memory and File.

## Phase 3 — Unledgered resources, clamped operations, retired resources (US1, US3, US4, FR-020..FR-035)

- [x] T030 `Ledger = false` skips the `ledger` event in `Apply` (`EconomyOperations.cs:141-142`, FR-020). Done when: tests in
  `tests/SampleGame.Tests/EconomyPlacementTests.cs` (or new `EconomyLedgerFlagTests.cs`) — grant / debit of an unledgered resource → no
  `ledger` outbox entry, the ledgered one beside it → one; an account-initializer grant of an unledgered resource → no entry
  (`CommandContextDouble` initializer double). Effort S. Depends on T021.
  — `Apply` and the clamped operations share one private `Write` (placement + `if (definition.Ledger)` ledger event).
  `tests/SampleGame.Tests/EconomyLedgerFlagTests.cs`: grant/debit/hidden item of unledgered resources → only `gold` recorded; clamped
  operations → none; `SampleAccountInitializer` on the initializer double with an unledgered `gold` → wallet written, outbox empty.
- [x] T031 `GrantUpTo`, `DebitUpTo`, `EconomyChange` (FR-021). Done when: new `tests/SampleGame.Tests/EconomyClampTests.cs` — partial,
  full, zero-applied (no `Set`: `context.Written<WalletState>` null when nothing else wrote; no ledger entry), quantity 0 / negative →
  `INVALID_QUANTITY`, unknown → `UNKNOWN_ITEM`, `GrantUpTo` on retired → `RESOURCE_RETIRED`, `DebitUpTo` on retired works, `GrantUpTo` with
  the balance above a lowered cap → applied 0, `long.MaxValue` quantity → clamped without overflow; ledger record carries the applied delta
  and the balance after; a hidden resource is placed per FR-013. Effort M. Depends on T030, T033 (error code) — implement T033's code
  constant first.
  — `EconomyOperations.GrantUpTo` / `DebitUpTo`, `EconomyChange` (in `EconomyModel.cs`; errors carry `Applied = 0` and the balance
  before, 0 for an unknown resource). `tests/SampleGame.Tests/EconomyClampTests.cs` (14 cases: partial, full, 0 applied → no write and
  no record, above a lowered cap, `long.MaxValue` both ways, ≤ 0, unknown, retired, hidden placement, ledger delta/balanceAfter).
- [x] T032 Debit never refused for `maxQuantity` (FR-024, BC-3): `Next` checks the cap for positive deltas only
  (`EconomyOperations.cs:147-165`); `Fits` unchanged. Done when: test "balance 50, cap lowered to 10, `Debit 5` → 45; `Grant 1` →
  `QUANTITY_LIMIT_EXCEEDED`"; grep of `tests/` for debits asserting `QUANTITY_LIMIT_EXCEEDED` finds none left (list any changed test in this
  task). Effort S.
  — `Next` checks the cap for `delta > 0` only. `EconomyRetiredTests.A_balance_above_a_lowered_cap_can_be_debited_but_not_granted`
  (50 → `Debit 5` → 45; `Grant 1` → `QUANTITY_LIMIT_EXCEEDED`; `Fits` false). Grep of `tests/`: no debit asserted
  `QUANTITY_LIMIT_EXCEEDED` (the four hits are grants); no existing test changed.
- [x] T033 Retired (FR-030..FR-034): `EconomyErrors.ResourceRetired` (11006) in `All`; `Apply` refuses positive deltas of a retired
  resource after the unknown check; `Fits` false; `cheat.grant` inherits it. Done when: tests — `Grant` retired → `RESOURCE_RETIRED`, nothing
  written; `Debit` retired → OK, key removed at 0; `Fits` with a retired grant → false; `cheat.grant` over HTTP (TestHost, Dev profile) →
  `RESOURCE_RETIRED`; `EconomyErrors.All` range test green; retired + hidden stays hidden after a debit (FR-034). Effort S.
  — `ResourceRetired` (11006) in `All` (landed with T010); `Apply` refuses `delta > 0` of a retired resource after the unknown check;
  `Fits` needs `Retired: false`. `tests/SampleGame.Tests/EconomyRetiredTests.cs`: grant refused / nothing written, debit to 0 removes
  the key, `Fits`, retired + hidden stays hidden, the code's number/name/status, `cheat.grant old_key` over HTTP (in-memory + File)
  → `RESOURCE_RETIRED` with no receipt. A retired row granted by the shared `iap.json` fails the start (seen while writing the test).
- [x] T034 GM (FR-045, FR-046): `economy.resource_options` labels (`EconomyModule.cs:45-49`); `economy.adjust` behaviour follows from
  T030–T033. Done when: `tests/GameServer.Gm.Tests/GmOptionRoutesTests.cs` — labels `X`, `X (hidden)`, `X (retired)`, `X (hidden,
  retired)`, still sorted by id; `GmAdjustTests.cs` — positive delta on retired → `RESOURCE_RETIRED`, negative → balance down + audit
  before/after; unledgered resource → audit entry present, no ledger entry; adjust down from above a lowered cap → OK. GM OpenAPI
  snapshot unchanged. Effort S. Depends on T030, T032, T033.
  — `EconomyModule.OptionLabel`. **Deviation (place):** the cases are in new `tests/GameServer.Gm.Tests/GmEconomyFlagsTests.cs` (own
  `resources.json` with hidden / retired / capped rows) instead of `GmOptionRoutesTests` / `GmAdjustTests`, which keep the shared
  config: labels sorted by id; `+1` retired → `RESOURCE_RETIRED`, no audit; `-4` retired → 0, audit before/after, ledger `-4`;
  unledgered `stat` → audit, no ledger, not in the wallet section; `capped` 50 above cap 10 → `-5` OK, `+1` refused. GM OpenAPI
  snapshot unchanged.

Checkpoint 3: commit `feat(economy): ledger flag, GrantUpTo/DebitUpTo, retired resources, debit above a lowered cap (027 T030-T034)`;
SampleGame, Gm, Platform.Web tests green in-memory and File.

## Phase 4 — IAP paths (FR-041..FR-044)

- [x] T040 Read-only resolver returning a retired resource → `INTERNAL` with `the retired resource '{id}'`
  (`src/GameServer.Modules.Iap/IapGrantResolver.cs:128-160`). Done when: `tests/SampleGame.Tests/IapGrantResolverHandlerTests.cs` case,
  nothing committed, claim free. Effort S. Depends on T033.
  — `IapGrantResolver.Problem`: retired check right after the unknown one. `IapGrantResolverHandlerTests.InvalidAnswers` gains
  "the retired resource 'relic'" (throws naming the resolver → `INTERNAL`, nothing committed, as the unknown-resource row).
- [x] T041 Parked entry with a retired grant (FR-042): check in `IapDeliverParkedHandler` after the unknown check
  (`IapParkedHandlers.cs:48-53`); `IIapReporter.ParkedResourceRetired` with empty default body (`IIapReporter.cs`); Warning in
  `src/GameServer.Modules.Iap.Adapters/IapDiagnostics.cs` (FR-042 text). Done when: `tests/SampleGame.Tests/IapParkingHandlerTests.cs` —
  entry kept, reporter called once per run, other entries still delivered; un-retiring the resource then delivers it; a `CapturedLog` test
  of the Warning text. Effort S. Depends on T033.
  — `IapDeliverParkedHandler` check after the unknown one; `IIapReporter.ParkedResourceRetired` (empty default body);
  `IapReporter` Warning with the FR-042 text. Tests: `IapParkingHandlerTests` (kept, reported once per run, later entries delivered,
  un-retired → delivered); `IapParkingHttpTests.An_entry_granting_a_resource_retired_after_parking_is_kept_and_warned` (two hosts on one
  store, before/after config; exact Warning text, twice in two runs) instead of a `CapturedLog` unit test.
- [x] T042 `iap.json` path with a retired grant in a hand-built catalog (FR-043): purchase parks (no `IapGrants.Apply` exception), delivery
  keeps it. Done when: handler test green; the 024 IAP goldens unchanged. Effort S. Depends on T041.
  — No production change needed (`Fits` says false, so the purchase parks). `IapParkingHandlerTests.A_purchase_granting_a_retired_
  resource_parks_and_delivery_keeps_it`. 024 IAP goldens green unchanged.

Checkpoint 4: commit `feat(iap): retired resources in resolver output and parked purchases (027 T040-T042)`.

## Phase 5 — Sample game end to end (FR-050..FR-052)

- [x] T050 Sample config and code: `samples/SampleHost/config/base/resources.json` rows `gold_earned`, `trophy`, `old_key` (FR-050);
  `battle.json` optional `trophies: {win, loss}`; `SampleGameConfigRules` (`samples/SampleGame/SampleGame/SampleGameConfigRules.cs`) checks
  `trophies` and passes `retiredFix` for rewards/drops (`:123`) and shop grants (`:274`); rule `sample.account` (`:30`, `:150-154`) adds
  "startingGold grants 'gold', which is retired in resources.json" via `ResourceReferences.IsRetired`; `EndBattleHandler`
  (`samples/SampleGame/SampleGame/BattleHandlers.cs:120-170`) — win: `GrantUpTo("gold_earned")` per gold line when the catalog has it,
  `GrantUpTo("trophy", win)`; loss: `DebitUpTo("trophy", loss)`; the battle catalog reads `trophies` (absent → no trophy change).
  `tests/Shared/config` unchanged. Done when: `tests/SampleGame.Tests/SampleConfigRulesTests.cs` (trophies rule lines, retired reward →
  line), `ConfigCatalogHostTests.cs`, `CatalogLoadAgreementTests.cs` green; handler tests in `tests/SampleGame.Tests/BattleTests.cs`
  (double): win adds `gold_earned` hidden + trophies, ledger lines only for `gold`/`potion`/`trophy`; loss at 3 trophies with loss 5 → 0,
  one ledger line `-3`; loss at 0 → no write of `wallet`. Effort M. Depends on phase 3.
  — Sample config rows + `trophies {win 30, loss 20}`; `BattleCatalog.Trophies` (`BattleTrophies`); rule `sample.battle` checks
  `trophies` (`win` 0..trophy cap, no cap without a `trophy` row; `loss` ≥ 0) and passes `retiredFix` for rewards/drops; shop grants
  (not prices) pass it; `sample.account` reports a retired gold. `EndBattleHandler`: `GrantUpTo(gold_earned)` after each granted gold
  line (rewards and drops), `GrantUpTo(trophy, win)`, loss `DebitUpTo(trophy, loss)`; any error rejects. `SampleConfigRulesTests` +12
  cases (42 green); `ConfigCatalogHostTests`, `CatalogLoadAgreementTests` green. Deviation: the double tests are a new
  `tests/SampleGame.Tests/EndBattleEconomyFlagsTests.cs` (`BattleTests.cs` is HTTP-only), plus a win near the trophy cap (+10).
- [x] T051 HTTP scenarios (new `tests/SampleGame.Tests/EconomyFlagsHttpTests.cs`, theory in-memory + File, `GameHttp.StartSampleHostAsync`
  on the committed SampleHost config): win → `wallet` section has `gold`, `trophy`, no `gold_earned`; GM player view has
  `hiddenBalances.gold_earned`; the analytics ledger JSONL has no `gold_earned` record; loss at 0 trophies; `cheat.grant old_key` →
  `RESOURCE_RETIRED`; GM `economy.adjust old_key +1` → `RESOURCE_RETIRED`, seeded balance (test seam) then `-n` → 0. Done when: green on
  both stores; existing SampleGame HTTP tests and config-version pins unchanged. Effort M. Depends on T050.
  — Deviation: the file is `tests/GameServer.Gm.Tests/EconomyFlagsHttpTests.cs` (the GM client helpers live there);
  `GmTestHost.StartAsync` gained `storeKind` and runs on `StorageFootprint.SampleHostConfigPath()` (FullGame + GM, so the stage-pack
  resolver is not registered; unused here). 6 green (3 cases × in-memory/File). The ledger check filters `sourceType = battle` (the
  account's starting gold has a record). SampleGame 608 / Gm 353 / Web 1171 green, config-version pins unchanged.
- [x] T052 Kit receipt parity of a battle with the hidden counter (`ReceiptParityTests` pattern): host and double measure the same receipt.
  Done when: green. Effort S. Depends on T050.
  — `ReceiptParityTests.A_battle_end_with_the_hidden_gold_counter_measures_the_same_in_the_host_and_the_double` on the SampleHost
  config (stored wallet has `hiddenBalances.gold_earned`); 0 bytes difference.
- [x] T053 **Couchbase gate** (FR-052): `tests/GameServer.Platform.Couchbase.IntegrationTests/CouchbaseEconomyTests.cs` — a hidden
  balance written and read back (compact, `hiddenBalances` present; an account without hidden resources stores the T002 bytes); the T024
  other-player query on Couchbase strips it. Done when: test compiles and skips without Couchbase like its neighbours; run results recorded
  in T072. Effort S. Depends on T024, T050.
  — Two tests (round trip + other-player strip with an own probe query module; v0.8.0 bytes `{"balances":{"gold":5,"gem":2}}`);
  compile, skip without `COUCHBASE_CONNSTR`. Results in T072.

Checkpoint 5: commit `feat(sample): hidden gold counter, clamped trophies, retired key (027 T050-T053)`.

## Phase 6 — Docs (FR-055) — may run in parallel with phase 5 after checkpoint 4

- [x] T060 PCR economy (`docs/pcr/economy.md`): header (framework version line), aggregate table (hidden members, null when empty),
  `resources.json` schema with `clientVisible` / `ledger` / `retired`, operations table (`GrantUpTo`, `DebitUpTo`, `EconomyChange`,
  `BalanceOf` / `QuantityOf`, debit-above-cap, placement + normalization), error table 11006, config lines table (3 new lines), GM section
  (labels, adjust rules), section table (Hidden column: `HiddenBalances` / `HiddenItems`), lifecycle of a retired resource, lifetime-counter
  recipe, "Breaking (slice 027)" list. Done when: every FR-0xx of the spec that changes economy behaviour is findable in the PCR (checklist
  under this task). Effort M.
  — `docs/pcr/economy.md` (Vietnamese, as the page): header (v0.8.0 + 025 + 027, module 0.3.0), aggregate table + hidden-member
  paragraph, flags table, operations table (`GrantUpTo`, `DebitUpTo`, `Balance`, `Debit` without cap check, `Fits` retired),
  `EconomyChange`, placement/normalization, counter recipe, retired lifecycle, ledger line, 11006, 3 config lines +
  `ResourceReferences.IsRetired` / `retiredFix` / `ConfigJson.OptionalBoolean`, GM labels and adjust rules, cheat, section table
  (Hidden column), initializer note, ledger table, "Breaking (slice 027)". Checklist: FR-001..005 ✓ (flags, rule lines, no
  cross-flag rule, IsRetired/CheckLine, 0.3.0); FR-010..018 ✓; FR-020..024 ✓; FR-030..035 ✓; FR-040..044 → PCR iap (T061);
  FR-045, FR-046 ✓; FR-050..052 → PCR sample-game (T061).
- [x] T061 PCR iap (retired rows: rule line FR-040, resolver output FR-041, parked FR-042, self-granting FR-044); PCR sample-game (FR-050
  config and battle behaviour); module-authoring l. 234 (`CheckLine` `retiredFix`). Done when: the three pages updated. Effort S.
  — PCR iap: header, rule line (FR-040), resolver output problem (FR-041), parked retired entry + Warning text (FR-042), `iap.json`
  path parks (FR-043), self-granting `RESOURCE_RETIRED` (FR-044), reporter list. PCR sample-game: battle behaviour, `trophies` and
  retired rule lines, sample config rows, account line. module-authoring (§ config rules, l. 232-238): `OptionalBoolean`,
  `CheckLine(… retiredFix)`, `IsRetired`.
- [x] T062 Consumer guide new §18 "Economy resources: hidden, unledgered, retired, clamped" (`docs/guides/consumer-guide.md`, after §17):
  flags table, counter recipe (zh-pvp shape: classification in game code + `GrantUpTo` on a `ledger: false` row), `DebitUpTo` for
  penalties vs `Debit` for prices, retire lifecycle, reading hidden balances (`BalanceOf`), kit test recipe; §11 bump checklist line for
  027; example code compiled as a test (`tests/SampleGame.Tests/ConsumerGuideEconomyExampleTests.cs`, 023 T046 pattern). Done when: the
  example test is green and the snippet in the guide equals the compiled one (existing doc-snippet check if any, else reviewed). Effort M.
  — Deviation: the section is **§19** (025 already added §18 "Stores and analytics for jobs"; if 026 also adds a §19, round close
  renumbers). §19.1-19.6 (flags, reading, counter recipe, penalties vs prices, retire lifecycle, kit test); §9 error table row
  `RESOURCE_RETIRED`; §11 bump line for 027. `tests/SampleGame.Tests/ConsumerGuideEconomyExampleTests.cs`: the §19.3 class compiled
  verbatim (`GuideGameCash`), the §19.6 test compiled with the sample's handler/module names (checked equal line by line otherwise),
  + full-counter case; 2 green. The §19.4 `DebitUpTo` fragment is illustrative (reviewed, not compiled).
- [x] T063 Doc sweep: `README.md`, `templates/module/README.md`, `docs/html/*.html`, `docs/pcr/platform.md` — grep `resources.json`,
  `maxQuantity`, `EconomyOperations`, `Balances`; update any statement that says "every balance goes to the client", "every change writes a
  ledger record" or "the floor/cap applies to debits". Done when: grep results listed under this task, each changed or marked "still true".
  Effort S.
  — Grep results: `README.md`, `templates/module/README.md`: no hit. `docs/html/01-gioi-thieu.html:606`, `02-them-command.html:1127`
  (quoted `maxQuantity` rule line): still true. `docs/pcr/platform.md:1519` (game rule on `resources.json`), `:1651` (015 BC-1),
  `:1696` (ledger entries per receipt), `:1702` (sample initializer grant): still true. Extra: `docs/guides/analytics.md:11`, `:117`
  said every resource change has a ledger record / the sum equals the balance → now name `"ledger": false` resources as the exception.

Checkpoint 6: commit `docs(economy): resource flags, clamped operations, retired lifecycle (027 T060-T063)`.

## Phase 7 — Release and verify

- [x] T070 `specs/027-economy/release-notes-draft.md` in the format of `specs/024-iap-grant-resolver/release-notes-draft.md`: status,
  **Fixed** (FG-049, FG-017 visibility/floor — audit part was 019/DG-396 —, FG-056), **Unchanged** list (proto, SDK, Unity package, `ledger`
  v1 fields, `payment`, receipts, collections, provisioning, descriptors, floor 0), Implementation (commits per phase, deviations),
  sections per feature, Breaking changes table `027/BC-1..BC-8` with "how it surfaces" and fix, **zh-pvp migration checklist** (spec items
  1–7) re-read read-only against the current `deadgate-server` HEAD (record the commit; every file:line verified or corrected), Decisions
  taken without the owner ([DEFAULT] list of the spec), Verification (test totals), VERIFY table (T072 items), Known limitations (flip lag,
  no automatic cleanup, initializer + retired). Done when: the draft exists and names only shipped types/files. Effort M. Depends on phases
  1–6.
  — `specs/027-economy/release-notes-draft.md` (024 format): status, Fixed, Unchanged, Implementation (7 commits, deviations), per
  feature sections, BC-1..BC-8, zh-pvp checklist (8 items) re-read at `deadgate-server` `ba381cc` (= HEAD of `develop`; every file:line
  verified at that commit — its working tree has uncommitted DG-488 work), [DEFAULT] list, Verification, VERIFY V-CB20..V-CB23, known
  limitations, T074 hand-off texts.
- [x] T071 `--no-incremental` Release build 0 warnings; full suite in-memory and File; architecture tests and the Unity SDK public API pin
  (`tests/GameServer.Client.Tests/TestData/sdk-public-api.txt`, expected unchanged) green. Done when: totals recorded in the draft and here.
  Effort S.
  — `--no-incremental` Release build 0 warnings / 0 errors. Full suite 4 059 tests: in-memory 3 904 passed / 155 skipped / 0 failed;
  File 3 904 / 155 / 0 (baseline 3 944 / 3 791 / 153). `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99; SDK public API pin
  unchanged.
- [x] T072 Couchbase / gate items (VERIFY V-027-1..3): T053 tests; `CouchbaseStoreConformanceTests` + `SampleHostFlavorTests` serial
  (`-- --parallel none`); storage footprint measurement (`StorageFootprintMeasurement.cs`) unchanged for the sample account without hidden
  resources. Done when: results (pass / not run + reason) in the draft's VERIFY table. Effort S.
  — Local Couchbase EE 7.6.13, `-- --parallel none`, full IT project: 191 / 185 passed / 4 skipped / 2 failed. V-CB20 pass. V-CB21
  failed on exact text (Couchbase returns `{"gem":2,"gold":5}`; in-memory/File keep the writer's order, probed) → test now compares
  JSON-equal + same length; rerun pass. `CouchbaseProvisioningTests.A_missing_collection_…` failed twice (index creation query
  timeout in the out-of-process host's provision step; 027 touches no provisioning) → open for the round gate. Footprint measurement
  pass (the sample account now holds `gold_earned` / `trophy`). Rows V-CB20..V-CB23 in the draft. Correction (review r1 n3): "unchanged"
  was not measured at the time; measured in T091 — every collection is byte-identical to the baseline except `pa_wallet` (+49 bytes,
  the sample account's `gold_earned` / `trophy`).
- [ ] T073 tech-lead review; fix; re-review until APPROVE. Done when: review sections appended here with every finding fixed or accepted by
  the owner. Effort M.
  — Not done by the implementing session: left to the orchestrator (separate reviewer). Branch `027-economy` is ready for review.
- [x] T074 Hand-off to round close: the 027 section for `docs/releases/v0.8.1.md` (intro line, fixed FG ids, BC rows, zh-pvp items) and the
  round summary row in `AgentMemories/features/improve-r3/00_summary.md`. Done when: both texts are ready (round close writes the release
  page). Effort S.
  — Both texts are in the draft's section "Hand-off to round close (T074)". `00_summary.md` is not edited here (avoid merge conflicts
  with 025/026/028; round close writes it and the release page).

## Review r1 (tech-lead, CONDITIONAL — 2026-12-05)

Fixed in the `027-economy` worktree. Every finding has a task; tests named in the commit.

- [x] T080 **M1** case-insensitive catalog flag names vs exact-name rules. — `EconomyConfigRules.CheckFlagNames`: a flag written in
  another case → `… row {n}: 'Retired' must be written 'retired'. Fix: rename it 'retired' (FG-056).` (`FG-017` for `clientVisible` /
  `ledger`); non-boolean values keep their line. `ResourceReferences.Read` keeps exact names. Tests: `EconomyConfigRulesTests` (theory),
  `ResourceCatalogFlagsTests.A_flag_in_another_case_is_a_config_error_at_startup` (the "upper" row is gone), `IapConfigRulesTests` and
  `ConfigStartupReportTests` (an `iap.json` grant of a resource written `"Retired": true` / `"Retired": "yes"` fails the start with the
  rule line). Commit `0b3963b`.
- [x] T081 **M2(a)** wire mappers drop catalog-hidden keys (flip lag). — New platform client state filters
  (`IClientStateFilter`, `ClientStateFilter<TState>`, `ClientStateFilters`, `AddClientStateFilter<TState>`), applied by
  `AggregateWireMapperRegistry.ToPayload` before any mapper (sections at login and snapshot, command `updates`, replay — all through
  `SectionWriter`) and by `QueryContext` to another player's state (020). A separate registration, not a services-aware mapper overload: it survives
  `ReplaceWireMapper` (factory mappers cannot be replaced, and an override would drop a mapper-embedded rule), it is created lazily (the
  catalog exists only after the config phase; provision mode never builds it), and the mapper API, the 020 hidden-member/startup checks,
  the bare-module kit conformance and the export (`hiddenMembers`) are unchanged. Economy: `EconomyClientViews.Wallet` / `Inventory`.
  Stored bytes and goldens unchanged (same instance when nothing is hidden). `QueryRunner` gains the dependency (BC-12). Kit:
  `QueryContextDouble` and `WireConformance.CheckAll` apply no filter (documented). Tests: `EconomyClientViewTests`,
  `EconomyHiddenSectionTests` (flip over replay, login, snapshot, next write), `EconomyHiddenQueryTests` (flip query),
  `WireMapperRegistrationTests` (filter before a replaced mapper, lazy creation, type mismatch message). Commit `03bd7ce`.
- [x] T082 **M2(b)** IAP results and section. — `iap.purchase` `Granted` / `Parked`, self-grant `granted`, `iap.deliver_parked`
  delivered grants go through `IapClientViews.Grants`; section `iap` through filter `<IapState>` (`IapClientViews.State`); stored parked
  entries keep every grant. Tests: `IapParkingHandlerTests`, `IapParkingHttpTests`. Commit `03bd7ce`.
- [x] T083 **M2(c)** `cheat.grant` keeps returning the hidden `BalanceAfter` (Development/Test tool, never in Production); documented in
  consumer guide §19.1 and PCR economy "Cheat". No code change.
- [x] T084 **M2(d)** consumer guide §19.1 (flag row, flip paragraph, exact names), PCR economy (flag table, client state filter
  paragraph, section paragraph, breaking list), PCR iap, PCR platform (client state filter API), module-authoring §5.2, release notes.
  Docs commit.
- [x] T085 **m1** retired counters. — Option chosen: a counter must not be retired while counted (stop counting first, then the §19.5
  lifecycle). Sample rule `sample.battle`: a retired `trophy` with `trophies.win` > 0 and a retired `gold_earned` are startup errors.
  Docs: guide §19.3, PCR economy, PCR sample-game. Tests: `SampleConfigRulesTests`. Commit `980ae43`.
- [x] T086 **m2** `iap.json` grant of a `"ledger": false` resource → startup error (`ResourceReferences.IsUnledgered`; `… has "ledger":
  false in resources.json, and a paid grant keeps its ledger record. Fix: … (ECO-06, IAP-01, FG-049).`). Resolver path: documented
  (game code the rule cannot read; guide §19.1, PCR iap "Resolver tự cấp"). Test: `IapConfigRulesTests`. Commit `0b3963b`.
- [x] T087 **m3** `GrantUpTo` / `DebitUpTo` with a negative stored balance. — Both refuse it explicitly before any arithmetic:
  `InvalidOperationException("negative stored balance of '{id}' ({n}); nothing is written. Fix: correct the stored balance by hand
  (slice 027).")` → `INTERNAL`, nothing committed; `GrantUpTo` uses checked arithmetic. Test: `EconomyClampTests` (theory). Commit
  `c75b05f`.
- [x] T088 **m4** guide §19.5 step 3 and PCR economy lifecycle: "re-add the row retired with the same `clientVisible`". Docs commit.
- [x] T089 **n1** `EconomyStates.With` takes the `ResourceDefinition` (uses `definition.ClientVisible`). Commit `c75b05f`.
- [x] T090 **n2** retired grant in an `iap.json` purchase: parks (FR-043 intent) with `reason` = `resource_retired`
  (`IapState.RetiredResourceReason`); over-cap entries keep `quantity_limit`. Test: `IapParkingHandlerTests`. Commit `03bd7ce`.
- [x] T091 **n3** footprint measured (`StorageFootprintMeasurement`, in-memory) at baseline `c58e9f8` and at `980ae43`: after the
  command list and 5 logins 18 documents / 6 447 → 6 496 bytes, after receipt expiry 9 / 1 312 → 1 361; the only difference is
  `pa_wallet` 112 → 161 (the sample account now holds `gold_earned` and `trophy` from won battles); every other collection is
  byte-identical. T072 line corrected.
- [x] T092 **n4** retired resource in an account initializer: host login answers `INTERNAL` (no account created), the kit
  `AccountInitializerDouble` reproduces it (`RESOURCE_RETIRED` from the grant). Test: `AccountInitializerDoubleTests`. Commit `980ae43`.
- [x] T093 Verification: `--no-incremental` Release build 0 warnings; full suite in-memory and File (totals below).
  — At the docs commit (code = `980ae43`): `--no-incremental` Release build 0 warnings / 0 errors. Full suite 4 088 tests: in-memory
  3 933 passed / 155 skipped / 0 failed; File 3 933 / 155 / 0 (+29 tests over T071).

## Review r2 (tech-lead — 2026-12-05)

Fixed in the `027-economy` worktree. Every finding has a task.

- [x] T094 **m1** client state filters checked at startup. — `IClientStateFilter.StateType`; `ClientStateFilters.Check(aggregates)` run
  by `GameServerApplicationExtensions.ValidateServices` (inside `MapPlayerApi`, after the config phase): one line per filter whose id
  is not a client-visible aggregate, whose state type differs from the aggregate's, or whose factory throws (a
  `GameServerStartupException` gives its own lines); each ends with "Fix:". A filter needing config or a catalog that is unavailable
  (provision, config already reported: the `Unavailable` marker) gives no line; when the config phase already reported errors the
  filters are not created (id and type are still checked), because a host's own throwing catalog registration is not marked
  unavailable and would repeat the `[catalog …]` line (`ConfigCatalogHostTests.A_throwing_host_factory_gives_the_host_line` pins the
  single line; found by the full suite). `AddClientStateFilter` registers a deferred filter
  (internal constructor `ClientStateFilter<TState>(id, Func<Func<TState, TState>>)`, failure kept): resolving the filters runs no
  factory, so `Apply` finds the aggregate's filters first and a failing factory fails only its own aggregate, without re-running.
  Deviation: `Apply` still reads the grouped dictionary first, but building it no longer runs any factory (the ids are known without
  creating the filter functions), which is what scopes the failure. Tests (`WireMapperRegistrationTests`):
  `A_client_state_filter_of_an_unknown_aggregate_fails_startup`, `A_client_state_filter_of_another_state_type_fails_startup`,
  `A_throwing_client_state_filter_factory_fails_startup`, `A_throwing_client_state_filter_factory_fails_only_its_own_aggregate`; each
  of the three startup tests fails with the check removed (checked). Docs: PCR platform, PCR economy, module-authoring §5.2.
  Commits `21836b0`, `31bd07b` (config-phase skip).
- [x] T095 **n1** a replay returns the stored result bytes: one sentence in consumer guide §19.1 and PCR iap ("Client không thấy
  resource ẩn"). Docs commit.
- [x] T096 **n2** `iap.proto` field 8 comment `// "quantity_limit" | "resource_retired"`; `Runtime/Generated/Iap.cs` regenerated with
  `dotnet run --project tools/GameServer.WireGen -c Release -- generate --config sdk/GameServer.Client/wiregen.json` (1 written, 5
  unchanged; the diff is the one doc comment line). Commit `0a38c1e`.
- [x] T097 **n3** consumer guide §19.1: "`clientVisible: false` hides the balance; the resource row itself ships with GetConfig when
  `resources.json` is in the manifest's `clientVisible` list." Docs commit.
- [x] T098 Verification: `--no-incremental` Release build 0 warnings; touched project `GameServer.Platform.Web.Tests` in-memory and File
  (1 187 tests: 1 183 passed / 4 skipped / 0 failed each) and `SampleGame.Tests` (627: 620 / 7 / 0 each); full suite at `31bd07b`
  4 092 tests: in-memory 3 937 passed / 155 skipped / 0 failed; File 3 937 / 155 / 0 (+4 tests over T093).

## r3 close review (round close, over `v0.8.0..improve-r3` — 2026-12-06)

Fixed on `improve-r3` (main worktree). Findings on 026 are listed here too, the round's last slice draft. n3 and n4 are not fixed:
`docs/releases/v0.8.1.md` "Known limitations and follow-ups".

- [x] T099 **M1** the player receipt lookup (`platform.receipt`) leaks hidden resources through outbox payloads. — `CoreEndpoints` sends
  `OutboxEntryView` with `entry_id` and `kind` only (`payload_json` empty; field kept: no proto, SDK or OpenAPI change; the Unity SDK
  never reads `Outbox`); the GM receipt view keeps the stored payloads. Test
  `EconomyHiddenSectionTests.The_player_receipt_of_a_pending_hidden_grant_carries_no_outbox_payload` (in-memory and File; fails without
  the fix, checked). 027/BC-14. Commit `4a8816b`.
- [x] T100 **M2** `wallet` / `inventory` at `schemaVersion: 2` with identity upgraders 1 → 2 ([DEFAULT], round orchestrator). —
  `EconomyAggregates.SchemaVersion`; IAP receipt goldens record `schemaVersions` 2 (only change); `EconomyStatePinTests`: v0.8.0
  document reads through the upgrader and is rewritten identical except `schemaVersion`; a v0.8.0 registration refuses a version 2
  document with `VERSION_AHEAD`. SC-006 / FR-018 reworded. 027/BC-13. Commit `e551577`.
- [x] T101 **M2 (split)** a split from a source with a client state filter is refused at startup in every host mode —
  `ClientStateFilters.CheckSplitSources`, run by `ValidateServices` (outside `MapPlayerApi`) and `ProvisioningRunner.ValidateAsync`
  (provision, census, bulk upgrade). Tests `StartupValidationTests.Split_from_the_wallet_fails_because_the_wallet_has_a_client_state_filter`,
  `Split_source_check_names_only_targets_of_a_filtered_source`. Commit `5f12f9d`.
- [x] T102 **m1** (026) `AggregateWritePlanner.MayWriteBack` looks at the Touches only (older version, split-materialized absent target,
  split source); `Changes` builds the written set only when it changes a source. Test
  `NoSplitAllocationTests.Write_backs_of_a_command_touching_no_split_aggregate_in_a_game_with_a_split_allocate_nothing`. Commit `72afa40`.
- [x] T103 **m2** (026) the bulk upgrade checks the token before each document and the pacer at the top of `WaitAsync`. Tests
  `AggregateUpgraderTests.A_cancellation_inside_a_page_stops_before_the_next_document_and_tears_no_transaction`,
  `The_pacer_sees_a_cancelled_token_even_when_no_wait_is_due` (both fail without the fix, checked). Commit `a889c88`.
- [x] T104 **n1** (026) `upgrade` line field `rewritten {target}={n}`; `DocumentsWritten` feeds `WroteNothing` and the runner's count.
  Test `A_stored_target_rewritten_during_the_source_pass_is_counted_and_the_pass_is_not_complete`; line docs (PCR platform §17,
  environments guide §6.2, 026 FR-065). Commit `abd1e4e`.
- [x] T105 **n2** (026) `CommandRunner` commits the receipt built by the write-back fit check (built twice, not three times). Commit
  `42c38f8`.
- [x] T106 Verification: see `AgentMemories/features/improve-r3/00_summary.md` "r3 close review".

## r3 close verify (verification review of the r3 close review fixes — 2026-12-06)

- [x] T107 **m1** SampleGame host test of a mixed store: `pa_wallet` / `pa_inventory` seeded at `schemaVersion: 1` (hidden keys in the
  visible member), `cheat.grant` on a visible and a hidden resource, a parked `iap.purchase`. Both documents stored at version 2 with
  every balance and item kept (hidden ones included); the receipt lists the write-back. `cheat.grant` touches both aggregates, so the
  parked purchase runs on a second player whose wallet is still at version 1: unchanged, written back, `wallet` in the receipt's
  aggregates and in `updates`. Test `EconomyMixedStoreTests` (InMemory and File; fails with `WriteBackUpgrades=false`, checked). Commit
  `401c716`.
- [x] T108 **m2** `AggregateMaintenanceHostTests.A_split_from_a_filtered_source_exits_1_with_its_line_in_every_store_host_mode`
  (upgrade, census, provision; `StartupValidationTests.WalletSplitModule` made internal). Commit `1e8d879`.
- [x] T109 **n1** `ClientStateFilters.CheckSplitSources` gives a `[client state filters] the split rule … could not be checked` line with
  the reason and a Fix when a registration cannot be resolved and some aggregate is split (no line without a split). Test
  `StartupValidationTests.Split_source_check_says_the_rule_could_not_be_checked_when_a_registration_fails`. Commit `9251ee8`.
- [x] T110 **n2** `core.proto` `OutboxEntryView.payload_json` comment (027/BC-14); Unity `Runtime/Generated/gameserver/core/v1/Core.cs`
  regenerated with WireGen (doc comment only); the SDK public-API pin and WireGen goldens are unchanged. Commit `d7c5cc6`.
- [x] T111 **n3** 026 FR-065 lists the upgrade exit codes 0/1/3/4/5/6 (PCR platform §17, consumer guide §20.1). Commit `962435a`.
- [x] T112 Verification: `dotnet build -c Release` 0 warnings; InMemory and `GAMESERVER_TEST_STORE=File` both: Platform.Tests 1082
  (4 skipped), Platform.Web.Tests 1240 (4 skipped), SampleGame.Tests 642 (7 skipped), Client.Tests 402 (2 skipped), WireGen.Tests 121,
  0 failed.

## Dependency summary

Phase 0 → 1 → 2 → 3 → 4 → 5 → 7; phase 6 after checkpoint 4, parallel with 5. Inside phase 3: T033's error constant first, then T030,
T031, T032, T034. T023/T024/T025 depend on T022/T021 and may run in any order.

## Acceptance test map

| Spec scenario | Test (task) |
| --- | --- |
| US1-1, US1-2 | `EconomyClampTests`, `EconomyLedgerFlagTests` (T030, T031) |
| US1-3 | zh-pvp repository test after the bump (release checklist, T070) |
| US2-1 | `EconomyPlacementTests` (T021), `EconomyHiddenSectionTests` (T022), `EconomyFlagsHttpTests` (T051) |
| US2-2 | query strip tests (T024) |
| US2-3 | `GmCompactStateViewTests` (T025), T051 |
| US2-4 | `EconomyStatePinTests` (T002, T020) |
| US2-5 | `EconomyPlacementTests` flip cases (T021) |
| US3-1..US3-3 | `EconomyClampTests` (T031), existing debit tests |
| US3-4 | debit-above-cap test (T032), `GmAdjustTests` (T034) |
| US4-1 | T033, T034, T040, T051 |
| US4-2 | T033, T034, T051 |
| US4-3 | `IapConfigRulesTests` (T013) |
| US4-4 | `IapParkingHandlerTests` (T041) |
| US5-1 | `EconomyConfigRulesTests` (T012) |
| US5-2 | `GmOptionRoutesTests` (T034) |

## Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| 025/026 changed the same files (analytics fields, compact check, descriptors) | Med | T001 re-baselines lines; implement after both merges |
| Normalization changes stored bytes of existing accounts | High (SC-003/SC-006 broken, receipts differ) | T002 pins before any change; normalization writes equal dictionaries when nothing moves (T021 Done when) |
| Hidden resource leaks through a path not covered (replay, login, other-player query, replaced mapper) | High | T022 (updates, login, replay), T024 (query), 021 carry-over for `ReplaceWireMapper` covered by an added case in T022 |
| Export snapshot / consumer fixture churn | Low | T023 limits the diff to the two `hiddenMembers` entries |
| Sample changes move config-version pins | Med | sample features only in `samples/SampleHost/config`; `tests/Shared/config` untouched (T050, T051 Done when) |
| Retired resource granted by an initializer stops account creation | High in a game | docs (T060, T062), sample rule passes `retiredFix` for starting grants (T050) |
| Couchbase not available for the gate | Med | T053/T072 recorded as "not run" and carried to the round gate list |
