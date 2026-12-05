# PCR — sample.game

Module game mẫu (slice 003). Nguồn: SMP-01..05, 8.4, PLY-04/05, G7.

Đúng với framework v0.7.0 (phát hành 2026-11-04) + nhánh `017-gm-api-contract` và `019-storage-footprint`, `020-query-route`,
`024-iap-grant-resolver` (phát hành v0.8.0).

## Aggregate

| Aggregate | Collection | Client-visible | State |
| --- | --- | --- | --- |
| `progression` | `pa_progression` | có | `{level, xp, stage}` — `stage` = stage cao nhất đã mở; level = 1 + xp/100 |
| `battle` | `pa_battle` | có | `{activeBattle?, stats{started, won, lost, abandoned, expired}}` |

`activeBattle = {battleId, stage, startedAtUtc, expiresAtUtc, seed, configVersion, xp, rewards[], drops[]}` — phần
thưởng chụp lúc start (PLY-05).

Cả hai aggregate giữ `StateFormat.Standard` (slice 019): `ProgressionState` khởi tạo `Level`/`Stage` = 1 (compact sẽ bỏ số 0 và
đọc lại thành 1 — `StorageConformance.Check` báo), `ActiveBattle` có member `required` (startup từ chối compact). Envelope gọn
`{schemaVersion, rev, updatedAtUtc, state}` như mọi aggregate (PCR platform mục 25).

## Command → Touches / Reads

| Operation | Route | Touches | Reads |
| --- | --- | --- | --- |
| `battle.start` | `POST /api/v1/battle/start` | `battle` | `progression` |
| `battle.end` | `POST /api/v1/battle/end` | `battle`, `progression`, `wallet`, `inventory` | — |
| `shop.buy` | `POST /api/v1/shop/buy` | `wallet`, `inventory` | — |
| `progression.set` (GM) | `POST /gm/v1/players/{playerId}/progression` | `progression` | — |

**Query (slice 020):** `sample.player_card` (`POST /api/v1/sample/player-card`, `PlayerCardHandler`) đọc `profile` và
`progression` của **người chơi bất kỳ** (`QueryTarget.AnyPlayer`; cả hai client-visible), không transaction, không receipt,
không ghi. Request `PlayerCardRequest { player_id }` (rỗng → 400 `BAD_REQUEST`), result
`PlayerCardResult { player_id, display_name, level, stage }`: chỉ tên hiển thị rời khỏi profile (ban, xoá, identity ở lại
server). Người chơi không tồn tại, id sai dạng, đang chờ xoá hay đã purge → `PLAYER_UNAVAILABLE` (HTTP 200 trong
`QueryResponse`), không bao giờ mã tài khoản; aggregate hỏng không bắt → `AGGREGATE_UNREADABLE` (PCR platform mục 26).

Login (SMP-01) = module identity; IAPurchase (SMP-04) = module iap.

## Quy tắc

- Một trận mở; StartBattle khi đang có trận: `IBattleStartPolicy` mặc định Replace (`abandoned++`), Reject →
  `BATTLE_IN_PROGRESS`; trận đã quá hạn tính `expired++`.
- `battleId`, `seed` sinh xác định từ receipt (`ctx.NewId`/`NewSeed`); hạn 24 h (`battle.json` `battleHours`).
- EndBattle: không trận/sai id → `NO_ACTIVE_BATTLE`; quá hạn → commit xoá trận + `BATTLE_EXPIRED` (không thưởng);
  thua → `lost++`; thắng → thưởng qua Economy (`sourceType = battle`), xp, mở stage kế tiếp.
- Slice 027 (FR-050, FR-022): thắng → mỗi dòng thưởng `gold` (rewards và drops) được đếm thêm vào `gold_earned` bằng
  `EconomyOperations.GrantUpTo` ngay sau grant của nó (bộ đếm trọn đời: currency ẩn, không ledger, cap 10^15; bỏ qua khi
  `resources.json` không có `gold_earned`), rồi `GrantUpTo("trophy", trophies.win)` (kẹp ở cap); thua →
  `DebitUpTo("trophy", trophies.loss)` (lấy những gì có: thua ở 0 trophy không ghi `wallet`, không ledger). `battle.json` không có
  `trophies`, giá trị 0, hay `resources.json` không có `trophy` → không đổi trophy. Lỗi economy nào cũng từ chối command.
- Evidence = eligibility-only (`IBattleResultPolicy` thay được).
- Shop: `shop.json` `{items: {id: {price{resource, amount}, grant{resource, quantity}}}}`; quantity 1–100.

## GM (slice 004)

`progression.set`: profile `Gm`, permission `progression.edit` (catalog của module này). Body `{level?, xp?, stage?, reason}`;
ít nhất một trường, `level ≥ 1`, `xp ≥ 0`, `stage ≥ 1` (sai → 400); `stage > maxStage` → `STAGE_LOCKED`. Trường null giữ
nguyên. Audit ghi `before`/`after` (progression không có record ledger).

**Ví dụ tham chiếu của luật body GM (slice 017, FR-027)**: `SetProgressionBody`
(`samples/SampleGame/SampleGame.Adapters/SampleGameModule.cs`) khai mỗi khoảng giá trị một lần:

```csharp
public sealed record SetProgressionBody(
    [property: Range(1, int.MaxValue)] int? Level,
    [property: Range(0, long.MaxValue)] long? Xp,
    [property: Range(1, int.MaxValue)] int? Stage,
    string? Reason) : IGmCommandBody;
```

Server kiểm trước `toDomain` (`level: 0, xp: -1` → 400 `BAD_REQUEST` có `errors.level` và `errors.xp`, không receipt); GM
document hiện `minimum`/`maximum` (`xp` max `9223372036854775807`), `required: ["reason"]`. `toDomain` chỉ còn luật chéo field
"đặt ít nhất một trong level, xp, stage" → 400 **không** `errors` (document không biểu diễn được). Route có `summary`;
`x-gm-confirm: simple`.

## Error codes (40000–40099)

`STAGE_LOCKED` 40001, `BATTLE_IN_PROGRESS` 40002, `NO_ACTIVE_BATTLE` 40003, `BATTLE_EXPIRED` 40004 (commit),
`UNKNOWN_SHOP_ITEM` 40005, `BATTLE_RESULT_REJECTED` 40006, `PLAYER_UNAVAILABLE` 40007 (slice 020, query `sample.player_card`).

## Kiểm `battle.json` và `shop.json` khi khởi động (slice 015 — FG-018, FR-070)

Module khai hai file bắt buộc, mỗi file một luật (bảng dưới), và hai catalog
`ConfigCatalogDeclaration.Of(c => BattleCatalog.Load(c.Config), "battle.json")`,
`ConfigCatalogDeclaration.Of(c => ShopCatalog.Load(c.Config), "shop.json")` (platform build và đăng ký; `SampleGameModule` không
còn factory lazy, BC-8). Resource được so với các row hợp lệ của `resources.json`.

| Luật | Kiểm (mỗi lỗi một dòng `[module sample.game] config {file}{location}: {problem}. Fix: {fix}.`) |
| --- | --- |
| `sample.battle` | `maxStage` số nguyên ≥ 1 (fix `set the highest stage, at least 1`); `battleHours` vắng hoặc 1..168; `trophies` vắng hoặc object `{win, loss}` (slice 027: `win` số nguyên 0..`maxQuantity` của `trophy` — không giới hạn khi không có row `trophy` —, fix `set the trophies a win grants, from 0 to the trophy maxQuantity`; `loss` số nguyên ≥ 0, fix `set the trophies a loss takes, at least 0`; không phải object → `'trophies' must be an object, found {kind}. Fix: write {"win": …, "loss": …} or remove trophies.`; `win` > 0 với `trophy` retired → `at $.trophies: 'win' grants 'trophy', which is retired in resources.json: every won battle would be rejected. Fix: set "retired": false on trophy, or set trophies.win to 0 (FG-056).`, 027 review r1 m1); `gold_earned` retired → `config battle.json: won battles count their gold into 'gold_earned', which is retired in resources.json: every won battle with gold would be rejected. Fix: set "retired": false on gold_earned, or delete its row to stop counting (FG-056).` (027 review r1 m1: bộ đếm không bao giờ retire khi còn được đếm); mảng `stages`; mỗi row: `stage` 1..maxStage và không trùng (`stage {n} is already defined in row {first}`), `xp` số nguyên ≥ 0 (`'xp' must be an integer of at least 0, found "70". Fix: give every stage an integer xp of at least 0.`), `rewards`/`drops` là mảng `{resource, quantity ≥ 1}` (vị trí `at $.stages[{i}].rewards[{j}]`; resource retired → `resource '{resource}' is retired in resources.json. Fix: grant a resource that is not retired, or set "retired": false (ECO-07, FG-056).`, slice 027); mỗi stage 1..maxStage có một row (`stage {n} has no row`; quá 10 stage thiếu → một dòng tóm tắt) |
| `sample.shop` | object `items`; key không rỗng; `price {resource, amount ≥ 1}`; `grant {resource, quantity 1..maxQuantity}`; resource chưa định nghĩa → `resource '{resource}' is not defined in resources.json. Fix: add it to resources.json or correct the line (ECO-07).`; `grant` của resource retired → cùng dòng retired như `sample.battle` (slice 027; `price` của resource retired hợp lệ: đó là debit) |

BC-1 trong chính repo: item `broken` (grant `unknown_item`) đã được bỏ khỏi `tests/Shared/config` (case `UNKNOWN_ITEM` chuyển sang
test handler không host). `samples/SampleHost/config` và `tests/Shared/config` qua mọi luật. Slice 027: `samples/SampleHost/config/base`
thêm vào `resources.json` `gold_earned` (currency, `maxQuantity` 10^15, `clientVisible: false`, `ledger: false`), `trophy` (currency,
1 000 000) và `old_key` (item, 10, `retired: true` — `cheat.grant` / GM `+n` trả `RESOURCE_RETIRED`, GM `-n` đưa số dư còn lại về 0),
và vào `battle.json` `"trophies": {"win": 30, "loss": 20}` (config version của SampleHost đổi); `tests/Shared/config` không đổi, nên
test full game và pin của nó giữ nguyên. Định dạng dòng chung: PCR platform §21.

## Route catalog và section (slice 014 — FG-026, FG-027, FG-028)

`SampleGameRoutes` (`samples/SampleGame/SampleGame/SampleGameRoutes.cs`, namespace server `SampleGame`; class client
cùng tên nằm ở namespace `SampleGame.Client`), liệt kê ở `SampleGameModuleDefinition.Routes`; endpoint map từ
declaration. Bảng route lấy từ export của SampleHost (`--environment Local --export-wire-contract`, format
`gameserver.wire-contract/1`). Endpoint check lúc khởi động, quy tắc đặt tên và điều kiện hosting: PCR platform mục 20.
Hằng số Unity sinh vào KestrelDemo (`samples/SampleGame/wiregen.json` → `Assets/SampleGame/Generated/`):
`SampleGameRoutes.BattleStart`, `BattleEnd`, `ShopBuy`, `SamplePlayerCard` (summary `query sample.player_card`, slice 020); route GM
không sinh.

| Route | Method | Template | Profile | Operation | Permission | Condition |
| --- | --- | --- | --- | --- | --- | --- |
| `battle.end` | POST | `/api/v1/battle/end` | Player | `battle.end` | — | — |
| `battle.start` | POST | `/api/v1/battle/start` | Player | `battle.start` | — | — |
| `progression.set` | POST | `/gm/v1/players/{playerId}/progression` | Gm | `progression.set` | `progression.edit` | — |
| `sample.player_card` (query) | POST | `/api/v1/sample/player-card` | Player | `sample.player_card` | — | — |
| `shop.buy` | POST | `/api/v1/shop/buy` | Player | `shop.buy` | — | — |

Section (mapper typed `AddAggregateWireMapper<ProgressionState, Wire.ProgressionState>` và `<BattleState,
Wire.BattleState>` trong `SampleGameModule.cs`; Unity `SampleGameSections.Progression` / `Battle`, client gọi
`client.Sections.Register(SampleGameSections.Table)`):

| Section | Message | Hidden (không lên wire) | May-stay-default |
| --- | --- | --- | --- |
| `battle` | `samplegame.v1.BattleState` | `ActiveBattle.ConfigVersion`, `ActiveBattle.Drops`, `ActiveBattle.Rewards`, `ActiveBattle.Xp` — phần thưởng chụp lúc start (PLY-05) và config version của trận chỉ dùng ở server | — |
| `progression` | `samplegame.v1.ProgressionState` | — | — |

`WireConformance` (TestKit) kiểm mapper mang mọi member không hidden lên wire và set mọi field proto
(`tests/GameServer.Platform.Web.Tests/WireConformanceTests.cs`).

## Account initializer và `account.json` (slice 016 — FG-015, FR-050)

- Initializer `sample.starting_gold` (`SampleAccountInitializer`, touches `wallet`, `ResourceCatalog` qua constructor) cấp
  `startingGold` gold bằng `EconomyOperations.Grant` với ledger source `account_init`, trong transaction tạo tài khoản.
- Đọc file **tuỳ chọn, chỉ server** `account.json` (`{ "startingGold": 100 }`) chỉ khi `Config.HasFile("account.json")`;
  không có file, hoặc `startingGold = 0` → không thay đổi gì, không receipt tạo tài khoản. `samples/SampleHost/config/base` có
  file (liệt kê trong `files`, không trong `clientVisible`, nên version client `sample-1+9b25b8b6bc0b` không đổi; version server
  đổi một lần: `sample-1+8a37f29ee2dc` → `sample-1+53ca1d498d7a`); `tests/Shared/config` không có, nên test full game giữ
  nguyên kỳ vọng.
- Luật `sample.account` (khai `ConfigFileDeclaration.Optional("account.json", …)`): `startingGold` là số nguyên từ 0 đến
  `maxQuantity` của gold trong `resources.json`:

```text
[module sample.game] config account.json: startingGold must be an integer from 0 to {maxQuantity} (the maxQuantity of gold in resources.json); found {value}. Fix: set the gold a new account starts with.
[module sample.game] config account.json: the file must be an object, found {kind}. Fix: write {"startingGold": …}.
[module sample.game] config account.json: startingGold grants 'gold', which is not defined in resources.json. Fix: add it to resources.json or remove account.json.
[module sample.game] config account.json: startingGold grants 'gold', which is retired in resources.json. Fix: set "retired": false on gold or remove account.json (account creation would fail) (FG-056).
```

  Hàng gold không có `maxQuantity` hợp lệ thì luật bỏ qua giới hạn (lỗi đó do luật economy báo một lần).
- Người chơi mới trên SampleHost: login đầu tiên `is_new_player = true`, `wallet` ở `rev = 1` với 100 gold, một record
  analytics `ledger` `account_init` (slice 019; trước đó là một ledger entry), một receipt `identity.create_account` (1068 byte ở
  `v0.7.0`; từ slice 019 544 byte sau relay trong phép đo R7, hết hạn theo `ReceiptRetentionHours`).

## Gói theo stage bán bằng resolver tự cấp (slice 024 — FG-057, FR-060, FR-061)

Ví dụ của "Resolver tự cấp" (PCR iap) và consumer guide §17.6: sản phẩm IAP bán từ bảng của game, không có trong `iap.json`.

- File **tuỳ chọn, chỉ server** `stage_packs.json`: `{"packs": {"{store}:{productId}": {"gemPerStage": n, "potion": m}}}`
  (`potion` tuỳ chọn, mặc định 0). `samples/SampleHost/config/base` có `google:stage_pack` và `apple:stage_pack` (100 gem mỗi stage)
  và `google:stage_bundle` (50 gem mỗi stage + 3 potion); liệt kê trong `files`, không trong `clientVisible` (version client không
  đổi, version server đổi một lần). `tests/Shared/config` không có file: test full game giữ nguyên kỳ vọng và config version.
- Khai `ConfigFileDeclaration.Optional("stage_packs.json", SampleGameConfigRules.StagePacks)` và catalog `StagePackCatalog`
  (`StagePackCatalog.Load`: không có file = catalog rỗng, không bán gói nào). Luật `sample.stage_packs`:

```text
[module sample.game] config stage_packs.json key '{key}': the key must be "google:{productId}" or "apple:{productId}" with a product id of 1 to 128 characters. Fix: correct the key (keys as in iap.json).
[module sample.game] config stage_packs.json key '{key}': 'gemPerStage' must be an integer from 1 to {gem maxQuantity}, found {value}. Fix: set the gems granted per unlocked stage, at least 1 and at most the gem maxQuantity.
[module sample.game] config stage_packs.json key '{key}': 'potion' must be an integer from 0 to {potion maxQuantity}, found {value}. Fix: set the potions of the pack, from 0 to the potion maxQuantity.
[module sample.game] config stage_packs.json key '{key}': gemPerStage {n} times maxStage {m} (battle.json) is over the gem maxQuantity {cap} of resources.json: a purchase at the highest stage could never be granted. Fix: lower gemPerStage or raise the gem maxQuantity.
```

  Dòng cuối (review 024 N5, cùng tinh thần 023 r1 M1 cho `iap.json`): purchase ở stage cao nhất không bao giờ vừa kể cả từ số dư 0
  thì mọi lần giao đều bị từ chối; chỉ kiểm khi `gemPerStage` hợp lệ và `maxStage` của `battle.json` là số nguyên ≥ 1.

  (cùng dạng dòng chung cho object `packs` thiếu và gói không phải object; test `SampleConfigRulesTests`.)
- `StagePackResolver` (business project `samples/SampleGame/SampleGame/`, tham chiếu `GameServer.Modules.Iap`): `Plan` = Touches
  `EconomyAggregates.TouchesFor(resources, gem [+ potion])` (gói chỉ có gem không đọc `inventory`), Reads `progression`; `GrantAsync`
  cấp `gemPerStage × stage` gem (+ potion) bằng `EconomyOperations.Grant(..., request.Ledger)`; bị từ chối (vượt cap) →
  `Reject(code)`, không commit gì. `samples/SampleHost/Program.cs`: `.AddModule(new IapModule(o =>
  o.UseSelfGrantingResolver<StagePackResolver>(mayTouch: [Wallet, Inventory], mayRead: [Progression])))`; test dùng cùng
  composition (`GameHttp.SampleHostGame`, `GameHttp.StartSampleHostAsync` trên config đã commit).
- Test HTTP (in-memory và File): `tests/SampleGame.Tests/IapSelfGrantingHttpTests.cs` — `stage_pack` ở stage 3 → `OK`, +300 gem,
  updates `wallet` + `iap`; `stage_bundle` cập nhật cả `inventory`; vượt cap gem → `QUANTITY_LIMIT_EXCEEDED`, không receipt, không
  claim, rồi `OK` sau khi `shop.buy sword` tiêu gem; `gems_100` và `starter_pack` parked y như 023 trên host này.

## Chiếm lại liên kết danh tính và tên mặc định (slice 028 — FG-047, FG-054, FR-090)

Ví dụ của "Chiếm lại liên kết" (PCR identity) và consumer guide §21.

- `SampleLinkConflictSummary` (`samples/SampleGame/SampleGame.Adapters/`, `ILinkConflictSummaryProvider`): `Reads` = `progression`,
  `wallet`; trả message `samplegame.v1.SampleLinkSummary { level, stage, gold, gem }` trong `LinkConflictResult.summary`. `wallet`
  là aggregate client-visible nên provider chỉ thấy số dư visible (bộ lọc client-state 027). Không bao giờ có id, tên hay ban của
  người giữ.
- `SampleDefaultDisplayName` (`samples/SampleGame/SampleGame/`, `IDefaultDisplayName`): `HERO_` + 6 chữ số từ SHA-256 của player id
  (cùng tài khoản luôn cùng tên). Đăng ký trong `SampleGameModule.ConfigureServices` (`AddSingleton`, thay `NoDefaultDisplayName`),
  nên mọi host có module sample (SampleHost, `GameHttp.FullGame`) đặt tên này cho tài khoản chưa có tên.
- `samples/SampleHost/appsettings.json` có hai option identity ở dạng comment với giá trị mặc định
  (`Identity:LinkConflict:TicketSeconds` 300, `Identity:LinkTakeOver:FormerHolder` `RequestDeletion`).
- Test HTTP (in-memory và File): `tests/SampleGame.Tests/LinkTakeOverSampleTests.cs` — B link G (provider test), A link G → 409 có
  `conflict_ticket` → summary thấy level / stage / gold / gem của B → take-over `OK` → provider login bằng G vào A; tài khoản mới có
  tên `HERO_dddddd`.
- KestrelDemo không script luồng identity (không gọi `LinkProviderAsync`): không đổi; luồng SDK có ở
  `tests/GameServer.Client.Tests/ProviderClientTests.cs` (`GetLinkConflictAsync`, `TakeOverLinkAsync`).
