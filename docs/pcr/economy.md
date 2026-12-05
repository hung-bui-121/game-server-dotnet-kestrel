# PCR — economy

Module framework `economy` (slice 003, version 0.2.0 từ slice 004, 0.3.0 từ slice 027). Nguồn: ECO-01..08, OPS-09, GM-03.

Đúng với framework v0.8.0 (phát hành 2026-12-05) + nhánh `025-store-analytics` và `027-economy` (resource ẩn, không ledger, retired;
`GrantUpTo` / `DebitUpTo` — FG-017, FG-049, FG-056; phát hành cùng v0.8.1).

## Aggregate

| Aggregate | Collection | Schema | Client-visible | State / wire |
| --- | --- | --- | --- | --- |
| `wallet` | `pa_wallet` | 2 (1 đến `v0.8.0`) | có | `balances: resource → int64`, `hiddenBalances?: resource → int64` (`WalletState`) |
| `inventory` | `pa_inventory` | 2 (1 đến `v0.8.0`) | có | `items: itemId → int64`, `hiddenItems?: itemId → int64` (`InventoryState`), chỉ stackable ở P0 |

Số dư 0 không được lưu (key bị xoá). Cả hai aggregate lưu state dạng compact (`StateFormat.Compact`, slice 019 — PCR platform
mục 25): `StorageConformance.Check` của kit qua cho `WalletState` và `InventoryState`.

Member ẩn (slice 027 — FR-010, FR-011, FR-018): `HiddenBalances` / `HiddenItems` giữ resource có `clientVisible: false`, mọi resource
khác của catalog nằm ở `Balances` / `Items`; key không có trong catalog không bao giờ bị chuyển. Member ẩn là `null` khi rỗng, và
compact không ghi member `null`: tài khoản không giữ resource ẩn nào lưu state **đúng từng byte** như `v0.8.0` (pin
`tests/SampleGame.Tests/EconomyStatePinTests.cs`); document chỉ khác `schemaVersion`. **Schema 2** (027/BC-13, r3 close review M2,
`EconomyAggregates.SchemaVersion`): version 2 có thể giữ member ẩn, mà server `v0.8.0` (STJ bỏ qua member lạ) sẽ đọc như version hiện
hành rồi xoá ở lần ghi kế tiếp; ở version 2 nó trả `AGGREGATE_VERSION_AHEAD`. Upgrader 1 → 2 là identity (state 1 = state 2 không có
resource ẩn); write-back (PCR platform mục 6) lưu document `v0.8.0` ở version 2 khi một command chạm nó; `--upgrade-aggregates
wallet,inventory` viết lại phần còn lại. Receipt ghi `schemaVersions` `wallet: 2, inventory: 2`. `wallet` / `inventory` không được làm
split source (có client state filter, PCR platform mục 6). Đọc số dư bằng `WalletState.BalanceOf(resource)` /
`InventoryState.QuantityOf(resource)` (= member thường + member ẩn, checked; 0 khi không có) hoặc `EconomyOperations.Balance`; code
đọc thẳng `Balances[id]` của một resource ẩn sẽ thấy 0 (027/BC-1). Người chơi khác đọc qua query (020) nhận state với member ẩn đã
bị xoá (`null`); chính người chơi và GM player view thấy nó (JSON chuẩn có `hiddenBalances` / `hiddenItems`).

**Client state filter** (027 review r1 M2): member ẩn chỉ là luật tĩnh; resource ẩn có thể còn nằm ở `Balances` / `Items` sau khi đổi
`clientVisible` (đến lần ghi economy kế tiếp). Module economy đăng ký `AddClientStateFilter<WalletState>` /
`AddClientStateFilter<InventoryState>` (`EconomyClientViews.Wallet` / `Inventory`): bỏ mọi key mà catalog đánh dấu ẩn, ở bất kỳ member
nào, và member ẩn. Platform áp filter trước mọi wire mapper (`AggregateWireMapperRegistry.ToPayload`, kể cả mapper thay bằng
`ReplaceWireMapper`), nên đúng cho section lúc login, snapshot, `updates` của command và replay, và cho state của người chơi khác trong
query (020). Chính người chơi qua query và GM player view không bị lọc. Byte lưu trữ và golden không đổi; state không có resource ẩn đi
qua nguyên vẹn (cùng instance). Filter tạo lúc startup, sau config phase (cần catalog; provision mode không dựng, không báo lỗi);
factory lỗi làm startup fail (027 review r2 m1, PCR platform). TestKit
`QueryContextDouble` và `WireConformance` không áp filter (kiểm nó qua host).

## Resource Catalog (`resources.json`, game sở hữu dữ liệu)

`{resources: [{id, kind: currency|item, maxQuantity, displayName, clientVisible?, ledger?, retired?}]}`; currency → `wallet`, item →
`inventory`.

| Flag (slice 027) | Mặc định | Ý nghĩa |
| --- | --- | --- |
| `clientVisible` | `true` | `false`: resource nằm ở member ẩn và không bao giờ lên client, dù nó đang nằm ở member nào: không section (login, snapshot, `updates`, replay), không query của người chơi khác, không result `iap.purchase` / `iap.deliver_parked`, không entry nào của section `iap`; server, GM và chính người chơi qua query vẫn đọc được. `cheat.grant` (chỉ Development/Test) vẫn trả `BalanceAfter` của nó (FG-017) |
| `ledger` | `true` | `false`: không ghi event analytics `ledger` nào cho resource này, từ mọi đường ghi (grant, debit, `GrantUpTo` / `DebitUpTo`, GM, cheat, IAP, initializer); audit GM vẫn ghi (FG-049) |
| `retired` | `false` | `true`: không cấp thêm được (`RESOURCE_RETIRED`), vẫn debit / đọc được; dùng để rút một resource khỏi game (FG-056) |

Ba flag độc lập, mọi tổ hợp đều hợp lệ (FR-003); thiếu flag = mặc định nên `resources.json` cũ giữ nguyên nghĩa. Trong code:
`new ResourceDefinition(id, kind, max, name) { ClientVisible = false, Ledger = false, Retired = true }` (init-only; constructor cũ
không đổi). Tên flag phải viết đúng hoa/thường (`"Retired"` là lỗi khởi động: catalog đọc không phân biệt hoa/thường, các luật config
và `ResourceReferences` đọc đúng tên). Đổi `clientVisible` trên dữ liệu đã có: từ lần khởi động kế tiếp client state filter bỏ resource
khỏi mọi payload ngay; key được chuyển sang member đúng ở **lần ghi economy kế tiếp** của aggregate đó (dưới).

## Thao tác (semantic)

| Thao tác | Kiểm tra | Lỗi |
| --- | --- | --- |
| `EconomyOperations.Grant` | quantity > 0, id trong catalog, không retired, không tràn int64, ≤ `maxQuantity` | `INVALID_QUANTITY`, `UNKNOWN_ITEM`, `RESOURCE_RETIRED`, `QUANTITY_LIMIT_EXCEEDED` |
| `EconomyOperations.Debit` | quantity > 0, id trong catalog, số dư ≥ quantity (sàn 0 cho mọi resource); **không** kiểm `maxQuantity` (slice 027 FR-024: số dư còn trên một cap đã hạ vẫn tiêu được); retired vẫn debit được | `INVALID_QUANTITY`, `UNKNOWN_ITEM`, `INSUFFICIENT_FUNDS` |
| `EconomyOperations.GrantUpTo` (slice 027 FR-021) | cấp `min(quantity, maxQuantity - số dư)` (0 nếu số dư đã ≥ cap); áp 0 → không ghi gì, không ledger | trả `EconomyChange(Error, Applied, BalanceAfter)`; lỗi (không ghi gì): `INVALID_QUANTITY`, `UNKNOWN_ITEM`, `RESOURCE_RETIRED`; số dư lưu trữ âm → `InvalidOperationException("negative stored balance of '{id}' …")` (command `INTERNAL`, không commit gì; review r1 m3) |
| `EconomyOperations.DebitUpTo` (slice 027 FR-021) | trừ `min(quantity, số dư)`; áp 0 → không ghi gì, không ledger. Dùng cho phạt (lấy những gì có); giá bán vẫn dùng `Debit` (từ chối khi thiếu) | `EconomyChange`; lỗi: `INVALID_QUANTITY`, `UNKNOWN_ITEM`; số dư lưu trữ âm → như `GrantUpTo` |
| `EconomyOperations.Balance` | `BalanceOf` / `QuantityOf` của aggregate giữ resource (member thường + ẩn); resource lạ → 0 | không ghi gì |
| `TryClaimExternalAsync` | claim `ExternalClaimKey(sourceType, externalReference)` trong `extref_claims` (dưới) | `ALREADY_GRANTED` (do caller trả) |
| `EconomyOperations.Fits(context, catalog, grants)` (slice 023 FR-001) | mọi grant vừa **cùng lúc**: theo resource, số dư + tổng grant ≤ `maxQuantity`, tổng và số dư không tràn int64; resource lạ, resource retired (slice 027) hay quantity ≤ 0 → `false`. Không ghi gì; cùng phép tính với `Grant` (một hàm riêng dùng chung) | trả `bool`; gọi trước grant đầu tiên của một bộ grant all-or-nothing (IAP dùng để park) |
| `EconomyAggregates.For(catalog, resource)` (slice 024 FR-055) | aggregate giữ resource: `wallet` (currency), `inventory` (item), `null` (không có trong catalog); `Grant`, `Debit` và `Balance` dùng đúng luật này | không ghi gì |
| `EconomyAggregates.TouchesFor(catalog, resources)` (slice 024 FR-055) | các aggregate phân biệt giữ `resources`, thứ tự `wallet`, `inventory` (rỗng nếu không có resource); dùng để dựng Touches của một command hay plan của sản phẩm IAP tự cấp | `ArgumentException` nêu resource lạ |

`EconomyChange` (slice 027): `readonly record struct EconomyChange(ErrorCode? Error, long Applied, long BalanceAfter)` với `IsOk`;
`BalanceAfter` = số dư sau lời gọi (bằng số dư trước khi `Applied = 0`). Một lượng áp khác 0 ghi đúng như `Grant` / `Debit` của lượng
đó. Phép tính không tràn (kẹp theo `maxQuantity` và số dư).

**Placement và chuẩn hoá** (slice 027 FR-013, 027/BC-2): mọi state do `EconomyOperations` ghi đi qua một helper nội bộ
(`EconomyStates.With`): đặt giá trị mới của resource vào member theo flag `clientVisible` (0 xoá key khỏi cả hai member), rồi chuyển
mọi key của catalog đang nằm sai member sang member đúng (gộp, checked; tràn int64 → `InvalidOperationException` nêu resource); member
ẩn rỗng thành `null`. Chuẩn hoá không đổi số dư nào và không ghi ledger. Aggregate không cần chuyển được ghi đúng như trước. Code ghi
`wallet` / `inventory` ngoài `EconomyOperations` (ngoài ECO-01) không được chuẩn hoá.

**Công thức bộ đếm trọn đời** (slice 027 FR-022, FG-049): bộ đếm là một resource bình thường **cùng kind** với resource được đếm (cùng
aggregate, không cần Touch thêm) với `"ledger": false` (thêm `"clientVisible": false` khi client không được thấy) và `maxQuantity` lớn
(sample: 10^15); game gọi `GrantUpTo` trên nó ngay sau grant thành công mà nó đếm, trong cùng command — phân loại "cái gì được đếm" là
code của game. Không có bộ đếm tự động hay hook "khi cộng" (mặc định). Ví dụ: sample `battle.end` đếm vàng thắng trận vào
`gold_earned` (PCR sample-game). Không retire một bộ đếm khi code còn đếm vào nó (`GrantUpTo` trả `RESOURCE_RETIRED`, command đếm bị từ
chối; luật `sample.battle` từ chối `gold_earned` / `trophy` retired): bỏ lời gọi `GrantUpTo` trước, rồi mới đi vòng đời dưới (review r1
m1).

**Vòng đời resource retired** (slice 027 FR-033, FR-035): (1) đặt `"retired": true` — không còn grant nào (`RESOURCE_RETIRED`), config
nào cấp nó bị từ chối lúc khởi động (luật `CheckLine` với `retiredFix`: IAP, sample); (2) đổi / xoá số dư còn lại bằng một command của
game (`Debit` / `DebitUpTo` rồi cấp thứ thay thế) hoặc GM `economy.adjust` với delta âm; (3) xoá row khỏi `resources.json`. Không gì tự
xoá số dư (không dọn key lạ hay retired khi ghi). Một số dư sót của row đã xoá: thêm lại row với `"retired": true` **và cùng
`clientVisible` như trước** (nếu không, lần ghi kế tiếp chuyển key), rồi debit. Key không
có trong catalog giữ hành vi cũ (`UNKNOWN_ITEM`, chuẩn hoá không đụng). Purchase IAP đang park cấp resource retired được giữ lại (PCR
iap).

### Claim key (ECO-08; review slice 012 T066)

`EconomyOperations.ExternalClaimKey`: `extref::{sourceType}::{externalReference}` khi key ≤ `MaxClaimKeyBytes` = **246 byte
UTF-8**, ngược lại `extrefh::{sourceType}::{SHA-256 hex chữ thường của UTF-8(externalReference)}` (85 byte với `iap_google`).
Một reference luôn ra cùng một key; hai prefix không bao giờ trùng nhau. 246 = giới hạn key **đo được** trên Couchbase EE
7.6.12 (collection có tên, insert trong transaction lẫn KV thường, 2026-10-31): 246 byte được nhận, 247–248 bị server từ chối
(`InvalidArgumentException`), từ 249 SDK 3.10 từ chối phía client ("251 bytes including the collection ID prefix, and the
maximum is 250"); không phụ thuộc collection (đo trên hai collection, uid 4515 và 4528); ký tự nhiều byte tính theo byte. Mọi
key trước đây chạy được trên Couchbase giữ nguyên dạng. Store in-memory và file nhận key dài bất kỳ (file store tự băm tên file
dài, MAX_PATH Windows) nên trước bản sửa một reference dài chỉ lỗi `INTERNAL` trên Couchbase (người chơi đã trả tiền); dữ liệu
local cũ (file store) có claim dạng `extref::` dài sẽ không chặn lần cấp lại của cùng reference — chỉ ảnh hưởng dữ liệu dev.
`sourceType` là hằng số ngắn của code (ví dụ `iap_google`). Record ledger giữ `externalReference` của nguồn (field, không phải
key); IAP ghi ở đó **transaction id** của record `payment`, không phải token của store (slice 019, dưới).

Claim marker `extref_claims/{key}` = `{receiptId, playerId}` (slice 019 FR-023; marker `v0.7.0` còn `claimKey`, `gameId`,
`environmentId`, `createdAtUtc` vẫn chặn cấp lại như cũ).

Mọi thay đổi chạy trong transaction của command gọi (command phải khai `wallet`/`inventory` trong Touches); mỗi delta của một
resource có `ledger` (mặc định) sinh **một event analytics `ledger`** trong outbox của receipt (slice 019, mục "Ledger là analytics"
bên dưới); resource `"ledger": false` không sinh event nào (slice 027 FR-020). Không còn document ledger trong database.

## Error codes (11000–11099)

| Number | Name |
| --- | --- |
| 11001 | INSUFFICIENT_FUNDS |
| 11002 | UNKNOWN_ITEM |
| 11003 | QUANTITY_LIMIT_EXCEEDED |
| 11004 | INVALID_QUANTITY |
| 11005 | ALREADY_GRANTED |
| 11006 | RESOURCE_RETIRED (slice 027; HTTP 200, không retryable: "The resource is retired and can no longer be granted.") |

## GM (slice 004 — GM-03, SEC-14)

Permission `resource.adjust` và `player.read` (cả hai khai trong catalog của module này; `player.read` dùng chung tên với
module gm nên Economy chạy được khi không đăng ký module gm).

| Route | Permission | Command |
| --- | --- | --- |
| `POST /gm/v1/players/{playerId}/resources/adjust` `{resource, delta, reason}` | `resource.adjust` | `economy.adjust` |
| `GET /gm/v1/economy/resources` | `gm.access` | — (slice 017: option list của resource catalog) |

`economy.adjust`: profile `Gm`, Touches `wallet`, `inventory`. `delta > 0` → Grant (resource retired → `RESOURCE_RETIRED`, slice
027), `delta < 0` → Debit (cả trên resource retired và khi số dư còn trên một cap đã hạ), `delta = 0` →
`INVALID_QUANTITY`; record ledger `sourceType = gm_adjust`, `actorId` = staff (không có record với resource `"ledger": false`, audit
vẫn ghi); audit `{permission: resource.adjust, action:
economy.adjust, reason}` với `before = {resource, balance}`, `after = {resource, balance}` (slice 019 FR-013: audit tự đứng được,
vì receipt hết hạn và ledger nằm ngoài database). Result `{balanceBefore, balanceAfter}`. Quy tắc chung của command GM (reason,
`X-Request-Id`, replay) ở PCR gm.

## Cheat (module `economy.cheat`, chỉ Development/Test)

`POST /api/v1/cheat/grant` profile `Dev`; command `cheat.grant` Touches `wallet`, `inventory`; ledger `sourceType = cheat`; resource
retired → `RESOURCE_RETIRED` (slice 027). Result `BalanceAfter` trả cả số dư của resource ẩn (công cụ dev, không có trong Production;
027 review r1 M2(c), giữ có chủ ý); section `wallet` / `inventory` của cùng response vẫn qua client state filter.

## Xoá tài khoản (slice 010 — PRIV-01, FR-019)

Deletion treatment: `extref_claims` = `Anonymize` (index `ix_extref_claims_player_ref` do platform tạo): purge ghi đè `playerId`
bằng anonymous id, marker vẫn chặn cấp lại. Từ slice 019 economy không còn collection `ledger`, nhưng purge vẫn giữ một mục
**retired** `(ledger, Anonymize)` có bước verify (review r1 M4): database provision bởi `v0.7.0` còn document ledger mang player
id tới khi người vận hành drop collection. Mục này không phải collection bắt buộc: `--provision` không tạo collection hay index
cho nó; database không có collection (mới, hoặc đã drop) → reference query ném `CollectionNotProvisionedException` (Couchbase
N1QL 12003) và purge bỏ qua bước. Store in-memory/File biết các collection retired (`ModuleRegistry.KnownCollections()`, review
r2 m5): thư mục File store do `v0.7.0` ghi có file `ledger` được nạp và purge anonymize chúng (trước đó loader bỏ qua thư mục
collection không khai báo và purge bỏ bước). Record analytics `ledger` nằm ngoài purge — người vận hành xử lý yêu cầu xoá với file
analytics theo `docs/guides/analytics.md` mục 8.
`economy.adjust` trên player đang chờ xoá/đang purge → 404 (`IGmTargetValidator`).

## Kiểm `resources.json` khi khởi động (slice 015 — FG-018, ECO-07)

Module khai `ConfigFileDeclaration.Required("resources.json", EconomyConfigRules.Resources)` và catalog
`ConfigCatalogDeclaration.Of(c => ResourceCatalog.Load(c.Config), "resources.json")`: platform build `ResourceCatalog` một lần
trước traffic và đăng ký nó (module không còn factory lazy trong `ConfigureServices`, BC-8). Luật `economy.resources` (một dòng
mỗi lỗi, row đếm từ 1; property lạ bị bỏ qua; `kind` so không phân biệt hoa thường):

| Lỗi | Dòng |
| --- | --- |
| không có mảng `resources` | `[module economy] config resources.json: 'resources' must be an array, found {kind}. Fix: put the resource rows in a "resources" array (ECO-07).` |
| row không phải object | `[module economy] config resources.json row {n}: the row must be an object, found {kind}. Fix: write each resource as an object (ECO-07).` |
| `id` thiếu / null / sai kiểu / rỗng | `[module economy] config resources.json row {n}: 'id' is missing. Fix: give every resource a non-empty id (ECO-07).` (cùng fix cho `is null`, `must be a string, found {kind}`, `must not be empty`) |
| `id` trùng (dòng ở row **sau**) | `[module economy] config resources.json row {n}: id '{id}' is already defined in row {first}. Fix: give every resource a unique id (ECO-07).` |
| `kind` lạ | `[module economy] config resources.json row {n}: 'kind' is '{value}'. Fix: use "currency" or "item" (ECO-07).` (kind kiểu số: `'kind' must be a string, found number`) |
| `maxQuantity` < 1 hoặc không phải số nguyên | `[module economy] config resources.json row {n}: 'maxQuantity' must be an integer of at least 1, found {value}. Fix: set the largest quantity a player may hold (ECO-07).` |
| `displayName` thiếu / sai kiểu | `[module economy] config resources.json row {n}: 'displayName' is missing. Fix: give every resource a display name (ECO-07).` |
| `clientVisible` không phải boolean (slice 027; `null` tính là sai kiểu) | `[module economy] config resources.json row {n}: 'clientVisible' must be a boolean, found {kind}. Fix: write true or false (FG-017).` |
| `ledger` không phải boolean (slice 027) | `[module economy] config resources.json row {n}: 'ledger' must be a boolean, found {kind}. Fix: write true or false (FG-017).` |
| `retired` không phải boolean (slice 027) | `[module economy] config resources.json row {n}: 'retired' must be a boolean, found {kind}. Fix: write true or false (FG-056).` |
| flag viết sai hoa/thường (027 review r1 M1; `Retired`, `ClientVisible`, `LEDGER`…) | `[module economy] config resources.json row {n}: 'Retired' must be written 'retired'. Fix: rename it 'retired' (FG-056).` (`FG-017` cho `clientVisible` / `ledger`) |

BC-1: một `resources.json` trước đây chỉ hỏng khi có request đọc nó giờ làm startup fail với các dòng trên. Game có thể thêm luật
của mình trên cùng file (ví dụ CASH/GOLD phải là currency); mỗi dòng nêu module khai báo. `ResourceReferences.Read(context)` đọc
lỏng các row hợp lệ cho luật của module khác (IAP, sample game): `TryGetMaxQuantity`, `IsRetired(resource)` (slice 027: chỉ `true`
khi row hợp lệ có `"retired": true`), `IsUnledgered(resource)` (027 review r1 m2: chỉ `true` khi row hợp lệ có `"ledger": false`;
cả hai đọc đúng tên flag) và `CheckLine(line, quantityProperty, at, problems, capAtMaxQuantity, fix, unknownFix, retiredFix =
null)` — `retiredFix` khác null và resource retired → một dòng `resource '{id}' is retired in resources.json. Fix: {retiredFix}.` (dòng
resource lạ thắng). Dòng cấp (grant, reward) truyền `retiredFix`; dòng giá / debit không truyền. Helper Core mới
`ConfigJson.OptionalBoolean(owner, property, at, problems, fix?) → bool?` (thiếu → `null`, sai kiểu kể cả `null` → một dòng). Định
dạng dòng chung: PCR platform §21.

### GM document (slice 017 — GM-1, FR-027, FR-042..FR-046)

- **`AdjustResourceBody`**: `[property: Required, GmOptions("economy.resource_options")] string? Resource`. `[Required]` từ chối
  null, rỗng và chỉ khoảng trắng — đúng luật `IsNullOrWhiteSpace` cũ (giữ lại trong `toDomain` làm guard); nay câu trả lời là
  cùng 400 `BAD_REQUEST` nhưng có `errors.resource`. `[property: Required] long Delta` (review r1 m3, **thay đổi hành vi**,
  mặc định do orchestrator chọn, chờ owner): thiếu `delta` → 400 có `errors.delta` (trước: đọc thành 0 → từ chối nghiệp vụ
  `INVALID_QUANTITY`); `delta: 0` vẫn là `INVALID_QUANTITY`. Document: `required: ["resource", "delta", "reason"]`, `resource`
  kiểu `string` (không `null`, `minLength: 1`, `pattern: "\\S"`) với `x-gm-options: economy.resource_options`.
- **Route `economy.resource_options`** `GET /gm/v1/economy/resources` (Gm, `gm.access` — tên resource không nhạy cảm, mọi staff
  chạy được `economy.adjust` tải được; review r1 m2, mặc định do orchestrator chọn, chờ owner; module khai `gm.access` trong
  catalog permission của mình như `player.read`): `GmOptionList` từ `ResourceCatalog`
  (`resources.json`), mọi row, sắp theo id, `value` = id, `label` = `displayName`, thêm ` (hidden)` / ` (retired)` /
  ` (hidden, retired)` theo flag (slice 027 FR-045). Command vẫn kiểm id với catalog (`UNKNOWN_ITEM`).
- `economy.adjust` có `WithGmConfirm(GmConfirm.Typed)` (Q7) → `x-gm-confirm: typed`.
- Route GM có `summary`. (`economy.ledger` bị bỏ ở slice 019 cùng collection.)

## Route catalog và section (slice 014 — FG-026, FG-027, FG-028)

Route khai trong business project: `EconomyRoutes` (`src/GameServer.Modules.Economy/EconomyRoutes.cs`, module `economy`)
và `CheatRoutes` (`src/GameServer.Modules.Economy/CheatRoutes.cs`, module `economy.cheat`), liệt kê ở
`ModuleDescriptor.Routes` của từng module; endpoint map từ declaration. Bảng route lấy từ export của SampleHost
(`--environment Local --export-wire-contract`, format `gameserver.wire-contract/1`). Endpoint check lúc khởi động, quy
tắc đặt tên và điều kiện hosting: PCR platform mục 20. `cheat.grant` (profile Dev) có hằng số
`FrameworkRoutes.CheatGrant` trong gói Unity; route GM không sinh.

| Route | Method | Template | Profile | Operation | Permission | Condition |
| --- | --- | --- | --- | --- | --- | --- |
| `cheat.grant` | POST | `/api/v1/cheat/grant` | Dev | `cheat.grant` | — | — |
| `economy.adjust` | POST | `/gm/v1/players/{playerId}/resources/adjust` | Gm | `economy.adjust` | `resource.adjust` | — |
| `economy.resource_options` | GET | `/gm/v1/economy/resources` | Gm | — | `gm.access` | — |

Section (mapper typed `AddAggregateWireMapper<WalletState, Wire.WalletState>` và `<InventoryState, Wire.InventoryState>`
trong `EconomyModule.cs`; từ slice 027 khai `o => o.Hidden(nameof(WalletState.HiddenBalances))` /
`o => o.Hidden(nameof(InventoryState.HiddenItems))`, mapping vẫn chỉ chép `Balances` / `Items`; proto, SDK và gói Unity không đổi;
Unity `FrameworkSections.Wallet` / `Inventory` và `WalletId` / `InventoryId`):

| Section | Message | Hidden (không lên wire) | May-stay-default |
| --- | --- | --- | --- |
| `inventory` | `gameserver.economy.v1.InventoryState` | `HiddenItems` | — |
| `wallet` | `gameserver.economy.v1.WalletState` | `HiddenBalances` | — |

Section `wallet` / `inventory` vẫn được gửi trong `updates` khi chỉ resource ẩn đổi (payload không mang nó; slice 027 FR-017, mặc
định). Wire catalog export liệt kê `hiddenMembers` của cả hai section; `ReplaceWireMapper` của game giữ các member hidden đã khai
(021) và client state filter (trên). Mapper API và các kiểm tra hidden member của 020 không đổi.

`WireConformance` (TestKit) kiểm mapper mang mọi member không hidden lên wire và set mọi field proto
(`tests/GameServer.Platform.Web.Tests/WireConformanceTests.cs`).

## Grant từ account initializer (slice 016 — FG-015)

`EconomyOperations.Grant`/`Debit` (và `GrantUpTo` / `DebitUpTo`, slice 027) dùng được trong `IAccountInitializer` như trong command (initializer phải khai `wallet`/
`inventory` trong `Touches`). Record ledger đi theo receipt tạo tài khoản `identity.create_account` và được relay như outbox
của command: `receiptId` = id receipt tạo tài khoản, `userID` = player, không có `actorId` (actor `system` với `ActorId` = player
id, trùng player), `sourceType` do initializer đặt (sample và game đầu tiên: `account_init`). Grant vượt `maxQuantity`, id lạ hoặc
resource retired (slice 027; luật `sample.account` báo trước lúc khởi động) làm hỏng việc tạo tài khoản (không tạo gì, login `INTERNAL`). Kích thước entry trong receipt: PCR platform §22 (số đo slice 016
là của entry `ledger` cũ; entry analytics nhỏ hơn và receipt mất outbox sau relay).

## Ledger là analytics (slice 019 — FG-052, FR-010..FR-016)

| Mục | Giá trị (semantic) |
| --- | --- |
| Event | `ledger`, schema version 1, time field `changeTime` (`EconomyAnalytics.Ledger`); một record mỗi delta của resource có `ledger` (slice 027: không record nào cho `"ledger": false`, kể cả GM / cheat / IAP / initializer; `GrantUpTo` / `DebitUpTo` áp 0 không ghi record), ghi bằng `ctx.AddAnalyticsEvent` trong cùng transaction với thay đổi (at least once, cùng pipeline và file như `payment`) |
| Field (theo thứ tự) | `sourceType`, `resource`, `delta`, `balanceAfter`, `externalReference?`, `orderId?` — field rỗng không ghi (`EconomyAnalytics.Fields(source, resource, delta, balanceAfter)`, slice 025) |
| Envelope (platform) | `userID` = player của receipt, `changeTime`/`changeTimeUtc` = `committedAtUtc` của receipt, `eventId`, `receiptId`, `operation`, `actorId?`, `gameId`, `environmentId`, `timeZone`, `utcOffset` (PCR platform mục 18, 27). Từ slice 025 `actorId` (chỉ khi actor khác player: GM `gm_adjust`, system khác player) do envelope ghi, ngay sau `operation`; payload outbox không còn mang nó |
| IAP | `externalReference` = transaction id của record `payment` (`{store}:{orderId}` hoặc digest), **không** bao giờ là token của store (LOG-05); claim `extref_claims` vẫn dùng reference của store |
| Receipt `v0.7.0` còn chờ | entry outbox kind `ledger` (payload `LedgerEntry`) được consumer tương thích `LegacyLedgerOutboxConsumer` giao thành event `ledger` (cùng entry id → cùng event id), reference cũ ghi dạng digest `h:{32 hex}`; payload hỏng → retry rồi dead-letter. Bỏ ở một round sau |
| Startup (FR-012) | economy đăng ký, deployment ngoài Development/Test, analytics không active → một lỗi trong startup report: `[economy] the ledger is written to analytics, which is not active in '{deployment}' (deployment {environmentId}): every resource change would commit without a ledger record. Fix: call AddAnalyticsFiles() on the game server builder (or register an IAnalyticsSink) and keep GameServer:Analytics:Enabled=true.` (validator của `AnalyticsOptions`, chỉ chế độ serve; `--provision` không kiểm) |
| Đã bỏ | outbox kind `ledger` (ghi mới), `OutboxProjection` của economy, collection `ledger`, index `ix_ledger_player`, route GM `economy.ledger` (`GET /gm/v1/players/{playerId}/ledger`) và tab Ledger của GM console |
| Database cũ | `--provision` không tạo `ledger`; collection `ledger` có sẵn được báo `unused` (dòng log `… is no longer used (…); it is left in place.`), không bị xoá — document cũ để người vận hành xử lý; purge vẫn anonymize chúng (mục "Xoá tài khoản") |
| Đối soát | tổng `delta` theo player/resource trong file analytics = số dư (helper test `LedgerSum` của SampleGame); load test ACC-06 đối soát receipt với revision của aggregate (`docs/guides/local-real-env-testing.md`) |

### Breaking (slice 019 — so với `v0.7.0`)

- Không còn collection `ledger` và route GM `economy.ledger`: mọi thứ đọc ledger phải đọc stream analytics `ledger`.
- Host có economy chạy ngoài Development/Test phải bật analytics (`AddAnalyticsFiles()` hoặc sink riêng + `Enabled = true`).
- `EconomyOperations.LedgerKind`/`LedgerCollection` bị bỏ; `LedgerEntry` chỉ còn cho consumer tương thích.
- Audit `economy.adjust` có `before`/`after` = `{resource, balance}` (GM UI hiển thị thêm).
- Record ledger IAP: `externalReference` là transaction id, không phải token.

### Breaking (slice 027 — so với `v0.8.0`)

- 027/BC-1: resource `"clientVisible": false` nằm ở `WalletState.HiddenBalances` / `InventoryState.HiddenItems`, không ở `Balances` /
  `Items`. Code đọc thẳng `Balances[id]` / `Items[id]` của resource đó → đọc `BalanceOf` / `QuantityOf` hoặc
  `EconomyOperations.Balance`.
- 027/BC-2: mọi lần ghi economy chuẩn hoá aggregate (chuyển key về member đúng). Code ghi `wallet` / `inventory` ngoài
  `EconomyOperations` và dựa vào vị trí key → chỉ ghi qua `EconomyOperations` (ECO-01).
- `Debit` không còn bị từ chối `QUANTITY_LIMIT_EXCEEDED` khi số dư còn trên một cap đã hạ (FR-024).
- Error mới 11006 `RESOURCE_RETIRED`: client nhận nó từ `cheat.grant` / command của game cấp resource retired.
- `economy.resource_options`: label có hậu tố ` (hidden)` / ` (retired)` / ` (hidden, retired)`.
- 027/BC-9 (review r1 M1): flag viết sai hoa/thường trong `resources.json` làm startup fail (trước đó catalog đọc được, luật không).
- 027/BC-10 (review r1 m2): grant `iap.json` của resource `"ledger": false` làm startup fail (PCR iap).
- 027/BC-11 (review r1 M2): result IAP và section `iap` bỏ resource ẩn (PCR iap).
- 027/BC-12 (review r1 M2): constructor `QueryRunner` thêm tham số `ClientStateFilters` (chỉ DI tạo nó).
- 027/BC-13 (r3 close review M2): `wallet` / `inventory` lên `schemaVersion: 2` (upgrader identity 1 → 2). Server `v0.8.0` trả
  `AGGREGATE_VERSION_AHEAD` cho document version 2 (không quay lại `v0.8.0` sau khi `v0.8.1` đã phục vụ); test ghim `schemaVersion`
  của document hoặc `schemaVersions` của receipt → 2.
- 027/BC-14 (r3 close review M1, PCR platform mục 3): lookup receipt của player (`GET /api/v1/player/receipts/{id}`) để
  `OutboxEntryView.payload_json` rỗng; GM receipt view vẫn có payload.
- Không đổi: proto, SDK, gói Unity, field `ledger` v1, `payment`, collection, provisioning, sàn 0.
