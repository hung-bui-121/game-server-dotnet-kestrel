# PCR — platform

Published Contract Register của nền tảng (PCR-01). Thay đổi mục **semantic** là breaking change (ARC-08);
thay đổi mục **vận hành** chỉ cần ghi changelog. Nguồn yêu cầu: `Requirements/Game_Server_System_Requirements_v1.2.md` rev 4.

Phiên bản: 0.7.0 (slice 001 + sửa sau review + slice 002 identity + slice 004 GM + slice 005 observability, 2026-10-26;
slice 010 lease job và xoá tài khoản, 2026-10-30 — mục 16; slice 011 môi trường theo flavor, file store, setting Couchbase,
`--provision`, 2026-10-30 — mục 17; slice 012 analytics login và payment, 2026-10-31 — mục 18; slice 013 consumer
readiness, 2026-11-03 — mục 19; slice 014 wire contract, 2026-11-03 — mục 20 và `RouteName` ở mục 13; slice 015 game config,
2026-11-04 — mục 21, nén `GetConfig` ở mục 1 và 9, metric/readiness ở mục 13, `IStartupCheck` ở mục 17; slice 016 login và
độ bền command, 2026-11-04 — mục 22, transaction tạo tài khoản ở mục 2, giới hạn ở mục 3 và 5, đọc suy giảm ở mục 4 và 6, ba mã ở
mục 8, kit ở mục 19). Đúng với framework v0.7.0 (phát hành / released 2026-11-04) + nhánh `017-gm-api-contract` (phát hành
v0.8.0): slice 017 hợp đồng GM API — mục 23, OpenAPI GM ở mục 14; + nhánh `018-gm-console-hosting-shell` (phát hành v0.8.0):
slice 018 GM console (hosting và shell) — mục 24, CORS ở mục 14, `/gm/v1/ui` ở mục 9; + nhánh `019-storage-footprint` (chưa
phát hành): slice 019 dung lượng lưu trữ — mục 25, receipt ở mục 3, 7, 16, 22; + nhánh `020-query-route` (phát hành v0.8.0): slice 020
query chỉ đọc — mục 26, limiter ở mục 1.

## 1. Limits và timeout theo nhóm endpoint (vận hành — API-06, PERF-04)

| Tham số | Player | GM | Cấu hình |
| --- | --- | --- | --- |
| Body tối đa | 64 KiB | 1 MiB | `GameServer:Limits:PlayerBodyBytes` / `GmBodyBytes` |
| Timeout request | 10 s | 30 s | `PlayerTimeoutSeconds` / `GmTimeoutSeconds` → 503 `REQUEST_TIMEOUT` |
| Concurrency limiter (per instance) | `command` 200 | `gm` 50 | queue = 2× permit, oldest-first → 429 `RATE_LIMITED` + `Retry-After` |
| Per-player ordering (CMD-06) | concurrency 1, queue 2 | — | `GameServer:Commands:PerPlayerQueueLimit` |
| Per-player query (slice 020, mục 26) | concurrency 2, queue 4 (limiter riêng, không chờ hàng command) | — | `GameServer:Queries:PerPlayerConcurrency` / `PerPlayerQueueLimit` |
| Protobuf decode | recursion ≤ 32, size = body | — | — |
| Kestrel `MaxRequestBodySize` | 1 MiB toàn cục, hạ per-endpoint theo profile | | |
| Bundle `GetConfig` (slice 015) | 1 MiB **chưa nén** (response lớn nhất có thể) | — | `GameServer:Limits:ConfigBundleBytes`; kiểm khi khởi động (mục 21), 413 khi request vẫn giữ |
| Nén `GetConfig` (slice 015) | ngưỡng 1024 B; gzip level 6, Brotli quality 4; encoding không nhỏ hơn ở lần thử lúc start thì không dùng; tối đa max(1, số CPU / 4) response nén cùng lúc **mỗi host**, còn lại gửi không nén (`config_compression_skipped_total{reason}`) | — | `GameServer:ConfigCompression` (mặc định `true`) |

Budget tổng = giá trị × số instance.

## 2. Transaction boundary và durability (semantic — DAT-04, DAT-05, DAT-09)

- Mỗi command thay đổi trạng thái = **một** transaction: aggregate trong `Touches` (≤ 4) + receipt
  `rcpt::{receiptId}` (Insert) + claim marker (≤ 2, Insert). Durability `Majority`. `ExpirationTime` 10 s,
  `KvDurableTimeout` 5 s. Deadline commit tách khỏi request token (PERF-02).
- **Bound và scope theo request (slice 024, FG-057 D1-a):** `CommandDescriptor` là **bound** của command — mọi aggregate một
  request có thể đọc (`Touches` ∪ `Reads`) và ghi (`Touches`). Command đăng ký `.ScopedBy<TScope>()`
  (`ICommandScopeResolver<TRequest>.Resolve(request, config)`, Core) được thu hẹp cho từng request: runner tính scope **một lần mỗi
  lần thực thi**, ngoài transaction, sau kiểm replay nhanh và guard, trước transaction; mọi attempt và mọi vòng insert-race của lần
  thực thi đó dùng lại kết quả. Luật (`CommandScopes.TryApply`, `GameServer.Platform.Commands` — một chỗ cho runner, kit và startup
  check của IAP): scope `Touches` khác null, 1..4, không trùng, mỗi id thuộc `Touches` của bound; `Reads` khác null, không trùng, không
  nằm trong `Touches` của scope, mỗi id thuộc `Touches` ∪ `Reads` của bound. Danh sách hiệu lực giữ **thứ tự của bound** (`Touches`;
  `Touches` rồi `Reads`): key đọc và receipt không phụ thuộc thứ tự resolver trả. Scope vi phạm = lỗi module: **một** dòng Error
  (category `GameServer.Commands`) `Command {op} scope from {type} is outside its declared bound: {problem}. Fix: return only
  aggregates the command declares, or declare the aggregate in the command's Touches/Reads (DAT-09).` và 500 `INTERNAL` trước khi đọc
  hay ghi gì (đánh dấu đã báo: middleware không ghi dòng thứ hai). Resolver ném `GameServerException` → trả đúng mã đó, không đọc gì;
  exception khác → `INTERNAL`. Descriptor hiệu lực quyết định key đọc, `CommandContext` (DAT-09/DAT-11 nêu thêm scope và bound), commit,
  luật audit, receipt (`schemaVersions` = tập đã đọc) và kích thước; guard vẫn nhận bound. Command không `ScopedBy` chạy byte-for-byte
  như 023 (golden test receipt + key đọc, `CommandReceiptGoldenTests`). Resolver phải thuần theo request và config (không store, đồng hồ,
  ngẫu nhiên, I/O): scope không thể phụ thuộc state của player. Constitution nguyên tắc I giữ nguyên: mọi ghi vẫn nằm trong `Touches`
  đã khai (≤ 4). Handler đọc scope hiệu lực qua `ICommandContext.Scope` (Core, default member: null khi không scoped hay context không
  biết; review 024 N4 — handler IAP tự cấp so plan của nó với scope). `CommandScopes` và `ConstructorDependencies` (luật constructor
  của scope resolver / query handler) là public chỉ vì adapter IAP của framework dùng chúng, có `[EditorBrowsable(Never)]`: không
  phải điểm mở rộng cho module (review 024 N2, N6).
- Đọc bundle (DAT-11): **mặc định đọc tuần tự** `GetOptionalAsync` (N + 1 RTT) cho tới khi TST-04 (V23-T1) và
  bộ conformance chạy trên cluster thật. **Phát hiện khi implement (SDK 3.10.0):** `GetMulti` không trả
  `TransactionGetResult`, nên ở chế độ `Couchbase:UseGetMulti=true` mỗi aggregate **thực sự bị ghi** cần thêm một
  `ctx.GetAsync` trước `ReplaceAsync`; nội dung được so với bản đọc bundle, khác → command chạy lại
  (`StaleReadException`). Chế độ GetMulti dùng `PrioritizeReadSkewDetection`. Chỉ tiêu "≈ 1 RTT" của DAT-11 **chưa
  đạt** cho tới khi bật GetMulti — cần owner quyết định sau khi có số đo. Số đo đầu tiên (mục 11, V23-T1,
  2026-10-27): `Task.WhenAll` nhiều `ctx.GetAsync` chạy được trong transaction và nhanh nhất — phương án thứ ba,
  ≈ 1 RTT mà không cần get lại trước khi ghi.
- Conflict: Couchbase chỉ phát hiện **write-write**; document chỉ đọc (`Reads`) có thể đổi trong lúc transaction
  chạy (read skew). Store in-memory mô phỏng đúng như vậy.
- **Tạo tài khoản (slice 016, FG-013, FG-015):** mọi login ghi profile qua `IAccountWriter` (`GameServer.Platform.Commands`);
  mỗi attempt tự quyết "tạo hay cập nhật" từ cái nó đọc, với `CommandContext` mới. Login đầu tiên không thấy profile ghi trong
  **một** transaction: profile + aggregate do account initializer ghi + claim marker của chúng + receipt `identity.create_account`
  (chỉ khi initializer có hiệu ứng; actor `system`, actor id = player, request id ngẫu nhiên mỗi lần gọi login). Login trả
  `is_new_player = true` chỉ khi attempt đã commit là attempt tạo. Initializer lỗi → không ghi gì, login 500 `INTERNAL`.
- **Mọi luật commit chạy trước lần ghi staged đầu tiên** (runner và account writer, slice 016 FG-016): handler → code → kích
  thước result → phát hiện thay đổi từng touch, dựng document và `AGGREGATE_TOO_LARGE` → audit → dựng receipt → kích thước receipt →
  chỉ khi đó mới stage aggregate, claim và receipt. Run bị từ chối không dựa vào rollback của store (VERIFY V2: store ném lại đúng
  exception của body, không bọc).
- Mọi ghi `pa_*` và `rcpt::*` chỉ qua `ICommandRunner` / `IAccountWriter` (login, slice 016) / `IPlayerAggregateWriter` / `IAccountPurgeWriter` (purge, mục 16;
  arch test: trong `GameServer.Platform` chỉ namespace `Commands`, `Aggregates`, `Persistence`, `Privacy` dùng
  `ITransactionContext`). Ngoại lệ: các cờ
  outbox của receipt **đã commit** (`outboxPending`, `outboxAttempts`, `outboxNextAttemptAtUtc`,
  `outboxDeadLetter`) được cập nhật bằng `MutateIn` ngoài transaction, có CAS lấy từ một get mới; receipt chưa nhìn
  thấy (đang unstaging) được bỏ qua cho sweeper. Rủi ro còn lại: receipt hết replay window bị transaction mới thay
  thế cùng lúc với `MutateIn` (hiếm; xem V15).
- Business rejection (HTTP 200 + code) **không tạo receipt**: transaction rollback, kể cả claim marker. Retry
  cùng `requestId` sau rejection được xử lý lại như mới. Rejection bằng mã có HTTP ≠ 200
  (`CommandOutcome.Reject(code, details)`, vd. 409 `IDENTITY_CONFLICT`) cũng rollback, nhưng trả **error envelope**
  đúng status kèm `details` thay vì `CommandResponse` (slice 009).
- Claim marker có thể mang `attributes` (`TryClaimAsync(collection, key, attributes)`), lưu trong document claim.
- `TryClaimWithOwnerAsync(collection, key)` (slice 023, default interface member) nói ai giữ marker đã có: `ClaimOwner.ThisPlayer` /
  `OtherPlayer` theo `playerId` của marker (id ẩn danh sau purge → `OtherPlayer`), `Unknown` khi marker không có player hoặc context
  không đọc được marker; `Claimed` khi vừa giữ. Kit: `SeedClaim(collection, key, playerId)`.
  Document insert-only cùng key space với claim nhưng tạo ngoài command (vd. mapping của login provider lần đầu) đi
  qua `ClaimStore.InsertOrGetAsync` (transaction đọc → insert, đua → trả bản thắng) — không bao giờ ghi KV vào key
  mà transaction có thể insert (V15-T2).
- Insert race (hai instance cùng ghi receipt/claim) hoặc stale read → runner chạy lại tối đa 3 vòng; hết vòng →
  409 `CONCURRENT_UPDATE` (retryable).

## 3. Idempotency và replay (semantic — CMD-01..09)

| Mục | Giá trị |
| --- | --- |
| `requestId` | UUID ở header `X-Request-Id` (cũng là correlation id); thiếu/sai → 400 |
| `receiptId` | `base64url(SHA-256(actorId|playerId|operation|requestId))[0..32]` (player đích nằm trong khoá) |
| `bodyHash` | hex SHA-256 trên raw body như nhận được |
| Replay window | 24 h theo `committedAtUtc` (`GameServer:Commands:ReplayWindowHours`) |
| Replay cùng body | cùng `code`, `receipt_id`, `result` (byte-identical), `replayed = true`; `updates` chứa aggregate **hiện hành** (`full = true`, `new_rev` = rev hiện tại ≥ rev đã commit, `base_rev` = rev đã commit − 1) |
| Replay khác body | 409 `IDEMPOTENCY_PAYLOAD_MISMATCH` |
| Ngoài window | như request mới; receipt cũ được thay bằng receipt mới |
| Lưu giữ receipt (slice 019) | receipt đã relay hết hạn ở `committedAt + ReceiptRetentionHours` (mặc định 25 h); sau đó cùng request id chạy như request mới. Receipt chỉ để phát hiện lệnh trùng và replay (mục 25) |
| Commit không rõ | 503 `COMMIT_UNKNOWN_RETRY` + `retry_after_ms`; retry cùng bytes |
| Receipt / resultCompact | ≤ `ReceiptMaxBytes` (4096) / ≤ `ResultCompactMaxBytes` (512) (setting, mục 22); vượt → từ chối nghiệp vụ `COMMAND_OUTPUT_TOO_LARGE` (HTTP 200, `details` `part`/`bytes`/`limit`), không commit, không receipt; đúng bằng giới hạn thì commit (slice 016, BC-1) |
| Lookup | `GET /api/v1/player/receipts/{receiptId}` — chỉ actor sở hữu; actor khác nhận 404. `outbox` (`OutboxEntryView`) chỉ có `entry_id` + `kind` của entry chưa relay; `payload_json` luôn rỗng từ `v0.8.1` (r3 close review M1: payload là dữ liệu server, ví dụ event `ledger` của resource ẩn). GM `GET /gm/v1/receipts/{receiptId}` vẫn trả receipt như đã lưu, có payload |
| Guard (`ICommandGuard`, ví dụ ban theo nhóm command) | chỉ chặn lần thực thi mới; retry của command đã commit vẫn replay |
| Scope theo request (slice 024) | không đường replay nào tính scope (replay nhanh, `TryReplayAsync`, replay trong transaction): replay chỉ dùng receipt; scope không lưu trong receipt |
| Commit kèm mã nghiệp vụ | `CommandOutcome.Commit(result, code)`: `code` phải có trong catalog (core hoặc ErrorCodeSet của một module đã đăng ký, đúng instance đã khai) và có HTTP 200; state + receipt được ghi, `resultCode = code`, HTTP 200; replay trả lại đúng mã. Mã ngoài catalog, mã trùng tên nhưng khác mã đã khai, mã có HTTP ≠ 200, hoặc `AGGREGATE_TOO_LARGE` / `COMMAND_OUTPUT_TOO_LARGE` (mã runner chỉ trả khi từ chối commit; slice 022 review r1 m8) = lỗi lập trình: 500 `INTERNAL`, không ghi gì (API-11). Receipt cũ có mã ngoài catalog: replay trả `OK` + log Warning |
| Id xác định | `ctx.NewId(purpose)` / `ctx.NewSeed(purpose)` = SHA-256(receiptId|purpose) — ổn định qua attempt và retry |
| Command có bước xác minh async (`MapPlayerCommand(..., toDomainAsync, ...)`: IAP, `identity.link`) | receipt đã commit trong window được replay **trước** `toDomainAsync` (`ICommandRunner.TryReplayAsync`): retry không gọi lại store/provider (mã dùng một lần); khác body → 409 trước khi gọi ra ngoài |

## 4. Revision và section (semantic — API-10)

Section ≡ player aggregate `ClientVisible`. `rev` tăng 1 cho mỗi commit làm aggregate đổi; aggregate không
đổi giữ `rev` và không có trong `updates` (trừ write-back, mục 6). Document chưa tồn tại = state mặc định, `rev = 0` (split target: state
split từ source, mục 6). Snapshot đọc
ngoài transaction, song song, nhất quán per aggregate (không chéo aggregate).

**Local và Couchbase khác nhau ở đọc nhiều key (slice 022, FG-031).** Couchbase: `GetManyAsync` = các KV get song song, mỗi
document nhất quán ở CAS của nó — một command commit giữa hai key cho một snapshot (login, refresh của replay) trộn hai commit.
Local store (in-memory, file): mọi key của một `GetManyAsync` đọc trong một lock, tức **nguyên tử**; test không tự gặp snapshot
trộn. Tái hiện: `StoreFaultInjector.InterleaveNextGetMany(afterKeys, action, collection = null)` — lần `GetManyAsync` ngoài
transaction kế tiếp có hơn `afterKeys` key (và có key thuộc `collection` khi đặt) đọc `afterKeys` key đầu, nhả lock, chờ `action`
(vd một command commit), rồi đọc phần còn lại. Entry dùng một lần, theo thứ tự (chỉ entry cũ nhất được xét); đọc trong transaction
và `GetAsync` không dùng entry; `Pending`/`Clear()` tính cả nó. Client SDK không làm lùi section (`Set` chỉ ghi khi `rev` ≥ rev cục
bộ), nên update của command sau đó đưa section về rev mới nhất.

**Ngoại lệ của API-10 (slice 016, FG-029, BC-3):** snapshot và login không còn luôn chứa mọi section client-visible. Aggregate
không đọc được (`AGGREGATE_VERSION_AHEAD` hoặc `AGGREGATE_UNREADABLE`, mục 6, 8) bị bỏ khỏi `sections` — không bao giờ gửi với
payload rỗng — và liệt kê trong `unavailable_sections` (`{id, code, code_number}`, theo thứ tự id); HTTP vẫn 200 và mọi section
khác byte-identical với lần đọc không hỏng. Áp dụng cho snapshot (mọi section hoặc danh sách chỉ định), login (aggregate không
phải `profile`), replay command đã commit, response command khi wire mapper ném sau commit (commit vẫn giữ) và GM player view
(`unreadable[]`). Command chạm hoặc đọc aggregate hỏng trả error envelope có mã trước handler và không ghi gì. `profile` hỏng làm
login và mọi request đã xác thực trả mã đó. Login sections = toàn bộ section client-visible kèm `rev`: client boot trên đó, không
cần snapshot thứ hai.

**Split target (slice 026, FG-063):** aggregate khai `SplitFrom` mà chưa có document hiện ở mọi reader (snapshot mọi section hoặc
danh sách, login, query của chính player và player khác, GM player view, `Get` của command, replay) với state split từ source
(mục 6), `rev = 0`, cùng payload byte ở mọi nơi. Reader đọc source trong cùng `GetManyAsync` (đọc ẩn: không bao giờ là section,
không vào context của handler). Lần ghi đầu của target là `SectionUpdate` bình thường, base rev 0 → 1; wire mapper, catalog, SDK
không đổi, không có alias section. **Không reader nào thấy mặc định của target đã có dữ liệu** (026 review r1 M1): Couchbase cho
thấy commit của một transaction từng document một, nên một lần đọc ngoài transaction có thể thấy source đã ghi lại không còn entry
cho target trong khi target mà cùng commit insert vẫn chưa có. Khi target được hỏi chưa có document, source của nó ở version >
`SourceSchemaVersion` (không vượt code) mà không mang entry cho nó, **và** source được ghi trong vòng `TornWindow` = 5 phút trước giờ
của reader (`updatedAtUtc` của source; không parse được hoặc thiếu thì coi như vừa ghi; review r2 M1), `AggregateReadSet` đọc lại
source đó cùng **mọi** target được hỏi của nó (review r2 M2: entry của target đã carry có thể đã mất khỏi source mới hơn) trong một
transaction chỉ đọc (transaction đọc thấy document staged của commit đã qua điểm commit): source trước, target sau. `TornWindow` là
khoảng một commit có thể còn hiện dở: transaction expiration (`GameServer:Transactions:ExpirationSeconds`, 10 s) + cửa sổ dọn
transaction mất của Couchbase (60 s) sau khi attempt hết hạn + lệch đồng hồ giữa các host; đủ cho expiration tới 60 s.
Chi phí: game không có split và mọi lần đọc không gặp trường hợp này không thêm gì (đường không split không cấp phát thêm); một
player có target chưa lưu với state mặc định (player mới, hoặc state split là mặc định) trả thêm một transaction chỉ đọc (hai lần
đọc tuần tự) **chỉ** ở các lần đọc trong `TornWindow` sau một lần ghi source; sau đó mặc định được tin mà không cần transaction.
Transaction đọc lại theo token của request (huỷ → dừng), giới hạn 3 s (gần KV timeout 2,5 s); lỗi hay hết hạn của nó là một lần đọc
hỏng (review r2 m1): `TimeoutException` (lỗi của transaction bên trong), error middleware log một lần `Unhandled exception.` và trả
`INTERNAL` như lần đọc KV hỏng; không bao giờ là `TransactionConflictExpiredException` / `TransactionFailedException` mà caller có
thể hiểu nhầm thành xung đột của command. In-memory và File đọc nhiều key nguyên tử nên lần đọc lại chỉ xác nhận mặc định.

## 5. Ngân sách aggregate (semantic — DAT-09)

≤ 16 aggregate/game; `Touches` 1..4; marker ≤ 2. Kích thước document: cảnh báo ≥ 32 KiB
(`aggregate_size_warnings_total`), cứng > 64 KiB → `AGGREGATE_TOO_LARGE` (HTTP 200), rollback toàn command. Slice 026: entry
`splits` của một split source (mục 6) nằm trong document và tính vào kích thước đó; runner giảm nó bằng cách lưu target được chạm
và bỏ entry của target đã lưu, bulk upgrade xoá hết.

Tạo tài khoản (slice 016) tính như một command: `profile` + hợp `Touches` của mọi account initializer ≤ 4
(`CommandDescriptor.MaxTouches`), tổng claim marker ≤ 2, kiểm khi startup (BC-9); kích thước aggregate và receipt kiểm bằng cùng
luật trước khi ghi. `GameServer:Commands:MaxAggregatesPerGame` nằm trong 1..16 (mục 22).

## 6. Schema version, split và nâng hàng loạt (semantic — DAT-02; slice 026 — FG-030, FG-062, FG-063)

Upgrader chain per aggregate (đủ một upgrader cho mỗi bước); nâng lười khi đọc. Document có `schemaVersion` mới hơn code →
`AGGREGATE_VERSION_AHEAD` (24, HTTP 503, retryable, `retry_after_ms = 1000`); upgrader thiếu hoặc ném, field envelope sai kiểu,
`state` thiếu/`null`/không phải object JSON hoặc không deserialize được, `splits` sai dạng → `AGGREGATE_UNREADABLE` (25, HTTP 500).
`details` chỉ có `aggregate`, exception không có inner exception. Nơi đọc suy giảm (mục 4) bỏ section và liệt kê nó; nơi ghi
(command) trả mã (slice 016, BC-4, BC-5). Mỗi lần đọc lỗi: một dòng category `GameServer.Aggregates` (Warning cho `version_ahead`,
Error cho lý do khác; không có nội dung state hay message exception) và `aggregate_read_failures_total{aggregateId, reason}`.

**Ghi lại khi chạm (write-back, slice 026 FR-040, BC-2):** `GameServer:Aggregates:WriteBackUpgrades` (mặc định `true`). Command
ghi thêm, trong cùng transaction, mỗi aggregate của `Touches` mà handler để nguyên và (a) lưu ở version cũ hơn code, (b) là split
source trước split hoặc có entry `splits` cần đổi, hoặc (c) là split target chưa lưu có state lấy từ source (materialize). Rev + 1,
có trong `aggregates` của receipt, section client-visible có trong `updates`. Không bao giờ cho `Reads` (DAT-09), không khi command
bị từ chối. **Write-back không bao giờ đổi kết quả** (FR-041): dựng sau mọi luật commit; một document vượt `HardBytes` bị bỏ
(`too_large`); receipt vượt `ReceiptMaxBytes` chỉ vì write-back → bỏ mọi write-back và dựng lại receipt (`receipt_limit`). Tắt
(`false`): document cũ chỉ được ghi lại ở lần ghi làm state đổi. `PlayerAggregateWriter` và `AccountWriter` chỉ ghi khi state đổi.

**Split (FR-001..FR-005):** `PlayerAggregateDescriptor.SplitFrom = new AggregateSplit(source, sourceSchemaVersion, initialState,
initialSchemaVersion = 1)` — `sourceSchemaVersion` là version cuối của source còn giữ phần chuyển đi (upgrader của source từ version
đó bỏ phần ấy); `initialState` nhận state của source **tại** version đó (bản sao) và trả state của target tại `initialSchemaVersion`
(null = mặc định), phải thuần (không clock, config, random, I/O). Luật startup (một dòng mỗi lỗi, `… (FG-062).`): source chưa đăng
ký, source = target, `sourceSchemaVersion` ngoài 1..`SchemaVersion` source − 1, `initialSchemaVersion` ngoài 1..`SchemaVersion`
target, `initialState` null, `profile` là target hoặc source, chuỗi split (target cũng là source). Một source có thể có nhiều target.
Source có client state filter (`wallet`, `inventory` của economy, hoặc aggregate game có `AddClientStateFilter`) bị từ chối ở mọi host
mode (serve, provision, census, bulk upgrade): `[aggregate {target}] is split from '{source}', which has a client state filter: …
(FG-062). Fix: …` — state split dựng từ toàn bộ state đã lưu của source, nên sẽ chép phần filter giấu (số dư ẩn) sang target không có
filter đó (r3 close review M2; `AggregateEvolutionCheck` của kit không có luật này vì không có DI).

**State split của target chưa có document (FR-011, một cài đặt duy nhất):**

| Source | State của target |
| --- | --- |
| không có document | `CreateDefault()` |
| version ≤ `SourceSchemaVersion` | upgrader của source tới `SourceSchemaVersion` → `InitialState` → upgrader của target từ `InitialSchemaVersion`; null → mặc định |
| version > `SourceSchemaVersion` | entry `splits.<target>` của source (`{schemaVersion, state}`) qua upgrader của target; không có entry → mặc định |
| target **có** document | chỉ document của target; source không được đọc (FR-012) |

Kết quả ở `StateFormat` của target, `rev` 0; `LoadedAggregate.FromSplit` đúng trừ khi kết quả là mặc định vì không có gì để chia.
Mọi reader đọc qua `AggregateReadSet`: key được hỏi, rồi key source của target được hỏi (đọc ẩn), rồi key probe (target của source
được chạm), một `GetManyAsync`; game không có split đọc đúng key và byte của `v0.8.0`. Lỗi: `InitialState` hoặc upgrader của target
ném, hoặc source không đọc được → `split_failed` (`AGGREGATE_UNREADABLE`); source `version_ahead` → target `version_ahead`.
`AggregateDocumentSerializer.Load`/`TryLoad` không có split input ném `InvalidOperationException` cho target chưa lưu (BC-3).

**Carry và prune (FR-020..FR-025, BC-4):** runner đọc thêm key của target thuộc source trong `Touches` (probe, chỉ xem có tồn tại).
Khi ghi một source: target có document hoặc được ghi trong transaction → không entry; còn lại → `splits.<target>` = state split của
nó ở version code (field thứ năm của envelope, sau `state`, target theo thứ tự ordinal; không còn entry → không có field). Entry của
target đã lưu bị bỏ ở lần ghi source kế tiếp (`pruned`). Writer không probe (`PlayerAggregateWriter`, `AccountWriter`, tạo tài
khoản) giữ mọi entry và thêm entry của source trước split. Carry không dựng được → lần ghi đó thất bại với `split_failed` của target
(không bao giờ bỏ phần đã chuyển). **Entry của target không còn khai báo** (`SplitFrom` gỡ khi source còn mang entry, review r1 m3) →
mọi lần ghi source đó thất bại với `split_failed` của target bị gỡ (một dòng log, `aggregate_read_failures_total`, không commit gì:
command trả `AGGREGATE_UNREADABLE`; write-back bị bỏ với lý do `split_failed`; bulk upgrade đếm `skipped`), thay vì bỏ entry — bản
sao duy nhất của phần đó. Sửa: khai lại `SplitFrom`, chạy `--upgrade-aggregates <source>` tới khi census thấy `carrying none`, rồi gỡ. Target chưa lưu được command ghi thì được insert; "trước" của nó là state split. Tool đọc `pa_*`
thô bỏ qua field envelope lạ (hợp đồng chỉ là `schemaVersion`, `rev`, `updatedAtUtc`, `state`). `ICommandContext.Presence(id)` →
`AggregatePresence(Exists, Rev, FromSplit)` của state trước các `Set` của lần chạy (default member ném `NotSupportedException`).

**Metric (vận hành, meter `GameServer.Platform`, không nhãn player/request):**

| Metric | Nhãn | Ý nghĩa |
| --- | --- | --- |
| `aggregate_upgrade_reads_total` | `aggregateId` | lần đọc đã chạy upgrader chain (một mỗi lần đọc, không mỗi document); tên cũ `aggregate_upgrades_total` (BC-1) |
| `aggregate_upgrade_writes_total` | `aggregateId`, `writer` = `command` \| `write_back` \| `writer` \| `bulk` | document lưu ở version code mà version lưu trước đó cũ hơn |
| `aggregate_split_reads_total` | `aggregateId` | lần đọc mà state lấy từ source hoặc entry (không đếm mặc định, không đếm việc dựng carry khi ghi source, review r1 m5) |
| `aggregate_split_writes_total` | `aggregateId` (target), `kind` = `materialized` \| `carried` \| `pruned` | target lấy từ source lưu lần đầu; entry được ghi; entry bị bỏ |
| `aggregate_upgrade_writes_skipped_total` | `aggregateId`, `reason` = `too_large` \| `receipt_limit` \| `split_failed` | write-back bị bỏ để không đổi kết quả (`split_failed`: carry của source không dựng được hoặc source mang entry của target không còn khai báo, review r1) |

**Census và nâng hàng loạt (FR-060..FR-065, host mode ở mục 17):** `--aggregate-census [ids]` đếm document theo `schemaVersion` và
entry `splits` (chỉ envelope, không ghi). `--upgrade-aggregates <ids>` ghi lại mọi document cũ hơn code hoặc mang entry, mỗi document
một transaction qua `AggregateReadSet`, insert target chưa lưu với state split, ghi source ở version code không còn `splits`;
không receipt, outbox hay analytics. Insert target kèm ghi lại `profile` không đổi (creation anchor) nên xung đột với purge bắt đầu
cùng lúc; player có record `account_deletions` hoặc (khi phải insert) không có `profile` → `skipped`. Xung đột CAS/`DocumentExists`/
`StaleRead` → đọc lại, tối đa 3 vòng, rồi `conflict`. Idempotent: chạy lại chỉ ghi phần còn cũ. Một lượt quét là một pass của
`ScanKeysAsync` (slice 025): không thứ tự, Couchbase đọc snapshot trên đĩa nên document ghi ngay trước hoặc trong lượt có thể thiếu.
Vì vậy **hoàn tất** chỉ được báo sau một lượt **không ghi gì**, và lượt đó (cũng như census dùng làm cổng) phải bắt đầu sau khi mọi
server chạy code mới và store đã ghi xuống đĩa mọi thay đổi (Couchbase: hàng đợi ghi đĩa của bucket về 0, hoặc chờ vài phút sau khi
server code cũ cuối cùng dừng).

**Luật gỡ (FR-067):** chỉ gỡ `SplitFrom` và upgrader cũ của source sau khi census (theo luật thời điểm ở trên) thấy không còn document
source ở version ≤ `SourceSchemaVersion` và không còn entry cho target (chạy `--upgrade-aggregates <source>` trước); chỉ gỡ upgrader
từ version v khi census không còn document ở v. Gỡ sớm → state split chưa lưu đọc thành mặc định (mất dữ liệu do cấu hình; startup
không phát hiện được).

**Luật deploy giữ nguyên:** deploy code đọc được `schemaVersion` mới lên mọi instance **trước** khi bất kỳ instance nào ghi nó.
Với write-back, instance mới ghi version mới ngay ở command đầu chạm document, nên `version_ahead` trên instance cũ đến sớm hơn: deploy
hết rồi mới mở traffic (hoặc `WriteBackUpgrades=false` trong lúc rolling deploy). Suy giảm chỉ giữ cho các section khác và login chạy
trong khoảng deploy; cảnh báo theo `aggregate_read_failures_total{reason="version_ahead"}`.

**Luật deploy của split (review r1 M2) — mạnh hơn:** không instance nào của code trước split được phục vụ khi đã có một instance
khai `SplitFrom` phục vụ. Deploy bản đầu khai split bằng **recreate** (dừng hết rồi khởi động bản mới) hoặc **blue/green** (chuyển hết
traffic một lần), không rolling; không rollback về code trước split sau khi bản mới đã phục vụ (roll forward). Lý do: instance mới
insert target T (lần ghi đầu của T, một command chỉ chạm T) trong khi source S vẫn ở version cũ; instance cũ đọc S cũ và đổi phần đã
chuyển ngay trong S; mọi reader từ đó chỉ đọc T (target có document, FR-012) → thay đổi đó mất im lặng, không lỗi, không metric.
`WriteBackUpgrades=false` không giúp: insert T là lần ghi của handler, không phải write-back.

## 7. Outbox (semantic — JOB-02, OPS-05)

Entry `{entryId = <receiptId>:<index>, kind, payload}` trong receipt. Relay inline sau commit (best effort) +
sweeper mỗi 30 s ±20 % cho receipt pending cũ hơn 10 s (partial index `ix_receipts_outbox_due`: `receipts(committedAtUtc) WHERE
outboxPending = true AND IFMISSINGORNULL(outboxDeadLetter, false) = false` — đúng các predicate của câu query sweeper,
`CouchbaseDocumentStore.PendingOutboxStatement`; dead letter **không** nằm trong index, xem mục 25). Consumer
idempotent theo `entryId`; projection mặc định Insert-if-absent `<kind>::<entryId>`. Các entry của một receipt được giao
đồng thời và không theo thứ tự (gate G9); một consumer có thể bị gọi đồng thời, kể cả cho cùng một entry (relay inline +
sweeper). Relay thất bại → backoff
`30 s × 2^(n-1)` (tối đa 1 h) theo `outboxNextAttemptAtUtc`; sau 10 lần → `outboxDeadLetter = true`, ra khỏi hàng
đợi, metric `outbox_dead_letter_total` (cần vận hành xử lý). Kind không có consumer tính là thất bại. Slice 019: **mọi** receipt
(kể cả không có entry) commit với `outboxPending = true`; relay giao hết thì một mutation CAS bỏ `outbox` + các field relay và
đặt expiry của receipt; dead letter giữ outbox và không có expiry (mục 25).

**Hoàn tất receipt không có entry sau khi trả lời (sau `v0.8.1`).** Receipt **có** entry vẫn được relay inline trước khi command
trả lời. Receipt **không** có entry (không có gì client phải chờ) đi qua `ReceiptFinisher` (`GameServer.Platform.Outbox`): command
trả lời ngay, một hàng đợi có giới hạn của instance (4 worker) bỏ các field relay và đặt expiry sau đó.
`GameServer:Outbox:FinishQueueCapacity` = sức chứa hàng đợi; không đặt = 2048 trên Couchbase, 0 trên InMemory và File; `0` = hoàn
tất trước khi trả lời (hành vi `v0.8.1`, cũng là công tắc rollback, không cần deploy code). Hàng đợi không phải cam kết: receipt gặp
hàng đầy, hoặc còn trong hàng khi instance dừng (dừng êm cho worker 2 s) hay chết, vẫn `outboxPending = true` trong store và sweeper
hoàn tất sau `MinAgeSeconds`; mỗi receipt bị bỏ khỏi hàng tính một lần ở `outbox_finish_queue_dropped_total{reason}` (`full` |
`stopping`). Vì vậy **không** ghép `GameServer:Outbox:SweeperEnabled=false` với hàng đợi khác 0 ngoài test: receipt bị bỏ sẽ không
bao giờ có expiry; host có cấu hình đó vẫn khởi động với **một cảnh báo** (`OutboxSettings.UnsweptFinishQueueWarning`, in cùng các
cảnh báo khởi động của host khi phục vụ). Hàng đợi chỉ giữ key, receipt id và thời điểm commit của mỗi receipt
(`IOutboxRelay.TryFinishAsync`), không giữ document receipt. Replay và lookup không đổi (receipt đã commit trước khi trả lời); chỉ công cụ hay test đọc thẳng document receipt
ngay sau response mới thấy nó còn pending.

**Sweeper (sau `v0.8.1`).** Một lượt quét lấy tiếp batch kế khi batch vừa rồi đầy **và** relay được ít nhất một receipt, trong
`GameServer:Outbox:SweepBudgetSeconds` (mặc định 20 s, thời gian thật): backlog không còn rút một batch mỗi chu kỳ; store hay
consumer đang lỗi (batch không relay được gì) thì dừng lượt, không quay vòng. Receipt pending **không đọc được** (document hỏng,
`committedAtUtc` không parse) không còn chặn các receipt sau nó: tính như một lần relay thất bại (attempt + backoff, dead letter ở
`MaxRelayAttempts`), `outbox_unreadable_receipts_total` + 1 mỗi lượt gặp, một dòng Error chỉ có key và kiểu exception (không có nội
dung document). Không ghi được thất bại vào store (không có commit time, hoặc store ném) thì instance nhớ key, bỏ qua nó ở các lượt
sau và xin thêm bấy nhiêu dòng. Relay hay giao entry bị huỷ do shutdown **không** tính là thất bại: không attempt, không
`outbox_relay_inline_failures_total`, không dòng log; sweeper giao lại.

| Setting (`GameServer:Outbox:*`) | Mặc định | Khoảng | Ý nghĩa |
| --- | --- | --- | --- |
| `GameServer:Outbox:InlineRelayEnabled` | `true` | bool | relay ngay sau commit |
| `GameServer:Outbox:SweeperEnabled` | `true` | bool | sweeper của instance |
| `GameServer:Outbox:SweepIntervalSeconds` | 30 | 1..3600 | chu kỳ sweeper (±20 %) |
| `GameServer:Outbox:MinAgeSeconds` | 10 | 0..3600 | receipt trẻ hơn để cho relay inline / hàng đợi hoàn tất |
| `GameServer:Outbox:BatchSize` | 100 | 1..1000 | receipt mỗi query của sweeper |
| `GameServer:Outbox:SweepBudgetSeconds` | 20 | 1..600 | thời gian tối đa một lượt quét lấy tiếp batch |
| `GameServer:Outbox:MaxRelayAttempts` | 10 | 1..100 | số lần thất bại trước dead letter |
| `GameServer:Outbox:RetryDelaySeconds` | 30 | 1..3600 | backoff đầu, gấp đôi mỗi lần |
| `GameServer:Outbox:MaxRetryDelaySeconds` | 3600 | `RetryDelaySeconds`..86400 | trần backoff |
| `GameServer:Outbox:FinishQueueCapacity` | không đặt (2048 Couchbase, 0 InMemory/File) | 0..65536 | hàng đợi hoàn tất receipt không entry; 0 = trước khi trả lời |

Mọi giá trị được kiểm lúc khởi động và trong `--check-config` (sau `v0.8.1`; trước đó giá trị sai chỉ lộ lúc chạy): mỗi key ngoài
khoảng một dòng `[deployment] GameServer:Outbox:{Key} is {v}; allowed {min}..{max} (OPS-05).`

## 8. Error-code catalog — core (semantic — API-05, API-11)

| Number | Name | HTTP | Retryable |
| --- | --- | --- | --- |
| 0 | OK | 200 | no |
| 1 | BAD_REQUEST | 400 | no |
| 2 | UNAUTHENTICATED | 401 | no |
| 3 | FORBIDDEN | 403 | no |
| 4 | NOT_FOUND | 404 | no |
| 5 | PAYLOAD_TOO_LARGE | 413 | no |
| 6 | UNSUPPORTED_MEDIA_TYPE | 415 | no |
| 7 | RATE_LIMITED | 429 | yes |
| 8 | REQUEST_TIMEOUT | 503 | yes |
| 9 | MAINTENANCE | 503 | yes |
| 10 | UPDATE_REQUIRED | 426 | no |
| 11 | IDEMPOTENCY_PAYLOAD_MISMATCH | 409 | no |
| 12 | CONCURRENT_UPDATE | 409 | yes |
| 13 | COMMIT_UNKNOWN_RETRY | 503 | yes |
| 14 | AGGREGATE_TOO_LARGE | 200 | no |
| 15 | INTERNAL | 500 | no |
| 16 | ACCOUNT_SUSPENDED | 403 | no |
| 17 | ACCOUNT_DELETED | 401 | no |
| 18 | SESSION_REPLACED | 401 | no |
| 19 | IDENTITY_CONFLICT | 409 | no |
| 20 | SWITCH_ACCOUNT | 409 | no |
| 23 | COMMAND_OUTPUT_TOO_LARGE | 200 | no |
| 24 | AGGREGATE_VERSION_AHEAD | 503 | yes |
| 25 | AGGREGATE_UNREADABLE | 500 | no |

Slice 016: `COMMAND_OUTPUT_TOO_LARGE` là từ chối nghiệp vụ (`details` `part` = `result`|`receipt`, `bytes`, `limit`; mục 3, 22);
`AGGREGATE_VERSION_AHEAD` (`retry_after_ms = 1000`) và `AGGREGATE_UNREADABLE` có `details` `aggregate` (mục 4, 6).
`CommandResponse.details` (field 11) và `details` của response GM command mang `details` của mọi từ chối HTTP 200, kể cả mã của
module (BC-11).

`REQUEST_TIMEOUT` có hai nguồn (sau `v0.8.1`): timeout của request (mục 1), và **một lần đọc store thất bại tạm thời** ngoài
transaction ghi — Couchbase key-value timeout, temporary failure, hoặc request bị SDK huỷ (`TransientStoreException`,
`GameServer.Platform.Persistence`) khi đọc section, snapshot, xác thực hay trong một query. Trả 503, retryable,
`retry_after_ms = 1000`, một dòng Warning (`Store read failed ({ExceptionType}); the answer is REQUEST_TIMEOUT, retry after 1000 ms.`
hoặc `Query {Operation} of actor {ActorId} could not read the store …`); trước đó là 500 `INTERNAL` + Error. Request do chính
caller huỷ (client bỏ đi, hết timeout) không tính là lỗi tạm thời. Đường commit không đổi: `COMMIT_UNKNOWN_RETRY` /
`CONCURRENT_UPDATE` (mục 2, 3). Test: `StoreFaultInjector.TransientReads = true` làm mọi lần đọc của store local ném exception đó
(transaction thất bại trước lần thử đầu, không stage gì).

Dải: core 0–999; module khai `ErrorCodeSet(rangeStart, rangeEnd)`; trùng tên/số/chồng dải → startup fail.

Dải đang dùng và dải giữ chỗ (slice 013, FG-011, FR-060; hằng số `GameServer.Errors.ErrorCodeBands`):

| Dải | Chủ |
| --- | --- |
| 0–999 | core |
| 10000–10099 | `sample.counter` |
| 11000–11099 | `economy` |
| 12000–12099 | `iap` |
| 13000–13099 | `gm` |
| 14000–14099 | `identity` |
| 40000–40099 | `sample.game` |
| **50000–89999** | **module của game (consumer)** — `ErrorCodeBands.GameStart`/`GameEnd`; game tự chia dải con (game đầu tiên: 50000–50999) |
| 90000–90099 | template `template.module` (ví dụ của tài liệu) |
| 90000–99999 | lãnh thổ framework — `ErrorCodeBands.FrameworkReservedStart`/`FrameworkReservedEnd` |

Module của framework (core, built-in, sample, template) không bao giờ khai dải hay mã trong dải game:
`ErrorCodeBandTests` (Architecture.Tests) fail và nêu module, dải hoặc mã. Framework không kiểm dải của game lúc chạy
(game *được* dùng dải đó); luật trùng/chồng dải ở trên vẫn áp dụng cho mọi module.
Player nhận `ErrorEnvelope` (Protobuf, kể cả lỗi middleware); GM nhận Problem Details JSON với `code`,
`codeNumber`, `requestId`, `retryable`, `retryAfterMs`. Cả hai có `details` (map chuỗi an toàn, ví dụ `until` của
`ACCOUNT_SUSPENDED`; field 9 của `ErrorEnvelope`, thêm ở 0.3.0, không breaking).

`ErrorCodeSet` có phần tử null (field `ErrorCode` khai dưới set liệt kê nó) → `ArgumentException` nêu cách sửa ngay khi
khởi tạo set (trước đây: `NullReferenceException` trong startup validation).

**Breaking (sau slice 012):** `CommandOutcome.Commit(result, code)` với mã ngoài catalog, mã trùng tên nhưng khác mã đã
khai, hoặc mã có HTTP ≠ 200 trước đây commit (client nhận `OK` hoặc mã sai); giờ trả 500 `INTERNAL` và không ghi gì. Kiểm
handler của game trước khi nâng cấp. Route command mà operation chưa đăng ký, hoặc sai profile/permission so với command,
giờ làm startup fail (mục 12).

Xác thực theo profile (SEC-02): endpoint Player chỉ thử scheme Player (`PlayerBearer`, + scheme thử nghiệm ở
Development/Test), endpoint GM chỉ thử scheme GM. Scheme thử nghiệm header (`X-Test-*`) và store in-memory bị
startup chặn ngoài Development/Test.

## 9. Public endpoint allowlist (semantic — SEC-09)

| Route | Mục đích |
| --- | --- |
| `GET /v1/time` | server time (TIME-01) |
| `POST /api/v1/identity/login/guest` | guest login (khai báo bởi module identity qua `ModuleDescriptor.PublicEndpoints`) |
| `POST /gm/v1/auth/login` | GM local login, chỉ map ở Development/Test (module gm) |
| `GET /gm/v1/ui` | trang GM tĩnh (module gm), chỉ map ở Development/Test (condition `development_tools`, slice 018); nơi khác 404 |

`GetConfig` (`POST /api/v1/config/get`) là endpoint **Player** (SEC-09, CFG-03): trả các file `clientVisible` (bytes sau
overlay), `not_modified` khi `config_version` của request bằng **một trong hai** version hiện tại (client hoặc server, so
ordinal; SDK trước 0.7.0 giữ version server); response có thêm field additive `client_config_version` (5, slice 015). Bundle
chưa nén > `GameServer:Limits:ConfigBundleBytes` (1 MiB) → startup fail (mục 21); 413 khi request vẫn giữ. Đây là route duy
nhất được nén (mục 21).

Health endpoints (`/health/live`, `/health/ready`) do module `platform.observability` khai (slice 005); đường dẫn cố
định, không có version (chỉ hai route này được miễn quy tắc `/v{n}/`). Xem mục 13.

## 10. Extensible capabilities (EXT-01)

| Capability | Điểm thay thế |
| --- | --- |
| Command handler | `ConfigureExtensions(x => x.ReplaceHandler<TReq, TRes, THandler>(operation))` |
| Policy/service của module | `ConfigureExtensions(x => x.ReplacePolicy<TService, TImpl>())` |
| Gate (maintenance/version) | đăng ký `IGateEvaluator` |
| Outbox consumer | đăng ký `IOutboxConsumer` cho một `kind` |
| Document store | `ITransactionalDocumentStore` + `IKeyValueStore` (Couchbase; in-memory chỉ Development/Test — startup chặn ở môi trường khác); `IKeyValueStore.TouchAsync` (slice 025) là member bắt buộc của mọi store tự viết — mục 27 |
| Command guard | `ICommandGuard` (chạy trước mỗi lần thực thi mới) |
| Scope theo request (slice 024) | `Command.Define<TReq, TRes>(bound).HandledBy<H>().ScopedBy<TScope>()`, `TScope : ICommandScopeResolver<TReq>` (Core): tạo từ DI mỗi lần thực thi; constructor theo luật của query handler (không store, runner, writer, provider — một dòng startup mỗi tham số); kiểu không resolve scope cho `TReq` → một dòng startup; `ReplaceHandler` giữ scope resolver — mục 2 |
| Identity provider | `IIdentityProviderAdapter` (module identity, slice 009) |
| Truy vấn phân trang | `IPagedQueryStore` (in-memory; Couchbase N1QL `RequestPlus`) |
| Health của store | `IStoreHealthProbe` (mặc định: một KV get key không tồn tại) |
| Endpoint cấp host | `IHostEndpointsModule` (map ở mọi host, bất kể `MapPlayerApi`/`MapGmApi`) |
| Lease job (slice 010) | `ModuleDescriptor.Jobs = [new JobDescriptor(name, typeof(TJob), intervalSeconds)]`, `TJob : ILeaseJob` (Core) — mục 16 |
| Xoá dữ liệu player (slice 010) | `CollectionSpec(..., Deletion: DeletionTreatment, PlayerField = "playerId")` bắt buộc; `ModuleDescriptor.DeletionSteps = [new DeletionStepRegistration(name, typeof(TStep))]`, `TStep : IAccountDeletionStep` — mục 16 |
| Truy vấn bảo trì (slice 010) | `IMaintenanceQueryStore` (`QueryDueAsync`, `QueryReferencesAsync`; in-memory và Couchbase) — chỉ cho job |
| Quét key cho job (slice 025) | `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery)`: một lượt duyệt không thứ tự, stream, các key của một collection theo prefix (in-memory, File, Couchbase 7.6+ KV range scan) — chỉ cho job, cấm ở query handler và resolver — mục 27 |
| Hook sau command (slice 010) | `MapPlayerCommand(..., afterExecute)` / `MapGmCommand(..., afterExecute)`: `Func<CommandExecution, HttpContext, Task>` chạy sau commit **hoặc** replay (execution có receipt), không chạy khi bị từ chối bằng mã nghiệp vụ; dùng để làm mới cache của instance phục vụ (vd. `ProfileCache`) |

## 12. GM API dùng chung (semantic — slice 004)

- `IPagedQueryStore.QueryPageAsync(PagedQuery)`: lọc bằng nhau một trường, sắp một trường (+ key), keyset cursor opaque;
  `pageSize` 1–200 (ngoài khoảng → 400); tên collection và đường dẫn trường chỉ gồm định danh (chặn injection). Trường
  lọc và trường sắp phải là **chuỗi JSON**; document thiếu hoặc khác kiểu không khớp (in-memory và Couchbase như nhau).
  Chỉ dùng ngoài hot path (PERF-07); collection cần index `(trường lọc, trường sắp [DESC], META().id [DESC])` theo
  hướng truy vấn để `ORDER BY … LIMIT` đọc từ index. **Chưa chạy trên Couchbase thật** (cần EXPLAIN khi có cluster).
- `GmHttp`: `ReadPageRequest` (`pageSize` bắt buộc), `QueryAsync`, `ReadJsonAsync` (body JSON ≤ GM limit), `RequirePlayerId`.
- `MapGmCommand<TBody, TRequest, TResult>(pattern, operation, permission, toDomain)`: route phải có `{playerId}`; `TBody :
  IGmCommandBody` (reason bắt buộc); xem PCR gm.
- `ICommandContext.AddAudit(...)` (Core): outbox kind `gm_audit`; module gm projection vào `gm_audit`.
- `PlayerSnapshotReader.ReadAllAsync(playerId)`: mọi aggregate kể cả hidden (cho GM).
- Runner: command profile `Player` chỉ cho actor player, `Gm` chỉ cho actor GM có permission của command, `Dev` chỉ khi
  development tools được phép (local, dev, test — `GameServerOptions.AllowsDevProfile`) và khi đó cho mọi actor → sai → 403
  `FORBIDDEN`. Từ chối Dev xảy ra trước limiter, đọc receipt, guard và transaction, ở cả `ExecuteAsync` lẫn
  `TryReplayAsync` (receipt Dev cũ không được replay; metric `command_results_total{code=FORBIDDEN}` đếm cả hai đường).
  Command `Gm` phải commit với đúng một audit; command khác không được có audit (SEC-14).
- **Profile Dev (slice 013, FG-010) — chặt hơn OPS-09:** Dev chỉ khi development tools được phép (local, dev, test),
  không bao giờ ở Staging (beta, uat), Production (live) hay deployment environment nào khác. Ba lớp độc lập cùng đọc
  `GameServerOptions.AllowsDevProfile` (= `AllowsDevelopmentTools`, không có setting): (1) startup — mỗi endpoint Dev
  (`[endpoint POST /api/v1/cheat/grant] uses profile Dev in deployment environment '…' (environment id '…'). Fix: …`) và
  mỗi command Dev đã đăng ký, kể cả module `ServiceOnly()`, `Hosting:MapPlayerApi=false`, command không route và
  `--provision` (`[module economy.cheat] command 'cheat.grant' has profile Dev in deployment environment '…' …`) là một dòng
  của báo cáo khởi động (exit 1); (2) pipeline — `ProfileEnforcementMiddleware` trả 403 `FORBIDDEN` ngay sau khi tìm
  profile, trước mọi scheme xác thực (không chạm session, không event resume), CSRF, cache header và body limit, ghi một
  Warning `Dev endpoint {Method} {Route} refused in deployment environment {DeploymentEnvironment} ({EnvironmentId}).` (chỉ
  route template, không header/token); switch profile tường minh, giá trị profile lạ → 403; (3) runner như trên.
- `IGmTargetValidator.ValidateAsync(playerId, operation, ct)`: kiểm player đích trước khi chạy command GM (module gm: tồn
  tại + không chờ xoá → 404; riêng `identity.cancel_deletion` được nhắm player đang chờ xoá, player đã purge → 409
  `DELETION_GRACE_OVER`). **Breaking (slice 010):** thêm tham số `operation` — implementation của game phải thêm tham số
  (migration: bỏ qua nó để giữ hành vi cũ).
- `IKeyValueStore` từ chối ghi `receipts`, `pa_*`, `gm_audit` và (slice 010) `account_deletions`.
- Response GM: `Cache-Control: no-store`.
- Middleware profile: mutation GM có `Sec-Fetch-Site: cross-site` → 403.
- `GateHeaders` (slice 006): `X-Client-Version`, `X-Platform`, `X-Build-Id` — SDK gửi trên mọi request (GATE-02); server so
  `minClientVersion` ở P0.5.
- Startup validator: endpoint GM phải có permission trong catalog của các module đã đăng ký (SEC-08).
- Startup validator (route command — `MapPlayerCommand`/`MapDevCommand`/`MapGmCommand` gắn `CommandOperationMetadata`):
  operation không module nào đăng ký → startup fail (ARC-07); profile của route ≠ profile của command → startup fail
  (SEC-08); route GM có permission ≠ `CommandDescriptor.Permission` → startup fail (SEC-07). Command đã đăng ký mà không có
  route thì không bị báo (host chỉ GM, module `ServiceOnly`, code game gọi `ICommandRunner` trực tiếp).

## 11. TST-04 — kết quả thực nghiệm

Test ở `tests/GameServer.Platform.Couchbase.IntegrationTests/Tst04TransactionExperiments.cs` (Skipped khi thiếu
`COUCHBASE_CONNSTR`). Lần chạy đầu: **2026-10-27, SDK 3.10.0, Couchbase Server Enterprise 7.6.12 (một node,
localhost, Windows), bucket replicas = 0** — 33/33 integration test pass. Số đo thời gian trên localhost (RTT < 1 ms)
chỉ để so sánh tương đối, không dùng làm số capacity.

| Test | Kết quả | Hệ quả |
| --- | --- | --- |
| V15-T1 replace(cas) thường vào doc đang staged | `CasMismatchException`; transaction commit; giá trị cuối = của transaction | Ghi CAS ngoài transaction không đè được bản staged |
| V15-T2 insert thường vào staged insert | **insert thường thành công, transaction vẫn báo commit, giá trị cuối = của insert thường** — bản ghi của transaction bị mất mà không lỗi | Xác nhận luật DAT-04: không được ghi ngoài transaction vào key mà transaction insert (`rcpt::*`, claim marker). `IKeyValueStore` đã chặn `receipts`/`pa_*`/`gm_audit`; collection claim marker (vd. `extref_claims`) **chưa** bị chặn — follow-up: khai báo collection claim trong descriptor và chặn ở `EnsureWritable` |
| V15-T3 staged insert vô hình với Get/Exists/N1QL | Vô hình với Get, Exists và N1QL `request_plus` (đúng tài liệu) | Đọc ngoài transaction không thấy receipt chưa commit |
| V23-T1 đọc 4 doc trong transaction, 50 vòng sau 3 vòng làm nóng (2 lần chạy) | tuần tự: median 1,25–2,91 ms, p95 2,10–4,98 ms · `Task.WhenAll` 4 × `ctx.GetAsync`: **median 0,49–0,90 ms**, p95 1,81–2,27 ms, không lỗi · `GetMulti` (`PrioritizeLatency`): median 1,53–2,80 ms, p95 2,81–4,46 ms · `Task.WhenAll` rồi `Replace` từng `TransactionGetResult` (tuần tự): commit | Đọc song song bằng `Task.WhenAll` chạy được trong transaction và nhanh nhất, kết quả dùng thẳng cho `Replace` (không cần get lại như chế độ GetMulti). Quy tắc SDK cho thao tác đồng thời: chờ mọi thao tác song song xong trước bước tiếp theo; mutation đầu tiên không chạy song song. Đề xuất cho DAT-11 — owner quyết (mục 2), đo lại trên cluster có độ trễ mạng thật |
| V17-T1 số ATR sau 200 transaction trên một key | Lần 1: 3 ATR trong `txn_meta`; lần 2 (đếm trước/sau): 3 → 4 (+1) | ATR dùng lại, không tăng theo số transaction (scope dùng chung với các thí nghiệm khác trong class) |
| V17-T2 ATR nằm ở `txn_meta` | 0 → 1 ATR trong `txn_meta`, 0 trong collection dữ liệu; `_txn:client-record` có trong `txn_meta` | `MetadataCollection` có hiệu lực (DAT-07) |
| V4-T1 `Majority` trên bucket replicas = 0 | Commit được | Một node dev phải dùng bucket replicas = 0 |
| V16-T1 counter ngoài transaction không rollback | Counter giữ giá trị sau khi transaction lỗi; lambda chạy 1 lần; `TransactionFailedException` | Counter cấp số (vd. id) không được coi là một phần của transaction |

Ghi chú đo: query/index **không** trả document hệ thống `_txn:*` (ATR, client record) — lần chạy đầu đếm ATR bằng
N1QL ra 0. Test đếm bằng KV `Exists` trên danh sách ATR id cố định của SDK (`AtrIds.AllAtrIds`, internal, đọc bằng
reflection — chỉ dùng trong test thực nghiệm).

Phần chưa tự động hoá (drill thủ công): lost-attempt cleanup khi kill process giữa commit (V17-T1), hai
process khác `MetadataCollection` (V17-T2), bucket replicas = 1 trên một node (V4-T1).

## 13. Observability và vận hành (slice 005 — LOG-01..06, OBS-01..04, OPS-02/03/08)

Bật bằng `gameServer.AddObservability()` (project `GameServer.Platform.Observability`, section `Observability`).

**Log (vận hành, trừ định dạng file là semantic với hệ thống ship log):**

| Mục | Giá trị |
| --- | --- |
| File | `{Logging:Directory}/{gameId}-{instanceId}-{yyyyMMdd}[_NNN].log`, compact JSON (`@t` UTC, `@mt`, `@l`, `@x`, `@tr`, `@sp`) |
| Instance id | `Observability:InstanceId` → `HOSTNAME` → tên máy. Nhiều process cùng máy + cùng thư mục phải đặt id khác nhau (LOG-03) |
| Rolling | ngày + kích thước (`FileSizeLimitBytes` 100 MiB), giữ `RetainedFileCountLimit` 30 file, `RetainedFileTimeLimitDays` tuỳ chọn; restart cùng instance append |
| Queue | async, `BufferSize` 10 000, không chặn khi đầy → bỏ và đếm `log_dropped_total{sink="file"}` (cộng dồn cả host đã dừng; console sink đếm riêng `sink="console"`, cùng tag cho `log_queue_entries`; health `log`: `dropped` = file, `consoleDropped` = console) |
| Mức theo nguồn | `Logging:LevelOverrides` (prefix SourceContext → level, key không phân biệt hoa thường), cấu hình ghi đè lên mặc định `Microsoft.AspNetCore`, `Couchbase.Client.Transactions`, `ExecuteApplicationLambda` = Warning — phần transaction của Couchbase SDK ghi ~6 dòng Information mỗi transaction (đo 2026-10-27); log bootstrap/topology của SDK giữ nguyên. Level sai → startup fail. Mức thấp hơn `Logging:LogLevel` của Microsoft vẫn bị filter đó cắt trước |
| Provider khác | Serilog thay `ILoggerFactory` và **không** ghi sang provider khác (console mặc định chờ khi queue đầy → có thể chặn request) |
| Thuộc tính | `InstanceId`, `GameId`, `EnvironmentId`, `RequestId` (scope), `SourceContext`; trace/span id |
| Che dữ liệu | giá trị thuộc tính (kể cả lồng trong object destructure `{@x}`) có tên chứa token/password/passwd/pwd/secret/pepper/authorization/bearer/jwt/cookie/privatekey/signingkey/apikey/connectionstring/receiptpayload/signeddata/credential → `***`. **Không** được che: object log bằng `{x}` (không `@`, bị `ToString()`), nội dung exception (`@x`), scope dạng chuỗi — module không được đưa secret vào các chỗ đó |
| Lỗi sink | `SelfLog` (process-wide; thay handler SelfLog khác) → `log_sink_errors_total` (thông báo "queue đầy" không tính — đã đếm ở drop), lỗi gần nhất trong chi tiết GM; `log_dir_free_bytes` đo **mount chứa thư mục log** (root dài nhất khớp); health `log` Degraded khi lỗi trong `SinkErrorWindowSeconds` (300) hoặc đĩa < `LowDiskBytes` (1 GiB) |

**Request event (semantic với vận hành và code consumer — slice 013, FG-025, FR-080..FR-089):** đổi tên/xoá một thuộc tính,
category, event id, result code cố định hoặc setting dưới đây là breaking (PCR-01).

- **Một event mỗi HTTP request** host trả lời hoặc client huỷ, trên mọi route (player, GM, public, Dev; command, query, login,
  snapshot, config; 404/405 và mọi lỗi), ghi khi pipeline framework xong. `RequestLogMiddleware` là middleware **ngoài cùng**
  của `UseGameServer` (trước forwarded headers và `ExceptionMiddleware`), nên đo cả pipeline và thấy status cuối. **Không** ghi
  cho `/health/live`, `/health/ready` (luôn loại) và path trong `GameServer:RequestLog:ExcludedPaths` (prefix theo segment,
  không phân biệt hoa thường); không ghi khi request log tắt cho deployment.
- Category `GameServer.Requests`, event id `1` / `Request`, template (`@mt` trong file) `{HttpMethod} {Route} -> {Status} {ResultCode} in {DurationMs} ms`
  (message đã format không chứa actor id).

| Thuộc tính | Kiểu | Giá trị |
| --- | --- | --- |
| `HttpMethod` | string | `GET`, `POST`, … |
| `Route` | string | template của endpoint (`/api/v1/player/receipts/{receiptId}`); không khớp endpoint (404, 405, scanner): chỉ segment đầu của path rồi `/...` (`/api/v1/nope` → `/api/...`, gốc → `/`; phần còn lại do client đặt, có thể chứa id/token), đã làm sạch (ký tự điều khiển → `?`, cắt 120 ký tự + `...`), không bao giờ có query string |
| `RouteName` | string? | tên route trong catalog (slice 014, mục 20: `battle.start`, `platform.config`): từ `RouteDeclarationMetadata` của endpoint, không có thì `WireCatalog.FindRouteName(method, template)`; null khi không khớp endpoint. Đứng ngay sau `Route`; không có trong dòng console; các thuộc tính của slice 013 không đổi |
| `Profile` | string? | `Public`, `Player`, `Gm`, `Dev`; null khi không khớp endpoint |
| `Operation` | string? | operation của command (`counter.increment`), cả khi command bị từ chối trước runner; null cho route không phải command |
| `ActorType` | string? | `player`, `gm`; null khi chưa xác thực |
| `ActorId` | string? | player id hoặc staff id từ principal đã xác thực (không bao giờ từ header/body/query), làm sạch và cắt 64 ký tự (header test-auth thành claim nên cũng bị làm sạch) |
| `RequestId` | string | correlation id (`X-Request-Id`: UUID của client hoặc do server sinh) |
| `TraceId` | string? | W3C trace id (32 hex) của activity request; null khi không có activity |
| `Status` | int? | HTTP status đã gửi; null khi client huỷ |
| `ResultCode` | string | code client nhận được (API-11): `OK` khi không có code; business code của command (commit có code hoặc reject ở HTTP 200); code của `ErrorEnvelope`/Problem Details; `ABORTED` khi client đi trước khi response bắt đầu (khi đó `Status` null, event không bao giờ khẳng định commit nó không thấy); `INTERNAL` cho lỗi không xử lý; `HTTP_{status}` cho response non-2xx viết ngoài framework mà không có code |
| `Replayed` | bool | command trả lời từ receipt |
| `NotModified` | bool | config get trả `not_modified` |
| `Aborted` | bool | client đi trước khi response bắt đầu |
| `DurationMs` | double | thời gian cả pipeline framework, làm tròn 0,1 ms |

  Cộng enrichment sẵn có khi dùng `AddObservability()`: `GameId`, `EnvironmentId`, `InstanceId`, `SourceContext`. Với command
  route đã tới runner, event và `command_results_total{code}` cùng một code (FR-083); request bị từ chối trước runner có event,
  không có metric.
- **Level**: Information khi `Status` < 400 (kể cả business code ở HTTP 200 — reject là gameplay bình thường), Warning cho 4xx,
  abort và **503** (mọi 503 của framework đều retryable: `REQUEST_TIMEOUT`, `MAINTENANCE`, `COMMIT_UNKNOWN_RETRY`,
  `AGGREGATE_VERSION_AHEAD`, `STORE_UNAVAILABLE`, `PROVIDER_UNAVAILABLE`), Error cho mọi 5xx còn lại. Alert theo level Error của
  request event vì thế không còn thấy 503; theo dõi 503 bằng metric theo code (`http_errors_total{code}`,
  `command_results_total{code}`), không đổi. Lọc theo deployment bằng `Observability:Logging:LevelOverrides:GameServer.Requests` (`Warning` = chỉ
  4xx/5xx/abort, `Fatal` = coi như tắt).
- **Quyền riêng tư (LOG-05)**: không body, query string, giá trị header, cookie, token, password, guest secret, provider token,
  CSRF token, purchase token hay địa chỉ IP; middleware không đọc body request/response. Player id và staff id là id nội bộ
  theo chính sách LOG-04/TBD-08 hiện có.
- **Mất mát chấp nhận được (LOG-06)**: event đi qua pipeline log bounded, có drop như mọi event khác; sink không theo kịp →
  event bị bỏ và đếm (`log_dropped_total`); log không bao giờ làm chậm hay làm hỏng request. Lỗi khi dựng/ghi event bị nuốt,
  đếm ở `request_log_failures_total` (meter `GameServer.Platform`; lỗi bên trong Serilog đã vào `log_sink_errors_total`), response
  không đổi.

**Outcome feature (semantic với code consumer, FR-084):** `IRequestOutcomeFeature` (namespace `GameServer.Platform.Web.Requests`)
trên `HttpContext.Features`, lấy bằng `context.RequestOutcome()` (không bao giờ null; host không có middleware thì tạo khi dùng lần
đầu). Thành viên: `ResultCode`, `Operation`, `Replayed`, `NotModified` (get/set), `StatusCode`, `Aborted`, `Completed` (get),
`RouteName` (get; slice 014, default interface member trả `null` — implementation của consumer không phải sửa; framework đặt
cùng giá trị với request event khi chốt).

```csharp
app.Use(async (HttpContext context, RequestDelegate next) =>   // middleware của game, đặt TRƯỚC app.UseGameServer()
{
    await next(context);
    var outcome = context.RequestOutcome();
    // outcome.Completed == true, outcome.ResultCode != null, StatusCode null chỉ khi Aborted
});
app.UseGameServer();
```

- Được framework đặt cho mọi response nó viết (`ErrorResponseWriter` — mọi lỗi, 404, 405, refusal profile/CSRF/permission/Dev,
  gate, rate limiter, timeout; endpoint command player/Dev/GM — code, replayed, operation, **trước** hook `afterExecute`; config
  — not-modified) và chốt sau pipeline framework, cùng giá trị với request event dù event bật hay tắt.
- Endpoint consumer và hook `afterExecute` đọc được giá trị đặt tới lúc đó (`Completed` false, `StatusCode` null); middleware
  consumer ngoài pipeline framework đọc giá trị cuối sau `await next`. Bao gồm rejection và route không phải command, điều mà hook
  `afterExecute` của `MapPlayerCommand` không thấy.
- Middleware consumer lấy feature **trước** `await next` cũng được: framework giữ đúng instance đã có (do
  `context.RequestOutcome()` tạo) và chốt chính instance đó, nên tham chiếu lấy sớm cũng đọc được giá trị cuối.
- Endpoint consumer có thể đặt `ResultCode`, `Operation`, `Replayed`, `NotModified` cho response của chính nó; framework không
  ghi đè code đó, trừ `ABORTED`/`INTERNAL` khi chốt. Response non-2xx của consumer không có code → `HTTP_{status}`.
- Đọc feature không bao giờ buffer, copy hay parse body response. Không phải hợp đồng wire: client không thấy nó.

**Console (vận hành, FR-087, FR-088):** `Observability:Logging:Console:Enabled` (mặc định `false`; flavor `Local` và `Dev` của
host mẫu đặt `true`), `Observability:Logging:Console:MinimumLevel` (`Information`, cùng luật level), `Observability:Logging:Console:BufferSize`
(1 000, ≥ 1). Một dòng dễ đọc mỗi event ≥ `MinimumLevel`: request event dạng
`08:15:02.123 INF POST /api/v1/counter/increment (counter.increment) player=p_7f3a… req=1a2b3c4d -> 200 OK 12.4 ms`
(`staff=` cho GM, `replayed`, `not_modified`, `-` thay status khi abort), event khác `HH:mm:ss.fff LVL message [SourceContext]` và
exception ở các dòng sau; màu chỉ khi stdout là terminal. Ký tự điều khiển trong mọi giá trị in ra (message, thuộc tính, category,
exception) → `?` (không có escape ANSI hay dòng giả; exception giữ xuống dòng). Queue riêng bounded, drop (đếm
`log_dropped_total{sink="console"}`, tách khỏi file) — không bao giờ là
console provider mặc định (chờ khi queue đầy); stdout bị dừng/redirect không chặn request. **Thêm vào** file sink, không thay: nội
dung file không đổi, log vận hành vẫn không đi tới provider khác. Bật ngoài Development/Test được phép, kèm một Warning khi start.

**Request log theo flavor (FR-086, quyết định 2026-11-03, owner có thể đổi):**

| Flavor (deployment environment) | Request event | Console (host mẫu) |
| --- | --- | --- |
| local, dev (Development) | bật (mặc định) | bật (file flavor) |
| test host của framework/consumer (Development/Test) | bật (test logger bắt) | tắt (`LocalFlavorFactory` ép tắt) |
| beta, uat (Staging) | **tắt** (mặc định); `GameServer:RequestLog:Enabled` = `true` bật (+ Warning khi start) | tắt |
| live (Production) | **tắt** (mặc định); cùng switch | tắt |

`GameServer:RequestLog:Enabled` (bool?, không đặt = theo deployment environment như bảng), `GameServer:RequestLog:ExcludedPaths`
(string[], tối đa 50, mỗi mục bắt đầu bằng `/`, ≤ 200 ký tự, không `?`; mảng bị thay chứ không gộp). Giá trị sai → startup
report `[request-log] …`, exit 1. Dung lượng khi bật: ~300–400 B/event (≈ 13–17 GB/instance/ngày ở 500 request/s, ≈ 1,3–1,7 GB ở
50 request/s, chưa nén); với giới hạn file mặc định (100 MiB × 30 file ≈ 3 GiB) 500 request/s chỉ giữ ~4–5 giờ log vận hành:
nâng `Observability:Logging:FileSizeLimitBytes`/`RetainedFileCountLimit` hoặc ship log trước khi bật ở Staging/Production.

**Metrics/traces:** OpenTelemetry; sources/meters `GameServer.*` + ASP.NET Core (hosting, Kestrel, rate limiting) + HttpClient
+ runtime. Span HttpClient ghi `url.full` của request; request mà URL mang secret đặt option
`OutboundHttpTelemetry.RedactedUrl` (`GameServer.Platform.Diagnostics`) và span ghi URL đó thay cho URL thật (sau `v0.8.1`: Google
purchase token, PCR iap). Metric HttpClient không có nhãn đường dẫn. OTLP khi `Observability:Otlp:Endpoint` có giá trị (`Protocol` `grpc` | `http/protobuf`; với HTTP, đường dẫn
`/v1/traces`, `/v1/metrics` được nối vào endpoint gốc); Prometheus qua collector. Cấu hình sai (level, URI, protocol) → startup fail.
Metric bổ sung slice 005: `command_results_total{operation, code, replayed}`, `http_errors_total{code}`, `log_*`. Slice 015:
gauge `config_version_info{version}` giữ tên, label và giá trị version **server**; gauge mới `client_config_version_info{version}`
= version client (mục 21); counter `config_compression_skipped_total{reason}` đếm response `GetConfig` đầy đủ gửi không nén dù
client chấp nhận một encoding (`busy`: gate của host hết permit; `probe`: client chỉ chấp nhận encoding bị loại ở lần thử lúc
start; mục 21). Slice 026: `aggregate_upgrade_reads_total` (đổi tên từ `aggregate_upgrades_total`, BC-1),
`aggregate_upgrade_writes_total{writer}`, `aggregate_split_reads_total`, `aggregate_split_writes_total{kind}`,
`aggregate_upgrade_writes_skipped_total{reason}` (bảng ở mục 6). Không metric nào
có tag player/request (OBS-02); `gs.request_id`, `gs.player_id` là attribute của span. Span `command {operation}` là con của span
HTTP. Couchbase SDK tracing và `txn_cleanup_lost_total`: chờ cluster thật (V2).

**Health (semantic):**

| Route | Profile | Check | Trả về |
| --- | --- | --- | --- |
| `GET /health/live` | Public | không có | 200 `Healthy` |
| `GET /health/ready` | Public | `store` (≤ 2 s), `config`, `log`, `shutdown` | 200 `Healthy`/`Degraded`, 503 `Unhealthy`; chỉ một từ, không chi tiết; kết quả dùng chung `Observability:ReadyCacheMilliseconds` (1000) để flood không thành flood vào store |
| `GET /gm/v1/health` | GM `ops.read` | như ready | JSON từng check: status, description, duration, data; data của check `config` có `configVersion` (server) và `clientConfigVersion` (slice 015) |

**Shutdown (OPS-03):** khi dừng, ready = 503 ngay; server vẫn nhận request thêm `GameServer:Hosting:DrainDelaySeconds` (5) để
load balancer kịp rút instance, rồi mới ngừng nhận; request đang chạy có tới `ShutdownTimeoutSeconds` (25, tính cả drain); commit
đang chạy hoàn tất (PERF-02); logger dispose cùng container → flush. Orchestrator đặt grace period ≥ 35 s. Cấu hình sai → startup fail.

**Reverse proxy (OPS-02):** `GameServer:Hosting:ForwardedHeaders {Enabled, KnownProxies[], KnownNetworks[] (CIDR), ForwardLimit=1}`;
chỉ proxy trong danh sách được tin `X-Forwarded-For`/`-Proto`; bật mà danh sách rỗng, hoặc network `/0` → startup fail. Chuỗi
CDN + load balancer cần `ForwardLimit` = số hop tin cậy (để 1 thì IP client là IP edge của CDN).

**Secret (OPS-08):** ngoài Development/Test, các khoá `GameServer:SecretKeys` (mặc định `Identity:GuestPepper`,
`Couchbase:Password`, `Iap:Google:ServiceAccountPrivateKeyPem`; danh sách hiện tại: mục 17) không được có giá trị trong **bất kỳ** file cấu hình nào (kể cả
khi biến môi trường ghi đè) → startup fail; dùng biến môi trường (`IDENTITY_GUESTPEPPER`) hoặc secret provider.

## 15. Gate: bảo trì và phiên bản client tối thiểu (slice 008 — GATE-01, GATE-02, PERF-08)

**Document `gate/gate`** (collection platform `gate`, chỉ ghi trong transaction có audit, qua GM API — PCR gm):
`{maintenance{enabled, message, expectedEndUtc}, minClientVersions{platform: {minVersion, updateUrl}}, rev}`.

| Mục | Giá trị (semantic với client) |
| --- | --- |
| Phạm vi | Endpoint có `GateMetadata`: mọi Player API + login + endpoint Dev (từ slice 021: ở Staging + công tắc mọi player gọi được). GM, health không bị chặn. Chạy **trước** authentication |
| Bảo trì | 503 `MAINTENANCE`, details `message`, `expectedEndUtc` (ISO UTC); `retryAfterMs` = thời gian tới giờ dự kiến (30 s … 1 h), không có giờ → 300 000 |
| Phiên bản | Header `X-Platform` (so khớp không phân biệt hoa thường) có `minVersion` → `X-Client-Version` (`a.b[.c[.d]]`, số) nhỏ hơn, thiếu hoặc sai → 426 `UPDATE_REQUIRED`, details `minClientVersion`, `updateUrl`. Thiếu `X-Platform` hoặc platform không có minimum → không kiểm phiên bản. Bảo trì ưu tiên |
| Cache | `GameServer:Gate:CacheSeconds` (mặc định 10, tối đa 10) per instance; instance xử lý thay đổi áp dụng ngay (thay đổi xảy ra trong lúc đang đọc không bị mất); lỗi đọc store → giữ bản cũ (fail-open, log Warning); lần đọc đầu lỗi → cho qua và thử lại sau 1 s; đồng hồ lùi → coi như hết hạn |
| Thay thế | `IGateEvaluator` (EXT-04); mặc định `StoreGateEvaluator` |

**TTL cache đọc chung (PERF-08):** session + `pa_profile` (epoch, ban) `Identity:CacheSeconds` ≤ 60; staff/permission/
ticket GM `Gm:CacheSeconds` ≤ 60; gate ≤ 10. Giá trị ngoài khoảng → startup fail. Config không cache TTL (bất biến theo
`configVersion`). Không cache nào quyết định trừ tiền: số dư đọc trong transaction.

## 14. Data Protection, CSRF, CORS, audited store, OpenAPI (slice 007 — OPS-04, SEC-05, SEC-06, SEC-14)

**Key ring dùng chung (semantic với vận hành):** mọi instance của một deployment (`gameId` + `environmentId`, application
name `gameserver:{gameId}:{environmentId}`) dùng một key ring trong document `dataprotection/keyring`
(`{keys[], rev}`, Insert/Replace có CAS, gộp khi ghi đồng thời). Bảo vệ cookie GM, antiforgery token, cookie
correlation/nonce của OIDC.

| Mục | Giá trị |
| --- | --- |
| Mã hoá at rest | AES-256-GCM bằng `DataProtection:MasterKey` (base64 32 byte, secret provider); phần tử lưu `masterKeyId`, `nonce`, `tag`; `DataProtection:PreviousMasterKeys` giữ khoá cũ còn giải mã được; id so **không phân biệt hoa thường** (`DATAPROTECTION_PREVIOUSMASTERKEYS_K1` phục vụ key ghi dưới id `k1`), `MasterKeyId` chỉ khác một id cũ ở hoa thường → startup fail. Thiếu/sai ngoài Dev/Test → startup fail; Dev/Test không có khoá → lưu không mã hoá (log Warning) |
| Khoá dẫn xuất | `DataProtectionSettings.DerivePurposeKeys(purpose, …)`: HKDF-SHA256 (info = purpose) từ master key hiện tại (khoá ký) và mọi `PreviousMasterKeys` theo thứ tự id (khoá kiểm tra); Dev/Test không có master key → từ chuỗi development cố định. Dùng cho MAC của session token player (PCR identity, slice 019 review r2 M1): rotation master key → giữ khoá cũ trong `PreviousMasterKeys` ≥ `Identity:SessionAbsoluteDays` |
| Không sync-over-async | `IXmlRepository` đọc snapshot trong RAM; `KeyRingService` tải trước khi nhận request (`StartingAsync`), làm mới mỗi `RefreshMinutes` (5) |
| Tạo key | Request không bao giờ tạo key. Key đầu tiên khi khởi động (instance khởi động cùng lúc: chỉ key ghi trước được giữ); key kế tiếp tạo trước `ActivationLeadHours` (48 h) khi key hiện tại hết hạn (`KeyLifetimeDays` 90). Rotate theo yêu cầu (`POST /gm/v1/ops/dataprotection/rotate`) kích hoạt sau `RotationDelaySeconds` (900; ≥ 2 × refresh + 5 phút ngoài Dev/Test) |
| Ghi | Mỗi lần thêm key = một transaction `IAuditedStore` {key ring, 1 audit}: key tạo theo lịch → audit `platform_audit` (`dataprotection.key_created`); rotate → audit `ops.keys.rotate` của staff, retry cùng `X-Request-Id` → replay, không tạo key thứ hai. `dataprotection` chỉ ghi trong transaction |
| Key kích hoạt | Lần làm mới gặp key kích hoạt từ lần trước (± 5 phút) → Data Protection dựng lại key ring, key mới thành mặc định ngay (không chờ ~24 h) |
| Grace | Key cũ không bị xoá: cookie phát hành trước rotate vẫn giải mã được (ACC-49) |
| Instance khác | Key ring tải về làm Data Protection bỏ cache ngay (`RefreshingKeyManager`); key id lạ → làm mới một lần |

**CSRF (SEC-05):** `ProfileEnforcementMiddleware` sau xác thực: method unsafe + (scheme cookie trong
`CsrfOptions.CookieSchemes` hoặc endpoint `RequireCsrf()`) → `IAntiforgery` (header `X-CSRF-Token` + cookie) +
`Sec-Fetch-Site` ≠ `cross-site` + `Origin` cùng origin/allowlist; lỗi 403 `CSRF_FAILED`. Endpoint Public `/gm/**` unsafe
thiếu `RequireCsrf()` → startup fail. Đường dẫn có nhưng sai method → 405 `METHOD_NOT_ALLOWED` (ErrorEnvelope/Problem Details).

**CORS (SEC-06):** middleware CORS chỉ trên `/gm/**` (`UseWhen("/gm", UseCors)` sau routing, trước gate, profile
enforcement, timeout và rate limiter), policy `gs-gm` do module gm đăng ký khi có allowlist; không có policy → không header
CORS. Slice 018 (`GmCors`): policy expose `X-Request-Id`, `Retry-After`, `ETag` (`Access-Control-Expose-Headers`) và cache
preflight `Access-Control-Max-Age: 7200`; methods `GET,POST,PUT,DELETE`, headers `Content-Type,X-CSRF-Token,X-Request-Id`
không đổi; ngoài Development tối đa một origin. Header CORS có trên **mọi** câu trả lời `/gm/**`, kể cả lỗi do
`ErrorResponseWriter` ghi (`Response.Clear()` không xoá callback): middleware CORS áp kết quả qua `Response.OnStarting`. Test
`GmCorsErrorHeadersTests` (200, 304, 400, 401, 403, 403 `CSRF_FAILED`, 404 endpoint và routing, 405, 415, 429 limiter, 500
exception, 503 timeout; origin cấu hình có header, origin khác không) xanh trên code cũ → kết quả T007: **không đổi**
`ErrorResponseWriter` hay thứ tự pipeline (claim H14 của thiết kế không tái hiện trên ASP.NET Core 10.0.14). Chi tiết cookie
và origin: PCR gm.

**`IAuditedStore` (SEC-14):** transaction cho document không phải dữ liệu player (staff, cấu hình vận hành): từ chối
`pa_*`/`receipts`; transaction có ghi phải insert đúng 1 `gm_audit`, audit không sửa được. `gm_staff`,
`gm_staff_identities` chỉ ghi trong transaction (`IKeyValueStore` từ chối — TST-04 V15-T2): module khai
`CollectionSpec(TransactionOnly: true)`, platform tự thêm `dataprotection`. `gm_audit` là collection của platform (có cả
khi không đăng ký module gm).

**OpenAPI:** document `gm`; route `GET /gm/v1/openapi/gm.json` chỉ Development/Test, bản commit `docs/api/gm-openapi.json`
được test so khớp (`UPDATE_OPENAPI=1` để ghi lại). Mỗi operation: `x-gm-permission` (`public` hoặc permission),
`x-gm-csrf`, response `4XX`/`5XX` = Problem Details. Từ slice 017 document được đăng ký ở **mọi môi trường** và phục vụ
cho console qua route `gm.console_catalog` (module gm), thêm các khoá `x-gm-*` khác: mục 23.

**Khởi tạo store dùng chung (`IStoreInitializer`):** Couchbase provisioner chạy một lần mỗi process; key ring và
bootstrap staff chờ nó trước khi đọc store, bất kể thứ tự hosted service. Tạo scope/collection: "đã tồn tại" = instance khác
đã tạo; cluster manager trả 503 "Service is temporarily unavailable" khi đang bận đổi manifest (gặp khi nhiều scope được
provision cùng lúc, 2026-10-30) → thử lại tối đa 6 lần, backoff 0,5 s × lần (như câu lệnh index; sửa ở slice 010).

## 16. Lease job và xoá tài khoản (slice 010 — JOB-01, PRIV-01, DAT-03, DAT-04, PERF-07, ACC-37)

### Lease job (semantic với vận hành)

Mỗi job khai trong `ModuleDescriptor.Jobs` chạy trên **một** instance tại một thời điểm, điều phối bằng document KV
`leases/leases::{jobName}` (CAS, **không expiry** — DAT-03): `{jobName, owner ({machine}:{pid}:{8 hex}) | null, fencingToken,
leaseUntilUtc, nextRunAtUtc, acquiredAtUtc, renewedAtUtc, lastRun{startedAtUtc, completedAtUtc, result}, gameId, environmentId}`.

| Mục | Giá trị |
| --- | --- |
| Lấy lease | document chưa có (insert, token 1), hoặc đã nhả và `nextRunAtUtc <= now`, hoặc đang giữ nhưng `leaseUntilUtc <= now` (takeover, log Warning). Mỗi lần lấy `fencingToken + 1`. Đua → một instance thắng, không retry |
| Gia hạn | mỗi `RenewSeconds`; CAS thua, hoặc không gia hạn được trước `leaseUntilUtc − 5 s` → mất lease, token của run bị huỷ (`LeaseLost`, không nhả) |
| Nhả | sau run: xong/lỗi → `nextRunAtUtc = now + interval`; bị dừng do shutdown (OPS-03, budget 2 s, không dùng token dừng) → `nextRunAtUtc = now` để instance khác chạy ngay |
| Fencing | lease chỉ giới hạn ai **bắt đầu**; tiến độ được rào ở nơi lưu (purge record, mục dưới): instance tạm dừng (GC/VM) quá lease bị từ chối khi ghi — đã kiểm trên Couchbase thật (`CouchbaseLeaseAndPurgeTests`). Gặp token lớn hơn ở record, job đọc lại document lease (`LeaseStore.IsHeldAsync`): lease đã sang token khác → `LeaseLost` (dừng, không nhả); lease vẫn mang token của run → document lease đã bị xoá/tạo lại (token bắt đầu lại từ 1): bỏ qua player đó + LogError, run tiếp tục (review T054) |
| **Runbook: không bao giờ xoá `leases::*`** | token tạo lại bắt đầu từ 1 trong khi purge record giữ token lớn hơn → các player đó bị bỏ qua mãi (LogError "Purge of player … skipped … never delete leases::*", metric `account_purges_total{result=fenced_out}`). Khắc phục: đặt `fencingToken` của `leases::identity.account-purge` (KV, CAS) lớn hơn token lớn nhất trong `account_deletions` |
| Thời gian | từ `IClock`; chỉ chờ poll/renew dùng giờ thật. `LeaseJobRunner.RunOnceAsync(job, ct)` cho test/vận hành |
| Khai báo | tên `^[a-z][a-z0-9._-]{1,63}$`, trùng giữa module, type không phải `ILeaseJob`, interval ngoài 10..86400 → startup fail; `GameServer:Jobs:Settings:{job}` với tên không có job nào đăng ký → startup fail (review T054). Tên job trong `Settings` được so **không phân biệt hoa thường** (biến môi trường chỉ viết được tên viết hoa: `GAMESERVER_JOBS_SETTINGS_SWEEP_ENABLED` là job `sweep`); hai job chỉ khác nhau ở hoa thường → startup fail |
| Metrics | `job_runs_total{job,result}` (chỉ run đã giữ lease), `job_run_duration_seconds{job}`, `job_lease_acquisitions_total{job}`, `job_lease_losses_total{job}`; activity `job {name}` |

| Cấu hình (vận hành) | Mặc định | Giới hạn |
| --- | --- | --- |
| `GameServer:Jobs:Enabled` | true (TestHost: false) | — |
| `GameServer:Transactions:ExpirationSeconds` | 10 | ≤ 60 (PERF-02; cửa sổ đọc dở của split read dựa vào nó, 026 review r3 m1) |
| `GameServer:Jobs:LeaseSeconds` | 60 | 30..600, ≥ 3 × `Transactions:ExpirationSeconds` |
| `GameServer:Jobs:RenewSeconds` | 20 | 1..LeaseSeconds/3 |
| `GameServer:Jobs:PollSeconds` | 30 (± 20 %) | 5..LeaseSeconds — mỗi instance không giữ lease tốn 1 KV get/job/poll |
| `GameServer:Jobs:Settings:{job}:Enabled` / `:IntervalSeconds` | true / mặc định của descriptor | interval 10..86400 |

### Deletion treatment (semantic với module — FR-019)

Mọi collection module khai và mọi collection đích projection phải có **đúng một** `DeletionTreatment` (`NoPlayerData`,
`Anonymize`, `Remove`, `ModuleStep`), nếu không startup fail (thông báo nêu module + collection). Platform cố định: `pa_*` =
Remove theo key; `receipts`, `gm_audit` = Anonymize (`playerId`); `leases`, `dataprotection`, `gate` = NoPlayerData;
`account_deletions` = purge record (ngoài kế hoạch). `ModuleStep` cần một `DeletionSteps` cùng module; tên step trùng, type
không phải `IAccountDeletionStep` → startup fail. `PlayerField` = đường dẫn trường chứa player id (mặc định `playerId`).

Provisioner tạo index tham chiếu `ix_{collection}_player_ref (playerField, META().id)` cho **mọi** collection Anonymize/Remove
(kể cả `receipts`, `gm_audit`; `ledger` cho tới slice 019), trừ khi đã có index khai báo đúng hai key đó và không có WHERE (review T054: index
partial không phục vụ mọi tham chiếu; index lịch sử `(player, time, id)` làm mỗi batch sort toàn bộ lịch sử của player);
`ix_receipts_player (playerId, committedAtUtc DESC, META().id DESC)` chuyển từ module gm sang platform (lịch sử GM).

### Purge (semantic)

- **Writer duy nhất**: `IAccountPurgeWriter` (Platform). Mỗi lời gọi = một transaction ≤ `BatchSize` document, đọc purge record
  và từ chối nếu `record.fencingToken > ticket.FencingToken` (`PurgeFencedOutException`) hoặc record đã `purged`
  (`PurgeAlreadyCompletedException`: chính claim này đã hoàn tất, ví dụ transaction cuối báo ambiguous nhưng đã commit →
  purge tính là `completed`, job đi tiếp — review T054), rồi ghi token
  của ticket vào record. Commit không nhận token của job (PERF-02). Phương thức: `BeginAsync` (đánh dấu profile purging + insert
  record trong một transaction, hoặc claim record đang purging), `ApplyAsync` (Anonymize/Remove theo kế hoạch, từ chối
  `pa_profile` và treatment sai), `RewriteAsync` / `ScrubOutboxAsync` (đường đi của module step), `CompleteStepAsync`,
  `CompleteAsync` (xoá `pa_profile` + record `purged` trong một transaction), `RecordFailureAsync` (backoff).
  Insert record thua đua (Couchbase báo "exists") hoặc stale read → đọc lại tối đa 3 vòng; hai instance cùng begin một player
  trên Couchbase → một record, token lớn hơn giữ (đã kiểm).
- **Thứ tự** (`AccountPurgeService`): `receipts` → `anonymize:{c}` (thứ tự đăng ký) → `step:{name}` (thứ tự module) →
  `verify` (≤ 3 vòng truy vấn lại receipts và các collection Anonymize) → `aggregates` (mọi `pa_*` trừ profile, theo key) →
  `remove:{c}` (sessions, identities…) → hoàn tất (profile + record). Các step Remove chạy **cuối** (review T054): khi mapping
  còn, credential cũ vẫn bị từ chối `ACCOUNT_DELETED`; sau `remove:identities` chỉ còn transaction cuối (cửa sổ còn lại: PCR
  identity). Step Remove tự drain mọi thứ đã vào collection của nó nên `verify` không cần truy vấn lại chúng. Step xong được ghi vào `completedSteps`; purge tiếp tục từ step dở, chạy lại
  step dở là vô hại. Mỗi step là vòng `QueryReferencesAsync` (RequestPlus, ≤ `BatchSize`) + ghi cho tới khi rỗng; một batch không
  ghi được gì mà lần sau trả lại đúng các key đó → lỗi (không lặp vô hạn).
- **Quy tắc ghi đè (R8, D1)**: mọi chuỗi bằng đúng player id (lồng ở bất kỳ đâu) → anonymous id; trường khác giữ nguyên. Receipt
  của player thêm: `resultCompact = ""`, `bodyHash = ""`, **`requestId = ""`, `correlationId = ""`**, `claimKeys` trỏ vào
  collection Remove → `"{collection}/redacted"`, outbox `gm_audit` → `payload.correlationId = ""`; `gm_audit` của player:
  `payload.correlationId = ""` (`receiptId` giữ). Lý do (review T054, B1): khoá receipt `SHA-256(actorId|playerId|operation|requestId)`
  không có secret — còn `requestId` (hoặc correlation id, cùng UUID) cạnh khoá thì ai cũng thử được `Compute(X, X, op, requestId)
  == receiptId` với id ứng viên X và nối lại mọi bản ghi qua `receiptId`/`entryId`. Test quét mọi chuỗi trong store sau purge.
  Remove ở collection không phải `pa_*` chỉ xoá document mà trường player **vẫn** bằng player id.
- **Anonymous id**: `anon_` + 26 base32 (128 bit, `RandomNumberGenerator`), một id cho mọi bản ghi giữ lại của player; chỉ nằm
  trong record khi đang purging, bị xoá khi `purged`; **không bao giờ log** (log purge chỉ có player id, step, kiểu exception).
- **Receipt outbox đang chờ**: sau khi viết lại receipt, purge tự relay outbox còn pending (`IOutboxRelay`) để projection mang
  anonymous id. Receipt đã relay bị transaction viết lại mất expiry: purge đặt lại expiry (`IOutboxRelay.TryRefinishAsync`, slice
  019; mutation CAS, receipt đã bị xoá hoặc bị commit đè là bình thường); xung đột CAS hoặc lỗi chỉ log Error (receipt đó ở lại
  tới khi xoá tay).
- **Collection retired** (slice 019 review r1 M4): `RetiredCollections.All` = `(ledger, Anonymize)`. Purge và `PurgeTargets`
  dùng `DeletionPlan()` + `ModuleRegistry.RetiredDeletionPlan()`; mục retired không nằm trong `RequiredCollections()` (không
  provision collection hay index). Collection không tồn tại → `CollectionNotProvisionedException` → bước được bỏ qua (chỉ cho
  mục retired; collection bắt buộc thiếu vẫn là lỗi provisioning).
- **Module step**: nhận `IPlayerDataEraser` (`PlayerId`, `AnonymousId`, `BatchSize`, `FindAsync`, `RewriteAsync` — trả null =
  xoá, `ScrubOutboxAsync` cho projection kind của chính module), chỉ trên collection của chính module; `pa_*`, `receipts`,
  `gm_audit`, collection module khác → từ chối. `FindAsync` trả tối đa `min(limit, BatchSize)` key; `RewriteAsync` > `BatchSize`
  key → `ArgumentException`; hết budget của run giữa step → `PurgeBudgetExhaustedException` (step **không được nuốt**), purge
  `incomplete`, step chạy lại từ đầu ở run sau (review T054). Step phải idempotent. Module không bao giờ mở transaction và chỉ
  job purge + `Platform.Privacy` được phụ thuộc `IAccountPurgeWriter` (arch test).
- **Thất bại**: record giữ `purging`, `attempts + 1`, `lastFailure{step, errorType, atUtc}` (không message),
  `nextAttemptAtUtc = now + RetryDelayMinutes × 2^(attempts−1)` (tối đa `MaxRetryDelayMinutes`); step xong reset `attempts`.
  Metric `account_purge_step_failures_total{step}` + LogError. Step id `begin`: purge chưa claim được record (lỗi store, profile
  không đọc được) — player bị bỏ qua tới run sau, không chặn hàng đợi.

**Document `account_deletions/deletion::{playerId}`** (chỉ ghi trong transaction, không expiry): `{playerId, gameId,
environmentId, state (purging|purged), requestedAtUtc, purgeAfterUtc, purgeStartedAtUtc, purgedAtUtc, anonymousId?,
fencingToken, completedSteps[]?, documentsProcessed, attempts?, lastFailure?, nextAttemptAtUtc}` (chi tiết data-model 010).
Sau purge là purge record (GM view, cancel → 409) — nơi duy nhất còn player id cũ (SC-002, kiểm bằng scan mọi collection
trên Couchbase).

**Truy vấn bảo trì (`IMaintenanceQueryStore`, PERF-07)** — chỉ dùng trong job, `RequestPlus`, limit 1..1000, tên collection/
trường chỉ gồm định danh:

| Truy vấn | Dùng cho | Index (EXPLAIN trên Couchbase 7.6.12, 2026-10-30) |
| --- | --- | --- |
| `QueryDueAsync(DueQuery)`: trường thời gian `<= now`, trường unset `IS NOT VALUED`, cũ nhất trước rồi theo key | record đến hạn (`nextAttemptAtUtc`), profile hết grace (`state.deleted.purgeAfterUtc`, định dạng STJ — `DueTimeFormat.Json`) | `ix_account_deletions_due (nextAttemptAtUtc, META().id) WHERE purgedAtUtc IS NOT VALUED`, `ix_profile_deletion_due (state.deleted.purgeAfterUtc, META().id) WHERE state.deleted.purgeStartedAtUtc IS NOT VALUED`: đọc theo thứ tự index, không sort. (Bản đầu không có `META().id` trong key → planner sort **toàn bộ backlog đến hạn** mỗi run — sửa khi chạy EXPLAIN ở T052) |
| `QueryReferencesAsync(ReferenceQuery)`: trường = giá trị, theo key, `AfterKey` (thêm ở slice 010, additive) để phân trang qua document job không đổi | các step purge, `ScrubOutboxAsync` | index `_player_ref (field, META().id)` của mọi collection Anonymize/Remove (receipts, gm_audit, identities, sessions, extref_claims, counter_log; `ledger` cho tới slice 019): thứ tự index, LIMIT đẩy xuống, không sort (assert trên EXPLAIN). Bản trước review T054 dùng `ix_receipts_player`/`ix_ledger_player`/`ix_gm_audit_player` (khoá thứ hai `committedAtUtc`) → sort toàn bộ lịch sử của player mỗi batch (~n²/BatchSize) — đã sửa. Không truy vấn nào primary/sequential scan |
| `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery)` (slice 025, interface riêng): mọi key của collection bắt đầu bằng prefix, một lượt, không thứ tự | collection không có field/index để truy vấn (slice 026: mọi `pa_*`) | **không index**: Couchbase KV range scan (ids only, Server 7.6+, `Data Reader`), chi phí tuyến tính theo collection; đọc snapshot trên đĩa của vbucket — mục 27 |

**Store primitive mới:** `ITransactionContext.RemoveAsync(StoredDocument existing)` (Couchbase `AttemptContext.RemoveAsync`;
in-memory: staged remove, có version check, rollback giữ document; conformance chạy cả hai store).

**Creation anchor (R9):** `IPlayerAggregateWriter.UpdateAsync(..., DocumentKey? creationAnchor, ct)` — aggregate chưa tồn tại
chỉ được tạo khi anchor tồn tại và cùng `playerId`; anchor được ghi lại nguyên trạng trong cùng transaction (write lock), nên
login lần đầu đua với purge xoá mapping: một bên commit; anchor mất → `AggregateAnchorMissingException`, không ghi gì (kiểm trên
Couchbase thật, cả mapping do login guest ghi bằng KV).

| Cấu hình (vận hành) | Mặc định | Giới hạn |
| --- | --- | --- |
| `GameServer:Purge:MaxPlayersPerRun` | 50 | 1..500 |
| `GameServer:Purge:BatchSize` | 25 | 1..100 document / transaction (DAT-04) |
| `GameServer:Purge:MaxDocumentsPerRun` | 5000 | 100..100 000 |
| `GameServer:Purge:RetryDelayMinutes` | 10 | 1..1440, nhân đôi mỗi lần lỗi liên tiếp |
| `GameServer:Purge:MaxRetryDelayMinutes` | 1440 | ≥ RetryDelayMinutes |

**Throughput:** mặc định 50 player / 10 phút ≈ 7 200 player/ngày; player có 100 k document lịch sử cần ~20 run. Đo trên
Couchbase 7.6.12 một node localhost (2026-10-30, trước slice 019): purge trọn một player (9 receipt, 2 ledger, 1 audit, claim, counter log,
2 identity, session, các `pa_*`) trong một run ≈ 0,9 s — chỉ số tương đối, không phải capacity.

**Metrics và cảnh báo:** `account_purges_total{result}` (`completed`, `incomplete`, `failed`, `fenced_out`),
`account_purge_step_failures_total{step}` (step id ở trên, `begin`, `complete`), `account_purge_documents_total{action}`
(`anonymize`, `remove`), gauge `account_purge_overdue_seconds` (tuổi quá `purgeAfter` của player đến hạn cũ nhất — record tiếp
tục **và** profile chờ, kể cả khi record tiếp tục lấp đầy run — mà run gần nhất trên instance giữ lease thấy). Giá trị chỉ được
báo trong 2 × interval của job (giờ thật) rồi biến mất: instance không còn chạy job không báo giá trị cũ (review T054).
**Cảnh báo: `max(account_purge_overdue_seconds) > 86400`** (SC-006) và **gauge vắng mặt > 3 × interval** (job không chạy). Giới
hạn đã biết: player đang chờ backoff sau lỗi (`nextAttemptAtUtc` ở tương lai) không nằm trong danh sách, nên lỗi lặp lại không
làm gauge tăng; theo dõi thêm `account_purge_step_failures_total`.

**Ngoại lệ CMD-08/SEC-14 (Complexity Tracking của plan 010):** `gm_audit` (và `ledger` cho tới slice 019) không bao giờ bị xoá, nhưng purge **ghi đè**
các giá trị bằng player id (anonymous id) trong chúng, và xoá `payload.correlationId` của audit (trường correlation của SEC-14 trở
thành rỗng cho player đã purge; tham chiếu receipt giữ nguyên — review T054, B1) — chỉ qua `AccountPurgeWriter`, trong
transaction có fencing. `AuditedStore` vẫn từ chối sửa audit ở mọi đường khác.

**Hook `afterExecute`:** chạy sau commit (hoặc replay); lỗi của hook được LogError và **không** biến command đã commit thành
5xx (review T054). Hook của identity ghi metric/log trước khi làm mới cache.

**Hạng mục mở (không làm ở slice 010):**

| Hạng mục | Ghi chú |
| --- | --- |
| Schema OpenAPI cho body/response của `POST /gm/v1/players/{playerId}/deletion/cancel` | **đã giải quyết** ở slice 016 (`GmCommandResponse`) và 017 (request body `CancelDeletionBody`, header, path parameter); ban đầu: review T054, 12b |
| Id đã purge trong `pa_*` của **player khác** | purge chỉ ghi dữ liệu của chính player; giá trị bằng id cũ nằm trong aggregate của người khác (bạn bè, tin nhắn, đối thủ…) không được xoá/ẩn — cần cơ chế khi có module xã hội; liên quan P1 MSG-01 (review T054, 12c) |

**Rủi ro còn lại (vận hành):**

| Rủi ro | Hệ quả | Xử lý |
| --- | --- | --- |
| Tombstone: Couchbase giữ tombstone của document đã xoá (key `pa_*` = player id) và entry ATR tới metadata purge (mặc định 3 ngày) | id cũ còn thấy ở tầng storage vài ngày với quản trị viên | không qua API/query nào; runbook (slice 013) |
| Relay đang chạy đã đọc receipt **trước** khi viết lại → insert projection với id cũ sau step anonymize | một projection còn id cũ | purge tự relay receipt pending sau khi viết lại; step `verify` truy vấn lại mọi collection (≤ 3 vòng); thông thường receipt đã relay ≥ 30 ngày trước purge. Cửa sổ còn lại = một batch sweeper đang bay |
| `MutateIn` của sweeper vào receipt cùng lúc transaction purge | mất ghi cờ `outboxPending` | một lần relay thừa, idempotent; sweeper không ghi `playerId` |
| Restore backup trước purge | dữ liệu quay lại | ngoài phạm vi; runbook restore (slice 013) phải chạy lại purge cho record `purged` |
| Log giữ scope `RequestId` cạnh player id (LOG-01) | trong thời gian giữ log, `RequestId` + player id trong log nối lại được receipt (khoá tính lại được) dù store đã ẩn danh | ngoài store; retention log là giới hạn thời gian của liên kết này — runbook (slice 013) đặt retention log ≤ grace + thời gian purge, hoặc xoá log theo player id khi purge |
| Document `leases::*` bị xoá | player có record token lớn hơn bị bỏ qua (LogError) | runbook ở mục Lease job |
| Backlog > ≈ 7 200/ngày | SC-006 trễ | cảnh báo overdue; tăng `MaxPlayersPerRun` / giảm interval |

## 17. Môi trường, store và provisioning (slice 011 — OPS-01, OPS-08, OPS-09, SEC-01, DAT-03, DAT-04, DAT-07)

Hướng dẫn dùng: `docs/guides/environments-and-local-run.md`. Đổi exit code, switch hoặc tiền tố output dưới đây là breaking
change với pipeline và script.

### Flavor (semantic với vận hành)

Flavor = tên môi trường của host (`ASPNETCORE_ENVIRONMENT`/`DOTNET_ENVIRONMENT`), nạp `appsettings.{Flavor}.json` trên file chung;
biến môi trường rồi dòng lệnh ghi đè. Nguồn duy nhất của bảng: `StandardFlavors` (`GameServer.Platform`).

Tên biến môi trường (semantic với vận hành): key cấu hình viết HOA, `:` → một `_` (`EnvironmentVariableNames`, `GameServer.Platform.Config`).
Thứ tự: file chung < file flavor < biến tên cũ kiểu .NET (hai dấu gạch dưới; vẫn đọc, mỗi biến một cảnh báo khởi động chỉ nêu tên) <
biến tên mới (`UppercaseEnvironmentVariablesSource`, `AddGameServer` chèn ngay sau nguồn biến môi trường của .NET) < dòng lệnh.
Biến là key gốc do host tự đọc (`MY_SECRET_JSON`) được loại khỏi ánh xạ bằng `ExcludeFromEnvironmentVariableMapping(...)`
(`GameServerBuilder` hoặc configuration builder; có hiệu lực cả sau khi đã nạp); module khai key gốc của mình qua
`IRootConfigurationKeysModule` và `AddModule` tự loại trừ (IAP: mọi alias của `GoogleServiceAccountJsonKeys`). Đặt cả tên cũ lẫn
tên mới: cảnh báo ghi biến tên cũ bị bỏ qua.
Giới hạn và service links của Kubernetes: guide §2.1.

| Flavor | `GameServer:DeploymentEnvironment` | `GameServer:EnvironmentId` | `GameServer:Store` | Công cụ dev |
| --- | --- | --- | --- | --- |
| `Local` | Development | `local` | `File` | bật |
| `Dev` | Development | `dev` | `Couchbase` | bật |
| `Beta` | Staging | `beta` | `Couchbase` | tắt |
| `Uat` | Staging | `uat` | `Couchbase` | tắt |
| `Live` | Production | `live` | `Couchbase` (bắt buộc TLS) | tắt |

| Quy tắc (khởi động, trước traffic) | Thông báo nêu |
| --- | --- |
| `GameServer:DeploymentEnvironment` ∈ {Development, Staging, Production, Test}, không phân biệt hoa thường, chuẩn hoá về cách viết chuẩn. Không đặt → dùng tên môi trường của host **chỉ khi** tên đó là deployment environment. Giá trị sai/thiếu không bao giờ thành Development (fail-closed) | key, giá trị hợp lệ, file `appsettings.<Tên>.json` mong đợi (tìm thấy hay không), bảng flavor |
| `GameServer:EnvironmentId` là id chuẩn ⇒ `GameServer:DeploymentEnvironment` = giá trị của bảng (Test không được miễn) | cả hai key, giá trị mong đợi |
| `GameServer:DeploymentEnvironment=Test` chỉ với `GameServer:EnvironmentId` = `test` (host test tự động; Test bật công cụ dev). Môi trường triển khai do game đặt (`qa`, …) phải dùng Development, Staging hoặc Production (slice 013, review m9, fail-closed) | `[deployment] GameServer:DeploymentEnvironment=Test is reserved for automated test hosts with GameServer:EnvironmentId 'test', but EnvironmentId is '<id>' …` |
| `GameServer.TestKit` được nạp ngoài Development/Test (trừ TestServer in-process của kit) (slice 013, review m8) | `[deployment] the consumer test kit (GameServer.TestKit) is loaded in '<env>' …`, cách sửa |
| Store `InMemory`/`File` chỉ ở Development/Test | `[deployment] the <InMemory/File> store is configured in '<env>'. Fix: set GameServer:Store=Couchbase …` |
| Secret trong file cấu hình ngoài Development/Test (`GameServer:SecretKeys`) | key, file, tên biến môi trường |
| Endpoint hoặc command profile Dev ngoài Development/Test (slice 013, mục 12) | endpoint (method + route) hoặc module + operation, deployment environment, environment id, cách sửa |
| Development nghe trên địa chỉ không phải loopback | một Warning sau khi server nghe (không lỗi) |

Mọi lỗi của một lần khởi động (deployment identity, registry, service, secret, `IStartupCheck`, validator option của module qua
`IStartupValidator`) nằm trong **một** `GameServerStartupException`; Warning ghi một lần, category `GameServer.Startup`.
Overlay config game `config/env/<DeploymentEnvironment>`: beta và uat dùng chung `Staging`. Staging (beta, uat) **không** có cheat,
xác thực thử nghiệm, seed staff GM, GM OpenAPI, verifier/provider giả (chặt hơn OPS-09). Từ slice 013 framework tự chặn
profile Dev ngoài Development/Test ở ba lớp (startup, pipeline, runner — mục 12), không chỉ dựa vào `if` trong host.

`GameServer:SecretKeys` mặc định (7 key): `Identity:GuestPepper`, `Couchbase:Password`, `Iap:Google:ServiceAccountPrivateKeyPem`,
`Iap:Google:ServiceAccountJson` (slice 023), `DataProtection:MasterKey`, `Gm:Oidc:ClientSecret`,
`Identity:Providers:PlayGames:ClientSecret`. Module có secret riêng ngoài danh sách gọi `DeploymentChecks.AddSecretFileErrors`
(slice 023: module IAP cho alias của JSON service account).

### Store (semantic)

| `GameServer:Store` | Dùng cho | Được phép |
| --- | --- | --- |
| `InMemory` (mặc định của class — test) | test, chạy thử bỏ đi | Development/Test |
| `File` | flavor `Local` | Development/Test |
| `Couchbase` | dev, beta, uat, live | mọi môi trường |

Store bị từ chối thì thư mục/kết nối không bị chạm tới (lỗi báo trước khi store mở).

- **Touch (slice 025):** `IKeyValueStore.TouchAsync(key, expiry, ct)` đổi expiry của document key-value mà không ghi lại nội dung: `true` khi document còn, `false` khi không có / đã hết hạn; `expiry` null = không bao giờ hết hạn, ≤ 0 → `ArgumentOutOfRangeException`. Đổi CAS (handle đọc trước touch thua CAS). Bị từ chối ở cùng collection như ghi (`receipts`, `pa_*`). Couchbase: **không durable** (SDK không có durability cho touch) — failover ngay sau touch có thể mất expiry mới, document hết hạn theo giờ cũ. File store giữ expiry qua restart. Mục 27.

### File store (semantic với công cụ dev)

`FileDocumentStore` (`GameServer.Platform.LocalStore` từ slice 021; trước đó `GameServer.Platform.Testing`) = `InMemoryDocumentStore`
(cùng semantic transaction; conformance chạy cả trên file store, kèm kiểm mở lại) + ghi xuống đĩa trước khi thay đổi được nhìn thấy.
Đăng ký: `AddFileDocumentStore(services, configuration, environment)`; arch test: ngoài `GameServer.Platform.LocalStore` chỉ host và
test được phụ thuộc; `GameServer.Platform.LocalStore` chỉ phụ thuộc `GameServer.Platform`; host không tham chiếu
`GameServer.Platform.Testing` (`LocalStoreArchitectureTests`).

| Mục | Giá trị |
| --- | --- |
| Cấu hình | `FileStore:Folder` (bắt buộc khi Store=File, tương đối tính từ content root; mẫu `../_database/dbbase`, gitignore `_database/`), `FileStore:ResetOnStart` (false) |
| Format | `store.json` = `{"format":"gameserver-file-store","version":1}`; document `g_<gameId>/<collection>/<tên>.json` = `{key, expiresAtUtc, content}`; tên: `[a-z0-9._-]` giữ nguyên, byte khác `%XX` (hex hoa), tên thiết bị Windows mã hoá ký tự đầu, tên mã hoá > 120 ký tự → `~` + 52 ký tự base32 của SHA-256 (khoá thật trong `key`) |
| Commit | một document: file tạm → rename; nhiều document: `journal.json.tmp` → rename `journal.json` (**commit point**) → áp → xoá journal. Khởi động: xoá `*.tmp`, replay journal. Tất cả hoặc không có gì (kiểm ở mọi bước crash + 20 lần kill process thật) |
| Độ bền | flush xuống OS, **không fsync**: chịu mọi kiểu process chết, không chịu mất điện/OS crash (file cắt dở → khởi động lỗi nêu tên) |
| Lỗi ghi | trước commit point → `TransactionFailedException` (`INTERNAL`), không ghi gì, readiness healthy (kể cả đĩa đầy); sau commit point → store faulted: mọi lần ghi sau lỗi, health `store` unhealthy, LogError; restart replay journal |
| Khoá | `.lock` mở `FileShare.None` suốt đời store; host thứ hai thoát 1 (≤ 5 s); OS nhả khi crash |
| Lỗi mở | lỗi I/O hoặc quyền khi mở (thư mục chỉ đọc, ACL, một file thay cho thư mục) → `[filestore] the data folder '<thư mục>' cannot be opened (<KiểuException>: …)`, exit 1 (T055) |
| Nạp | song song; file hỏng (JSON sai, key ≠ tên, `content` không phải object, `expiresAtUtc` sai, tên lạ) → khởi động lỗi nêu 20 file đầu + số còn lại; thư mục lạ không rỗng / format hoặc version khác → lỗi có hướng dẫn reset |
| Hết hạn | absolute UTC; không bao giờ trả về; file xoá ở lần khởi động sau (không sweeper) |
| Đọc nhiều key | `GetManyAsync` ngoài transaction đọc mọi key trong một lock (nguyên tử; Couchbase đọc song song, mục 4); `Faults.InterleaveNextGetMany` tách một lần đọc quanh một action để tái hiện snapshot trộn hai commit (slice 022, FG-031) |
| Reset | `FileStore:ResetOnStart=true`: sau khi lấy khoá, xoá mọi thứ trừ `.lock`, tạo lại `store.json`; từ chối thư mục không phải store và không rỗng, gốc ổ đĩa, user profile, content root và thư mục cha, thư mục có `.git` |
| Giới hạn | không N1QL; không hot reload (sửa tay chỉ khi host dừng); Windows: đường dẫn document dài nhất ≤ 259 ký tự (kiểm khi khởi động); thao tác file đồng bộ trong lock của store (ngoại lệ constitution IV, chỉ Development) |
| Bảo mật | thư mục chứa key ring Data Protection **không mã hoá** (Development không có master key), phiên, credential guest |

**Hiệu năng (T020, `GAMESERVER_PERF=1`, Windows 11, SSD, 2026-10-30):** ổ D: nạp 10 000 document 546 ms (chỉ tiêu ≤ 10 s);
500 commit 6 document p50 22,8 ms, p95 44,8 ms (chỉ tiêu ≤ 50 ms), max 404 ms. Trong `%TEMP%` trên C: p95 82 ms (không đạt):
antivirus làm ghi + rename ~3,5 ms so với ~0,8 ms — giữ thư mục dữ liệu ngoài đường dẫn bị quét hoặc thêm exclusion.

### `IStartupCheck` (extension point, semantic với package store/host)

```csharp
public interface IStartupCheck { void Check(StartupCheckResult result); }   // GameServer.Platform
public sealed class StartupCheckResult { List<string> Errors; List<string> Warnings; }
```

Đăng ký bằng DI (nhiều implementation). `UseGameServer` và chế độ provisioning chạy mọi check: Errors gộp vào báo cáo khởi động
(exit 1), Warnings ghi một lần (provisioning: stderr `warning: …`). Check không được ném lỗi và không I/O ngoài đọc file local do
cấu hình chỉ định. Một check vẫn ném (T055): `GameServerStartupException` → các violation của nó vào báo cáo; exception khác →
một lỗi `[<TênKiểuCheck>] the startup check failed: <KiểuException>: <message>`; các check còn lại vẫn chạy, báo cáo vẫn đủ. Có
sẵn: `DeploymentIdentityCheck`, `CouchbaseSettingsCheck`, `FileStoreCheck`.

Slice 015 (FG-023, BC-9, BC-10): mỗi check được framework **tạo** từ đăng ký của nó (instance, kiểu qua `ActivatorUtilities`,
hoặc factory) trong một `try` riêng, mỗi lần start một lần, rồi chạy `Check` trong một `try` khác; check không còn là singleton
resolve từ container và không bị dispose. Constructor/factory ném → một dòng "could not be created" mang tên check (kiểu
implementation; factory → class mà factory trả về khi nó là class không abstract cài `IStartupCheck`
(`AddSingleton<IStartupCheck, X>(sp => …)`, method group trả `X`), nếu không thì kiểu khai báo factory, bỏ qua lớp closure do
compiler sinh), các check khác vẫn chạy. Factory trả null → dòng "could not be created" với `InvalidOperationException: the
registration's factory returned null`. Constructor ném `GameServerStartupException` không marker → các violation của nó, nguyên
văn (serve và provisioning như nhau). Check chỉ được đọc từ `IServiceCollection` đưa cho `AddGameServer`: check đăng ký chỉ trong
container builder của bên thứ ba (Autofac `ConfigureContainer`) không được thấy và không chạy (không phát hiện; hoãn). Check cần
config đọc qua `GameConfigStatus` (`State` `NotLoaded`/`Loaded`/`Failed`, `Config`, `DeclarationsPassed`, `TryGetConfig`,
`TryGetCatalog<T>`; không bao giờ ném, publish một lần trước khi các check chạy). Check nhận `IGameConfig` hoặc một catalog khai báo vẫn an toàn: khi config hoặc
catalog không có, nó nhận một dòng "did not run" thay vì lặp lại nguyên nhân. Provisioning **không** load game config
(`GameConfigStatus` ở `NotLoaded`): check cần config hay catalog được bỏ qua với **warning** trên stderr, exit code không đổi.
Host/test đưa instance `IGameConfig` (`TestHost` `config:`) đi vòng qua loader, nên check như vậy vẫn chạy trong provisioning ở
đó. Văn bản dòng: mục 21.

Binding: `IConfiguration.GetSettings<T>(section)` (`GameServer.Platform.Web.Hosting.ConfigurationBinding`, dùng cho
`GameServer` trong `AddGameServer` và cho `Couchbase` trong host mẫu) đổi lỗi binder (giá trị sai kiểu) thành
`GameServerStartupException` `[configuration] … at '<key>' …` → exit 1 với báo cáo, thay vì exception không xử lý.

### Couchbase (vận hành)

| Key | Mặc định | Giới hạn |
| --- | --- | --- |
| `Couchbase:ConnectionString` | — (bắt buộc) | `couchbase://` hoặc `couchbases://`, ≥ 1 host, seed list phân tách bằng dấu phẩy |
| `Couchbase:Username` | — (bắt buộc) | |
| `Couchbase:Password` | — | bắt buộc ở mọi môi trường (từ T055 cả Development/Test), chỉ từ môi trường |
| `Couchbase:BucketName` | — (bắt buộc) | |
| `Couchbase:KvTimeoutMs` | 2500 | 100 .. 1000 × min(`GameServer:Limits:PlayerTimeoutSeconds`, `GameServer:Limits:GmTimeoutSeconds`) |
| `Couchbase:QueryTimeoutMs` | 20000 | 100 .. 1000 × `GameServer:Limits:GmTimeoutSeconds` |
| `Couchbase:TrustCertificatePath` | null | file X.509 PEM/DER đọc được của **root CA**, tương đối tính từ content root |
| `Couchbase:Compression` | true | Snappy (`WithSnappyCompression()` của SDK 3.10) |
| `Couchbase:CompressionMinSizeBytes` | 32 | 0 .. 20 971 520 |
| `Couchbase:NumKvConnections` | 2 | 1 .. 32 |
| `Couchbase:MaxKvConnections` | 5 | `Couchbase:NumKvConnections` .. 64 |
| `Couchbase:UseGetMulti` | false | không đổi (mục 2) |
| `Couchbase:ProvisionOnStartup` | Development true, còn lại false | |
| `Couchbase:ProvisioningTimeoutSeconds` | 600 | 30 .. 7200 |

- **TLS (SEC-01):** Production + `couchbase://` → lỗi khởi động; Staging → Warning; Development/Test → không gì. CA của
  `Couchbase:TrustCertificatePath` là root tin cậy **duy nhất** cho KV và HTTP (`X509Chain` `CustomRootTrust` qua callback xác thực
  certificate của `TlsSettings`; `WithTrustedServerCertificates` của SDK vẫn tin trust store của OS trước nên không dùng), tên host
  vẫn được kiểm, không kiểm revocation (như mặc định SDK). File phải là root CA tự ký: chỉ intermediate → chuỗi `PartialChain` →
  từ chối (test đơn vị `Only_the_root_ca_anchors_the_chain_and_missing_intermediates_are_not_fetched`). Không tải certificate
  thiếu qua AIA trong handshake (`ChainPolicy.DisableCertificateDownloads = true`): node phải gửi intermediate.
- **Cổng phát hành TLS (bắt buộc trước mọi cutover Live):** cluster local không có TLS, nên hai test opt-in
  `CouchbaseSettingsIntegrationTests.Tls_trusts_the_configured_ca_and_refuses_another` và
  `CouchbaseProvisioningTests.Production_provisions_without_runtime_secrets_and_serves_on_the_data_only_identity_over_tls` phải
  chạy và pass trên một cluster TLS có CA riêng (`COUCHBASE_TLS_CONNSTR` + `COUCHBASE_CA_PATH`) trước khi live dùng `couchbases://`.
- **Nén:** trước slice 011 `Compression=true` không nén gì (thuật toán mặc định của SDK là null); nay body KV ≥ 32 byte được nén
  Snappy — cả bộ Couchbase chạy với nén bật. Vận hành: theo dõi CPU của data service và latency KV (p95/p99 của command) trên
  beta trước khi lên live; rollback không cần deploy code: `Couchbase:Compression=false` (biến `COUCHBASE_COMPRESSION=false`)
  rồi restart instance.
- **Key cũ** của `database_settings.json` (`Couchbase:ServerIp`, `Couchbase:OperationTimeOut`, `Couchbase:CompressThreshold`,
  `Couchbase:MoxiPort`, `Couchbase:BucketType`, `Couchbase:DbCache`, `dbbase:*`, `dbcache`) → Warning nêu key thay thế, không bao giờ
  lỗi. Bỏ hẳn: `dbcache` (owner), bucket memcached (deprecated, không transaction), `moxiPort` (Moxi không còn).
- Query timeout 20 s cũng giới hạn câu lệnh của provisioner → `CREATE INDEX` dùng `Couchbase:ProvisioningTimeoutSeconds` làm timeout
  câu lệnh (dưới tải, 20 s làm build index bị cắt phía client).

### Provisioning (semantic với pipeline — DAT-07)

```text
<host> [--provision] [--urls <url>] [--<Section>:<Key>=<value> …]
```

| Mục | Giá trị |
| --- | --- |
| Switch | `--provision`, không phân biệt hoa thường (bị bỏ khỏi args trước khi dựng cấu hình); không có → chạy server. `--provision=…`, `-provision`, `/provision[=…]` → exit 1 (`[provision] '<arg>' is not the provisioning switch …`, không in giá trị) |
| Cần | flavor hợp lệ, `GameServer:Store=Couchbase`, connection string, user, password, bucket; secret không nằm trong file JSON ngoài Development/Test (như chạy server). **Không** cần SSO GM, IAP, pepper, master key. Không chạy web server, job, sweeper |
| Thứ tự | scope → `txn_meta` → collection khác (thứ tự ordinal) → chờ collection trả lời KV → index (framework, module, tham chiếu purge) → chờ mọi index `online` (poll 2 s) → kiểm lại |
| Output (stdout) | `provision: game <id>, environment <env> (<DeploymentEnvironment>), bucket <b>, scope g_<id>`, mỗi mục `provision: <kind> <name> created` hoặc `present` (index mới: `created (online after N s)`), cuối `provision: done: X created, Y present`. Lỗi: `provision: FAILED <kind> <name>: <cause>` + `provision: stopped after N items; fix the cause and run again (idempotent)`; nguyên nhân = `<kiểu exception>[ (HTTP n)]: <dòng đầu message>`, không chứa credential |
| Exit code | 0 mọi thứ đã có; 1 cấu hình sai, secret trong file, switch viết sai hoặc store không phải Couchbase (`[provision] --provision needs GameServer:Store=Couchbase …`); 2 lỗi, timeout hoặc Ctrl+C |
| Lỗi tạm thời | cluster manager trả 503 khi bận (đo: cả `GetAllScopesAsync` lẫn tạo collection dưới tải) → liệt kê scope, tạo scope, tạo collection thử lại tối đa 8 lần, backoff 0,5 s gấp đôi, tối đa 5 s; lỗi khác không thử lại. Câu đọc `system:indexes` là read-only (SDK tự thử lại lỗi tạm thời trong timeout của câu lệnh); timeout mỗi lần đọc 60 s (không phải `QueryTimeoutMs`), hết timeout hoặc lỗi tạm thời khác (temporary failure, request bị SDK huỷ) → đọc lại tối đa 8 lần với cùng backoff, tổng thời gian không vượt `Couchbase:ProvisioningTimeoutSeconds`; lỗi xác thực, cú pháp và Ctrl+C không thử lại. Index trạng thái `error` → exit 2 ngay (gợi ý `DROP INDEX`); chờ index `online` giới hạn bởi `Couchbase:ProvisioningTimeoutSeconds` |
| Idempotent | mục có sẵn báo `present`, không bao giờ sửa/xoá; chạy lại sau lỗi tiếp tục phần còn thiếu; không tạo bucket; index trùng tên khác định nghĩa vẫn `present`; index có sẵn ở trạng thái `deferred` → lỗi kèm gợi ý `BUILD INDEX` |
| Credential | cùng key `Couchbase:Username`/`Couchbase:Password`, pipeline đặt identity quản trị: `bucket_admin[b]` + `query_manage_index[b]` + `data_reader[b]` (bước chờ/kiểm đọc KV) + `query_system_catalog` — cấp bucket vì scope chưa có ở lần đầu. Đã kiểm bằng user hạn chế (T055, `CouchbaseProvisionerRolesTests`: scope mới exit 0, chạy lại toàn `present`); bỏ bất kỳ role nào trong bốn role → exit 2 (đã đo từng role). Runtime dùng identity data-only trên scope (`Data Reader`, `Data Writer`, `Query Select/Insert/Update/Delete`); role theo scope viết `[bucket:scope]` (7.6 từ chối `[bucket:scope:*]`). Data-only chạy `--provision` → exit 2 ở mục đầu (`FAILED scope …: CouchbaseException (HTTP 403)`, đã kiểm) |
| Thời gian | `CREATE INDEX` không `defer_build` chờ tới khi build xong (EE 7.6.12: 200 000 document 8,3 s); dưới tải của cả bộ test mỗi index của scope mới 23–88 s → một scope mới có thể vượt 600 s: exit 2, chạy lại tiếp tục |

**Kiểm schema khi khởi động (`Couchbase:ProvisionOnStartup` = false):** trước khi nghe cổng, mọi collection bắt buộc (kể cả
`txn_meta`) được đọc thử song song (`GetAsync("_schema_probe")`, 3 s) bằng identity runtime. Collection lạ trên SDK 3.10 + EE 7.6.12
**không** ném `CollectionNotFoundException`: là `UnambiguousTimeoutException` (sau `KvTimeout`) có retry reason `CollectionNotFound`
(scope lạ: `ScopeNotFound`) — cả hai dạng đều tính là thiếu; lỗi khác (không kết nối được, xác thực) giữ nguyên. Thiếu → exit 1
trước khi nghe cổng: `[couchbase] scope g_<id> in bucket <b> is missing collections <c1>, <c2>. Fix: run the provisioning command
(<host> --provision) with an administrative credential (DAT-07).` (`<host>` in nguyên văn). Index không được kiểm khi khởi động.

**Exit code của host (chạy server):** 0 dừng êm; 1 cấu hình sai hoặc bị từ chối trước traffic (validation kể cả giá trị sai kiểu,
file store khoá/hỏng/sai format/không đọc-ghi được, thiếu collection, switch `--provision` viết sai), stderr
`Game server startup validation failed:` + mỗi lỗi một dòng ` - …`; khác = lỗi runtime không xử lý. `RunGameServerAsync` trả code, không gọi `Environment.Exit` (`WebApplicationFactory<Program>` chạy cùng entry point).

### Kiểm config (semantic với pipeline — slice 021, FG-037)

```text
<host> --check-config [<path>] [--<Section>:<Key>=<value> …]
```

| Mục | Giá trị |
| --- | --- |
| Switch | `--check-config`, không phân biệt hoa thường; `HostMode.CheckConfig`. Tham số kế tiếp không bắt đầu bằng `-` = thư mục config (thay `GameServer:ConfigPath`, đổi thành đường dẫn đầy đủ theo thư mục hiện tại). `--check-config=…`, `-check-config`, `/check-config[=…]`, hai lần, ghép với `--provision` hoặc `--export-wire-contract` → exit 1 một dòng `[check-config] …` |
| Chạy | deployment identity (FR-003/FR-004 của slice 011), giai đoạn config của `UseGameServer`: manifest + file, luật registry (deployment, module, công tắc Staging), file bắt buộc, luật khai báo, catalog, cỡ bundle khi `MapPlayerApi` |
| Không chạy | store (không resolve, không cần `Couchbase:*`), nguồn secret, options module (SSO GM, IAP, pepper, master key), `IStartupCheck`, endpoint, hosted service, cổng |
| Output | stdout `Config check: OK (<label>, <n> files, <r> rules, <c> catalogs)`; lỗi: stderr báo cáo startup (`Game server startup validation failed:` + ` - <dòng>`), cảnh báo config `warning: <dòng>` |
| Exit code | 0 sạch; 1 lỗi (`HostExitCodes.InvalidConfiguration`) |

### Census và nâng hàng loạt (semantic với pipeline — slice 026, FR-060..FR-065)

```text
<host> --aggregate-census [<id>[,<id>…]] [--<Section>:<Key>=<value> …]
<host> --upgrade-aggregates <id>[,<id>…] [--<Section>:<Key>=<value> …]
```

| Mục | Giá trị |
| --- | --- |
| Switch | không phân biệt hoa thường; `HostMode.AggregateCensus` / `HostMode.UpgradeAggregates`. Tham số kế tiếp không bắt đầu bằng `-` và không chứa `=` = danh sách id (tách bằng `,`); census không id = mọi aggregate (thứ tự ordinal); upgrade bắt buộc id. Viết sai (`--aggregate-census=…`, `-…`, `/…`), hai lần, ghép với nhau hoặc với `--provision`/`--export-wire-contract`/`--check-config`, upgrade thiếu id → exit 1 một dòng `[aggregates] …`; id không đăng ký → exit 1 một dòng |
| Chạy | validation như `--provision` (luật registry không config game, khai báo, nguồn secret, `IStartupCheck`), rồi mở store (`IStoreInitializer`). Không endpoint, hosted service, job hay cổng |
| Quét | mỗi aggregate một pass `ScanKeysAsync` trên `pa_<id>`, `PageSize` key mỗi `GetManyAsync`, stream (không giữ danh sách key); Couchbase cần 7.6+ và quyền Data Reader (upgrade: thêm Data Writer, như runtime) |
| Output census | `census {id}: {n} documents; schemaVersion {v}={count}[, …]; carrying {target}={count}[, …]; unreadable {k}` (`none` khi rỗng; `unreadable` = envelope hỏng, vẫn tính trong n), rồi một dòng nhắc luật thời điểm (mục 6) |
| Output upgrade | `upgrade {id}: scanned {n}; written {w}; materialized {target}={m}[, …]; rewritten {target}={r}[, …]; current {c}; unreadable {u}; conflict {k}; skipped {s}` (`rewritten`: target đã lưu ở version cũ được ghi lại trong transaction của source — r3 close review n1; tính vào "lượt đã ghi"); id là split target → thêm một dòng: target chưa lưu chỉ đến từ source, chạy `--upgrade-aggregates <source>`. Dòng cuối: `upgrade: complete: …` chỉ khi lượt không ghi gì và sạch; ngược lại `upgrade: not complete: …` (chạy lại) |
| Phân loại | `unreadable`: envelope hỏng, upgrader/split ném, hoặc document **mới hơn** code; `skipped`: player đang bị purge, không có `profile` khi phải insert target, hoặc một write-back bị bỏ: vượt `HardBytes` (`too_large`, phần còn lại vẫn ghi, entry giữ dữ liệu) hoặc carry không dựng được / entry của target không còn khai báo (`split_failed`, không ghi document đó) |
| Tốc độ | upgrade: tối đa `GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond` (100) document bắt đầu **ghi** mỗi giây; census **và upgrade (sau `v0.8.1`)**: tối đa `MaxCensusDocumentsPerSecond` (1000) document **đọc** mỗi giây, mỗi trang chờ tới lượt trước khi đọc (review r1 m6). Trước đó upgrade đọc không giới hạn, nên lượt xác nhận (không ghi gì) quét cả collection nhanh hết mức store trả lời. Hai pacer riêng (đọc, ghi), không dùng chung. Theo `IClock`; sau khi store chậm lịch bắt đầu lại, không dồn |
| Exit code (`HostExitCodes`, review r1 m2) | 0 xong (census; upgrade: lượt không ghi gì và sạch); 1 cấu hình/id sai; 3 `UpgradeIncomplete`: lượt upgrade đã ghi document, chạy lại (vòng `until exit 0` tiếp tục); 4 `UpgradeDocumentsFailed`: lượt không ghi gì nhưng còn document `unreadable`/`conflict`/`skipped`, sửa nguyên nhân hoặc chờ rồi chạy lại; 5 `MaintenanceStoreFailed`: store lỗi giữa lượt (dòng `stopped, the store failed: …`); 6 `MaintenanceInterrupted`: Ctrl+C hoặc SIGTERM (Kubernetes Job) giữa hai document, dòng `interrupted (Ctrl+C or SIGTERM)`. Mọi lượt chạy lại an toàn (idempotent) |
| Giới hạn | Mỗi trang giữ KV range scan dừng `PageSize / rate` giây (mặc định upgrade 500 / 100 = 5 s, census 500 / 1000 = 0,5 s). Đo trên EE 7.6.13 (V-CB19, 120 000 key): scan dừng 90 s chạy tiếp đủ; dừng 330 s thì `RangeScanContinue` hết hạn sau KV timeout 75 s → pass dừng một dòng `stopped, the store failed`, exit 5, chạy lại tiếp tục phần còn cũ (không bao giờ kết thúc sớm im lặng). **Kiểm lúc khởi động** (review r1 m1): `PageSize / MaxDocumentsPerSecond` và `PageSize / MaxCensusDocumentsPerSecond` ≤ 30 s (một nửa 60 s, phần còn lại cho latency và vòng xung đột); vượt → một dòng `[deployment] GameServer:Aggregates:Maintenance: PageSize … / … keeps the key scan paused … s per page; allowed at most 30 s … Fix: …` |

### Chạy local (vận hành)

| Mục | Giá trị |
| --- | --- |
| Cổng mặc định | `http://localhost:5080` (`Urls` trong `appsettings.Local.json`, launch profile, client Unity mẫu, `smoke-build.ps1`) |
| Thứ tự URL | `--urls` > `Urls` của file flavor > `ASPNETCORE_URLS` (biến tiền tố host là nguồn thấp nhất: `applicationUrl` của launch profile **không** đổi được cổng) |
| Launch profile | `local` (mặc định; flavor Local) và `dev-couchbase` (flavor Dev, mật khẩu từ biến môi trường user `COUCHBASE_PASSWORD`); `dotnet run --launch-profile` dùng thư mục project làm working directory |
| `tools/local/run-local.ps1` / `.sh` | `-Port`/`--port` (5080), `-Reset`/`--reset` (`--FileStore:ResetOnStart=true`), `-Lan`/`--lan` (`0.0.0.0`, cảnh báo đỏ + địa chỉ LAN); build Debug mỗi lần, `dotnet run --no-build --project <host> --launch-profile local` từ thư mục host, readiness `http://127.0.0.1:<port>/health/ready` ≤ 60 s |
| Exit code script | 0 dừng bằng Ctrl+C sau khi host dừng êm; 2 tham số sai; 3 thiếu SDK của `global.json`; 4 cổng bận; 5 build lỗi; 6 host thoát trước khi sẵn sàng; 7 quá 60 s (in 20 dòng log cuối, dừng host); khác = exit code của host sau khi sẵn sàng. Không đường nào để lại host chạy |
| `start-hosts.ps1` | đặt `ASPNETCORE_ENVIRONMENT=Dev` cho mỗi host (khôi phục sau); tham số và cổng 5080+ giữ nguyên |

Nghiệm thu thủ công (T048, 2026-10-30): Windows PowerShell 5.1 và Git Bash đạt mọi mục đã chạy; **chưa chạy**: PowerShell 7,
macOS/Linux, IDE, điện thoại thật qua `-Lan`, Unity E2E trên 5080.

### Breaking (so với slice 010)

| Mục | Thay đổi | Cách chuyển |
| --- | --- | --- |
| `Couchbase:ConnectionString` | bỏ mặc định `couchbase://localhost` | đặt trong file flavor hoặc `COUCHBASE_CONNECTIONSTRING` |
| Host `Program.cs` | trong `try … catch (GameServerStartupException)`: `GameServerCommandLine.Parse(args)` (ném khi switch viết sai) → `WebApplication.CreateBuilder(commandLine.HostArgs)` → … (section store đọc bằng `GetSettings<T>`) → `Build()`; sau đó `return await app.RunGameServerAsync(mode);` thay cho `UseGameServer()` + `Run()` | theo `samples/SampleHost/Program.cs`; `--provision` chỉ có khi dùng `RunGameServerAsync` |
| `Couchbase:Password` ở Development/Test | trước: không bắt buộc; nay thiếu → lỗi khởi động | đặt `COUCHBASE_PASSWORD` (biến môi trường user cho profile `dev-couchbase`) |
| Khoá IAP | trước: chỉ lỗi ở lần xác minh receipt đầu tiên; nay kiểm khi khởi động (PCR iap) | đặt đủ `IAP_*` (kể cả `IAP_APPLE_ROOTCERTIFICATEBASE64`) cho beta/uat/live |
| `GameServer:SecretKeys` | thêm `Identity:Providers:PlayGames:ClientSecret` | chuyển giá trị đó khỏi file cấu hình ngoài Development/Test |
| Thông báo store chỉ-dev | `in-memory store is configured` → `[deployment] the <InMemory/File> store is configured in '<env>'. …` | ai so khớp text cũ phải sửa |
| `TestHost` | `GameServer:EnvironmentId` mặc định `dev` → `test` (id chuẩn `dev` + Staging/Production/Test giờ là lỗi) | test cần `dev` phải đặt cả Development |
| `appsettings.json` của host mẫu | không còn deployment environment, environment id, store, seed staff; chạy không flavor → exit 1, không bao giờ Development | chọn flavor (`ASPNETCORE_ENVIRONMENT`) |
| Nén Couchbase | thực sự bật (Snappy) | theo dõi CPU data service + latency KV trên beta; rollback `Couchbase:Compression=false` |

### Breaking (slice 013, FG-010 — so với `v0.6.0`)

| Mục | Thay đổi | Cách chuyển |
| --- | --- | --- |
| BC-1 Dev ở startup | endpoint và command profile Dev trước đây chỉ bị chặn ở Production; nay startup fail ở mọi môi trường ngoài Development/Test (beta, uat, live, giá trị khác), một dòng cho mỗi endpoint và mỗi command, kể cả module `ServiceOnly()`, `MapPlayerApi=false` và `--provision` | chỉ `AddModule` module cheat/Dev trong `if (gameServer.Options.AllowsDevelopmentTools)` (như `samples/SampleHost/Program.cs`); test dựng host Staging/Production với module Dev phải bỏ module hoặc chờ lỗi mới |
| BC-2 Dev lúc chạy | route Dev map sau `UseGameServer` trả 403 `FORBIDDEN` ngoài Development/Test (Warning trong log); runner từ chối command Dev (`FORBIDDEN`) cho mọi actor, cả execute lẫn replay | job hoặc luồng GM gọi command Dev ở Staging phải dùng command không phải Dev |
| BC-3 Thông báo | `[endpoint …] uses profile Dev in Production. Fix: do not register cheat/dev modules in Production (OPS-09).` → `[endpoint …] uses profile Dev in deployment environment '<env>' (environment id '<id>'). Fix: register Dev (cheat) modules only when development tools are allowed (GameServerOptions.AllowsDevelopmentTools: Development/Test, flavors local and dev) (OPS-09, SEC-08).` + dòng mới `[module …] command '…' has profile Dev …` | test so khớp text cũ: so khớp nhãn endpoint (`[endpoint POST /api/v1/cheat/grant]`) hoặc text mới |

### Công tắc cheat ở Staging (slice 021 — FG-039, R13)

| Mục | Hợp đồng |
| --- | --- |
| Key | `GameServer:Staging:AllowCheatModule` (bool, mặc định `false`) |
| Quyết định | `GameServerOptions.AllowsDevProfile = AllowsDevelopmentTools \|\| (IsStaging && Staging.AllowCheatModule)`; `AllowsDevelopmentTools` **không đổi** (Development/Test) |
| Staging + công tắc bật | module Dev (cheat) đăng ký được (host đặt điều kiện `AllowsDevProfile`); endpoint và command Dev nhận **mọi** bearer player (và GM) của deployment đó — owner 2026-12-03, không cần permission GM; một Warning khởi động `[security] Dev-profile commands are enabled in Staging by GameServer:Staging:AllowCheatModule …` |
| Production hoặc deployment khác Development/Test/Staging + công tắc bật | lỗi khởi động một dòng `[deployment] GameServer:Staging:AllowCheatModule is true in deployment environment '<env>' …` (mọi chế độ: serve, `--provision`, `--export-wire-contract`, `--check-config`) |
| Development/Test + công tắc | bỏ qua, không lỗi (Dev luôn được phép) |
| Vẫn chỉ Development/Test | xác thực thử nghiệm (SEC-16), seed staff GM và đăng nhập GM local, trang GM OpenAPI / `gm.ui`, verifier IAP giả, pepper và master key dev, store InMemory/File — mỗi mục có test ở Staging + công tắc (`StagingCheatSwitchTests`) |
| Audit | mọi command Dev đã commit (mọi môi trường) ghi event analytics `dev_command` v1 (mục 18). Staging + công tắc mà analytics không hoạt động (`GameServer:Analytics:Enabled=false` hoặc không có sink) → lỗi khởi động `[deployment] GameServer:Staging:AllowCheatModule is true … but analytics is not active …` (serve và `--check-config`; review 021 M1). `--check-config` chỉ đọc analytics khi deployment là Staging và công tắc bật, áp các bước `Configure` / `PostConfigure<AnalyticsOptions>` của host mà không chạy validator; giá trị không bind được (ví dụ `Enabled=maybe`) là một dòng `[analytics] GameServer:Analytics does not bind: …` (exit 1; review 021 r2 m1) |
| Endpoint Dev | mọi môi trường nhận đúng vỏ của endpoint Player: gate bảo trì / phiên bản (`GateMetadata`, `MAINTENANCE` / `UPDATE_REQUIRED`), timeout Player, limiter `gs-command`; limiter theo player của runner vẫn chạy (review 021 M2). Chỉ command Dev (`MapDevCommand`) ghi `dev_command`; route Dev khác không có audit |
| Thông báo lỗi Dev | phần Fix nêu `GameServerOptions.AllowsDevProfile: Development/Test, flavors local and dev; Staging with GameServer:Staging:AllowCheatModule=true` |

### Không cung cấp

| Hạng mục | Ghi chú |
| --- | --- |
| Overlay config theo `EnvironmentId` | beta/uat dùng chung `config/env/Staging` (owner) |
| Kiểm index khi khởi động | cần quyền catalog; báo cáo provisioning là nguồn đúng |
| CI chạy integration Couchbase | CI-01 còn mở; chạy local với EE 7.6.12 trước merge |

## 18. Analytics: login và payment (slice 012 — ANA-01, JOB-02, LOG-01/03/05/06, OBS-01..03, TIME-01, PRIV-01)

Hướng dẫn cho data team và game team: `docs/guides/analytics.md`; vận hành (volume, shipper, tzdata, rollback):
`docs/guides/environments-and-local-run.md` mục 7. Đổi tên/kiểu/ý nghĩa một field, ngữ nghĩa thời gian, quy tắc dedupe,
tên file, key, metric hay health check dưới đây là breaking change (PCR-01, ARC-08).

### Event và envelope (semantic với data team)

| `event` | Sự kiện | Giao | Dedupe |
| --- | --- | --- | --- |
| `payment` | purchase được store xác minh và server cấp (`iap.purchase`) | **at-least-once**: outbox entry kind `analytics` commit cùng grant, inline relay + sweeper | `transactionID` |
| `login` | `source=login`: login cấp session mới (guest, provider, switch đã xác nhận); `source=resume`: request đầu tiên của player trong một ngày local trên một instance, xác thực bằng `PlayerBearer` | **best effort** (hàng đợi trong bộ nhớ) — mất được chấp nhận (JOB-02), xem dưới | `eventId` (hiếm khi cần) |
| `dev_command` | slice 021 (FG-039): một command profile Dev (cheat) đã commit, mọi môi trường (local/dev, và beta/uat khi bật `GameServer:Staging:AllowCheatModule`); runner ghi, game không cần làm gì | **at-least-once**, như payment | `eventId` |

Không bao giờ ghi: login bị từ chối/thất bại, link identity, request mua bị replay (cùng request id), purchase bị từ chối
(`ALREADY_GRANTED`, `INVALID_RECEIPT`, sản phẩm lạ), xác minh store thất bại.

Mỗi record là **một** object JSON trên một dòng (UTF-8, không BOM, `\n` kết thúc), key theo thứ tự cố định:

| # | Field | Kiểu | Ý nghĩa |
| --- | --- | --- | --- |
| 1 | `event` | string | `^[a-z][a-z0-9_]{0,31}$` |
| 2 | `schemaVersion` | number | ≥ 1, theo từng event (v1 cho cả hai) |
| 3 | `eventId` | string | 32 hex thường. Payment: SHA-256 của `{entryId}\|{committedAtUtc}` (32 hex đầu) — giống nhau ở mọi bản sao; login: GUID ngẫu nhiên |
| 4 | `gameId` | string | key `GameServer:GameId` |
| 5 | `environmentId` | string | key `GameServer:EnvironmentId` (`local`, `dev`, `beta`, `uat`, `live`, …) — **lọc `live` khi tính doanh thu** |
| 6 | `userID` | string | id player nội bộ (thô); payment giao trễ sau khi tài khoản bị purge mang id ẩn danh `anon_…` |
| 7 | `{time}` | string | giờ local của deployment kèm offset của **thời điểm đó**: `yyyy-MM-ddTHH:mm:ss.fff±hh:mm` |
| 8 | `{time}Utc` | string | cùng thời điểm, `yyyy-MM-ddTHH:mm:ss.fffZ` (cắt tới millisecond **trước** khi đổi múi giờ) |
| 9 | `timeZone` | string | tên IANA của deployment (`UTC` chỉ khi mặc định ở Development/Test) |
| 10 | `utcOffset` | string | `±hh:mm` tại thời điểm đó (`+00:00` cho UTC, không bao giờ `Z`) |
| 11 | `receiptId` | string | chỉ event qua outbox (payment, `ledger`, `dev_command`, event game từ command) |
| 12 | `operation` | string | slice 025: operation của command đã ghi event (ví dụ `iap.purchase`, `economy.adjust`) — mọi event qua outbox |
| 13 | `actorId` | string | slice 025: chỉ khi actor của command khác player (staff id của GM `staff-7`, hoặc actor system do consumer tự dựng); command của chính player không có key này |
| 14.. | field theo type | — | null không ghi (event `Omit = Empty` bỏ thêm field rỗng, mục 27); field trùng tên envelope **mà record này ghi** bị bỏ (log lỗi một lần mỗi type): `operation`/`actorId` chỉ tính là tên envelope trên record có chúng (event best effort giữ field cùng tên) |

`{time}` là `chargeTime` (payment) và `activeTime` (login). `log_month`/`log_date` = 7/10 ký tự đầu của `{time}` (lịch local
của deployment, theo yêu cầu owner); muốn lịch UTC dùng `{time}Utc`. Một deployment = một múi giờ (không theo player).

### Schema v1

`payment` (owner: `userID`, `transactionID`, `chargeTime`):

| Field | Kiểu | Bắt buộc | Ý nghĩa |
| --- | --- | --- | --- |
| `chargeTime`, `chargeTimeUtc` | string | có | **giờ cấp của server** = `committedAtUtc` của receipt (giờ server của lần chạy transaction đã commit, ≤ 10 s trước commit), không phải giờ store. Xác minh 23:59:59 và cấp 00:00:01 thuộc ngày/tháng sau |
| `receiptId` | string | có | receipt của command mua |
| `transactionID` | string | có | `apple:{transactionId}` · `google:{orderId}` · `google:h:{32 hex}` = SHA-256 của purchase token khi Google không trả `orderId` (license tester, một số promo). **Không bao giờ là purchase token** (LOG-05) |
| `store` | string | có | `google`, `apple` |
| `productId` | string | có | ≤ 128 ký tự; giá và tiền tệ **không** có trong record |
| `orderId` | string | không | order id của store khi có |
| `isTest` | bool | có | purchase test/sandbox của store hoặc verifier giả; luôn `false` trên `live` (purchase test bị từ chối ở Production) |
| `purchaseCategory` | string | không | Google `purchaseType`: `test`, `promo` (grant hợp lệ **không có doanh thu**), `rewarded` |
| `storePurchaseTimeUtc` | string | không | giờ mua store báo, UTC |

`dev_command` v1 (slice 021 FR-006; owner: `userID` = player bị tác động, `commandTime`): `commandTime`/`commandTimeUtc` (giờ commit),
`receiptId`, `operation` (ví dụ `cheat.grant`), `actorType` (`player`, `gm`, `system`), `actorId` (chỉ khi actor khác player, ví dụ
GM). Từ slice 025 `operation` và `actorId` là key của envelope (vị trí 12, 13); payload outbox chỉ còn `actorType` — dòng giữ nguyên bộ key
và giá trị, `schemaVersion` vẫn 1. Deployment = `gameId` + `environmentId` của envelope. Entry outbox thêm 203–222 byte vào receipt của command Dev (đo với `cheat.grant`, actor player / GM) cho tới khi relay xong.

`login` (owner: `userID`, `activeTime`): `activeTime`/`activeTimeUtc` (giờ login thành công hoặc request được xác thực),
`source` (`login` | `resume`), `provider` (chỉ `source=login`: `guest`, `pgs`, `gamecenter` hoặc provider của game),
`isNewUser` (login tạo player; luôn `false` với `resume`).

Phiên bản: `schemaVersion` theo từng event. Thêm field tuỳ chọn → giữ version (reader bỏ qua field lạ). Bỏ/đổi tên/đổi kiểu,
định dạng hoặc ý nghĩa field → version mới, công bố ở PCR trước release; giai đoạn chuyển tiếp hai version có thể cùng
xuất hiện (lọc theo `schemaVersion`).

### File (semantic với data team và vận hành)

- Tên `{gameId}-{instanceId}-{event}-{yyyyMMdd}.jsonl` trong thư mục `GameServer:Analytics:Directory`; `gameId`, `instanceId`
  làm sạch như tên file log (chữ, số, `-`, `_`, `.`; khác → `_`); parse từ phải (`event` không có `-`, instance id có thể có).
- Ngày = ngày **UTC** của đồng hồ server (`IClock`) **lúc ghi**, đơn điệu trong một process (đồng hồ lùi qua 00:00 UTC không
  mở lại ngày đã đóng). File của ngày UTC trước hôm nay là hoàn chỉnh, không bao giờ được ghi thêm.
- Append; ghi và flush mỗi batch: file nhận record giao outbox trong batch (payment, `ledger`, `dev_command`, event game; ack
  receipt) flush **xuống đĩa** (sống qua crash node / mất điện; một `fsync` nằm trên đường ack inline của command — SC-004 sửa
  2026-10-31), file chỉ có login flush xuống OS, kể cả khi batch có record outbox của file khác (sống qua process chết, không
  qua mất điện — như file store 011). Thư mục phải nằm trên SSD / block volume: `fsync` trên HDD 20–300 ms mỗi lần, đủ để
  mọi delivery inline quá `DeliveryTimeoutMs` (gate G9 v0.8.0). Khi mở lại file
  không rỗng mà byte cuối không phải `\n`, sink ghi `\n` trước: dòng bị cắt do crash thành **một dòng không parse được**,
  có thể nằm giữa file. **Reader bỏ qua mọi dòng không phải JSON hợp lệ** (SD2); dòng đó chưa từng được ack (payment trong
  đó sẽ được giao lại ở dòng sau; login trong đó mất).
- **Không suy ra ngày nghiệp vụ từ tên file**: payment có thể được instance khác ghi muộn, vào ngày UTC sau `chargeTime`.
- Một writer cho mỗi (game, instance, thư mục): lock `.{gameId}-{instanceId}.lock` (`FileShare.None`) lấy trong
  `StartingAsync` (trước khi server nghe — [VERIFY] V3 đã kiểm trên Windows và Linux); bận → exit 1, thông báo nêu
  `Observability:InstanceId`. Lock không đáng tin trên NFS/SMB: chỉ volume local/block.
- **Kubernetes**: Deployment + instance id mặc định `HOSTNAME` → tên pod đổi mỗi lần restart → file mới mỗi lần; từ slice 025
  `RetainLocalDays` dọn file cũ của **mọi** instance của game trong thư mục (file của pod cũ được pod còn lại dọn). StatefulSet
  (tên pod ổn định) hoặc `Observability:InstanceId` rõ ràng vẫn nên dùng để số file không tăng theo số lần restart. `Directory` mặc định `analytics` nằm trong filesystem của container (mất
  khi container bị thay): mount volume bền và trỏ `GameServer:Analytics:Directory` vào đó lúc deploy (ví dụ
  `GAMESERVER_ANALYTICS_DIRECTORY=/var/lib/gameserver/analytics`); flavor mẫu không đặt đường dẫn tuyệt đối.
- Ghi file là I/O đồng bộ dưới một lock, không theo cancellation: đĩa treo (I/O stall) chặn dispatcher và **ngân sách drain
  lúc dừng không giới hạn được** trường hợp này (process chờ tới khi orchestrator kill). Payment vẫn an toàn (receipt chờ
  sweeper); login còn trong hàng đợi mất.
- Server không xoá file analytics trừ khi đặt `GameServer:Analytics:RetainLocalDays`: khi start và mỗi lần đổi ngày UTC, xoá file dữ liệu
  của **mọi instance của game** (tên bắt đầu bằng `{gameId}-`) có ngày UTC trước hôm nay − N; file lock và file khác giữ nguyên; file
  không xoá được bỏ qua (một Warning mỗi lượt, lượt sau thử lại). **Một thư mục analytics cho mỗi deployment**: beta và uat của một game,
  hay game `x` và `x-y`, không được dùng chung; marker `.{gameId}.{environmentId}.deployment` của deployment khác trong thư mục làm
  lượt retention bỏ qua (một Error) (slice 025, mục 27).

### Cấu hình (vận hành; section `GameServer:Analytics`, kiểu `AnalyticsOptions`, `ValidateOnStart`)

| Key | Mặc định | Hợp lệ | Ghi chú |
| --- | --- | --- | --- |
| `GameServer:Analytics:Enabled` | `true` | — | **phải giống nhau trên mọi instance của deployment** (instance tắt sẽ ack entry payment của instance bật mà không ghi — FR-039) |
| `GameServer:Analytics:TimeZone` | (không) | IANA, `HasIanaId`; Windows id bị từ chối ([VERIFY] V1) | **bắt buộc** ở Staging/Production khi analytics active; Development/Test mặc định `UTC` + một warning |
| `GameServer:Analytics:Directory` | `analytics` | không rỗng; tương đối → content root | phải tạo được và ghi được (lỗi → exit 1 nêu key và đường dẫn) |
| `GameServer:Analytics:QueueCapacity` | `10000` | 100..1 000 000 | hàng đợi chung (payment và login) |
| `GameServer:Analytics:DeliveryTimeoutMs` | `500` | 50..5 000 | chặn trên thời gian chờ inline của một payment (FR-013) |
| `GameServer:Analytics:ResumeTrackerCapacity` | `200000` | 1 000..10 000 000 | player nhớ cho quy tắc resume mỗi ngày local mỗi instance |
| `GameServer:Analytics:LowDiskBytes` | `1073741824` | ≥ 0 | ngưỡng Degraded |
| `GameServer:Analytics:ErrorWindowSeconds` | `300` | 10..86 400 | Degraded sau lỗi sink |
| `GameServer:Analytics:RetainLocalDays` | (không = không xoá) | ≥ 1 | file của mọi instance của game trong thư mục (slice 025) |

"Active" = `Enabled` **và** có ít nhất một `IAnalyticsSink` đăng ký (SD5). Không key nào là secret (không thêm vào
`GameServer:SecretKeys`). `--provision` không đọc setting analytics, không tạo thư mục/lock/file. Flavor mẫu: cả năm flavor
`Enabled=true`, `TimeZone=Asia/Ho_Chi_Minh`; file chung không có key analytics. Instance id không phải key analytics:
`Observability:InstanceId` → `HOSTNAME` → tên máy (như log, LOG-03).

### Giao và chặn trên (semantic)

- **Payment**: handler `iap.purchase` thêm entry kind `analytics` (index = số grant) trong transaction của grant; payload
  `{event, schemaVersion, timeField, fields}` **không chứa player id** (userID, giờ, receiptId, eventId lấy từ receipt lúc giao →
  purge 010 ẩn danh hoá cả record giao trễ). Consumer chỉ ack khi **mọi** sink đã ghi và flush dòng; inactive → ack, không ghi.
  Hết hàng đợi / quá `DeliveryTimeoutMs` / sink lỗi / đang dừng / payload hỏng → ném → relay ghi một attempt, backoff
  30 s → 1 h, dead letter sau `GameServer:Outbox:MaxRelayAttempts` (10, ≈ 3 h). Bản giao inline đã hết giờ nhưng dispatcher
  đã lấy vẫn có thể được ghi → bản sao trùng mọi field định danh, dedupe loại.
- **Chặn trên inline (FR-013, SD12)**: response mua chờ record payment tối đa `DeliveryTimeoutMs` = **500 ms** (ngoài relay
  outbox sẵn có); bình thường < 1 ms. Hết giờ: mua vẫn thành công, sweeper giao record sau. Relay giao mọi entry của một
  receipt cùng lúc (gate G9 v0.8.0): một receipt có nhiều entry analytics (payment + `ledger`) chờ tối đa **một**
  `DeliveryTimeoutMs`, không phải một lần cho mỗi entry; consumer không được dựa vào thứ tự entry trong một receipt.
- **Login/resume (JOB-02, mất được chấp nhận)**: `TryEmit` không bao giờ chờ hay ném. Mất khi: hàng đợi đầy, sink lỗi, dừng
  quá ngân sách drain, crash (record còn trong hàng đợi). Tín hiệu: `analytics_events_dropped_total{event="login"}`. Lý do
  chấp nhận: UL tính từ payment; active days đếm ngày local phân biệt, một login/resume khác trong ngày bù lại.
- Dừng êm: readiness 503 → Kestrel drain → sweeper dừng → pipeline drain hàng đợi tới hết `GameServer:Hosting:ShutdownTimeoutSeconds`
  (phần còn lại đếm `dropped{reason=shutdown}`, delivery còn chờ thất bại `stopped`) → sink đóng file và nhả lock.

### Kind outbox `analytics` được giữ chỗ (semantic với module)

Framework đăng ký consumer kind `analytics` trong `AddGameServer` (luôn luôn). Game đăng ký projection hoặc `IOutboxConsumer`
cùng kind → lỗi khởi động `[outbox] two consumers handle kind 'analytics'`.

### Điểm mở rộng (extension point, **preview**)

| Điểm | Cách dùng |
| --- | --- |
| Sink mới (P1: Couchbase, Kafka, HTTP) | đăng ký thêm `IAnalyticsSink` (`GameServer.Platform.Analytics`); nhận đúng các byte của file sink; payment chỉ ack khi **mọi** sink thành công |
| Event at-least-once từ command | `ctx.AddAnalyticsEvent(new AnalyticsEventType(name, version, timeField), fields)` (Core, `GameServer.Analytics`); file riêng theo `name`; envelope tự thêm `operation` và `actorId` (slice 025); `new AnalyticsEventType(...) { Omit = AnalyticsFieldOmission.Empty }` bỏ field rỗng (mục 27). **Preview**: field của event game chưa phải hợp đồng công bố |
| Event best effort từ adapter | `IAnalyticsEmitter.TryEmit(type, userId, occurredAtUtc, fields)` |
| Host | `gameServer.AddAnalyticsFiles()` (`GameServer.Platform.Observability.Analytics`) — host mẫu gọi sau `AddObservability()`; idempotent (gọi hai lần = một lần). `Enabled=true` mà không có sink nào: Staging/Production **lỗi khởi động** (exit 1, nêu cách sửa `AddAnalyticsFiles()` hoặc `GameServer:Analytics:Enabled=false`); Development/Test → inactive + một warning, entry payment được ack mà không ghi |

### Metric và health (vận hành)

Meter `GameServer.Analytics` (một instance mỗi host): `analytics_events_written_total{event,sink}`,
`analytics_events_dropped_total{event,reason=queue_full|sink_error|shutdown}`, `analytics_sink_errors_total{sink}`,
`analytics_delivery_failures_total{reason=queue_full|timeout|sink_error|stopped|malformed}`, `analytics_queue_entries`,
`analytics_dir_free_bytes`; meter `GameServer.Identity`: `login_resume_tracker_resets_total`. Payment không bao giờ bị
"dropped" ở đây (nằm trong outbox, đếm ở `analytics_delivery_failures_total` và `outbox_relay_inline_failures_total{kind="analytics"}`).
Tag không bao giờ chứa player id, event id hay transaction id (OBS-02). Inactive → không metric nào.

Readiness check `analytics` (tag `ready`, đăng ký bởi `AddAnalyticsFiles()`): **Degraded** khi thư mục còn ít hơn
`GameServer:Analytics:LowDiskBytes` hoặc có lỗi sink trong `GameServer:Analytics:ErrorWindowSeconds` (đồng hồ server);
**không bao giờ Unhealthy**; trạng thái theo host (không static như `LogSinkMonitor`). `/health/ready` công khai chỉ trả chữ
trạng thái; chi tiết GM (`ops.read`): `sinkErrors`, `dropped`, `queue`, `freeBytes`, `lastError` (≤ 500 ký tự).

### Quyền riêng tư (owner Q11, PRIV-01)

`userID` là id thô (không băm) — dữ liệu cá nhân theo privacy policy của game. Dữ liệu đã ship giữ **25 tháng** (chính sách
kho dữ liệu, server không cưỡng chế). Xoá tài khoản **không** ghi lại file đã ghi/đã ship; payment giao sau purge mang id ẩn
danh. Record không bao giờ chứa session token, mật khẩu, guest secret, token/auth code provider, subject id provider, purchase
token Google, payload/JWS receipt, IP client, body request (kiểm bằng test quét, SC-006).

### Hiệu năng (đo 2026-10-31, Windows 11, .NET 10.0.403)

| Đo | Kết quả |
| --- | --- |
| p95 trong process (`TestHost`, 400 mẫu, file sink trên ổ dữ liệu) — tắt / bật | trước review T066 (flush xuống OS): login 0,16 / 0,15 ms; purchase 0,34 / 0,45 ms → chênh login ≈ 0, purchase +0,11 ms (SC-004: ≤ 1 ms / ≤ 5 ms). **Sau review T066 (batch có payment flush xuống đĩa)**: login 0,11 / 0,32 ms; purchase 0,17 / 58,5 ms → chênh login +0,21 ms, purchase +58 ms, đạt **SC-004 sửa 2026-10-31** (login ≤ 1 ms; purchase ≤ 100 ms trên máy dev, luôn < `DeliveryTimeoutMs` 500 ms). fsync thô một dòng 300 byte: D: (Windows) p50 40 ms / p95 53 ms; Linux trong Docker Desktop p50 92 ms; SSD/block volume production dự kiến nhanh hơn |
| Burst 180 login/s × 60 s, hàng đợi mặc định | 10 800 login, hàng đợi tối đa 23, **0 dropped** (SC-008) |
| Sink bị chặn, 200 000 emit | hàng đợi giữ 10 000, 189 986 dropped (đã đếm), heap tăng ~2 MiB |
| Load tool `burst --purchase-every 5` trên flavor Local (file store), 10/5 rps × 2 | p95 bị file store chi phối (50–1 000 ms, dao động lớn giữa các lần chạy); chênh bật/tắt nằm trong nhiễu, không quy được cho analytics; ở 50/20 rps × 3 file store bão hoà (p95 vài giây) cả khi tắt |

### Breaking (so với slice 011)

| Mục | Thay đổi | Ai bị ảnh hưởng |
| --- | --- | --- |
| Kind outbox `analytics` | được giữ chỗ (consumer của framework) | game có consumer/projection tên `analytics` → lỗi khởi động |
| Receipt `iap.purchase` | thêm một entry outbox (≤ 512 B) | ngân sách 4 KiB của receipt; build trước 012 relay receipt này sẽ dead-letter (rollback) |
| Lỗi khởi động mới khi analytics active | thiếu zone ở Staging/Production, zone lạ/Windows id, thư mục không ghi được, trùng instance id trên một thư mục | deployment gọi `AddAnalyticsFiles()` phải đặt `GameServer:Analytics:TimeZone` và instance id riêng |
| Lỗi khởi động mới khi enabled mà không có sink (review T066) | Staging/Production: `GameServer:Analytics:Enabled=true` (mặc định) mà không có `IAnalyticsSink` nào → exit 1 | host không gọi `AddAnalyticsFiles()`: gọi nó hoặc đặt `GameServer:Analytics:Enabled=false` |
| Lỗi khởi động của consumer outbox (review T066) | consumer đọc options có `.Validate()` (không `ValidateOnStart`) bị sai → lỗi khởi động thay vì mọi command trả `INTERNAL` | game có consumer như vậy |
| `IAnalyticsSink` (preview) | `AnalyticsRecord.Guaranteed` (init-only, record giao outbox) | sink tự viết nên làm batch có record này bền trước khi trả về |
| Claim key `extref` dài (review T066) | key > 246 byte UTF-8 → `extrefh::{sourceType}::{sha256 hex}` (PCR economy) | key cũ ≤ 246 byte không đổi; trước đây key dài hơn lỗi `INTERNAL` trên Couchbase |
| `VerifiedPurchase` | thêm init-only `IsTest`, `PurchasedAt`, `PurchaseCategory` | tương thích source/binary; equality của record gồm chúng; verifier tự viết không đặt `IsTest` → báo purchase thật |
| Verifier giả | mọi purchase là test; quy ước mới `noorder:{ref}` | test/công cụ dùng verifier giả |
| Hợp đồng ngữ nghĩa mới | JSONL schema v1, tên file, thời gian, dedupe | pipeline dữ liệu |
| Hạ tầng test | `TestHost` đăng ký `InMemoryAnalyticsSink` (`TestHost.Analytics`) và `GameServer:Analytics:TimeZone` = `UTC`; `WebApplicationFactory<Program>` của host mẫu phải đặt `GameServer:Analytics:Directory` (+ instance id) riêng hoặc tắt analytics | test của game dựng trên host mẫu |
| API bị cấm | `TimeZoneInfo.Local`, `DateTime.Today` trong code framework/module | tác giả module (lỗi biên dịch) |

## 19. Consumer readiness (slice 013 — FG-001/002/003/004/006/007/010/011/012/025, ARC-08, API-05, LOG-04)

Dùng framework từ repo game (submodule pin vào annotated tag): `docs/guides/consumer-guide.md`. Mọi API trong mục này là
API cho consumer; xoá hoặc đổi chữ ký sau `v0.7.0` là breaking (ARC-08). Đúng với framework v0.7.0 (phát hành 2026-11-04).

### API công khai mới (semantic với code consumer)

| API | Assembly / namespace | Hợp đồng |
| --- | --- | --- |
| `GameServerOptions.AllowsDevProfile` | Platform, `GameServer.Platform` | quyết định duy nhất cho profile Dev (= `AllowsDevelopmentTools`: Development/Test); xem "Luật Dev" dưới |
| `GameServerOptions.RequestLog` (`RequestLogSettings`) | Platform | section `GameServer:RequestLog` (mục 13) |
| `IRequestOutcomeFeature`, `HttpContext.RequestOutcome()`, `RequestResultCodes`, `RequestLog.Category`/`EventId` | Platform.Web, `GameServer.Platform.Web.Requests` | outcome của request (mục 13): framework đặt cho mọi response nó ghi; sau pipeline mọi thành viên là cuối cùng và `ResultCode` không bao giờ null; đọc không cần body |
| `ConsoleLoggingSettings` (`Observability:Logging:Console`) | Platform.Observability | console sink tuỳ chọn (mục 13) |
| `ErrorCodeBands` (`GameStart` 50000, `GameEnd` 89999, `FrameworkReservedStart` 90000, `FrameworkReservedEnd` 99999) | Core, `GameServer.Errors` | dải game (mục 8) |
| `GameServerVersion` (`Framework`, `FrameworkInformational`, `Of(Assembly)`, `InformationalOf(Assembly)`) | Platform | version framework; `Of` = phần trước `+` của informational version, không có thì `AssemblyName.Version` 3 phần, không có nữa thì `unknown` |
| `GameServerRuntimeInfo` (record: `GameId`, `EnvironmentId`, `DeploymentEnvironment`, `InstanceId`, `GameAssembly`, `GameVersion`, `FrameworkVersion`; `ResolveInstanceId(configured)`), `GameServerBuilder.Runtime` | Platform / Platform.Web | singleton mỗi host, dựng một lần trong `AddGameServer`; game assembly = `IHostEnvironment.ApplicationName` (entry assembly, cả dưới `WebApplicationFactory<TEntryPoint>`), không có thì entry assembly của process, không có nữa thì `unknown`. `ResolveInstanceId` = luật instance id duy nhất (`Observability:InstanceId` → `HOSTNAME` → tên máy) cho tên file log, `service.instance.id`, file analytics và GM |
| `GmModule.VersionRoute`, `GmVersionResponse` | Gm.Adapters, `GameServer.Modules.Gm` | `GET /gm/v1/ops/version`, `ops.read` (PCR gm) |
| Test kit `src/GameServer.TestKit` (`TestHost`, `CapturedLog`, `LocalFlavorFactory<TEntryPoint>`, `LocalFlavorOptions`, `LocalFlavorSettings`, `TestGameConfig`, `CommandContextDouble`, `RecordedWrite`, `RecordedClaim`, `ProtobufHttp`, `IdentityHttp`, `TestStores`/`TestStoreKind`, `GmBrowser`/`CookieJarHandler`) | TestKit, `GameServer.TestKit` | không phụ thuộc framework test nào, không `Sample.*`; xem luật dưới |

**Luật của test kit:** thành viên chỉ được thêm (additive); tham số thêm sau luôn tuỳ chọn và đứng cuối (slice 014 thêm
kiểm mapping FG-027 vào đây). `tests/Shared` (`SampleTestHost`, `GameHttp`, `FileStoreTestSupport`) không phải API
consumer.

**Luật `LocalFlavorSettings`:** setting của framework mà ghi đĩa, chạy việc nền hoặc ghi console được thêm vào
`LocalFlavorSettings.Keys` trong chính slice đưa nó vào; `LocalFlavorSettingsTests` kiểm mỗi key có trên một kiểu options
và được nêu trong consumer guide. Bộ hiện tại (8 key): `FileStore:Folder`, `GameServer:Outbox:SweeperEnabled`,
`GameServer:Jobs:Enabled`, `GameServer:Hosting:DrainDelaySeconds`, `GameServer:Analytics:Directory`,
`Observability:InstanceId`, `Observability:Logging:Directory`, `Observability:Logging:Console:Enabled` (= `false`).

**`CommandContextDouble`:** bọc chính `CommandContext` của runner, nên mọi luật truy cập (Touches/Reads, kiểu state, giới
hạn claim, claim `receipts`/`pa_*`, claim trùng hoặc có sẵn) ném đúng exception và thông báo của runner; `NewId`/`NewSeed`
bằng của runner với cùng receipt id (test conformance). `Writes` như runner: `Set` lại state đã nạp (hoặc đổi rồi đặt lại)
không phải là ghi. `CheckCommit(outcome)` trả đúng thông báo commit-rule của runner (dùng chung `CommitRules`): code commit
không có trong catalog hoặc ≠ HTTP 200, aggregate ghi vượt `HardBytes` (runner trả `AGGREGATE_TOO_LARGE`; envelope đo như
runner — từ slice 019 `{schemaVersion, rev, updatedAtUtc, state}`, không phụ thuộc id của actor), luật audit GM; `CheckCommit(outcome, encodeResult)` thêm giới hạn
resultCompact (`ResultCompactMaxBytes`, giới hạn = mặc định framework hoặc `WithCommandSettings`) và, từ slice 016 (FG-016,
FR-034), kích thước receipt (`ReceiptMaxBytes`) đo bằng chính receipt builder của runner từ actor, request id, receipt id, config
version, `At`, revision đã seed (`Seed(id, state, rev)`), claim và outbox; body hash của request là placeholder 64 ký tự (cùng độ
dài SHA-256 hex của runner). Cùng giá trị cấu hình như host → cùng kích thước (VERIFY V7, `ReceiptParityTests`). Account
initializer: `ForAccountInitializer(name, modules)` + `CheckAccountCreation()` (luật của account writer).

### Luật Dev (semantic — FG-010, FR-001..FR-008)

Một quyết định: `GameServerOptions.AllowsDevProfile` (Development/Test = flavor `local`, `dev` và host test; không có
setting). Ba lớp độc lập dùng nó:

1. startup validation: một dòng cho mỗi endpoint Dev và mỗi command Dev đã đăng ký (kể cả module `ServiceOnly()`,
   `GameServer:Hosting:MapPlayerApi=false`, command không có route và `--provision`), exit 1;
2. pipeline: route Dev lọt qua (map sau `UseGameServer`) trả 403 `FORBIDDEN` trước mọi scheme xác thực, một Warning; giá
   trị profile lạ bị từ chối như vậy;
3. runner: command Dev bị từ chối `FORBIDDEN` cho mọi actor ở `ExecuteAsync` và `TryReplayAsync`, trước limiter, đọc
   receipt, guard và transaction.

Chi tiết và thông báo: mục 17 ("Breaking (slice 013, FG-010)").

### Request log và console (vận hành)

| Key | Mặc định | Ghi chú |
| --- | --- | --- |
| `GameServer:RequestLog:Enabled` | không đặt = bật ở Development/Test, tắt ở Staging/Production | `true` ngoài Development/Test → một Warning khi start kèm ước lượng dung lượng |
| `GameServer:RequestLog:ExcludedPaths` | `[]` | ≤ 50 mục, bắt đầu bằng `/`, ≤ 200 ký tự, không `?`; prefix theo segment |
| `Observability:Logging:Console:Enabled` | `false` | flavor `Local`/`Dev` của host mẫu đặt `true`; `LocalFlavorSettings` ép `false` |
| `Observability:Logging:Console:MinimumLevel` | `Information` | |
| `Observability:Logging:Console:BufferSize` | `1000` | ≥ 1; đầy thì bỏ và đếm `log_dropped_total` |

Thuộc tính của event, level và outcome feature: mục 13. Dung lượng: `docs/guides/environments-and-local-run.md` mục 8.

### Version và phát hành (semantic — FG-007, FR-050..FR-055)

- Một khai báo: `GameServerFrameworkVersion` trong `Directory.Build.props` của framework (`0.7.0`) → `Version` của mọi
  project framework: assembly và file version `0.7.0.0`, informational `0.7.0+{40 hex sha}` (Source Link của SDK; không
  có metadata git thì không có hậu tố). Áp dụng cả khi consumer build project framework qua `ProjectReference` (props
  của framework được niêm phong, FG-003). `sdk/unity/com.gameserver.client/package.json` `version` bằng giá trị đó
  (`VersionTests`, thông báo nêu cả hai giá trị).
- Dòng khởi động (Information, category `GameServer.Startup`, cuối `UseGameServer` thành công; không có khi validation
  fail hay `--provision`): `Starting {GameId} {GameVersion} on framework {FrameworkVersion}: environment {EnvironmentId} ({DeploymentEnvironment}), instance {InstanceId}.`
- Telemetry resource: `service.name` `game-server-{gameId}` (không đổi), `service.version` = `GameVersion`,
  `service.instance.id` = `InstanceId` (không đổi), `gameserver.framework.version` = `FrameworkVersion`,
  `deployment.environment.name` (không đổi).
- GM `GET /gm/v1/ops/version` (`ops.read`); endpoint Public và health probe không lộ version (OBS-03).
- Phát hành: annotated tag `v{GameServerFrameworkVersion}` (`v0.7.0`); tăng props và `package.json` cùng một commit; giữa
  hai tag các build phân biệt bằng sha. Release notes của slice 013–016 gộp thành message của tag.

### Breaking (slice 013 — so với `v0.6.0`)

| # | Thay đổi | Cách chuyển |
| --- | --- | --- |
| BC-1 | endpoint và command Dev làm startup fail ngoài Development/Test (trước: chỉ Production), một dòng mỗi endpoint/command | chỉ đăng ký module cheat/Dev trong `if (gameServer.Options.AllowsDevelopmentTools)`; chạy thử mọi flavor không phải development một lần (cả `--provision`) |
| BC-2 | route Dev map sau `UseGameServer` trả 403 `FORBIDDEN` ngoài Development/Test; runner từ chối command Dev | như BC-1; job/luồng GM ở Staging dùng command không phải Dev |
| BC-3 | text startup cho endpoint Dev đổi, thêm dòng cho command Dev (mục 17) | test so khớp nhãn `[endpoint POST …]` hoặc text mới |
| BC-4 | `tests/Shared/{ProtobufHttp,IdentityHttp,TestStores,GmBrowser,TestHost}.cs` chuyển vào `src/GameServer.TestKit` (namespace `GameServer.TestKit`); `TestStores.CreateFileStore` không còn public; `TestHost` của kit mặc định chỉ Identity và config rỗng | bỏ link `Compile` tới `tests/Shared`, thêm `ProjectReference` tới kit, đổi `using`, dùng `LocalFlavorFactory<Program>` và `CommandContextDouble` |
| BC-5 | `Directory.Build.targets` của consumer không còn tới project framework; `IsTestProject` theo đường dẫn tương đối với root framework | chuyển những gì từng chèn vào project framework sang project của game; bỏ target chặn thư mục `tests` (FG-004) |
| BC-6 | assembly framework mang `0.7.0.0` / informational `0.7.0+sha` (trước: `1.0.0.0`); telemetry có `service.version` (= version game) và `gameserver.framework.version` | sửa dashboard theo `1.0.0.0` hoặc theo việc thiếu `service.version`; xoá stamp tag framework tự viết và dòng log version tự viết của game |
| BC-7 | một request event mỗi request ở Development/Test (mặc định) và console tuỳ chọn; tăng dung lượng log nơi bật | Staging/Production không đổi trừ khi bật; xoá request log tự viết của game; bật console trong file flavor local của game |

Bước chuyển đầy đủ: release notes `v0.7.0` (bản nháp `specs/013-consumer-readiness/release-notes-draft.md`).

## 20. Wire contract: route catalog, endpoint check, export, section contract (slice 014 — FG-026, FG-027, FG-028, ARC-07, API-02, API-10, SEC-07..09)

Mỗi route HTTP được khai **một lần** dưới dạng dữ liệu (`RouteDeclaration`); mapping, check khi khởi động, request log
(`RouteName`, mục 13) và code sinh cho Unity (`tools/GameServer.WireGen`, PCR unity-sdk) đều đọc cùng khai báo đó. Không có
setting nào tắt check (FR-013). Đúng với framework v0.7.0 (phát hành / released 2026-11-04).

### Catalog entry (semantic với code consumer và generator)

`WireCatalog` (namespace `GameServer.Platform.Web.Catalog`, singleton DI, có sau `Build()` mà không cần start) giữ `Routes`
(ordinal theo `Name`) và `Sections` (ordinal theo `Id`); `TryGetRoute`, `TryGetSection`, `FindRouteName(method, template)`
(khai báo any-method khớp mọi method), `Validate()` (lỗi khai báo, dưới đây), `ToExportJson()`.

| Trường `RouteDeclaration` (Core, `GameServer.Routing`) | Luật |
| --- | --- |
| `Name` | `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$`, ≤ 64 ký tự, duy nhất mỗi host; route command mặc định lấy tên = operation (`RouteDeclaration.Command`). **Ổn định: đổi tên là breaking (ARC-08)** |
| `Methods` | HTTP method viết hoa, sắp ordinal, không trùng; rỗng = mọi method (health probe, `AnyMethod`) |
| `Template` | đúng một `/` đầu; route template ASP.NET hợp lệ; có segment version `(^\|/)v[0-9]+(/\|$)` trừ `/health/live`, `/health/ready` (API-02) |
| `Profile` | `Public`, `Player`, `Gm`, `Dev` (`SecurityProfile`) |
| `Surface` | `PlayerApi` (map khi `GameServer:Hosting:MapPlayerApi`), `GmApi` (khi `GameServer:Hosting:MapGmApi`), `Host` (luôn map) |
| `Operation` | operation của command; null cho route không phải command |
| `Permission` | permission GM; bắt buộc với profile `Gm`, null với profile khác (SEC-07) |
| `Condition` | tên một hosting condition đã đăng ký; null = luôn map khi surface được map |

`RouteEntry(Declaration, Owner, Origin, ServiceOnly)`: `Owner` = tên module, `platform` (`RouteEntry.PlatformOwner`) hoặc
`host` (`RouteEntry.HostOwner`, khai bằng `GameServerBuilder.DeclareRoutes(...)` trước `Build()`; route Public của host vẫn
cần `GameServer:PublicEndpointAllowlist`); `ServiceOnly` = owner đăng ký bằng `ServiceOnly()`. Module khai route trong
`ModuleDescriptor.Routes` (project business); route Public trong `Routes` cũng tính là public endpoint (SEC-09, mục 9).
Platform: `PlatformRoutes` (`Time`, `Snapshot`, `Config`, `Receipt`, `GmOpenApi`, `All`); module framework: `IdentityRoutes`,
`IapRoutes`, `EconomyRoutes`, `CheatRoutes`, `GmRoutes`, `ObservabilityRoutes` (`Live`, `Ready`). Bảng route của từng module:
PCR của module.

**Luật đặt tên:** `<area>.<route>` chữ thường, phần cách bằng `.`, chữ trong phần cách bằng `_` (`identity.login_guest`,
`gm.ops_gate_min_client_version`). Tên sinh trong Unity = tách theo `.` và `_`, viết hoa chữ đầu mỗi phần, nối lại
(`identity.login_guest` → `IdentityLoginGuest`; section `wallet` → `Wallet`/`WalletId`).

**Origin:** `Framework` khi owner là `platform` hoặc tên assembly của kiểu module bắt đầu bằng `GameServer.` (prefix dành riêng
cho framework — game không đặt assembly bắt đầu bằng `GameServer.`); còn lại `Game`. Khai báo của host là `Game`.

**Hosting condition:** `services.AddRouteCondition(name, sp => bool)` (Platform.Web) trong module; khai báo tham chiếu bằng
tên. Có sẵn: `development_tools` (`RouteConditions.DevelopmentTools`, platform, = `GameServerOptions.AllowsDevelopmentTools`:
`platform.gm_openapi`, `gm.auth_login`) và `gm.sso` (module GM, = `Gm:Oidc` đã cấu hình: `gm.sso_start`, `gm.sso_callback`).
Condition quyết định hai chiều: khai báo chưa map chỉ là lỗi khi condition đúng, và endpoint đã map mà condition sai là lỗi
(dòng "Map khi condition sai" dưới đây); route Public có condition sai không tính là public endpoint. Tên không đăng ký là
lỗi khai báo (chỉ một dòng, không thêm dòng condition sai). Condition đọc option module không hợp lệ (vd. `gm.sso` khi `Gm`
sai) được coi là sai; lỗi option đã có dòng riêng.

**Mapping từ khai báo:** `MapPlayerCommand`/`MapDevCommand(declaration, …)`, `MapGmCommand(declaration, …)` (operation và
permission lấy từ khai báo; thiếu → `ArgumentException`), `MapDeclared(declaration, handler).As*Endpoint()` cho route không
phải command, `.WithDeclaration(declaration)` cho endpoint do thư viện map (`MapHealthChecks`, `MapOpenApi`). Endpoint mang
`RouteDeclarationMetadata`; endpoint map bằng chuỗi được khớp theo cặp (method, template). Khai báo gắn vào endpoint phải là
**chính instance** mà module, platform hoặc host liệt kê (so sánh tham chiếu): map từ khai báo không ai liệt kê (hoặc từ một bản
sao cùng tên) là "chưa khai", vì export (và route sinh cho Unity) không có nó.

### Lỗi khai báo (semantic — dòng startup, `WireCatalog.Validate`)

Chạy trong `UseGameServer`, `--provision` và export mode; mỗi lỗi một dòng, exit 1, không bind port.

| Lỗi | Dòng |
| --- | --- |
| Tên sai | `[route {name}] (owner {owner}) name does not match ^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$ (≤ 64). Fix: use <area>.<route> in lower case (FG-026).` |
| Tên trùng | `[route {name}] is declared by {ownerA} and {ownerB}. Fix: give each route a unique name (FG-026).` |
| Trùng method + template | `[route {method} {template}] is declared twice: {nameA} ({ownerA}) and {nameB} ({ownerB}). Fix: declare it once (ARC-07).` |
| Template không hợp lệ | `[route {name}] template '{template}' is not a valid route template: {parser message}. Fix: correct the declaration (FG-026).` |
| Thiếu version | `[route {name}] template '{template}' has no version segment. Fix: prefix with /v{n}/ (API-02).` |
| Gm không permission / không phải Gm mà có permission | `[route {name}] has profile {profile} and permission '{permission}'. Fix: GM routes declare their permission, other routes none (SEC-07).` |
| Condition chưa đăng ký | `[route {name}] uses hosting condition '{condition}' which is not registered. Fix: services.AddRouteCondition("{condition}", …) in the module (FG-026).` |
| `PublicEndpoints` khác profile (BC-5) | `[module {module}] lists {template} in PublicEndpoints but route {name} declares profile {profile}. Fix: declare it Public or remove it from PublicEndpoints (SEC-09).` |
| Hai mapper cho một aggregate (BC-4) | `[aggregate {id}] has {n} wire mappers. Fix: register one mapper per aggregate; replace a framework mapper with ConfigureExtensions(e => e.ReplaceWireMapper<TState, TWire>(…)) (API-10).` |
| Hidden member không tồn tại | `[aggregate {id}] hidden member '{path}' does not exist on {TState}. Fix: use C# member names joined by '.' (FG-027).` |
| Field may-stay-default không tồn tại | `[aggregate {id}] field '{path}' does not exist on {message full name}. Fix: use proto field names joined by '.' (FG-027).` |
| `TState` của mapper không nhận state của aggregate | `[aggregate {id}] wire mapper takes {TState} but the aggregate holds {state type}. Fix: AddAggregateWireMapper<{state type}, TWire>(…) (API-10).` |
| `ReplaceWireMapper` đổi message | `[aggregate {id}] ReplaceWireMapper must keep {message full name}; a new payload needs a new aggregate (FG-021).` |
| Mapper không kiểu (Warning, không phải lỗi) | `[aggregate {id}] wire mapper registered without its message type: the catalog has no message for this section and Unity gets no parser. Fix: AddAggregateWireMapper<TState, TWire>(…) (FG-028).` |

`{method}` của dòng trùng là các method chung, nối bằng `,`; `{TState}` là tên kiểu state. Warning được ghi một lần mỗi
section không kiểu, category `GameServer.Startup` (cùng đường với warning của `IStartupCheck`, mục 17); host vẫn chạy.

### Lỗi endpoint (semantic — dòng startup, `EndpointCatalogValidator`)

Mọi endpoint route đã map ↔ catalog, ở **mọi** môi trường; `{label}` = `METHODS /template`. Endpoint không phải route bị bỏ
qua. Template so sau khi chuẩn hoá `/` đầu, phân biệt hoa thường.

| Lỗi | Dòng |
| --- | --- |
| Chưa khai (kể cả endpoint gắn khai báo không ai liệt kê) | `[endpoint {label}] is not declared in the route catalog. Fix: declare it in the module's ModuleDescriptor.Routes (or GameServerBuilder.DeclareRoutes for a host endpoint) and map it from the declaration (FG-026).` |
| Gắn bản sao của khai báo đã liệt kê (cùng tên, khác instance) | `[endpoint {label}] is mapped from a declaration named {name} that is not the one {owner} lists. Fix: map it from the declaration instance listed in ModuleDescriptor.Routes (or GameServerBuilder.DeclareRoutes), not a copy (FG-026).` |
| Map khi condition sai | `[route {name}] is mapped but its condition '{condition}' does not hold. Fix: map it only when the condition holds, or correct the declaration's condition (FG-026).` (dòng duy nhất: route Public có condition của module/platform vẫn là public template, không thêm dòng allowlist) |
| Condition đọc options không hợp lệ | chính dòng lỗi options (`OptionsValidationException.Failures`), sau các dòng endpoint, một lần (không lặp khi `ValidateModuleOptions` đã báo); condition coi là sai. Options chỉ có `Validate()` (không `ValidateOnStart`) cũng làm startup fail |
| Template khác (endpoint gắn khai báo) | `[route {name}] declared at {declared template} but mapped at {mapped template}. Fix: map it with the declaration and no route group prefix, or correct the declaration (FG-026).` |
| Method khác | `[endpoint {label}] maps method {method} but route {name} declares {declared methods}. Fix: declare one route per method or correct the mapping (FG-026).` |
| Profile khác | `[endpoint {label}] has profile {mapped} but route {name} declares {declared}. Fix: use the As*Endpoint helper of the declared profile or correct the declaration (SEC-08).` |
| Operation khác | `[endpoint {label}] runs command '{mapped}' but route {name} declares '{declared}'. Fix: map it with MapPlayerCommand/MapDevCommand/MapGmCommand(declaration, …) (ARC-07).` |
| Permission khác | `[endpoint {label}] requires permission '{mapped}' but route {name} declares '{declared}'. Fix: map it with the declaration (SEC-07).` |
| Khai mà không map | `[route {name}] ({label}, owner {owner}, surface {surface}) is declared but not mapped. Fix: map it in the module's {map method} method or remove the declaration (FG-026).` |

`{map method}` = `MapPlayerApi` (surface `PlayerApi`), `MapGmApi` (`GmApi`), `MapHostEndpoints` (`Host`). "Khai mà không map"
chỉ báo khi owner đã đăng ký và không `ServiceOnly()`, surface của nó được map và condition đúng. Endpoint map bằng chuỗi gõ
sai cho hai dòng (chưa khai + khai mà không map); endpoint gắn khai báo trong `MapGroup` có prefix cho một dòng (template
khác). Profile chỉ được so khi endpoint có đúng một `SecurityProfileMetadata`.

### Kiểm tra trước khi phục vụ (semantic — FR-012)

- `EndpointSetValidationService` (`IHostedLifecycleService`, đăng ký **đầu tiên** trong `AddGameServer`) chạy trong
  `StartingAsync`, trước `GenericWebHostService.StartAsync` (pipeline + Kestrel bind) và trước mọi hosted service khác: dựng
  tập endpoint cuối cùng **một lần** (kể cả endpoint map sau `UseGameServer`, trực tiếp hoặc trong `MapGroup`) và chạy cùng ba
  validator (security, command route, catalog — gồm "khai mà không map"). Lỗi → một `GameServerStartupException` chứa mọi
  dòng, exit 1 qua `RunGameServerAsync`, không port nào được bind; `TestServer` và `WebApplicationFactory` ném cùng exception.
- `UseGameServer` chạy các check không phải endpoint; nó chỉ dựng endpoint (để gộp vào cùng một báo cáo) khi đã có lỗi khác.
  Cấu hình hợp lệ chỉ có lỗi endpoint → báo khi host start (cùng dòng, exit 1, không bind). Dòng `Starting …` (mục 19) được
  ghi sau khi check endpoint đạt.
- Endpoint map muộn nhận đúng các dòng trên (và các dòng security/command sẵn có); không có gì đánh dấu "muộn". Từ chối Dev
  lúc request của slice 013 vẫn giữ.
- Chi phí: validation ≈ 1 ms cho 217 endpoint; mỗi endpoint được build một lần trước khi phục vụ, như slice 013 (đo
  2026-11-03, `EndpointCheckPerformanceTests`, `GAMESERVER_PERF=1`).

### Export (semantic với generator — FR-030, format `gameserver.wire-contract/1`)

`<host> --environment <flavor> --export-wire-contract <file>` (qua `GameServerCommandLine.Parse` + `RunGameServerAsync`;
host phải dùng hai API này): `Build()`, `ModuleRegistry.Validate` (deployment identity, luật module như `--provision`) và
`WireCatalog.Validate()` (lỗi → mỗi dòng một dòng stderr, exit 1, không ghi file), thư mục của file phải tồn tại (không thì
exit 1 nêu tên), ghi `ToExportJson()` (UTF-8 không BOM, LF; ghi vào file tạm `<tên file>.<guid>.wire-contract.tmp` cùng thư mục rồi
move đè lên path, nên path không bao giờ chứa export dở; process bị kill giữa hai bước có thể để lại file tạm đó, xoá được),
dispose, exit 0. **Không bao giờ** `UseGameServer`, hosted
service, store, game config, secret, socket. Bị từ chối (exit 1): thiếu path, dạng `=`, `-export-wire-contract`,
`/export-wire-contract`, switch hai lần, argument tiếp theo bắt đầu bằng `-`, kết hợp với `--provision`, file không ghi được.

| Thuộc tính | Kiểu | Ý nghĩa |
| --- | --- | --- |
| `format` | string | `gameserver.wire-contract/1` |
| `frameworkVersion` | string | `GameServerVersion.Framework` (`0.7.0`) |
| `protobufVersion` | string | informational version của `Google.Protobuf` mà host nạp |
| `routes[]` | object | `name`, `methods[]` (bỏ = mọi method), `template`, `profile`, `surface`, `owner`, `origin` (`framework`/`game`), `kind?` (`command`/`query`, slice 020, mục 26), `operation?`, `permission?`, `condition?`, `serviceOnly?` (chỉ khi true) |
| `sections[]` | object | `id`, `owner`, `origin`, `message?`, `hiddenMembers[]?`, `mayStayDefault[]?` |

Tất định: thuộc tính theo thứ tự trên, indent 2 space, null và mảng rỗng bị bỏ, `routes` theo `name`, `sections` theo `id`
(ordinal); không timestamp, path, máy, user, game id hay environment — hai lần chạy cho cùng bytes. **Versioning:** thêm thuộc
tính là thay đổi minor (reader bỏ qua thuộc tính lạ); đổi nghĩa hay xoá thuộc tính là major mới (`/2`) và reader fail với
major khác.

### Section contract (semantic với Unity — FG-027, FG-028, API-10)

- Một aggregate client-visible có wire mapper = một section `SectionEntry(Id, Owner, Origin, MessageFullName, HiddenMembers,
  MayStayDefaultFields)`. Đăng ký: `services.AddAggregateWireMapper<TState, TWire>(aggregateId, map,
  o => o.Hidden(...).MayStayDefault(...))` — `MessageFullName` = full name proto của `TWire`.
- `Hidden("A.B", …)`: member của state giữ trên server có chủ đích (tên member C# nối bằng `.`, phần tử collection trong suốt);
  `MayStayDefault("a.b", …)`: field proto mà giá trị có nghĩa có thể là default (enum 0; tên field proto nối bằng `.`). Hai danh
  sách sắp ordinal, có trong catalog và export (nguồn của PCR module), được kiểm ở startup (dòng ở trên) và bởi
  `WireConformance` của test kit.
- `AddAggregateWireMapper<TState>(id, Func<TState, IMessage>)` (không kiểu) là `[Obsolete]` (BC-3, giữ qua v0.7.x; CS0618 thành
  lỗi build dưới `TreatWarningsAsErrors`): section không có `message`, Unity không có parser, một Warning lúc start.
- Một mapper mỗi aggregate id: registry giữ mapper **đầu tiên** và báo trùng (BC-4; không còn last-wins). Thay mapper (kể cả của
  framework): `ConfigureExtensions(e => e.ReplaceWireMapper<TState, TWire>(id, map, configure))` — xoá các mapper đăng ký trước
  đó cho id bằng `AddAggregateWireMapper` (instance) rồi đăng ký mapper có kiểu; id chưa có mapper → chỉ đăng ký (không lỗi).
  Mapper đăng ký bằng kiểu hoặc factory không bị xoá và vẫn bị báo trùng. **Mapper thay phải giữ message** (`TWire`) của mapper
  có kiểu mà nó thay: Unity parse section bằng parser của message đó (section framework: parser trong gói), nên đổi message làm
  startup fail (dòng ở trên); payload mới cần aggregate mới. Mapper thay **thừa hưởng member hidden** của mapper có kiểu mà nó
  thay, gộp với `configure` của nó (review r2 m1, slice 020): override quên `o.Hidden(…)` không làm lộ `Ban`/`Deleted`/`Identities`
  của `profile` cho handler query; map member hidden thừa hưởng lên wire → `HiddenMemberOnWire` của conformance check. `TState` của mapper (thay hoặc không) phải nhận được state của
  aggregate (`IsAssignableFrom`), nếu không startup fail thay vì 500 ở mỗi snapshot.
- Client state filter (slice 027 review r1 M2, `GameServer.Platform.Aggregates`): `IClientStateFilter { AggregateId; StateType; object
  Filter(object state) }`, `ClientStateFilter<TState>(aggregateId, Func<TState, TState>)`, đăng ký bằng
  `services.AddClientStateFilter<TState>(aggregateId, sp => filter)`. `ClientStateFilters` (DI, một instance) gom theo aggregate id,
  theo thứ tự đăng ký, ở lần `Apply` đầu; gom không chạy factory nào (filter đăng ký bằng `AddClientStateFilter` tạo hàm của nó ở lần
  dùng đầu, lỗi được giữ), nên factory lỗi chỉ làm hỏng aggregate của nó (review r2 m1). **Startup** (host map player API, sau pha
  config, `ClientStateFilters.Check(registry.Aggregates)`): tạo mọi filter và fail với một dòng cho mỗi filter có id không phải
  aggregate client-visible (`[aggregate {id}] has a client state filter, but no client-visible aggregate has this id, …`), có
  `StateType` khác state của aggregate (`[aggregate {id}] its client state filter filters {T}, but the aggregate's state is {S}. …`),
  hoặc factory ném (`[aggregate {id}] its client state filter could not be created: {Type}: {message}. …`; `GameServerStartupException`
  → các dòng của nó); mỗi dòng kết thúc bằng câu "Fix:". Config / catalog không có (provision, config lỗi đã báo) → không dòng nào;
  pha config đã có lỗi → không tạo filter (chỉ kiểm id và kiểu), để factory đọc catalog hỏng không lặp lại dòng của pha config.
  `ClientStateFilters.None` cho registry / query context dựng ngoài host. `AggregateWireMapperRegistry.ToPayload` áp filter trước
  mapper (constructor mới `(mappers, filters)`; constructor một tham số = không filter), `QueryContext` áp cho state người chơi khác
  (sau `HiddenStateStripper`). Filter nhận sai kiểu state → `InvalidOperationException` nêu aggregate và hai kiểu. Byte lưu trữ không
  đổi. `QueryContextDouble`, `WireConformance.CheckAll` không áp filter.
- `WireConformance.Check`/`CheckModules` chỉ thấy mapper do module đăng ký; override `ReplaceWireMapper` của host chỉ được
  kiểm qua `CheckAll(services)` trên host đã build. Sample dựng từ state type của **aggregate** (không phải `TState` của
  mapper), nên mapper khai trên lớp cơ sở vẫn bị kiểm member chỉ lớp dẫn xuất có; collection/dictionary hai phần tử, perturb
  phần tử đầu và cuối (bắt `.First()`/`.Last()`), enum lấy lần lượt các giá trị khác 0 theo vị trí phần tử, perturbation
  không trùng giá trị cùng member ở phần tử khác (data-model §7.2).
- **FR-055:** slice này không đổi message wire, route player, document hay response GM API nào; payload của section framework
  giữ nguyên từng byte (`WireMapperRegistrationTests`).

### Breaking (slice 014 — so với `v0.6.0`)

| # | Thay đổi | Lộ ra thế nào | Cách chuyển |
| --- | --- | --- | --- |
| BC-1 | mọi endpoint đã map phải có trong catalog (gắn đúng instance khai báo đã liệt kê) và khớp khai báo; endpoint chưa khai, lệch khai báo, hoặc map khi condition sai làm startup fail ở mọi môi trường | exit 1, một dòng mỗi endpoint (method, route, fix) | khai route trong `ModuleDescriptor.Routes` của module (hoặc `GameServerBuilder.DeclareRoutes` cho endpoint của host) và map từ khai báo đó |
| BC-2 | endpoint map sau `UseGameServer` được kiểm trước khi phục vụ: catalog, profile, segment version, trùng, allowlist Public, luật Dev, route command | exit 1, cùng dòng như endpoint trong pipeline; với cấu hình không có lỗi nào khác, lỗi endpoint giờ ném từ `StartAsync`/`RunAsync` chứ không từ `UseGameServer`, và dòng `Starting …` cũng chuyển sang đó | sửa endpoint theo dòng báo, hoặc chuyển nó vào một module |
| BC-4 | hai wire mapper cho một aggregate id làm startup fail (trước: cái sau thắng) | exit 1, dòng nêu aggregate | một mapper mỗi aggregate; thay bằng `ConfigureExtensions(e => e.ReplaceWireMapper<TState, TWire>(…))`, giữ nguyên message (`TWire`) — payload mới cần aggregate mới |
| BC-5 | route liệt kê trong `ModuleDescriptor.PublicEndpoints` mà khai profile khác làm startup fail | exit 1, dòng nêu module, template và route | khai profile `Public` hoặc bỏ khỏi `PublicEndpoints` |

BC-3 (mapper không kiểu `[Obsolete]`): "Section contract" ở trên. BC-6 (`sdk/GameServer.Client` không còn sinh code cho
KestrelDemo): PCR unity-sdk. Bước chuyển đầy đủ: release notes `v0.7.0` (bản nháp
`specs/014-wire-contract/release-notes-draft.md`).

## 21. Game config: kiểm nội dung khi khởi động, catalog, config status, hai version, nén và bundle (slice 015 — FG-018, FG-019, FG-023, FG-024, CFG-01..03, API-03, API-06, ARC-06, ARC-08)

Module khai file config nó đọc, luật nội dung và catalog có kiểu trong `ModuleDescriptor`; framework kiểm mọi thứ ở **khối đầu
tiên** của `UseGameServer` và báo một dòng mỗi lỗi, trước mọi traffic. Đúng với framework v0.7.0 (phát hành / released 2026-11-04).

### Thứ tự một lần start ở chế độ serve (semantic)

1. Loader (`[config] …`). Config không load được → **không** chạy luật, catalog, bundle (all or nothing).
2. Registry (có dòng file bắt buộc), luật của module, rồi catalog — theo thứ tự đăng ký module, thứ tự khai báo, thứ tự luật báo.
3. Dòng kích thước bundle, khi player API được map.
4. Wire catalog, services, deployment, gate, request log (không đổi).
5. Startup check (tạo, did not run, dòng riêng của check).
6. Option của module và endpoint (không đổi, slice 014).

Provision và export không chạy pha này. Một dòng của luật/catalog là error; warning của luật có cùng văn bản, được log một lần
(category `GameServer.Startup`), không fail.

### Loader (semantic — văn bản dòng)

Loader báo **mọi** lỗi trong một `GameServerStartupException` (BC-3; trước: dừng ở lỗi đầu). Mỗi `.json` và manifest được parse một
lần, tên property lặp ở bất kỳ độ sâu nào bị từ chối (BC-2; so không phân biệt hoa thường — `OrdinalIgnoreCase`, như reader của framework — sau khi unescape: `"a"`/`"A"` trong
cùng một object là lỗi). Lỗi parse của
một manifest, hoặc manifest không đọc được, chỉ bỏ danh sách file của manifest đó. File không đọc được (`IOException`,
`UnauthorizedAccessException`) là một dòng, không phải exception. Một mục `files`/`clientVisible` null, rỗng hay chỉ có khoảng
trắng là một dòng mỗi danh sách và bị bỏ qua (không dòng "does not exist" hay "not listed" theo sau). Tên file có ký tự điều khiển
(`char.IsControl`) bị từ chối bằng dòng "is not allowed", ký tự đó in dạng `\uXXXX` (hex hoa); `GameConfigVersions.Compute` ném
`ArgumentException` với tên như vậy.

```text
[config] '{path}' not found. Fix: create config/base/manifest.json with label, files and clientVisible (CFG-01).
[config] '{path}' is not valid JSON: {parser message}. Fix: correct the manifest (CFG-01).
[config] manifest 'label' is empty. Fix: set a label in config/base/manifest.json (CFG-01).
[config] file name '{name}' is not allowed. Fix: use a plain relative file name.
[config] file '{path}' listed in the manifest does not exist. Fix: add the file or remove it from the manifest.
[config] '{path}' is not valid JSON: {parser message}. Fix: correct the file (CFG-01).
[config] clientVisible file '{name}' is not listed in 'files'. Fix: add it to manifest 'files'.
[config] '{path}' has property '{name}' twice at {jsonPath} (line {line}, byte {byte}). Fix: keep one property; the last one used to win silently (CFG-01).
[config] '{path}' has properties '{firstName}' and '{name}' at {jsonPath} (line {line}, byte {byte}), which differ only in case. Fix: keep one property; config is read ignoring case, so the last one used to win silently (CFG-01).
[config] '{path}' cannot be read: {message} Fix: check that the host process can read the file (CFG-01).
[config] '{manifestPath}' lists an empty name in '{files|clientVisible}'. Fix: remove the entry or name a file (CFG-01).
```

`{line}` là dòng (từ 1) của tên lặp, `{byte}` là byte (từ 1) của dấu ngoặc mở tên đó trong dòng (với cặp khác hoa thường: vị trí
của tên thứ hai; `{firstName}` là cách viết đầu tiên trong object).

### Khai báo (semantic với code module — `GameServer.Config`, Core)

| Thành viên `ModuleDescriptor` | Ý nghĩa |
| --- | --- |
| `RequiredConfigFiles` (có sẵn) | file bắt buộc, không luật |
| `ConfigFiles` | `ConfigFileDeclaration.Required(name, rules…)` / `Optional(name, rules…)` |
| `ConfigCatalogs` | `ConfigCatalogDeclaration.Of<T>(c => T.Load(c.Config), files…)` |

Tập file bắt buộc của một module = `RequiredConfigFiles` ∪ `ConfigFiles` bắt buộc ∪ file của catalog mà module không khai
`Optional`. Thiếu một file trong tập đó → dòng registry có sẵn, một lần mỗi (module, file); không luật nào của file đó chạy và
không catalog nào đọc nó được build (không dòng thứ hai):

```text
[module {module}] required config file '{file}' is missing. Fix: add it to config/base/manifest.json 'files' and to config/base (CFG-01).
```

Luật (`ConfigRule(name, check)`) đọc `ConfigContext` (`Json(file)`: một `JsonDocument` mỗi file, parse một lần; `Config`) và báo qua
`ConfigProblems` (`Error`/`Warning` tại `ConfigLocation.WholeFile`, `Row(n)`, `Key(k)`, `Path(jsonPath)`, `InFile(file)`). Luật
viết bằng `ConfigJson` (`TryGetObject`, `TryGetArray`, `RequiredString`, `RequiredInteger`, `OptionalInteger`, `RequireObject`,
`PathOf`) để mọi module dùng cùng câu chữ: `'{property}' is missing`, `'{property}' is null`, `'{property}' must be {a type}, found
{kind}`, `'{property}' must be an integer of at least {min}, found {value}`. "Số nguyên JSON" = `TryGetInt64` (`1.0`, `1e3`, `"5"`
là lỗi). Một luật của game có thể nằm trên file của framework (`resources.json`); mỗi dòng nêu module khai báo. Test kit:
`ConfigDeclarationCheck.Check(config, modules)` cho đúng các dòng của host (`Errors`, `Warnings`, `Passed`, `ThrowIfFailed()`,
`Catalog<T>()`, `AddCatalogsTo(services)`).

### Dòng luật và catalog (semantic — văn bản dòng)

```text
[module {module}] config {file}[ (config/env/{env})]{location}: {problem}. Fix: {fix}
[module {module}] config {file}: rule '{rule}' threw {ExceptionType}: {message}. Fix: report problems through ConfigProblems instead of throwing (FG-018).
[module {module}] catalog {Type}[ ({file}{location})]: {problem}. Fix: {fix}
[module {module}] catalog {Type}: the build threw {ExceptionType}: {message}. Fix: report problems through ConfigProblems instead of throwing (FG-018).
[module {module}] catalog {Type}: the build read optional config file '{file}', which is absent. Fix: build an empty catalog when Config.HasFile("{file}") is false, or declare the file Required (FG-018).
[catalog {Type}] was not built and no other line explains why (framework fault). Fix: report it with this config; the catalog would fail at its first use (FG-018).
[module {module}] catalog {Type}: the build returned no catalog and reported no problem. Fix: return the catalog or report why (FG-018).
[catalog {Type}] is declared by {moduleA} and {moduleB}. Fix: declare it in one module; the other takes it from DI (FG-018).
[catalog {Type}] the registration that replaces the declaration of module {module} could not be resolved: {ExceptionType}: {message}. Fix: correct that registration (host or test), or remove it so the platform builds the declared catalog (FG-018).
```

`{location}` là `""`, `" row {n}"`, `" key '{key}'"` hoặc `" at {jsonPath}"`. `{problem}` và `{fix}` do luật đưa; formatter bỏ một
dấu `.` cuối của mỗi phần nên mỗi dòng kết thúc đúng một lần. Luật của framework (văn bản từng dòng): PCR economy và PCR iap; luật
mẫu: PCR sample-game.

### Catalog và DI (semantic)

| Binding của kiểu T (quyết định sau `Build()`, descriptor non-keyed cuối cùng của T) | Pha config làm gì | DI trả gì |
| --- | --- | --- |
| *Declared*: descriptor do platform đăng ký trong `AddModule` (`TryAdd`) | build một lần khi file có mặt và không có lỗi luật | instance đã build; build hỏng → exception có marker; pha chưa chạy → `InvalidOperationException` hướng dẫn `UseGameServer` hoặc `ConfigDeclarationCheck` |
| *Provided*: host/test đăng ký T (trước **hoặc** sau `AddModule`) | resolve T một lần trong `try` (dòng cat-host khi hỏng) | đăng ký của host |
| Module thứ hai khai cùng T | dòng cat-dup; bỏ qua | của module đầu |

File `Optional` vắng **không** chặn build: build tự quyết catalog rỗng (`c.Config.HasFile(file)`), build đọc
(`c.Json`) một file `Optional` vắng → dòng "the build read optional config file … which is absent" nêu đúng file đã đọc (chỉ khi
exception là lần đọc file vắng đó; build ném vì lý do khác → dòng "the build threw", dù có file vắng). Catalog không build được
(file bắt buộc thiếu hoặc có lỗi luật) không thêm dòng thứ hai; một catalog không build mà không dòng nào giải thích → dòng
"framework fault" (chốt chặn, cả host và kit), nên không catalog khai báo nào lazy. service phụ thuộc nó (outbox consumer, startup
check) không lặp nguyên nhân. Module **không** đăng ký catalog khai báo trong `ConfigureServices` (test kiến trúc
`ConfigCatalogArchitectureTests`); catalog không khai báo vẫn lazy (lỗi của nó lộ ở request đầu tiên).

### Config status (semantic với startup check — `GameServer.Platform.GameConfigStatus`)

`State`: `NotLoaded` (chưa publish; provisioning) → `Loaded` (`Config` = instance mà `IGameConfig` resolve ra, `DeclarationsPassed`
= không có dòng file bắt buộc, luật hay catalog ở lần start này; warning không tính) hoặc `Failed`. `TryGetCatalog<T>(out
catalog)`: catalog khai báo T đã build ở lần start này (bởi khai báo, hoặc đăng ký của host/test); false khi không `Loaded`, T
không phải catalog khai báo, hoặc không build được. Publish một lần bởi pha config, trước các check; không thành viên nào ném.
Unit test của check: `TestGameConfigStatus.NotLoaded()`, `.Failed()`, `.From(report)` (kit).

### Startup check (semantic — văn bản dòng, mục 17)

```text
[{check}] the startup check could not be created: {ExceptionType}: {message}. Fix: register its dependencies; a check that reads config takes GameConfigStatus (FG-023).
[{check}] the startup check did not run: the game config did not load (see the [config] lines). Fix: take GameConfigStatus instead of IGameConfig and skip when it is not Loaded (FG-023).
[{check}] the startup check did not run: catalog {Type} was not built (see the lines above). Fix: take GameConfigStatus and read the catalog with TryGetCatalog (FG-023).
[{check}] the startup check did not run: provision mode does not load the game config. Fix: take GameConfigStatus and skip when it is NotLoaded (FG-023).
[{check}] the startup check failed: {ExceptionType}: {message}
```

Dòng thứ tư là **warning** (chỉ ở provisioning, BC-9); dòng cuối là văn bản có sẵn. Ở provisioning mọi trường hợp "config hay
catalog không có" đều là warning, không bao giờ là error. Check (constructor hoặc `Check`) ném `GameServerStartupException` không marker → các violation của nó, nguyên văn.

### Hai version (semantic — FG-024, FG-019, API-03)

```text
server = label + "+" + hex12(SHA-256("gameserver.config.server/1\n" + "label\n" + label + "\n"
           + for name in sort_ordinal(files):         "file\n" + name + "\n" + len(bytes) + "\n" + bytes
           + "visible\n" + for name in sort_ordinal(clientVisible): name + "\n"))
client = label + "+" + hex12(SHA-256("gameserver.config.client/1\n" + "label\n" + label + "\n"
           + for name in sort_ordinal(clientVisible): "file\n" + name + "\n" + len(bytes) + "\n" + bytes))
```

| Thay đổi | Version server | Version client |
| --- | --- | --- |
| Bytes của file chỉ server | đổi | **giữ** |
| Bytes của file client-visible | đổi | đổi |
| Thêm/bớt file trong `clientVisible` (base hoặc overlay env) | đổi | đổi |
| Label | đổi | đổi |
| Thứ tự hoặc trùng lặp trong danh sách manifest | giữ | giữ |
| Mọi file client-visible | ≠ version client | ≠ version server |

Version server: receipt, `ReceiptView.config_version`, `ICommandContext.ConfigVersion`, response command của GM, `config_version`
của năm message player (nghĩa không đổi), metric `config_version_info`, readiness `configVersion`. Version client: field additive
`client_config_version` (`ErrorEnvelope` 10, `CommandResponse` 9, `SnapshotResponse` 4, `GetConfigResponse` 5, `LoginResponse` 7),
metric `client_config_version_info`, readiness `clientConfigVersion`, khoá cache của SDK (PCR unity-sdk). `IGameConfig.ClientConfigVersion`,
`GameConfigVersions.Compute(label, files, clientVisible)`, `new GameConfig(label, files, clientVisible)`; constructor 4 tham số và
`FileGameConfigLoader.ComputeVersion` là `[Obsolete]` (BC-6).

### Bundle `GetConfig` và kiểm kích thước (semantic — FR-052, FR-053)

Bundle được serialize **một lần** khi khởi động (file client-visible sắp ordinal + version server); mỗi request chỉ serialize phần
đuôi (giờ server, version client), byte giống hệt serialize cả message. Khi config load được và
`GameServer:Hosting:MapPlayerApi=true`, response lớn nhất (đuôi với giờ âm, varint 10 byte) được so với
`GameServer:Limits:ConfigBundleBytes` (giới hạn bytes **chưa nén**); bằng giới hạn thì start được, lớn hơn → (BC-7):

```text
[config] the client-visible bundle needs a GetConfig response of up to {size} bytes ({files} files), over GameServer:Limits:ConfigBundleBytes = {limit}. Fix: raise the limit or remove files from 'clientVisible' (CFG-03, API-06).
```

### Nén (semantic với client và vận hành — FR-050, FR-051)

| Điều kiện | Kết quả |
| --- | --- |
| `GameServer:ConfigCompression=false` (rollback) | bytes và header như trước 015: không `Content-Encoding`, không `Vary` |
| `not_modified`, hoặc body < 1024 B | không nén + `Vary: Accept-Encoding` |
| không có `Accept-Encoding`, `identity`, mọi ứng viên `q=0`, không parse được, chỉ `deflate` | không nén + `Vary` |
| `br` chấp nhận (q > 0, trực tiếp hoặc qua `*`) và q(br) ≥ q(gzip) | Brotli quality **4**, `Content-Encoding: br` |
| còn lại, `gzip` chấp nhận | gzip level **6**, `Content-Encoding: gzip` |
| kết quả nén không nhỏ hơn | không nén + `Vary` |
| encoding không được chọn ở lần thử lúc start (bundle không nén nhỏ hơn được) | không nén; client chỉ chấp nhận encoding đó → `config_compression_skipped_total{reason="probe"}` |
| host này đã có max(1, CPU/4) response đang nén (gate theo host, không theo process) | không nén (body như khi tắt nén, + `Vary`), `config_compression_skipped_total{reason="busy"}` |

Chỉ handler `GetConfig` nén (theo request, buffer từ pool); không có middleware nén của ASP.NET nên không route nào khác (login,
session, GM, health, error) có `Content-Encoding` (BREACH). `Content-Length` = bytes trên dây; body đã giải nén giống hệt body chưa
nén. Body request không bao giờ được giải nén. Đo (2026-11-04, Windows 11, .NET 10.0.14, đường code thật, 200 lần sau 20 warm-up):
bundle 1 MiB gzip 6 p95 ≈ 9 ms tỉ lệ 14,0 %, Brotli 4 p95 ≈ 7,5 ms 14,2 %; mẫu 1,7 KB gzip 28,3 %; bundle 28 KB dạng first consumer
gzip 15,7 %. gzip 9 / Brotli 6 (luật T006) cho p95 ≈ 18,2–18,7 ms, trong 10 % của ngân sách 20 ms (SC-005), nên dùng mức thấp hơn.
Unity Editor và Windows player gửi `Accept-Encoding: deflate, gzip` và tự giải gzip; Android/iOS: PCR unity-sdk.

### Dòng thông tin khi khởi động (vận hành)

Sau dòng `Starting …` (slice 013), một lần, category `GameServer.Startup`, Information:

```text
Config {Label}: version {ConfigVersion}, client version {ClientConfigVersion}, {FileCount} files ({ClientVisibleCount} client-visible, bundle {BundleBytes} B, compression {Compression}), {RuleCount} rules, {CatalogCount} catalogs.
```

`{BundleBytes}` = response lớn nhất (số so với giới hạn); `{Compression}` = `off` (rollback switch) hoặc encoding mà lần thử lúc
start giữ (`br,gzip`, `br`, `gzip`, `none`) và số permit của host, ví dụ `br,gzip, permits 2` (max(1, CPU/4); bundle vượt giới hạn
thì không thử, host không start); khi player API không map: `… client-visible, bundle not served), …`.

### Breaking (slice 015 — so với `v0.6.0`)

| # | Thay đổi | Lộ ra thế nào | Cách chuyển |
| --- | --- | --- | --- |
| BC-1 | Nội dung config được kiểm khi khởi động (luật `resources.json`, `iap.json`, luật mẫu), catalog build trước traffic | exit 1, một dòng mỗi lỗi nêu module, file, row/key/path và fix | sửa file theo dòng báo |
| BC-2 | Property JSON lặp tên trong file config hoặc manifest là lỗi loader; tên chỉ khác hoa thường cũng tính là lặp (config đọc không phân biệt hoa thường) | exit 1, dòng "has property … twice" hoặc "has properties … which differ only in case" | giữ một property |
| BC-3 | `FileGameConfigLoader.Load` báo mọi lỗi trong một exception | nhiều violation hơn, văn bản cũ giữ nguyên | đọc mọi violation |
| BC-4 | SDK khoá cache, `ConfigOutdated`, `ConfigVersionChanged` theo version client khi server gửi | ít `ConfigVersionChanged` hơn (không có khi sửa file chỉ server); một lần tải lại sau deploy | so cache với `ClientConfigVersion` |
| BC-5 | Version server hash thêm tập `clientVisible`: giá trị đổi một lần khi nâng cấp | giá trị mới trong metric và receipt | cập nhật giá trị ghim |
| BC-6 | `IGameConfig.ClientConfigVersion`; constructor 4 tham số và `ComputeVersion` `[Obsolete]` | CS0535, CS0618 (= lỗi build) | thêm member; `new GameConfig(label, files, clientVisible)` hoặc `TestGameConfig` |
| BC-7 | Bundle client-visible lớn hơn `GameServer:Limits:ConfigBundleBytes` làm startup fail (trước: 413 cho mọi client) | exit 1, dòng kích thước bundle | nâng giới hạn hoặc chuyển file thành chỉ server |
| BC-8 | Catalog khai báo do platform đăng ký, không còn trong `ConfigureServices` của module | `InvalidOperationException` khi dựng services chỉ từ `ConfigureServices` | đăng ký instance, hoặc `ConfigDeclarationCheck.Check(config, modules).ThrowIfFailed().AddCatalogsTo(services)` |
| BC-9 | Provisioning không load game config; check cần nó được bỏ qua với warning | dòng `warning:` trên stderr, exit code không đổi | nhận `GameConfigStatus`, bỏ qua khi `NotLoaded` |
| BC-10 | Startup check được tạo từ đăng ký ở mỗi lần start, trong isolation riêng; không phải singleton, không dispose. Check chỉ đăng ký trong container của bên thứ ba (Autofac `ConfigureContainer`) không chạy | không có với check stateless | giữ check stateless, không disposable; đăng ký mọi check trong `IServiceCollection` |

Bước chuyển đầy đủ: release notes `v0.7.0` (bản nháp `specs/015-config/release-notes-draft.md`).

## 22. Giới hạn command, tạo tài khoản và đọc suy giảm (slice 016 — FG-013, FG-015, FG-016, FG-022, FG-029, CMD-03, CMD-06, CMD-07, DAT-04, DAT-09, API-06)

### Bảng giới hạn (semantic với vận hành và code module)

Sáu setting `GameServer:Commands:*` được kiểm khi khởi động (serve, `--provision` và kit), một dòng mỗi giá trị sai (BC-2);
giá trị mặc định đều hợp lệ.

| Giới hạn | Mặc định | Setting hay hằng số | Khoảng | Chi phí khi nâng | Khi vượt |
| --- | --- | --- | --- | --- | --- |
| `GameServer:Commands:ReplayWindowHours` | 24 | setting | 1..168 | receipt giữ lâu hơn (dung lượng `receipts`); retry muộn hơn vẫn replay | ngoài window: command chạy như mới, receipt cũ bị thay (mục 3) |
| `GameServer:Commands:ReceiptRetentionHours` | `ReplayWindowHours` + 1 (25) | setting (slice 019) | `ReplayWindowHours` + 1..8760 | receipt giữ lâu hơn (dung lượng `receipts`) | ngoài khoảng (≤ `ReplayWindowHours` hoặc > 8760, review r1 m1): startup fail; receipt đã relay hết hạn `committedAt` + giá trị này rồi bị xoá |
| `GameServer:Commands:PerPlayerQueueLimit` | 2 | setting | 0..16 | nhiều request chờ hơn mỗi player mỗi instance (bộ nhớ, latency) | 429 `RATE_LIMITED` |
| `GameServer:Commands:ReceiptMaxBytes` | 4096 | setting | 1110..65536, và luật chéo bên dưới | receipt lớn hơn: lưu suốt replay window, đọc ở mỗi replay | `COMMAND_OUTPUT_TOO_LARGE` part `receipt` (HTTP 200, không commit); tạo tài khoản: `INTERNAL` |
| `GameServer:Commands:ResultCompactMaxBytes` | 512 | setting | 64..16384 | result lưu base64url trong receipt và replay byte-identical; cần `ReceiptMaxBytes` lớn hơn | `COMMAND_OUTPUT_TOO_LARGE` part `result` |
| `GameServer:Commands:MaxAggregatesPerGame` | 16 | setting | 1..16 | — (DAT-09 chặn trên 16) | startup fail `[deployment] {n} player aggregates registered (max …)` |
| `CommandDescriptor.MaxTouches` | 4 | hằng số (DAT-09) | — | — | startup fail (command, và `profile` + touches của account initializer) |
| `CommandDescriptor.MaxClaimMarkersLimit` | 2 | hằng số (DAT-04) | — | — | startup fail (khai báo); claim vượt `maxClaimMarkers` đã khai ném lỗi lập trình khi chạy |
| Ngân sách document aggregate (`HardBytes`) | 64 KiB (cảnh báo 32 KiB) | khai theo aggregate | — | document lớn hơn mỗi lần đọc/ghi | `AGGREGATE_TOO_LARGE` (HTTP 200, không commit) |
| Body request player | 64 KiB | `GameServer:Limits:PlayerBodyBytes` (mục 1) | — | request lớn hơn | 413 `PAYLOAD_TOO_LARGE` |

**Luật chéo (slice 019, FG-040):** `⌈4·ResultCompactMaxBytes/3⌉ + 1024 ≤ ReceiptMaxBytes` (result lớn nhất phải vừa receipt của
chính nó). Result lưu base64url không padding: không ký tự nào bị JSON escape, nên độ dài lưu đúng bằng `⌈4R/3⌉` (base64 chuẩn
trước đây có `+`/`/` bị escape thành 6 byte, luật cũ không tính). 1024 (`ReceiptOverheadBytes`) = mọi field khác của receipt lúc
commit với outbox rỗng; outbox đo thêm bằng kit. Cận dưới của `ReceiptMaxBytes` suy ra từ luật này với result nhỏ nhất (64):
`⌈4·64/3⌉ + 1024 = 1110` (hằng `CommandSettings.MinReceiptMaxBytes`; 1112 trước slice 019). Giá trị dưới 1110 nhận dòng khoảng
(`allowed 1110..65536`) và dòng luật chéo. `MaxAggregatesPerGame` ngoài khoảng chỉ nhận dòng khoảng; số aggregate khi đó được so với 16.

Quy tắc so sánh là "lớn hơn": đúng bằng giới hạn thì commit. Không commit thì không có receipt, nên retry cùng request id chạy lại
và nhận cùng mã.

**Setting aggregate (slice 026, section `GameServer:Aggregates`, kiểm khi khởi động như trên):**

| Setting | Mặc định | Khoảng | Ý nghĩa |
| --- | --- | --- | --- |
| `GameServer:Aggregates:WriteBackUpgrades` | `true` | bool | write-back khi chạm (mục 6) |
| `GameServer:Aggregates:Maintenance:PageSize` | 500 | 1..5000 | key mỗi `GetManyAsync` của census và upgrade |
| `GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond` | 100 | 1..10000 | document upgrade bắt đầu mỗi giây (traffic thật dùng chung store); `PageSize / giá trị` ≤ 30 s |
| `GameServer:Aggregates:Maintenance:MaxCensusDocumentsPerSecond` | 1000 | 1..10000 | document census và upgrade (sau `v0.8.1`) đọc mỗi giây (review r1 m6); `PageSize / giá trị` ≤ 30 s |

### Ví dụ: bao nhiêu ledger entry vừa một receipt (đo, slice 016 T072)

> Số đo của `v0.7.0`: entry kind `ledger` cũ (payload có `playerId`, `actorId`, field null). Từ slice 019 mỗi delta là một entry
> `analytics` nhỏ hơn (không player/actor trùng, field rỗng không ghi) và receipt không còn `receiptId`/`gameId`/`environmentId`/
> `committedAt`, nên cùng giới hạn vừa nhiều entry hơn; đo lại cho command của game bằng `CheckCommit` của kit. Giới hạn chỉ áp
> lúc commit: sau relay outbox bị bỏ khỏi receipt.

Đo bằng `ReceiptBuilder` (qua `CommandContextDouble.ForAccountInitializer` + `CheckAccountCreation`, cùng builder với runner) với
receipt tạo tài khoản của sample: initializer cấp gold (`EconomyOperations.Grant`, ledger source `account_init`) lặp *n* lần,
player id thật 28 ký tự, correlation id và request id UUID, game `sample`, môi trường `local`, config
`sample-1+53ca1d498d7a`, ngày 2026-11-04:

| Ledger entry | Byte receipt |
| --- | --- |
| 1 (`sample.starting_gold`, 100 gold) | 1068 |
| 2 | 1345 |
| 11 | 3841 |
| 12 | 4120 |
| 55 | 16117 |
| 56 | 16396 |

Tức là base ≈ 791 B + khoảng 277–279 B mỗi entry (số chữ số của `balanceAfter` tăng dần). Ở mặc định 4096 vừa **11** entry (12 thì
vượt); ở 16384 vừa **55** (56 thì vượt). Game đầu tiên đo được base ≈ 894 B, entry ≈ 278 B cho `battle.end` (receipt command có
thêm result và body hash), cùng kết quả khoảng 11 / 55. Command nhiều outbox hơn: nâng `ReceiptMaxBytes` và kiểm bằng
`CheckCommit(outcome, encodeResult)` của kit (consumer guide §13.4).

### Metric (vận hành)

| Metric | Nhãn | Ý nghĩa |
| --- | --- | --- |
| `command_output_too_large_total` | `operation`, `part` | một lần mỗi command bị từ chối vì result/receipt (kể cả `identity.create_account`, part `receipt`) |
| `account_creations_total` | `result` = `created` \| `failed` | tài khoản tạo qua login |
| `account_initializer_failures_total` | `initializer`, `result` = `rejected` \| `threw` \| `rule` | initializer làm hỏng việc tạo; luật không thuộc riêng initializer nào (kích thước receipt) dùng `initializer="*"` |
| `aggregate_read_failures_total` | `aggregateId`, `reason` | mỗi lần đọc aggregate hỏng (`version_ahead`, `unreadable` …); cảnh báo trong deploy (mục 6) |

`command_results_total{code}` và `http_errors_total{code}` có thêm ba mã mới, không đổi gì khác.

### Dòng log (semantic — văn bản dòng, errors-and-report-lines §2)

```text
Command {Operation} refused with COMMAND_OUTPUT_TOO_LARGE: {Part} is {Bytes} bytes, limit {Limit}. Fix: return less or raise GameServer:Commands:{SettingName} (PCR platform §22).
Account {PlayerId} created: {InitializerCount} initializers, receipt {ReceiptId}.
Account creation of player {PlayerId} failed: initializer {Initializer} (module {Module}) returned {Code}. Nothing was created; the next login retries.
Account creation of player {PlayerId} failed: initializer {Initializer} (module {Module}) threw {ExceptionType}. Nothing was created; the next login retries.
Account creation of player {PlayerId} failed: {RuleLine} Nothing was created; the next login retries.
Aggregate {AggregateId} of player {PlayerId} is unavailable: version_ahead (stored schemaVersion {Stored}, code {Code}). Deploy code that reads it before writing it (PCR platform §6).
Aggregate {AggregateId} of player {PlayerId} is unavailable: {Reason} ({ExceptionType}).
```

Category lần lượt `GameServer.Commands` (Error), `GameServer.Accounts` (Information / Error), `GameServer.Aggregates` (Warning /
Error). Không dòng nào chứa nội dung state hay message exception của code game. Tạo tài khoản lỗi chỉ có **một** dòng (dòng
`GameServer.Accounts`, mang nguyên nhân): exception được đánh dấu "đã báo" như read failure, nên error middleware không ghi thêm
`Request failed with …`; request log vẫn ghi `INTERNAL` (slice 016 T082). Lỗi store của transaction tạo tài khoản (mơ hồ, hết
hạn, thất bại) vẫn đi đường cũ: không có dòng `GameServer.Accounts`, error middleware ghi
`Request failed with INTERNAL: Login transaction failed for player {id}.` (hoặc trả mã retryable, BC-10).

`{RuleLine}` của receipt và của aggregate quá lớn khi tạo tài khoản (cũng là dòng `CheckAccountCreation()` của kit; dòng aggregate
từ T082 vòng 2, trước đó dùng văn bản của runner "rejects the command with AGGREGATE_TOO_LARGE"):

```text
Command 'identity.create_account (initializer {names})' receipt would be {Bytes} bytes; ReceiptMaxBytes is {Limit}: the account writer refuses the creation and the login answers INTERNAL. Fix: fewer outbox entries (analytics events, audit) or raise GameServer:Commands:ReceiptMaxBytes.
Command 'identity.create_account (initializer {name})' would store aggregate '{AggregateId}' as {Bytes} bytes; its HardBytes is {HardBytes}: the account writer refuses the creation and the login answers INTERNAL. Fix: keep the state smaller or split it into another aggregate.
```

`account_creations_total{result="failed"}` đếm mọi lần tạo tài khoản không thành: initializer lỗi, lỗi store của transaction tạo,
anchor đã mất (`AggregateAnchorMissingException`) và aggregate của initializer không đọc được (FG-029).

### Dòng startup (semantic — văn bản dòng)

Sau dòng command, theo thứ tự: khối account initializer, rồi khối command settings:

```text
[module {m}] account initializer '{name}' touches 'profile'. Fix: remove it; the framework writes the profile of a new account.
[deployment] account creation touches {count} aggregates (profile + {list} from initializers {names}); max is 4. Fix: move state into fewer aggregates or seed it in a later command (DAT-09).
[deployment] account initializers reserve {sum} claim markers ({name}: {n}, …); max is 2. Fix: reserve fewer claims (DAT-04).
[deployment] GameServer:Commands:ReplayWindowHours is {v}; allowed 1..168 (CMD-07).
[deployment] GameServer:Commands:PerPlayerQueueLimit is {v}; allowed 0..16 (CMD-06).
[deployment] GameServer:Commands:ReceiptMaxBytes is {v}; allowed 1110..65536 (CMD-03).
[deployment] GameServer:Commands:ResultCompactMaxBytes is {v}; allowed 64..16384 (CMD-03).
[deployment] GameServer:Commands:ReceiptRetentionHours is {v}; allowed {w+1}..8760: a receipt must outlive the replay window by a margin for clock skew between instances, and it is no history (FR-001). Fix: set it in that range or leave it unset (ReplayWindowHours + 1).
[deployment] GameServer:Commands:ResultCompactMaxBytes {r} needs {need} receipt bytes (base64url + 1024) but ReceiptMaxBytes is {v}. Fix: raise ReceiptMaxBytes or lower ResultCompactMaxBytes.
[deployment] GameServer:Commands:MaxAggregatesPerGame is {v}; allowed 1..16 (DAT-09).
```

Tên initializer: các đoạn chữ thường nối bằng dấu chấm (`^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$`), bắt đầu bằng đoạn đầu của tên
module và dấu chấm (`sample.game` → `sample.starting_gold`); sai thì dòng `[module {m}] account initializer '{name}' has an
invalid name. Fix: use '{prefix}<name>' in lowercase.` (slice 016 T082). Các dòng initializer khác (tên sai, trùng, aggregate lạ, khai hai lần, claim ngoài 0..2, command trùng operation
`identity.create_account`): `specs/016-login-command/contracts/errors-and-report-lines.md` §4.1.

### Breaking (slice 016 — so với `v0.6.0`)

| # | Thay đổi | Lộ ra thế nào | Cách chuyển |
| --- | --- | --- | --- |
| BC-1 | Result/receipt vượt giới hạn là từ chối nghiệp vụ `COMMAND_OUTPUT_TOO_LARGE` (HTTP 200, không commit) thay vì 500 `INTERNAL` | response 200 mã 23 với `details`; dòng Error `Command … refused with …`; `command_output_too_large_total` | coi là lỗi thiết kế command; nâng giới hạn hoặc trả ít hơn |
| BC-2 | `GameServer:Commands:*` được kiểm khoảng khi khởi động; `MaxAggregatesPerGame` > 16 bị từ chối | exit 1, một dòng `[deployment] GameServer:Commands:…` mỗi giá trị | dùng giá trị trong khoảng |
| BC-3 | Snapshot và login có thể thiếu section không đọc được, liệt kê trong `unavailable_sections` (mục 4) | HTTP 200, section vắng mặt | đọc danh sách unavailable, hiện trạng thái phục hồi được |
| BC-4 | Command/replay chạm aggregate hỏng trả `AGGREGATE_VERSION_AHEAD` (503) hoặc `AGGREGATE_UNREADABLE` (500) thay vì `INTERNAL`; `profile` hỏng làm login và request xác thực fail với mã đó | error envelope mã 24/25, `details` `aggregate` | khớp mã mới; giữ luật deploy mục 6 |
| BC-5 | `AggregateDocumentSerializer.Load` và `PlayerSnapshotReader.Read*` ném `GameServerException` mã 24/25 thay vì `INTERNAL`, `JsonException`, `InvalidOperationException`, `FormatException`, `OverflowException`; `state` thiếu/`null`/không phải object giờ là `AGGREGATE_UNREADABLE` (trước đọc như state mặc định). Thêm `TryLoad`, `ReadAvailableAsync`, `ReadAllAvailableAsync` | kiểu exception khác lúc chạy | catch `GameServerException` hoặc dùng member suy giảm |
| BC-6 | Login đầu tiên chạy mọi account initializer trong transaction tạo tài khoản | section seed ở `rev = 1`, một receipt `identity.create_account` khi có hiệu ứng | assert state đã seed |
| BC-7 | `LoginResult.IsNewPlayer`, `LoginResult.Unavailable`; tham số tuỳ chọn `correlationId` cuối của `LoginCompletion.CompleteAsync`, `GuestLoginService.LoginAsync`, `ProviderLoginService.LoginAsync`; `LoginCompletion` nhận `IAccountWriter` | không lỗi compile; binary build trên chữ ký cũ phải build lại | đọc giá trị mới khi cần |
| BC-8 | SDK: section không đọc được giữ bản tốt cuối và bị đánh dấu; `AGGREGATE_VERSION_AHEAD` được SDK retry | `Sections.IsUnavailable(id)`, event `AvailabilityChanged` | đọc tập unavailable |
| BC-9 | Khai báo account initializer được kiểm khi khởi động | exit 1, dòng `[module …] account initializer …` / `[deployment] account creation …` | sửa khai báo |
| BC-10 | Login có transaction mơ hồ, hết hạn hoặc thua mọi vòng race trả `COMMIT_UNKNOWN_RETRY` (503) / `CONCURRENT_UPDATE` (409) thay vì 500 | error envelope retryable | xử lý như mã retryable |
| BC-11 | `CommandResponse.details` (field 11) và `details` của GM command mang `details` của mọi từ chối HTTP 200, kể cả mã module | `details` có giá trị của `Reject(code, details)` | giữ details an toàn để hiện |
| BC-12 | Constructor public của `CommandRunner` nhận `ILoggerFactory loggers` thay cho `ILogger<CommandRunner> logger` (tham số cuối) | code tự `new CommandRunner(…)` (test, host riêng): `CS1503` ở tham số cuối; tạo qua DI thì không đổi gì | truyền `ILoggerFactory` (ví dụ `NullLoggerFactory.Instance` hoặc factory của host) |

Bước chuyển đầy đủ: release notes `v0.7.0` (bản nháp `specs/016-login-command/release-notes-draft.md`).

## 23. Hợp đồng GM API (slice 017 — GM-1; FR-001..FR-055, API-04, SEC-07..09, OBS-03, CI-01)

Bối cảnh: GM-1 của track GM tool (console GM chung do owner xây, GM-1..GM-4; thiết kế
`AgentMemories/features/gm-tool/01_design.md` §19). Chỉ hợp đồng backend: không đổi cookie, CORS, SSO, hosting, proto,
Couchbase hay Unity; JSON GM chỉ thêm member. Chi tiết document, route và câu trả lời: PCR gm mục "GM document và hợp đồng
console".

### GM document trong mọi môi trường (semantic với console và CI của game)

- `GameServerBuilder` gọi `GmOpenApi.Add` và đăng ký singleton public `GmCatalogDocument` (`GameServer.Platform.Web.OpenApi`)
  ở **mọi môi trường** (trước: chỉ development tools). Document sinh **lười** lần đầu dùng (catalog route hoặc kit), qua
  `IOpenApiDocumentProvider` keyed `"gm"` (không cần request), giữ cả process; host start không đổi.
- `GmCatalogDocument.GetAsync(CancellationToken)` → `GmCatalogBytes(ReadOnlyMemory<byte> Bytes, string ETag)`: JSON OpenAPI 3.1
  viết lại thụt lề, LF, một newline cuối, UTF-8 không BOM; `ETag` = `"` + 32 hex đầu SHA-256 + `"`. Nhiều lời gọi đầu dùng
  chung một lần sinh; lần sinh lỗi được giữ `FailureHold` (30 s, đồng hồ `IClock`) rồi mới sinh lại (lỗi xác định không tốn một
  lần sinh mỗi request). Một dòng Information category `GameServer.Gm.Catalog` mỗi lần sinh.
- Transformer (nội bộ, đăng ký bởi `GmOpenApi.Add`): operation (`operationId` = tên route, tag = area, path/header/query
  parameter, `x-gm-kind`, `x-gm-operation`, `x-gm-target`, `x-gm-confirm`, `x-gm-paged`), schema (DataAnnotations, `required`
  thật của request body, luật `reason`, `x-gm-options`), document (`info` cố định, **không `servers`**, danh sách tag từ
  operation). Enum mô tả bằng chuỗi camelCase: schema transformer viết `type: string` + `enum` = chuỗi `GameServerJson.Options`
  ghi ra; HTTP JSON options của host **không** đổi (review r1 m1).
- Route `platform.gm_openapi` (`/gm/v1/openapi/{documentName}.json`, Public, condition `development_tools`) **không đổi**,
  trả cùng document.

### Câu trả lời lỗi `errors` (semantic — API-04, FR-022, FR-026)

- Core: `GameServerException.Errors` (`IReadOnlyDictionary<string, IReadOnlyList<string>>?`, init) — lỗi theo field của body
  JSON không hợp lệ; message phải an toàn để hiện.
- `ErrorResponseWriter.WriteAsync(context, code, retryAfterMs, details, errors)` (tham số tuỳ chọn cuối mới) ghi `errors` vào
  Problem Details sau `details`: object JSON path → mảng message, khoá thứ tự ordinal. Envelope Protobuf (`ErrorEnvelope`)
  **không đổi** (bỏ qua `errors`). `ExceptionMiddleware` chuyền `ex.Errors`.
- `MapGmCommand` (mọi overload) kiểm body trước `toDomain`, target validator và runner; `GmHttp.ReadJsonAsync<T>` kiểm
  annotation (không có luật `reason`). Hỏng → `GameServerException(BAD_REQUEST, "Body validation failed: <keys>.") { Errors }`:
  400, đếm `http_errors_total{code="BAD_REQUEST"}`, một dòng Information `Request rejected with BAD_REQUEST: Body validation
  failed: <keys>.`. Body không annotation xử lý như trước. Luật `reason` của command: 1..500 ký tự, không chỉ khoảng trắng,
  message `reason is required (1..500 characters, not only white space).`.

### Presentation API (semantic với code module — `GameServer.Platform.Web.Endpoints`, chỉ metadata)

| API | Tác dụng trong document |
| --- | --- |
| `WithGmConfirm(GmConfirm.Simple \| Typed)` | `x-gm-confirm` của mutation |
| `ProducesGmPage<T>()` (trên `RouteHandlerBuilder`) | `Produces<GmPage<T>>`, `pageSize` (bắt buộc, 1..200), `cursor`, `x-gm-paged: true` |
| `WithGmQueryParameter(name, required, maxLength, minLength)` | query parameter handler đọc tay |
| `WithGmRequestId()` | header `X-Request-Id` bắt buộc (mutation ngoài `MapGmCommand`) |
| `[GmOptions("<route>")]` (property hoặc tham số) | `x-gm-options`; kiểm lúc khởi động |
| `GmOption(Value, Label)`, `GmOptionList(Items)` | câu trả lời của option route |
| `GmConfirmMetadata`, `GmPagedMetadata`, `GmQueryParameterMetadata`, `GmRequestIdMetadata` | metadata đọc bởi transformer |

`MapGmCommand` tự thêm `Accepts<TBody>("application/json")` và `GmRequestIdMetadata`. `Accepts` **không chỉ là metadata**:
routing gửi request có Content-Type không khớp tới endpoint 415 của nó (không có profile); `ProfileEnforcementMiddleware` trả
415 `UNSUPPORTED_MEDIA_TYPE` cho endpoint đó (như với 405), không phải 403 (review 017 M1). Core và business project không phụ
thuộc API này (ARC-01).

**Giới hạn đã biết (quyết định chờ owner, review 017 M4):** server kiểm body tới độ sâu 3 (body → object lồng → object lồng
của nó) và không kiểm phần tử của body là mảng ở gốc; document vẫn hiện keyword của attribute `[property: …]` trên type sâu hơn
(generator tự sinh) mà server không kiểm. Giữ body GM ≤ 3 cấp và gốc là object.

**Luật có mặt** (review r1 m3, r2 M1, BC-9): value type không nullable của body GM (có hay không `[Required]`) được đọc từ JSON
(có setter hoặc tham số constructor) và tham số không có giá trị mặc định là bắt buộc — document liệt kê trong `required`, server
từ chối khi vắng (`The <name> field is required.`); nullable, tham số có mặc định (không `[Required]`) hoặc member tính toán chỉ-get = tuỳ chọn; `[Required]` tường minh
trên value type luôn kiểm có mặt. `[RegularExpression("p")]`
được viết `pattern: "^(?:p)?$"` (khớp toàn bộ, `""` qua — như .NET).

**Content-Type sai** (`text/plain`, form) trên mọi GM command/action có `Accepts`: 415 `UNSUPPORTED_MEDIA_TYPE`.

### Dòng startup `[GmOptions]` (semantic — văn bản dòng, FR-045)

Chạy cùng endpoint check (mục 20; lần trước khi phục vụ và đường lỗi của `UseGameServer`), một dòng mỗi (endpoint, property),
nhập vào báo cáo startup chung:

`[endpoint <METHOD> <template>] body <Type> property '<jsonPath>' names option route '<name>', which is not a GM GET route of this host. Fix: declare the route (RouteDeclaration.Get(..., RouteSurface.GmApi)) or correct the name in [GmOptions] (FR-045).`

Route hợp lệ: có trong catalog, method `GET`, surface `GmApi`, không thuộc module service-only, condition (nếu có) giữ trên
host. Property trong list object được ghi `items[].pick`.

### Test kit (semantic với test của game — CI-01)

`GmOpenApiSnapshot` (`GameServer.TestKit`): `GetDocumentAsync(IServiceProvider)`, `WriteAsync(IServiceProvider, path)`,
`DiffAsync(IServiceProvider, path)` và overload `TestHost` của `WriteAsync`/`DiffAsync`. Diff bỏ qua kiểu xuống dòng; khác → dòng
khác đầu tiên (`GM OpenAPI document differs from <path> at line <n>:` + hai dòng, cắt 200 ký tự, `(end of file)`); thiếu file →
message. Chỉ dùng API public (`GmCatalogDocument`): allow-list nội bộ của kit không đổi.

### Breaking (slice 017 — so với `v0.7.0`)

| # | Thay đổi | Ai bị ảnh hưởng | Lộ ra thế nào | Cách chuyển |
| --- | --- | --- | --- | --- |
| BC-1 | Hình dạng GM document: `operationId`, tag = area, body/path/header của command, `required` thật, `x-gm-*`, không `servers` | tool sinh client hoặc diff `docs/api/gm-openapi.json` | diff file commit; tên client sinh theo tag/operation id đổi | sinh lại và commit; codegen theo path không ảnh hưởng |
| BC-2 | Problem Details của `BAD_REQUEST` do luật body (và `reason`) có thêm `errors` | client GM từ chối member lạ (chưa thấy) | member mới | bỏ qua hoặc hiện |
| BC-3 | Body GM có DataAnnotations được kiểm trước `toDomain` (`MapGmCommand`, `GmHttp.ReadJsonAsync`) | game có body GM **đã** gắn annotation cho mục đích khác | 400 có `errors` nơi trước chạy | bỏ annotation hoặc chấp nhận luật |
| BC-4 | `GmMeResponse` (`/me`, login local) thêm `frameworkVersion`, `gameVersion` | chính sách lộ version; client assert đủ member | hai member mới | không (thêm member) |
| BC-5 | Bốn route mới: `gm.auth_methods` (Public), `gm.console_catalog`, `economy.resource_options`, `identity.ban_scopes` | test/tool ghim danh sách route; route game trùng template | test ghim fail; trùng template fail startup | thêm tên; đổi route game |
| BC-6 | Dịch vụ OpenAPI đăng ký ở mọi môi trường | host đã thay/xoá chúng (chưa thấy) | `IOpenApiDocumentProvider` có ngoài Development/Test | không |
| BC-7 | `GameServerException.Errors` (init) | không ở compile time | — | — |
| BC-8 | `[GmOptions]` trỏ route không phải GM GET → startup fail | chỉ code mới | một dòng startup | sửa tên hoặc khai route |
| BC-9 | Mọi value type không nullable của body GM, không có giá trị mặc định, là bắt buộc: vắng → 400 `BAD_REQUEST` có `errors` (trước: đọc thành mặc định `0`/`false`); document liệt kê trong `required` | body GM của game có member value type (`int`, `long`, `bool`, enum) mà client có thể bỏ | 400 có `errors` nơi trước chạy | khai nullable (`int?`) hoặc cho tham số constructor giá trị mặc định (`int Weight = 3`) để giữ tuỳ chọn |

Bước chuyển đầy đủ: bản nháp release notes `specs/017-gm-api-contract/release-notes-draft.md`.

## 24. GM console: hosting và shell (slice 018 — GM-2; FR-040..FR-099, SEC-04/05/06/11/12, CI-01, PCR-01)

Bối cảnh: GM-2 của track GM tool. Phía server (cookie `__Host-`, CORS, SSO quay về console, `/gm/v1/ui` chỉ Dev/Test): PCR
gm (mục "Xác thực và phạm vi", "Cấu hình", "Console hosting") và mục 14. Mục này là phía console: npm workspace
`gm-console/` ở gốc repository (`framework/gm-console/` nhìn từ submodule của game), ngoài solution .NET.

### Workspace (semantic với game — GM-4)

| Thành phần | Hợp đồng |
| --- | --- |
| `gm-console/package.json` | `@gameserver/gm-console-workspace`, private, workspaces `packages/*` và `app`, `engines.node >=22.20.0`, script bên dưới; `package-lock.json` lockfileVersion 3 được commit |
| `.npmrc` / `.nvmrc` | `engine-strict=true`, `save-exact=true`, `@gameserver:registry=https://registry.invalid/` (scope `@gameserver` không bao giờ lấy từ registry: chống dependency confusion, review T068 M2) / `22.20.0` |
| `packages/shell` | `@gameserver/gm-shell`, private, **source TypeScript** qua `exports` (`.` → `./src/index.ts`, `./package.json`), không bước build, không `dist/`; thư viện runtime (React, React DOM, Mantine core/hooks, TanStack Query, React Router, openapi-fetch) là `peerDependencies` version chính xác; không import từ `app/` hay ra ngoài package |
| `app` | `@gameserver/gm-console-default`: Vite app, `src/main.tsx` = `createGmConsole()`, không gì riêng của game; `dependencies` = peer của shell + shell |
| `deploy/`, `e2e/`, `scripts/` | header static host, smoke trình duyệt, `gen-api.mjs` / `check-dist.mjs` |

- `version` của root, shell và app = `GameServerFrameworkVersion` (0.7.0), test
  `VersionTests.The_gm_console_packages_carry_the_declared_version`; bump cùng `Directory.Build.props` và package Unity.
  Version của shell là framework version "built for" của console.
- Mọi giá trị trong `dependencies`, `devDependencies`, `peerDependencies`, `overrides` là version chính xác `MAJOR.MINOR.PATCH`
  (không prerelease, không `*`; `GmConsoleWorkspaceTests`); dependency `@gameserver/gm-shell` của app = framework version, lockfile
  link `node_modules/@gameserver/gm-shell` → `packages/shell` (`link: true`), version root/`app`/`packages/shell` trong lockfile =
  framework version, và dòng registry của `.npmrc` (`GmConsoleWorkspaceTests.WorkspaceLinkFailures`); bump: mọi `version`, dependency
  shell của app, rồi `npm install` trong `gm-console`; không file `node_modules/` hay `dist/` nào được track; không `.csproj`/`.props`/`.targets` nào gọi
  `npm`/`npx`/`node` — `dotnet build` và `dotnet test` không cần Node (FR-046); shell chỉ import source của chính nó.
- Quy tắc version (FR-043): bản stable mới nhất đã phát hành ≥ 14 ngày, chạy được trên Node 22.20 (`engine-strict`), thoả peer
  của các bản khác. Bảng chọn ngày 2026-11-06 (tasks T025): React/React DOM 19.3.1, `@mantine/core`/`hooks` 9.7.3,
  `@tanstack/react-query` 5.104.5, `react-router` 7.18.4, `openapi-fetch` 0.17.0, `openapi-typescript` 7.13.0, TypeScript 5.9.3,
  Vite 8.3.5, `@vitejs/plugin-react` 6.1.2, Vitest 5.0.5, jsdom 29.1.1, Testing Library (react 16.3.3, dom 10.4.2, user-event
  14.6.8, jest-dom 7.0.1), ESLint 10.13.0 + `@eslint/js` 10.0.1 + `typescript-eslint` 8.72.0 + `eslint-plugin-react-hooks` 7.1.1,
  `globals` 17.13.0, `playwright-core` 1.64.1, `postcss` 8.5.31 + `postcss-preset-mantine` 1.18.0, `@types/react(-dom)` 19.3.0,
  `@types/node` 22.20.5. Không mới hơn vì: TypeScript 6/7 ngoài peer của `typescript-eslint` (`<6.1.0`) và
  `openapi-typescript` (`^5.x`); React Router 8 và jsdom 30 cần Node ≥ 22.22.
- npm 10.9.3: root có `"overrides": { "vitest": "5.0.5" }` — thiếu nó `npm install` lỗi `Cannot read properties of null
  (reading 'edgesOut')` (lỗi peer-set của Arborist qua chuỗi peer tuỳ chọn của vite `@vitejs/devtools` → `vitest@*`). Root
  workspace của game có Vitest cạnh Vite 8 cần cùng override.
- Game (GM-4, đã thử ở V9): root `package.json` của game với workspaces `["gm-console", "framework/gm-console/packages/shell"]`;
  peer của shell được cài tự động và hoist một bản; tiêu thụ **cả** thư mục `framework/gm-console` (tsconfig của shell extends
  `../../tsconfig.base.json`); app của game tự `define` `__GM_BUILT_FOR__`; root của game cần `.npmrc` riêng với
  `@gameserver:registry=https://registry.invalid/` (npm chỉ đọc `.npmrc` của root workspace đang chạy).

### Script (semantic với CI — CI-01)

| Script | Làm gì |
| --- | --- |
| `gen:api` | `node scripts/gen-api.mjs`: CLI `openapi-typescript` trên `../docs/api/gm-openapi.json` → `packages/shell/src/generated/gm-api.d.ts` (LF, không timestamp; output xác định — V12) |
| `check:api` | sinh lại và so với file trên đĩa (khác → ghi lại, exit 1 nêu tên file), rồi `git diff --exit-code` trên file đó |
| `lint` | `eslint --max-warnings 0 .` |
| `typecheck` | `tsc` cho shell (`tsconfig.json`, `tsconfig.test.json`), app, công cụ (`tsconfig.tools.json`) |
| `test` | Vitest: shell (jsdom), `tooling` (node: luật lint trên fixture, `eslint.rules.test.ts`) và `deploy` (node) |
| `build` | `vite build` của `app` |
| `check:dist` | `node scripts/check-dist.mjs app/dist` |
| `verify` | `check:api`, `lint`, `typecheck`, `test`, `build`, `check:dist` theo thứ tự |
| `dev` / `preview` | Vite dev / preview trên `localhost:5173` (strict port) |
| `e2e` | smoke trình duyệt (`e2e/vitest.e2e.config.ts`), cần host run-local đang chạy |

Lint (FR-048; luật dùng chung trong `gm-console/eslint.rules.js`, có test fixture) báo lỗi ở mọi file: `dangerouslySetInnerHTML`,
`srcDoc`/`srcdoc`, `innerHTML`, `outerHTML`, `insertAdjacentHTML`, `document.write`/`writeln`, `document.cookie`, `eval`, implied eval,
`new Function`, `localStorage`, `sessionStorage`, `indexedDB` (cả qua `window`/`globalThis`/`self` và truy cập computed như
`w['indexedDB']`); luật React hooks, `typescript-eslint` recommended-type-checked. **Ranh giới GM-2 (D10)** trong source shell
(không tính test): mọi dùng member `POST`/`PUT`/`DELETE`/`PATCH`/`request` (gọi, `.call`, gán), destructure chúng
(`const { POST } = api`), gọi qua member computed không literal (`api[m](…)`), `method: 'post'` hoặc template, và `fetch` thô
(`fetch`, `window/globalThis/self.fetch`) ngoài `api/client.ts`, `config/loadConfig.ts`, `session/SessionProvider.tsx`; trong
`session/` chỉ `.POST('/gm/v1/auth/login' | '/gm/v1/auth/logout', …)` với path literal. Chuỗi CI của game: snapshot GM document (`GmOpenApiSnapshot.DiffAsync`, mục 23) → `npm ci` →
`npm run verify`.

### Shell (semantic với console)

- API công khai GM-2: `createGmConsole(options?: { root?: HTMLElement })` và type `GmConsoleConfig`, `GmBuiltFor`, `GmMe`,
  `GmProblem`. Registry trang (`GmConsoleRegistry`, `GmPageDef`, `GmPlayerTabDef`, hình dạng design §7.3) là **nội bộ** (D9),
  GM-4 export thêm.
- `config.json` đọc tương đối theo document (`cache: 'no-store'`): `apiBaseUrl` URL `http(s)` tuyệt đối (pattern
  `^https?://[^/?#@\s]+(/[^?#\s]*)?$`, không query/fragment/user info, `/` cuối bỏ qua), `gameId`/`environmentId` 1..64 ký tự,
  member lạ bỏ qua; sai → màn hình lỗi nêu field, không gọi API. Build stamp `__GM_BUILT_FOR__` = version của shell
  (+ `GM_CONSOLE_GAME_VERSION`).
- Client `openapi-fetch` typed theo `gm-api.d.ts`, `credentials: 'include'`: GET không thêm header; method khác thêm
  `X-CSRF-Token` (và `Content-Type` khi có body); `403 CSRF_FAILED` → làm mới token và thử lại **một** lần; 401 → login (giữ
  trang trong bộ nhớ, không vào URL); 403 khác → `/me` một lần mỗi điều hướng; không có câu trả lời → "No answer from the GM API
  at <origin>" (cả khi lần thử lại CSRF không có câu trả lời). Path parameter mã hoá thành đúng một segment; `''`, `.`, `..` bị từ
  chối trước khi gửi. **Guard lúc chạy**: request không phải GET/HEAD tới path (tính từ path của `apiBaseUrl`) khác
  `/gm/v1/auth/login`, `/gm/v1/auth/logout` bị từ chối trước khi gửi với `MUTATION_NOT_ALLOWED` (GM-3 thay bằng kiểm theo catalog).
  Token CSRF: lấy ẩn danh trước login; sau login token bị bỏ và token gắn phiên được lấy lười trước mutation kế tiếp; các lần
  refresh đồng thời dùng chung một request; đăng xuất bỏ token và lấy một token ẩn danh mới.
- Trạng thái chỉ trong bộ nhớ (không storage; Mantine dùng color-scheme manager trong bộ nhớ). Mutation duy nhất: đăng nhập,
  đăng xuất (+ lấy CSRF token) (D10), kiểm ba lớp: luật lint ở trên, test quét source (`mutationBoundary.test.ts`), guard
  `MUTATION_NOT_ALLOWED` của client lúc chạy.

### Static host (semantic với vận hành — SEC-11)

- Nguồn duy nhất: `gm-console/deploy/security-headers.json`; `nginx.conf.example` và `headers.md` (bảng CDN) bằng nó
  (`deploy.test.ts`); `config.example.json` + `config.schema.json` (JSON Schema 2020-12, cùng luật với shell).

| Lớp đường dẫn | Header |
| --- | --- |
| mọi câu trả lời | `Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self' {{apiOrigin}}; img-src 'self' data:; font-src 'self'; manifest-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'`, `Strict-Transport-Security: max-age=31536000`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `Cross-Origin-Opener-Policy: same-origin`, `Permissions-Policy: camera=(), microphone=(), geolocation=()` |
| `/`, `/index.html`, `/config.json` | `Cache-Control: no-cache` |
| `/assets/*` | `Cache-Control: public, max-age=31536000, immutable` |

- Các lớp đường dẫn **tính từ base path của console**, không phải gốc domain. Console dưới sub-path (`Gm:Console:BaseUrl`
  `https://gm.beta.example.com/console/`): thêm tiền tố cho mọi lớp (`/console/`, `/console/index.html`, `/console/config.json`,
  `/console/assets/*`), nginx dùng `location = /console/`, `location = /console/index.html`, `location = /console/config.json`,
  `location /console/assets/` và `location /console/` thay `location /`, giá trị header không đổi (`deploy/headers.md`).
  Origin của console **chỉ phục vụ console**: sub-path chỉ dành cho một host riêng của console, không bao giờ là origin dùng chung của CDN/app khác (mọi trang khác trên cùng origin đọc được token CSRF bằng `credentials` và gửi được mutation GM).
- `{{apiOrigin}}` = origin của `apiBaseUrl` trong `config.json` của môi trường (CSP theo môi trường). Header phải là response
  header HTTP (`<meta>` không mang được `frame-ancestors`); custom domain + TLS dưới domain công ty; hash routing → không cần
  rewrite SPA.
- **Quyết định V3: giữ `style-src 'self'`** (không `'unsafe-inline'`). Lần đo đầu có 2 vi phạm `style-src-elem` (thẻ
  `<style>` CSS variables của `MantineProvider`, `<style>` responsive của `SimpleGrid`); shell bỏ chúng
  (`withCssVariables={false}` — biến của theme mặc định nằm trong `styles.css` tĩnh —, `withGlobalClasses={false}`, không style
  prop responsive) → 0 vi phạm. Theme riêng của game phải ship biến dưới dạng CSS tĩnh.
- Build không phụ thuộc môi trường (FR-084): URL asset tương đối (`base: './'`, console dưới sub-path được), `dist/` không có
  `config.json` (`build.copyPublicDir: false`; `app/public/config.json` chỉ cho dev loop). `npm run preview` phục vụ `dist/` với
  đúng header trên mỗi lớp đường dẫn và `config.json` từ `GM_CONSOLE_CONFIG` (mặc định `app/public/config.json`), `apiOrigin` =
  `GM_E2E_API` hoặc origin của `apiBaseUrl` (V11).
- `check:dist` (FR-083, SC-007) fail khi: `index.html` có `<script>` inline; `src`/`href` không phải đường dẫn tương đối hoặc
  gốc; file nào chứa `localhost:5080`; có `config.json` trong `dist/`; JS+CSS mà `index.html` tải > 500 KB gzip. Hiện tại
  185.2 KB gzip (JS 154.8 + CSS 36.2).

### End-to-end smoke (vận hành — FR-087)

`npm run e2e` trong `gm-console/` khi host run-local (flavor Local, `http://localhost:5080`) đang chạy: Vitest (node) +
`playwright-core` với trình duyệt **hệ thống** (`GM_E2E_BROWSER`, mặc định
`C:/Program Files (x86)/Google/Chrome/Application/chrome.exe`; Edge `C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe`),
không bao giờ tải trình duyệt. Hai target trên `http://localhost:5173`: `dev` (Vite dev) và `preview` (bản build dưới header
tham chiếu). Biến: `GM_E2E_API` (`http://localhost:5080`), `GM_E2E_TARGET` (`dev,preview`), `GM_E2E_STAFF`/`GM_E2E_PASSWORD`
(`admin`/`dev-only-change-me`). Cổng 5180 không bao giờ dùng. Host không trả lời → fail với gợi ý chạy
`tools/local/run-local.ps1`.

Kết quả 2026-11-07 (Chrome 157.0.8103.38 và Edge 156.0.4314.58, cả hai target xanh): POST login có
`Origin: http://localhost:5173`, `Sec-Fetch-Site: same-site`, `X-CSRF-Token`; cookie `gs_gm_dev`/`gs_gm_dev_csrf` HttpOnly,
`Lax`, `Path=/`; một request catalog; chỉ POST login và logout được preflight; `X-Request-Id` đọc được trên 404; đăng xuất rồi
`/me` 401; màn hình chặn Q19 với `config.json` `beta`; 0 vi phạm CSP (preview); storage trình duyệt rỗng; trang đầu khoảng
0,1 s sau câu trả lời login; tải lại → catalog revalidate `If-None-Match` → 304 (V13). Báo cáo JSON ở `e2e/.artifacts/`
(không commit).

### Breaking (slice 018 — so với `v0.7.0` + 017)

Không đổi route, permission, body request/response, document lưu trữ, proto, Couchbase hay Unity; `docs/api/gm-openapi.json`
không đổi. Thay đổi nằm ở cookie, cấu hình, redirect và response header.

| # | Thay đổi | Ai bị ảnh hưởng | Lộ ra thế nào | Cách chuyển |
| --- | --- | --- | --- | --- |
| BC-1 | Tên và path cookie: `__Host-gs_gm` / `__Host-gs_gm_csrf` (`Path=/`, `Secure`) ngoài Development, `gs_gm_dev` / `gs_gm_dev_csrf` (`Path=/`) ở Development | mọi staff đang đăng nhập; tool/script đọc hoặc gửi `gs_gm` | 401 tới lần đăng nhập sau (một lần mỗi trình duyệt) | đăng nhập lại; script dùng tên mới (PCR gm) |
| BC-2 | Hằng số public `GmCookieAuthenticationHandler.CookieName` và `GmCookies.CsrfCookieName` thay bằng member tên của `GmCookies` | code/test của game tham chiếu chúng | lỗi compile | `GmCookies.SessionName(options)` / `CsrfName(options)` hoặc hằng số của môi trường |
| BC-3 | Origin CORS không còn kéo theo `SameSite=None`; `Gm:Cookies:SameSite` quyết định, mặc định `Lax` | deployment dựa vào console khác site (trường hợp B, không hỗ trợ) | cookie phiên không gửi cross-site; `Gm:Cookies:SameSite = None` fail startup ngoài Development/Test | chuyển sang trường hợp A |
| BC-4 | Host đặt `Gm:Cors:AllowedOrigins` phải đặt `Gm:Console:BaseUrl` cùng origin | chỉ host đã cấu hình origin console CORS (chưa thấy; zh-pvp không đặt) | startup fail một dòng | thêm URL console của origin đó; host không có cấu hình CORS/console không cần gì |
| BC-5 | Ngoài Development tối đa một origin CORS | host liệt kê nhiều origin console | dòng startup fail | giữ một origin console của môi trường |
| BC-6 | `/gm/v1/ui` chỉ khi có development tools | staff mở nó ở beta/uat/live (ở đó không đăng nhập được) | 404 | dùng console |
| BC-7 | Đích SSO: có `BaseUrl` → `returnUrl` là đường dẫn console, thành công/từ chối về console; không có → mặc định `/gm/v1/ui` (có development tools) hoặc `/gm/v1/me`, từ chối + `?error=sso_denied`, thay cho `/gm/` 404 | bookmark/tool bắt đầu SSO với `returnUrl=/gm/...` trên host có `BaseUrl`; staff sau SSO trên host không console | redirect về console, hoặc `/gm/v1/me` thay vì 404 | bắt đầu SSO từ console khi có |
| BC-8 | Route catalog: `gm.ui` có condition `development_tools` | test của game ghim route theo flavor | danh sách ghim khác ở flavor Staging/Production | bỏ `gm.ui` khỏi danh sách không phải development |
| BC-9 | Câu trả lời CORS thêm `Access-Control-Expose-Headers`; cache preflight 600 s → 7200 s | chưa thấy (chỉ thêm) | header mới | — |

Bước chuyển đầy đủ (zh-pvp: không cần setting mới để bump; staff đăng nhập lại một lần): bản nháp release notes
`specs/018-gm-console-hosting-shell/release-notes-draft.md`.

## 25. Dung lượng lưu trữ: receipt chỉ để replay và hết hạn, envelope gọn, state compact, CAS remove (slice 019 — FG-050, FG-051, FG-040, FG-053; FR-001..FR-033, FR-050)

Đúng với nhánh `019-storage-footprint` (phát hành v0.8.0). Ledger thành analytics: PCR economy; session một document mỗi player:
PCR identity; route GM: PCR gm. Số đo trước/sau: `specs/019-storage-footprint/research.md` R7.

### Receipt (semantic — FR-001..FR-007)

| Mục | Giá trị |
| --- | --- |
| Mục đích | chỉ để phát hiện command trùng và replay result (kể cả command client-predicted sau này); không phải lịch sử |
| Field lưu (sau relay) | `actorId`, `actorType`, `playerId`, `operation`, `requestId`, `bodyHash`, `resultCode`, `resultCompact`, `configVersion`, `schemaVersions`, `aggregates`, `claimKeys`, `committedAtUtc`, `correlationId` chỉ khi khác `requestId`. Không lưu `receiptId` (= key), `gameId`, `environmentId`, `committedAt` (tính từ `committedAtUtc`). `actorId`/`playerId`/`operation` giữ vì GM list và purge đọc |
| Lúc commit | thêm `outbox` (entry còn phải giao) và `outboxPending = true` — **mọi** receipt, kể cả không có entry (relay là nơi duy nhất đặt expiry; transaction Couchbase không đặt được expiry, research R1). Field `outboxAttempts`/`outboxNextAttemptAtUtc`/`outboxDeadLetter` chỉ xuất hiện sau một lần relay lỗi |
| Hoàn tất (relay inline hoặc sweeper) | giao hết entry → **một** mutation CAS (Couchbase `MutateIn` + `Expiry`; in-memory/File: expiry của entry) bỏ `outbox`, `outboxPending`, `outboxAttempts`, `outboxNextAttemptAtUtc`, `outboxDeadLetter`, các field cũ `receiptId`/`gameId`/`environmentId`/`committedAt` và `correlationId` bằng `requestId`; đặt expiry = `committedAt + ReceiptRetentionHours` (thời gian còn lại, tối thiểu 1 s). Chỉ áp dụng cho receipt có cùng `committedAtUtc` với receipt relay đã giao (review r1 m2). Couchbase: `DurabilityLevel.None` khi receipt còn pending (mất write → receipt vẫn pending, sweeper relay lại, consumer dedupe; expiry đi cùng mutation), `Majority` khi re-finish receipt đã xong (không ai làm lại) — review r1 M5 |
| Đánh dấu lỗi | relay lỗi → `outboxAttempts`, `outboxNextAttemptAtUtc`, `outboxDeadLetter` ghi bằng mutation CAS **chỉ khi** `outboxPending` còn true và `committedAtUtc` khớp (review r1 M1): lỗi tới muộn sau khi receipt đã hoàn tất hoặc bị commit đè không đổi gì. Document ghi **không expiry** tường minh (Couchbase expiry 0 + `PreserveTtl(false)`, review r1 M2) |
| Commit đè receipt cũ | resend sau replay window commit receipt mới cùng key đè receipt đã hoàn tất; replace trong transaction có thể giữ expiry cũ → ngay sau commit, trước relay inline, runner gọi `IOutboxRelay.KeepPendingAsync` (store `ClearPendingReceiptExpiryAsync`, CAS, không expiry). Còn một cửa sổ: crash giữa commit và lệnh xoá expiry → receipt có thể hết hạn trước relay (lệnh xoá lỗi hoặc CAS xung đột → log Error; receipt đã mất lúc xoá — hết hạn trước relay, dạng không crash của cửa sổ này — → log Warning, review r2 m3) |
| Kết quả đánh dấu | `ReceiptMarkOutcome`: `Applied`, `Missing` (receipt không còn), `Skipped` (receipt khác: đã hoàn tất, commit lại), `Conflict` (thua CAS 5 lần liên tiếp; relay log Warning/Error + metric) |
| `ReceiptRetentionHours` | `GameServer:Commands:ReceiptRetentionHours`, mặc định `ReplayWindowHours + 1` (25 h; 1 h bù lệch đồng hồ giữa instance); ngoài `ReplayWindowHours + 1`..8760 → startup fail (mục 22). Không có `maxTTL` của collection |
| Dead letter | relay thất bại `MaxRelayAttempts` lần → `outboxDeadLetter = true`, giữ outbox, **không** expiry, ra khỏi hàng đợi sweeper. Vận hành xử lý: sửa nguyên nhân rồi đặt `outboxDeadLetter = false`, `outboxAttempts = 0` (document edit) → sweeper relay lại và đặt expiry; hoặc xoá receipt khi đã giao tay |
| Result | `resultCompact` = base64url không padding (FG-040). Reader nhận cả base64 chuẩn có padding của receipt `v0.7.0` (`ReceiptResultEncoding.Decode`) |
| Receipt `v0.7.0` | đọc được (cả hai dạng result, có/không outbox, có `gameId`/`environmentId`/`committedAt`). Receipt cũ còn pending được relay rồi nhận dạng mới + expiry; entry kind `ledger` cũ đi qua consumer tương thích (PCR economy). Receipt cũ **đã relay** (`outboxPending = false`) không bao giờ được chạm lại → ở lại mãi; release note có câu N1QL tuỳ chọn đặt expiry cho chúng |
| Purge | viết lại receipt trong transaction làm mất expiry → purge gọi `IOutboxRelay.TryRefinishAsync` đặt lại (mục 16) |
| GM | `gm.player_receipts`, `gm.receipt` chỉ thấy receipt trong `ReceiptRetentionHours` gần nhất (mô tả route trong GM OpenAPI); `gm.receipt` trả JSON như lưu kèm `receiptId` |
| Index | `ix_receipts_player` (GM) không đổi. Sweeper: `ix_receipts_outbox_due` (`CouchbaseProvisioner.OutboxDueIndex`) thay `ix_receipts_outbox_pending` (`WHERE outboxPending = true`) của các bản trước. Lý do: dead letter giữ `outboxPending` và không có expiry, lại là các dòng cũ nhất của scan `ORDER BY committedAtUtc`, nên với index cũ **mỗi** sweep của **mỗi** instance fetch từng dead letter rồi mới lọc bỏ (chi phí ở query service; sweeper không bao giờ thấy chúng). Index mới không chứa dead letter. Tên mới vì provisioner là `CREATE INDEX … IF NOT EXISTS` theo tên (không đổi được định nghĩa của index có sẵn). **Nâng cấp:** chạy `--provision` (tạo index mới, chờ `online`; index cũ còn tồn tại được báo `unused … left in place`, `CouchbaseSchema.RetiredIndexes`); provisioner **không bao giờ** xoá index cũ. **Index mới mới chỉ được kiểm trên một cluster local một node** (test `CouchbaseOutboxIndexTests`, chỉ chạy khi có cluster: planner chọn nó kể cả khi index cũ còn tồn tại, dead letter không bị fetch): phiên bản server khác có thể lập plan khác, và sweeper không có index khớp thì mọi sweep lỗi. Vì vậy người vận hành chạy `EXPLAIN` của `CouchbaseDocumentStore.PendingOutboxStatement` (nguyên văn và tham số ở guide `environments-and-local-run.md` §5.5) và **chỉ** `DROP INDEX ix_receipts_outbox_pending ON <bucket>.g_<gameId>.receipts` khi plan ghi `ix_receipts_outbox_due`; plan ghi index cũ hoặc primary scan → giữ cả hai và báo lại (sweeper chạy như trước: câu query không đổi, đúng với index nào cũng được, chỉ không có lợi ích). Re-drive (đặt `outboxDeadLetter = false`) đưa receipt trở lại index mới |

### Envelope aggregate (semantic — FR-020..FR-022)

| Mục | Giá trị |
| --- | --- |
| Document `pa_{aggregate}/{playerId}` | `{schemaVersion, rev, updatedAtUtc, state}` — không còn `gameId`, `environmentId`, `playerId`, `aggregateId` (bucket, scope, collection và key đã nói), `createdAtUtc` (không reader nào; `LoadedAggregate.CreatedAtUtc` bị bỏ) |
| Document cũ | load bỏ qua field envelope lạ; field cũ biến mất ở lần ghi kế tiếp. Không migration tại chỗ |
| `splits` (slice 026, BC-4) | field thứ năm, chỉ ở split source trong lúc migration: `{ "<target>": { "schemaVersion": n, "state": {…} } }` (mục 6); tính vào kích thước; mất khi mọi target đã lưu |
| Đo | overhead envelope 78 B (game `test`, env `dev`, test `AggregateEnvelopeTests`); mỗi document nhỏ hơn `v0.7.0` 146 B + độ dài aggregate id (R7: 146..151 B) |
| Kích thước | `CommitRules` và kit (`CheckCommit`, `CheckAccountCreation`) đo envelope mới; ngưỡng `AGGREGATE_TOO_LARGE` không đổi |
| Reader đã sửa | tìm theo display name của GM sắp theo `state.displayName` rồi key, index mới `ix_profile_display_name_key` (PCR gm) |

### State compact (semantic với code module — FR-030..FR-033)

| Mục | Giá trị |
| --- | --- |
| Bật | `new PlayerAggregateDescriptor<TState>(…) { StateFormat = StateFormat.Compact }` — opt-in từng aggregate; mặc định `StateFormat.Standard` (byte state giữ như `v0.7.0`, FR-033) |
| Ghi | `GameServerJson.CompactStorage`: member bằng default của kiểu (null, 0, false, thời điểm zero) không ghi; `DateTimeOffset` (cả nullable) ghi Unix **millisecond** (UTC; mất phần dưới ms và offset) |
| Đọc | nhận cả số và chuỗi ISO → đổi sang compact không cần bump schema, không upgrader; lần ghi sau lưu dạng mới. So sánh thay đổi (canonical JSON) theo đúng format của aggregate |
| Điều kiện | member vắng mặt phải đọc lại đúng bằng default của kiểu: không initializer/default của constructor khác default (`int Level { get; init; } = 1` đọc lại 1 khi lưu 0), không member `required` |
| Startup (member `required`) | aggregate compact có member `required`/`[JsonRequired]` (cả kiểu lồng) → một dòng: `[module {m}] aggregate '{id}' is stored compact but {Type} has required member(s) {Members}: compact storage leaves a default value out and reading it back would fail. Fix: drop 'required' (give the member its type's default) or keep StateFormat.Standard (FR-032).` Kiểu không có contract STJ → `… has no System.Text.Json contract ({message}). Fix: make the state type serializable (FR-030).` |
| Startup (round trip, review r1 M6) | `ModuleRegistry.Validate` chạy cùng round trip với kit (`CompactStorageCheck` trong `GameServer.Platform`, cache theo kiểu state) cho mọi aggregate compact; mỗi member hỏng một dòng: `[module {m}] aggregate '{id}' is stored compact but {Type}.{Member} does not survive it: set to its default ({json}), the member is left out of the compact document and reads back as {json}. Fix: remove the member initializer or constructor default (the type's default must be the member's default), or keep StateFormat.Standard (FR-032).` Kiểu check không dựng được sample (member value type không có giá trị mẫu, vd. `Half`) → `… but the startup check cannot build a sample of {Type} ({reason}), so its compact round trip is unverified. Fix: set CompactSample on the descriptor (a state with every member set), keep StateFormat.Standard, or use member types StorageConformance.Check<TState>() can fill (FR-032).` — không bao giờ ném exception. Lối ra (review r2 m2): `PlayerAggregateDescriptor.CompactSample` (`Func<object>?`, init) = state có mọi member được gán; startup chạy round trip từ nó (vẫn bắt initializer default). Factory ném → `… but its CompactSample threw {Exception}: {message}. Fix: …`; trả kiểu khác → `… but its CompactSample returned {Type}, not a {StateType}. Fix: …`; sample không ghi/đọc được → `… but its CompactSample of {Type} cannot be written and read back ({reason}) …`. Giá trị mẫu có sẵn: số nguyên (cả `Int128`/`UInt128`), số thực, `bool`, `char`, `string`, `DateTimeOffset`, `DateTime`, `DateOnly`, `TimeOnly`, `TimeSpan`, `Guid`, `Uri`, `byte[]`, enum |
| Due query (review r1 M7) | thời điểm trong state compact là số: `DueQuery` trên `state.*` của `pa_*` phải dùng `DueTimeFormat.UnixMilliseconds` (state standard: `DueTimeFormat.Json`; `DueQuery.StateTimeFormat(descriptor.StateFormat)`). `UnixMilliseconds` so số (`IS_NUMBER`, tham số ms) rồi chuỗi ISO mà document ghi trước khi chuyển sang compact còn giữ: kết quả số trước, mỗi nhóm cũ nhất trước (Couchbase: các range scan riêng cho số và chuỗi). **Giới hạn (review r2 m4):** chuỗi cũ được `DueQuery.LegacyStringShare` = `max(1, Limit / 10)` dòng **trước** số; số lấy `Limit − (số chuỗi tìm được)`; số còn chừa chỗ thì chuỗi lấp tiếp (Couchbase: quét chuỗi lần hai với giới hạn mới, thay lần đầu). Vì aggregate compact chỉ ghi số, tập chuỗi cũ hữu hạn và không lớn thêm: mỗi lô rút ít nhất một chuỗi (hết sau tối đa ⌈chuỗi đến hạn / share⌉ lần chạy), số có ít nhất `Limit − max(1, Limit / 10)` dòng mỗi lô đầy (`Limit` = 1 → chuỗi rút hết trước). Trước đó một tồn đọng số ≥ `Limit` làm chuỗi cũ không bao giờ được trả về. Lúc startup maintenance store nhận kiểu và format state của mọi `pa_*` (`IStateFormatAwareStore`, `AggregateStateStorage`) và từ chối format sai — chỉ khi path (tên JSON) trỏ tới member `DateTimeOffset`/`DateTimeOffset?` của kiểu state, member do serializer ghi; member `string` (thời điểm module tự format, vd. `DueTimeFormat.Platform`) và path kiểu state không khai báo nhận mọi format (review r2 m1) — bằng `ArgumentException` (`Due query on '{collection}'.{field} uses DueTimeFormat.{f}, but the aggregate's state is stored {s} and writes its times as {expected}: the compare would never match. Fix: …`) ở lần chạy đầu của job — job dựng query lúc chạy nên không có chỗ khai báo sớm hơn. Trước đó query so khác kiểu JSON và **không bao giờ** khớp |
| GM (review r1 m4) | view player của GM hiện state theo format standard (đủ member, thời điểm ISO) cho cả aggregate compact |
| Kit | `StorageConformance.Check<TState>(sample?)` → `StorageConformanceReport` (`Passed`, `Findings`, `ThrowIfFailed()`): đặt từng member về default, ghi/đọc qua format compact, báo member đọc lại khác (initializer trap) và mọi member `required`. Chạy trong test của game ở mỗi build, trước khi bật compact |
| Framework | `wallet`, `inventory` compact; `profile` giữ standard (truy vấn due của purge so `state.deleted.purgeAfterUtc` với `DueTimeFormat.Json`; đổi sang compact phải đổi query theo `DueQuery.StateTimeFormat`); SampleGame `progression` (Level/Stage = 1) và `battle` (member `required`) giữ standard |

### Store (semantic với store tự viết)

- `IKeyValueStore.RemoveAsync(StoredDocument existing, CancellationToken)`: xoá khi document chưa đổi từ lúc đọc (CAS); `false`
  khi CAS lệch hoặc không còn. Dùng cho logout (PCR identity). Store tự viết phải cài.
- `ITransactionalDocumentStore.MarkOutboxRelayedAsync(receiptKey, committedAt, expiry, …)`: bỏ outbox + field relay + field cũ
  và đặt expiry trong một mutation, có CAS của một lần đọc mới; chỉ gọi khi mọi entry đã giao (receipt dead letter không bao giờ
  tới đây); bỏ qua receipt có `committedAtUtc` khác. Receipt không còn gì để bỏ ghi lại `committedAtUtc` của chính nó kèm expiry
  (đường của `TryRefinishAsync`; không touch thiếu CAS).
- `MarkOutboxFailedAsync(receiptKey, committedAt, attempts, nextAttemptAt, deadLetter, …)`: chỉ khi `outboxPending` còn true và
  `committedAtUtc` khớp; không expiry. `ClearPendingReceiptExpiryAsync(receiptKey, committedAt, …)`: bỏ expiry của receipt pending
  (đường của `KeepPendingAsync`). Ba lệnh trả `ReceiptMarkOutcome` (review r1 M1, M2, m2).
- Collection chưa provision: `CollectionNotProvisionedException` (con của `InvalidOperationException`, property `Collection`) —
  in-memory/File khi collection không khai báo, Couchbase khi query gặp N1QL 12003 (review r1 M4).
- `IStateFormatAwareStore.UseAggregateStates(IReadOnlyDictionary<string, AggregateStateStorage>)` (kiểu state + format theo
  collection, `ModuleRegistry.AggregateStates()`): store maintenance tự viết cài nó và gọi `DueQuery.Validate(states)` để từ chối
  due query sai format trên member thời điểm của state (tuỳ chọn; không cài thì chỉ kiểm hình dạng query; review r2 m1).
- `InMemoryDocumentStore` (cả File) xoá entry đã hết hạn, tối đa một lần mỗi phút thời gian store, lúc ghi; File ghi việc xoá
  xuống đĩa (review r1 m6). Test dùng fake clock nên vẫn tất định.
- Collection `ledger` của database cũ: `--provision` không tạo, báo `unused`, không xoá; purge vẫn anonymize (PCR economy).
  In-memory/File nhận `ModuleRegistry.KnownCollections()` = `RequiredCollections()` + collection retired (review r2 m5): file
  `ledger` của thư mục File store cũ được nạp và purge xử lý; provision chỉ dùng `RequiredCollections()`.

### Document framework khác (FR-023)

Claim marker của command `{receiptId, playerId, attributes?}` và mapping identity (PCR identity) không còn bản sao key, `gameId`,
`environmentId`, giờ marker (không reader nào; purge và index tham chiếu dùng `playerId`). Session player: PCR identity. Ngoài
phạm vi đổi: session GM giữ `gameId`/`environmentId` (`GmSessionService` kiểm chúng), purge record (`AccountDeletionRecords` đọc
chúng), lease và key ring (document cấp deployment, một bản); projection `gm_audit` giữ shape cũ (GM audit trả nguyên document).

### Đo (FR-050, `research.md` R7)

Test `StorageFootprintMeasurement` (SampleGame.Tests: in-memory/File; Couchbase.IntegrationTests: bỏ qua khi không có Couchbase)
dựng một tài khoản bằng SampleHost config (guest login, đổi tên, 2 trận thắng, 2 lần mua, 1 IAP, 5 login) rồi đọc theo key mọi
document của player (không N1QL scan). In-memory, byte = JSON UTF-8 không nén: 30 document / 17 988 B (`v0.7.0`) → 17 / 6 276 B
ngay sau lệnh → 8 / 1 182 B sau khi receipt hết hạn.

### Breaking (slice 019 — so với `v0.7.0`)

| # | Thay đổi | Thấy ở đâu | Việc của game |
| --- | --- | --- | --- |
| 1 | Receipt hết hạn sau `ReceiptRetentionHours`; GM chỉ thấy receipt gần đây | GM receipts | không dựa vào receipt làm lịch sử (dùng analytics/audit) |
| 2 | Receipt mới không có `receiptId`/`gameId`/`environmentId`/`committedAt`/outbox sau relay; result base64url | document `receipts` | công cụ đọc thẳng receipt phải nhận dạng mới |
| 3 | `ReceiptMaxBytes` tối thiểu 1110 (trước 1112); luật chéo đo base64url | startup | không cần |
| 4 | Envelope `{schemaVersion, rev, updatedAtUtc, state}` | document `pa_*`, kit đo kích thước | test ghim byte count đo lại |
| 5 | `AggregateDocumentSerializer`: constructor không còn `GameServerOptions`; `BuildDocument` là static; `SerializeState`/`DeserializeState` nhận `PlayerAggregateDescriptor` thay vì `Type`; `LoadedAggregate.CreatedAtUtc` bị bỏ | code gọi thẳng serializer | sửa lời gọi |
| 6 | `IKeyValueStore.RemoveAsync(StoredDocument)`; chữ ký mới của `MarkOutboxRelayedAsync`/`MarkOutboxFailedAsync` + `ClearPendingReceiptExpiryAsync` (trả `ReceiptMarkOutcome`); `IOutboxRelay.TryRefinishAsync`, `KeepPendingAsync` | store/relay tự viết | cài thêm |
| 7 | `TestKit` đo receipt/envelope mới | test ghim kích thước | cập nhật số |
| 8 | Startup chạy round trip compact cho mọi aggregate compact (review r1 M6) | game có aggregate compact với initializer/default của constructor hoặc member kiểu check không điền được | bỏ default hoặc giữ `StateFormat.Standard` |
| 9 | `DueQuery` trên state phải dùng format aggregate ghi (review r1 M7) | job truy vấn state aggregate | `DueQuery.StateTimeFormat(descriptor.StateFormat)` |
| 10 | `ReceiptRetentionHours` phải > `ReplayWindowHours` và ≤ 8760 (review r1 m1) | deployment đặt bằng window | bỏ setting hoặc đặt trong khoảng |

## 26. Query chỉ đọc (slice 020 — FG-048, FG-014, FG-047c; FR-001..FR-052)

Query là operation của module chỉ đọc aggregate theo key rồi trả lời: không transaction, không receipt, không outbox, không claim,
không ghi (SC-001, test bằng store decorator đếm). Không N1QL, không scan.

### Khai báo (semantic với code module — `GameServer.Queries`, Core)

- `QueryDescriptor(operation, reads, target = QueryTarget.Self, profile = SecurityProfile.Player, maxOtherPlayers = 20)`; `Reads` 1..8
  (`QueryDescriptor.MaxReads`) aggregate id khác nhau. `maxOtherPlayers` (sau `v0.8.1`; mặc định
  `QueryDescriptor.DefaultMaxOtherPlayers` = 20, cho phép 1..`QueryDescriptor.MaxOtherPlayersLimit` = 100): số người chơi **khác**
  phân biệt mà một request của query `AnyPlayer` được đọc hoặc hỏi trạng thái; query `Self` không dùng. `Query.Define<TReq, TRes>(descriptor).HandledBy<THandler>()` trong
  `ModuleDescriptor.Queries`.
- `IQueryHandler<TReq, TRes>.HandleAsync(IQueryContext, TReq, CancellationToken) → ValueTask<QueryOutcome<TRes>>`
  (`QueryOutcome<T>.Ok(result)` / `Reject(code, details?)`); handler tạo mỗi lần gọi bằng `ActivatorUtilities`, như command.
- `IQueryContext`: `Actor`, `Now`, `Config`, `ReadAsync<TState>(playerId, aggregateId) → QueryRead<TState>`
  (`IsAvailable`, `State`, `Status`), `GetPlayerStatusAsync(playerId) → PlayerStatus` (`Active` | `Unavailable`).
- `RouteDeclaration.Query(descriptor, template)`: POST, Player, `Operation` = tên query, `Kind = RouteKind.Query`
  (`RouteDeclaration.Kind`: `None` cho route không có operation, `Command`, `Query`).

### Dòng startup (semantic — văn bản dòng)

```
[module {m}] query '{op}' has an invalid name. Fix: use '<module>.<query>' in lowercase.
[module {m}] query '{op}' has the name of a command of module '{n}'. Fix: commands and queries share one operation namespace; rename the query (FR-001).
[module {m}] query '{op}' is already registered by module '{n}'. …
[module {m}] query '{op}' uses profile {P}. Fix: queries are Player only; GM reads use the GM API (FR-001).
[module {m}] query '{op}' reads {n} aggregates. Fix: declare 1..8 distinct aggregates in Reads (FR-001).
[module {m}] query '{op}' may read {n} other players per request. Fix: set maxOtherPlayers on the QueryDescriptor to 1..100.
[module {m}] query '{op}' reads unknown aggregate '{id}'. Fix: register the aggregate or fix Reads.
[module {m}] query '{op}' may read any player but declares server-only aggregate '{id}'. Fix: read only client-visible aggregates of other players, or use QueryTarget.Self (FR-021).
[module {m}] query '{op}' handler {H} takes {Type} '{param}'[, which reaches {Forbidden} through its constructor | , whose type argument reaches {Forbidden} | , whose element type reaches {Forbidden}]: a query reads only through IQueryContext (declared reads, target rule, hidden members, no writes). Fix: read through the context; inject only services that never reach the store (review r1 M2).
[aggregate {id}] hidden member '{path}' {is required | is a constructor parameter of a non-nullable reference type without a default value | is a non-nullable reference member whose default is null}, and query '{op}' reads the aggregate of other players without its hidden members. Fix: give the member a default (an initializer, a nullable type, or a defaulted constructor parameter), or read the aggregate with QueryTarget.Self (FG-027, review r1 M1).
[deployment] GameServer:Queries:PerPlayerConcurrency is {v}; allowed 1..8 (FR-030).
[deployment] GameServer:Queries:PerPlayerQueueLimit is {v}; allowed 0..16 (FR-030).
```

Kiểm tra trước khi phục vụ (mục 20): route khai `Query` phải được map bằng `MapPlayerQuery` tới query đã đăng ký cùng operation,
route khai `Command` tới command; lệch thì startup fail với dòng `[endpoint …] runs query 'x' but route … declares command 'x'.
Fix: map a query route with MapPlayerQuery(declaration, …) and a command route with MapPlayerCommand/MapDevCommand/MapGmCommand(declaration, …) (FR-010).`
(và chiều ngược lại), hoặc dòng của route validator khi operation không phải query/command đã đăng ký. Gọi `MapPlayerQuery` với
route không phải query, hay `MapPlayerCommand` với route query, ném `ArgumentException` lúc map.

### Pipeline (semantic)

`MapPlayerQuery<TWire, TRequest, TResult>(route, toDomain, toWire)` (`GameServer.Platform.Web.Queries`): `AsPlayerEndpoint`
(profile Player, gate, timeout 10 s, limiter `command` per instance của mục 1), body ≤ `GameServer:Limits:PlayerBodyBytes`
(413), parse Protobuf, actor từ claim. `X-Request-Id` không bắt buộc (chỉ để tương quan; không có replay). Rồi `QueryRunner`:

1. Actor phải là player (`FORBIDDEN`), rồi lease của limiter per-player riêng của query (`PerPlayerQueryLimiter`):
   `PerPlayerConcurrency` chạy cùng lúc + `PerPlayerQueueLimit` chờ mỗi player mỗi instance; vượt → 429 `RATE_LIMITED`,
   `retryAfterMs` 500. Không dùng chung với hàng command (CMD-06): command đang chờ không chặn query. Limiter `gs-command` per
   instance (mục 1) thì dùng chung với command (429 `RATE_LIMITED`, `retryAfterMs` 1000). Người chơi bị cấm command
   (không cấm login) vẫn query được.
2. Đọc qua context: chỉ aggregate trong `Reads` (ngoài `Reads` hay sai kiểu state → `INTERNAL`); `Target = Self` chỉ đọc
   chính caller (đọc người khác → `INTERNAL`); người khác đọc qua `PlayerSnapshotReader.ReadClientVisibleAsync` (ném khi
   aggregate là server-only, SC-003), caller đọc qua `ReadOneAsync`. Mỗi (player, aggregate) đọc một lần mỗi query.
   **Member hidden (review r1 M1):** state của người chơi khác bị bỏ các member mà wire mapper của aggregate khai `Hidden` (FG-027,
   `IHiddenStateMembers`, web host: `WireMapperHiddenMembers`) khỏi JSON trước khi deserialize, nên chúng về giá trị mặc định
   (`profile`: `Ban`, `Deleted`, `Identities`); state của chính caller giữ nguyên. Startup từ chối member hidden không về được mặc
   định (`required`, tham số constructor kiểu tham chiếu non-null không có default, member kiểu tham chiếu non-null mà giá trị mặc
   định là null — review r2 m3, tìm bằng cách deserialize kiểu khai báo từ `{}`; constructor từ chối tham số mặc định thì không
   kiểm được) trên aggregate mà một query `AnyPlayer` đọc.
3. Trạng thái người chơi khác (`IPlayerStatusSource`, FR-023) được hỏi trước khi đọc: id sai dạng (ngoài 1..64 ký tự
   `[A-Za-z0-9_-]`) là `Unavailable` không cần tra; `Unavailable` thì `ReadAsync` trả status, không dữ liệu. Caller luôn `Active`.
   **Giới hạn người chơi khác (sau `v0.8.1`):** một request đọc hoặc hỏi trạng thái tối đa `MaxOtherPlayers` người chơi khác phân
   biệt (đếm trước khi tra; caller và id sai dạng không tính; cùng một người hỏi lại không tính thêm). Người thứ
   `MaxOtherPlayers + 1` → 400 `BAD_REQUEST`, không tra người đó, một dòng Warning
   `Query {Operation} of actor {ActorId} refused: Query '{op}' asked for more than {n} other players in one request. Fix: raise maxOtherPlayers on the QueryDescriptor (at most 100) or send fewer player ids.`
   Lần đọc store thất bại tạm thời trong query → 503 `REQUEST_TIMEOUT` (mục 8).
4. Đọc hỏng (FG-029): lỗi có kiểu `AGGREGATE_UNREADABLE` / `AGGREGATE_VERSION_AHEAD` với `details.aggregate`, handler bắt được;
   không bắt thì client nhận mã đó.
5. Kết quả: OK → `QueryResponse { code = "OK", result, server_time_utc_ms }`; mã HTTP 200 → `QueryResponse { code, details }`;
   mã khác → error envelope (như command). Handler ném exception khác → `INTERNAL` + một dòng Error
   `Query {Operation} of actor {ActorId} failed: {ExceptionType}.`
6. **Mã sự kiện client (FR-024, review r1 m1):** query không bao giờ trả `SESSION_REPLACED`, `ACCOUNT_DELETED`, `ACCOUNT_SUSPENDED`,
   `SWITCH_ACCOUNT` (SDK xoá phiên hay khoá tài khoản của caller), `MAINTENANCE`, `UPDATE_REQUIRED` (sự kiện toàn app). Handler hay
   `toDomain` trả hay ném một trong các mã đó → `INTERNAL` + một dòng Error
   `Query {Operation} of actor {ActorId} answered {Code}; a query never answers SESSION_REPLACED, ACCOUNT_DELETED, ACCOUNT_SUSPENDED, SWITCH_ACCOUNT, MAINTENANCE or UPDATE_REQUIRED (the client would end its own session or stop the app), so the answer is INTERNAL. Fix: reject with a code of the game, e.g. a 'player unavailable' code (FR-024).`
   Reject với `OK` (review r1 m6) → `INTERNAL` + dòng `Query {Operation} of actor {ActorId} rejected with OK; the answer is INTERNAL. …`.
   Lỗi phiên của chính caller (token bị thay, tài khoản caller bị xoá) và gate (bảo trì, bắt buộc cập nhật) vẫn do middleware trả như
   mọi route, trước khi query chạy.
7. **Constructor của handler (review r1 M2):** handler tạo từ root provider; startup từ chối tham số là (hay qua constructor của
   một class cụ thể dẫn tới, hay là type argument của `IEnumerable<T>`/`Lazy<T>`/`Func<T>`/phần tử mảng — review r2 m2) store,
   `IStoreInitializer`, kiểu truy cập store thô (`IRawStoreAccess`: `CouchbaseConnection`, `FileDocumentStore`), `PlayerSnapshotReader`,
   `IPlayerAggregateWriter`, `IAccountWriter`, `ClaimStore`, `ReceiptReader`, runner, outbox, analytics,
   `IServiceProvider`/`IServiceScopeFactory`. Category của `ILogger<T>` không bị lần theo. Interface do game tự cài không lần theo được
   trước khi có DI.

### Trạng thái người chơi (extension point — `GameServer.Platform.Queries.IPlayerStatusSource`)

| Nguồn | Khi nào | `Unavailable` khi |
| --- | --- | --- |
| `ProfileDocumentStatusSource` (mặc định của platform, `TryAdd`) | không có module identity | không có document profile |
| `ProfilePlayerStatusSource` (module identity thay thế) | có identity | id không đúng dạng player id của identity, không có profile, hoặc `Deleted` (chờ xoá hay đã purge) — qua `ProfileCache` (cũ tối đa `CacheSeconds`) |

Cả hai nguồn trả `Unavailable` khi document profile không đọc được (hỏng, hay `AGGREGATE_VERSION_AHEAD` do instance mới hơn ghi trong
lúc rolling deploy; lỗi đọc đã được báo một lần ở chỗ đọc): mã lỗi có kiểu sẽ lộ người chơi có tồn tại (review r1 m3). Trong rolling
deploy, người chơi có profile do instance mới ghi hiện "unavailable" trên instance cũ cho tới khi deploy xong.

Người chơi bị ban vẫn `Active` (query không lộ ban). Một giá trị cho mọi trường hợp: không lộ người chơi có tồn tại hay không.

### Wire (semantic với client — API-03, additive)

`core.proto`: `message QueryResponse { string code = 1; bytes result = 2; int64 server_time_utc_ms = 3; map<string,string> details = 4; }`.
Không mã lỗi mới. Export wire contract (mục 20) có thêm `"kind": "command" | "query"` mỗi route (không có cho route không có
operation), viết trước `"operation"`; WireGen đọc export không có `kind` như trước (command) và ghi summary `query <op>`.

### Cấu hình (vận hành)

| Setting | Mặc định | Khoảng | Khi vượt |
| --- | --- | --- | --- |
| `GameServer:Queries:PerPlayerConcurrency` | 2 | 1..8 | query thứ 3 chờ trong hàng |
| `GameServer:Queries:PerPlayerQueueLimit` | 4 | 0..16 | 429 `RATE_LIMITED`, `retryAfterMs` 500 |

### Metric và trace (vận hành — FR-031)

| Metric | Nhãn | Ý nghĩa |
| --- | --- | --- |
| `query_results_total` | `operation`, `code` | một lần mỗi query trả lời (client bỏ đi giữa chừng không tính) |
| `query_duration_seconds` | `operation` | thời gian runner, gồm cả lúc chờ limiter per-player |

Activity `query {operation}` (tag `gs.operation`, `gs.player_id`). Request log (mục 19) có `operation` và mã của query như command.

### Test kit (semantic với test của game)

`QueryContextDouble.Create(operation, modules…)` bọc chính context của runner (luật `Reads`, target, id sai dạng và thông điệp
của runner); `Seed(playerId, aggregateId, state)`, `Break(playerId, aggregateId, reason)`, `WithStatus(playerId, status)`,
`AsPlayer`/`WithActor`/`At`/`WithConfig`; `Reads`, `Violations`. `QueryCheck.RunAsync(handler, context, request)` trả
`QueryCheckReport<T>` (`Outcome`, `Code` mà client sẽ nhận, `Violations`, `Reads`, `Exception`); mã tài khoản là vi phạm và
`INTERNAL`. Consumer guide §16.4.

### Hiệu năng (SC-002, đo 2026-12-03, in-process, in-memory)

`PlayerCardQueryPerformanceTests` (opt-in `GAMESERVER_PERF=1`, 100 lượt khởi động + 1 000 mẫu): p95 `sample.player_card`
0.267 ms, p95 snapshot 0.244 ms, chênh 0.023 ms (≤ 1 ms).

### Breaking (slice 020 — so với `v0.7.0` + 017..019)

| # | Thay đổi | Thấy ở đâu | Việc của game |
| --- | --- | --- | --- |
| 1 | Export wire contract có `kind` trước `operation` | test ghim JSON export | cập nhật golden |
| 2 | Tên operation chung cho command và query | module có command và query trùng tên | đổi tên query |
| 3 | `CommandRouteValidator` nhận thêm tham số tuỳ chọn (tập operation query); `EndpointCatalogValidator` báo route query/command map lệch | code gọi thẳng validator | không cần (tham số tuỳ chọn) |

## 27. Store và analytics cho job (slice 025 — FG-060, FG-061, FG-064 a/b/d; FR-001..FR-056)

Bốn thay đổi nhỏ cho job và data team: đổi expiry không ghi lại document, duyệt key của một collection không có index, envelope
analytics mang `operation`/`actorId`, event bỏ field rỗng, retention dọn file của mọi instance.

### Touch key-value (semantic với store tự viết — FR-001..FR-009)

- `Task<bool> IKeyValueStore.TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken)`: đặt expiry mới (tính từ bây giờ)
  cho document key-value, nội dung giữ nguyên. `true` = document còn; `false` = không có hoặc đã hết hạn (không tạo document).
  `expiry` null = không bao giờ hết hạn; `expiry <= 0` → `ArgumentOutOfRangeException` (`ParamName` "expiry"), kiểm trước khi gọi
  store (`KeyValueExpiry.EnsureValidTouch`).
- Đổi CAS: `ReplaceAsync`/`RemoveAsync` với handle đọc trước touch trả `false`. Touch và CAS replace chạy đua: lệnh tới sau thắng;
  replace tự đặt expiry của nó.
- Từ chối như ghi: `receipts` và `pa_*` (aggregate chỉ ghi qua transaction) → `InvalidOperationException`.
- Couchbase: `collection.TouchAsync`, **không durable** (SDK không có durability cho touch): failover ngay sau touch có thể mất
  expiry mới, document hết hạn theo giờ cũ. Expiry > 30 ngày dùng đường giờ tuyệt đối của SDK (đã kiểm 90 ngày, V-CB10).
  In-memory: dưới lock, `Write` lại cùng nội dung với expiry mới (version tăng). File: expiry mới sống qua restart.
- Store tự viết **phải** cài (member trừu tượng, CS0535 khi bump — BC-1); decorator đếm/forward như ghi.
- Test: `StoreConformanceTests` (4 ca, chạy trên in-memory, File, Couchbase), `InMemoryDocumentStoreTouchTests`,
  `FileDocumentStoreTests.A_touched_expiry_survives_a_restart_and_an_expired_document_cannot_be_touched`, `CouchbaseTouchTests`.

### Quét key (semantic với job — FR-010..FR-022)

- `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery query, CancellationToken)` → `IAsyncEnumerable<string>`; interface riêng,
  đăng ký → cùng instance store (`AddInMemoryDocumentStore`, File, `AddCouchbaseDocumentStore`). `KeyScanQuery(Collection, Prefix = "")`:
  tên collection theo luật truy vấn bảo trì, prefix khác null và ≤ 250 byte UTF-8, `""` = cả collection. Query sai →
  `ArgumentException` ngay khi gọi (trước khi enumerate).
- Hợp đồng: enumerate = **một lượt** qua các key của collection bắt đầu bằng prefix **theo trạng thái store giữ lúc lượt bắt đầu — trên
  Couchbase là snapshot trên đĩa của từng vbucket, nên document ghi hoặc xoá ngay trước lượt có thể thiếu hoặc vẫn còn** (xem "Độ mới"
  dưới); chỉ key (đọc nội dung bằng `GetAsync`); **thứ tự không xác định** (in-memory/File tình cờ theo ordinal — không test, doc hay
  caller nào dựa vào); document tồn tại suốt lượt (Couchbase: đã xuống đĩa trước khi lượt bắt đầu) được trả đúng một lần; document
  tạo/xoá trong lượt có thể có hoặc không; document hết hạn bị bỏ khi store biết. Enumerate hai lần = hai lượt. Cancellation dừng lượt
  (`OperationCanceledException`). Collection chưa provision → `CollectionNotProvisionedException` từ enumeration. Mọi collection đã
  provision quét được, kể cả `pa_*` và `receipts` (chỉ đọc).
- Luật cho job: không có cursor, tiếp tục là việc của caller. Job làm việc **idempotent theo từng key** và **chạy lại được** (bắt đầu
  lượt mới sau crash, mất lease hay run bị huỷ). Job mà kết quả phải **đầy đủ** ("không còn orphan") chỉ kết thúc sau một lượt không
  tìm thấy việc, hoặc sau một lượt bắt đầu muộn hơn lần ghi liên quan cuối cùng ít nhất một độ trễ mà job ghi rõ (025 review r1 m4).
  Ví dụ đã compile: `OrphanSweepJob` trong `tests/GameServer.Platform.Web.Tests/KeyScanJobTests.cs` (consumer guide §18.2).
- In-memory/File: dưới lock, snapshot key còn sống của collection theo prefix, trả ngoài lock, kiểm token giữa các key.
- Couchbase: KV range scan, `ScanOptions().IdsOnly(true)`; `PrefixScan(prefix)`, prefix rỗng → `RangeScan()`; id trả ngay khi SDK
  stream (không buffer, không sort). Cần **Couchbase Server 7.6+** (server cũ → `NotSupportedException` có `Fix:`, không kiểm lúc
  startup) và `Data Reader` (identity runtime chỉ data có quyền này — đã kiểm). Chi phí: mỗi id đọc một lần, tuyến tính theo
  collection. **Độ mới:** range scan đọc **snapshot trên đĩa** của từng vbucket — document ghi hoặc xoá ngay trước/trong lượt mà còn
  trong hàng ghi đĩa có thể thiếu / vẫn còn (EE 7.6.13: ngay sau 100 000 insert, một lượt thấy 55 823). "Tồn tại suốt lượt" trên
  Couchbase = "đã nằm trong snapshot của vbucket trước khi lượt bắt đầu" (đã xuống đĩa, cộng một độ trễ ngắn: ngay sau ack
  `PersistToMajority` của 200 key, các lượt thấy 184, 191, 197 rồi 200); job bỏ qua key mà `GetAsync` trả null và dựa vào lượt sau.
  Test Couchbase ghi không durability rồi lặp scan thường tới khi thấy các lần ghi (`CouchbaseScanWrites`); scan `ConsistentWith`
  mutation token không dùng được (với 100 000 token, `RangeScanCreate` không trả lời trong 15 phút; SDK 3.10).
- Cấm ở đường request: `ConstructorDependencies.Forbidden` có `IMaintenanceScanStore` — query handler, scope resolver và
  resolver tự cấp quyền nhận nó → một dòng startup `… takes IMaintenanceScanStore '…'`.
- Đo (V-CB11, opt-in `GAMESERVER_PERF=1`, `CouchbaseKeyScanTests`): 100 000 key dưới một prefix, 3 lượt:
  823–840 ms một lượt = **~120 000 key/giây**, key đầu sau 1–2 ms (EE 7.6.13 một node local, 2026-12-05).
  Chi phí tuyến tính: ước lượng ~8 s cho 1 triệu key trên cùng máy.
- Test: `StoreConformanceTests` (7 ca quét), `KeyScanQueryTests`, `InMemoryDocumentStoreScanTests`, `KeyScanJobTests`,
  `QueryStartupAndLimitTests`, `CouchbaseKeyScanTests`.

### Envelope analytics: `operation` và `actorId` (semantic với data team — FR-030..FR-037)

- Mọi dòng của event qua outbox (payment, `ledger`, `dev_command`, event game từ command) có `operation` (operation của command)
  ngay sau `receiptId`, rồi `actorId` khi actor khác player (so sánh ordinal; staff id của GM `staff-7`, hoặc actor system do consumer
  tự dựng — framework không tạo actor system khác player: tạo account dùng actor system với `ActorId` = player, nên không có key này).
  Command của chính player: không có `actorId`. Event best effort (login): không key nào.
- **Đổi ở slice 028 (FR-015, 028/BC-7):** entry ghi cho một player khác actor (`forPlayerId`, mục 28) mang `userID` = player đó và
  **không** `actorId` (trước: `actorId` có mặt khi khác `userID`, nên record của B sẽ mang id của A). Quy tắc mới: `actorId` chỉ có
  khi actor khác player của receipt **và** entry không tự nêu player của nó; `operation` vẫn có. Entry không có `playerId` (mọi command
  trước slice 028) giữ nguyên byte.
- Va chạm theo từng record: field của type tên `operation`/`actorId` bị bỏ (một Error mỗi type) chỉ trên record mà envelope ghi key
  đó; event best effort hoặc record không có actor khác giữ field cùng tên.
- `ledger` và `dev_command` thôi mang bản sao trong payload outbox (`LedgerFields.ActorId`, `DevCommandFields.Operation`/`ActorId`
  bỏ; `EconomyAnalytics.Fields(source, resource, delta, balanceAfter)`, `DevCommandAnalytics.Fields(actorType)`). Dòng giữ nguyên bộ
  key và giá trị (thêm `operation`), `schemaVersion` vẫn 1 — ghim bằng `AnalyticsLineParityTests` (fixture `analytics-lines-v080.json`
  tạo ở `v0.8.0`).
- `AnalyticsEnvelope(..., object Fields, string? Operation = null, string? ActorId = null)`: sink tự viết nhận cùng byte.

### Bỏ field rỗng theo type (semantic với code module — FR-040..FR-046)

- `AnalyticsEventType.Omit` (`AnalyticsFieldOmission`): `Null` (mặc định, như `v0.8.0`) bỏ field null cấp trên cùng; `Empty` bỏ thêm,
  đệ quy, member có giá trị `""`, `false`, mảng rỗng, object rỗng sau khi tỉa. Số giữ nguyên (cả 0). Phần tử mảng giữ vị trí: object
  trong mảng được tỉa (có thể thành `{}`), null/`""`/`false` trong mảng giữ.
- Áp một lần: `AddAnalyticsEvent` tỉa payload lưu trong receipt (`AnalyticsFields.Omit`); event emit (best effort) của type `Empty`
  được formatter tỉa trên bản sao (object của caller không đổi). `Omit` không lưu trong payload outbox. Type của framework giữ `Null`.
- Enum trong field: serializer mặc định ghi số — muốn chuỗi thì đặt `JsonStringEnumConverter` trên property.

### Retention analytics (semantic với vận hành — FR-050..FR-056)

- `RetainLocalDays` = N: khi start và mỗi lần đổi ngày UTC, sink chạy một lượt **nền** (`Task.Run`, cờ `Interlocked`: một lượt một
  lúc; đổi ngày khi lượt trước còn chạy → không chạy thêm, một Information) — không bao giờ dưới lock ghi (025 review r1 m1). Lượt xoá
  file dữ liệu của **mọi instance của game** trong thư mục (`AnalyticsFileNames.IsGameDataFile`: tên parse được, owner bắt đầu bằng
  `GamePrefix` = `{gameId}-` đã làm sạch) có ngày UTC trước hôm nay − N. File ngày hôm nay − N trở đi không bao giờ bị xoá.
  `StoppedAsync` chờ lượt đang chạy.
- Lock file: sink ghi lại lock của mình lúc start (giờ ghi = lần start cuối). Lượt xoá lock `.{gameId}-*.lock` của instance khác khi
  giờ ghi trước hôm nay − N **và** mở được với `FileShare.None` (`DeleteOnClose`): lock đang được giữ (pod sống) giữ nguyên. Một pod
  start lại đúng id đó trong khoảnh khắc lock bị giữ thì start lỗi một lần (dòng lock) và được orchestrator chạy lại. File khác giữ.
- **Marker deployment (025 review r1 M1)**: lúc start sink tạo `.{gameId}.{environmentId}.deployment` (làm sạch như tên file; nội dung
  là id gốc, nên hai deployment có id làm sạch trùng nhau vẫn phân biệt được); không bao giờ ghi đè marker có sẵn. Tên file không
  phân biệt được game `x` instance `y-pod1` với game `x-y` instance `pod1`, hay beta với uat (`AnalyticsFileNames.GamePrefix` doc,
  test `Two_games_sharing_a_directory_delete_nothing_of_each_other` ghim điều này) — nên mỗi lượt **bỏ qua toàn bộ** (không xoá file
  dữ liệu, không xoá lock) và log **một Error** khi thư mục có marker của deployment khác (hoặc không đọc được marker):
  `Fix: one analytics directory per deployment — …; delete a marker only after its deployment is removed for good`. Marker
  không ghi được lúc start → `GameServerStartupException`. Deployment chạy bản cũ (chưa có marker) không được bảo vệ.
- Mỗi file một `try/catch`: file không xoá được bị bỏ qua, lượt chạy tiếp; một Warning mỗi lượt (số file, thư mục); một Information
  khi có file bị xoá (tổng, bao nhiêu của instance khác). Lượt sau (ngày UTC sau) thử lại.
- **Một thư mục analytics cho mỗi deployment**: beta và uat của một game, hay game `x` và `x-y` (`x-` là prefix của `x-y-…`), không
  dùng chung một thư mục — dùng chung thì retention dừng (marker, ở trên) thay vì xoá file của nhau.
- Thư mục trên SSD / block volume (FG-064 e, nhắc lại): mỗi batch có record outbox `fsync` trên đường ack inline.
- Test: `AnalyticsFileSinkTests.Retention_deletes_old_files_of_every_instance_of_the_game`,
  `An_undeletable_file_does_not_stop_the_retention_pass`, `Retention_is_skipped_while_the_directory_holds_the_marker_of_another_deployment`,
  `Two_games_sharing_a_directory_delete_nothing_of_each_other`, `A_marker_name_shared_by_another_deployment_after_sanitizing_stops_retention`,
  `A_write_is_not_blocked_by_a_slow_retention_delete`, `Retention_deletes_the_unheld_lock_files_of_instances_last_started_before_the_horizon`.

### Deploy (slice 025 — 025 review r1 m3)

- **Không chạy lẫn hai bản**: dừng mọi pod `v0.8.0` trước khi start `v0.8.1`. Receipt của `v0.8.1` không còn `operation`/`actorId`
  trong payload outbox (BC-4); pod `v0.8.0` giao nó thì dòng analytics mất cả hai key. Game bump từ `v0.7.0` theo cùng luật.

### Breaking (slice 025 — so với `v0.8.0`)

| # | Thay đổi | Thấy ở đâu | Việc của game |
| --- | --- | --- | --- |
| BC-1 | `IKeyValueStore` thêm member trừu tượng `TouchAsync` | mọi store/decorator tự viết: CS0535 | cài (forward tới store bên trong; đếm như ghi) |
| BC-2 | `AnalyticsEnvelope` thêm hai tham số vị trí (`Operation`, `ActorId`) | code deconstruct nó hoặc chưa build lại (sink/test tự viết) | build lại; tạo với 6 tham số vẫn compile |
| BC-3 | Dòng analytics qua outbox thêm `operation` (luôn) và `actorId` (actor ≠ player); field cùng tên của event game qua outbox bị bỏ (envelope thắng, một Error mỗi type) | ingestion của data team (cột mới trên mọi event của command, ví dụ `payment`); event game có field như vậy | nhận cột mới; đổi tên field của game |
| BC-4 | `EconomyAnalytics.Fields`, `DevCommandAnalytics.Fields` bỏ tham số player/actor (và operation); `LedgerFields.ActorId`, `DevCommandFields.Operation`/`ActorId` bỏ; payload receipt không còn các key đó | code gọi helper; test đọc `actorId`/`operation` từ payload outbox | gọi chữ ký mới; đọc dòng record (key vẫn có, từ envelope) |
| BC-5 | `RetainLocalDays` xoá file cũ của **mọi** instance của game trong thư mục (và lock của instance đã chết); thư mục có marker của deployment khác → không xoá gì, một Error mỗi lượt | vận hành dùng chung một thư mục cho nhiều deployment cùng game id, hoặc game `x` và `x-y` | một thư mục analytics cho mỗi deployment |

## 28. Command có player thứ hai, chuyển claim, outbox theo entry, adapter outbox (slice 028 — FG-047 a/b/d, FG-064 c; FR-001..FR-016, FR-060..FR-064, FR-080, FR-081)

Ví dụ dùng: `identity.take_over_link` (PCR identity "Chuyển liên kết"). Viết module: `docs/guides/module-authoring.md` §3.2
(command đổi player khác); game: consumer guide §21.

### Counterparty (semantic với code module — FR-001..FR-009)

| Mục | Giá trị |
| --- | --- |
| Khai báo | `new CommandDescriptor(..., counterpartyTouches: [ids])` + `.WithCounterparty<TResolver>()`; `ICounterpartyResolver<TRequest> { string? Resolve(TRequest) }` thuần trên request (không store, clock, I/O; constructor theo luật dependency của query handler) |
| Startup (một dòng mỗi lỗi, có `Fix:`) | 0..2 id đã đăng ký, không trùng; `Touches + CounterpartyTouches ≤ 4` (`CommandDescriptor.MaxTouches`; nguyên tắc I của constitution: touch của counterparty tính vào 4); có touch ⇔ có resolver; không vừa scoped (024) vừa counterparty **[DEFAULT]**; touch của counterparty không là đích split 026 **[DEFAULT]** |
| Runner | id resolve **một lần mỗi lần chạy**, sau replay nhanh và guard, dùng lại mọi round / attempt, không bao giờ trên đường replay. Resolver ném `GameServerException` → trả nguyên; lỗi khác, id = player của actor, id không hợp lệ → một dòng Error `GameServer.Commands` + `INTERNAL`, không đọc gì. `null` = không counterparty (handler thấy `CounterpartyPlayerId = null`) |
| Đọc | key của counterparty nối vào cùng `GetManyAsync`, sau key của actor, trước key receipt; nạp vào dictionary riêng (receipt `SchemaVersions`, `updates`, replay không đổi). **Không** lease bởi `PerPlayerCommandLimiter`, **không** qua guard (ban, deletion) của counterparty: handler tự kiểm trạng thái B từ state đọc được |
| Context | `CounterpartyPlayerId`, `GetCounterparty<T>(id)` (null khi không có document; state **chưa lọc** — không trả cho actor, không vào analytics / outbox của actor; muốn cho actor xem thì lọc như `OtherPlayerStates`, review r1 m5), `SetCounterparty<T>(id, state)`; id ngoài `CounterpartyTouches`, không có counterparty, hoặc `SetCounterparty` lên document không tồn tại → `InvalidOperationException` (không bao giờ tạo dữ liệu của player khác). Member mặc định của `ICommandContext` ném `NotSupportedException` (implementer khác không vỡ) |
| Commit | ghi của counterparty theo cùng luật (đổi state mới ghi, `HardBytes` → `AGGREGATE_TOO_LARGE`, rev + 1), stage ngay sau ghi của actor; không write-back schema lười (026) cho document của counterparty **[DEFAULT]**. Receipt **không** chứa id hay aggregate của counterparty **[DEFAULT]**; chỉ entry outbox viết cho B mang `playerId` = B. Receipt của A hết hạn sau relay (slice 019) nên id đó đi cùng nó; receipt còn pending hoặc dead-letter khi B bị purge **giữ** `outbox[].playerId` = B (purge chỉ sửa receipt có `playerId` = B; tìm receipt của player khác theo entry cần index mới) — giới hạn đã biết (review r1 m6). Document mỗi transaction ≤ touch actor + touch counterparty + `MaxClaimMarkers` + 1 ≤ 7 |
| Không có | account initializer và query (FR-007) |

### Chuyển claim (semantic — FR-010, FR-011)

`ReassignClaimAsync(collection, key, expectedOwner, newOwner)` → `ClaimReassignment`: `Reassigned` (stage replace: `playerId = newOwner`,
`receiptId` = receipt này, `reassignedAtUtc` = thời điểm attempt, giữ mọi field khác như `attributes`, `linkedAtUtc`), `Missing`,
`OtherOwner`, `AlreadyNewOwner` (claim đã của `newOwner`; slice 028 thêm giá trị thứ tư so với FR-010 để handler phân biệt "đã là của
caller" với "player thứ ba"). Cùng luật collection như `ClaimAsync`, hai owner ∈ {actor, counterparty} và khác nhau, tính vào
`MaxClaimMarkers`. Ngoài command không có reassign: `ClaimStore` vẫn insert-only **[DEFAULT]**.

**Document thiếu của counterparty (review r2 C1).** Handler có thể quyết định dựa trên việc một document của counterparty **không
tồn tại** (take-over mapping mồ côi: holder không có profile). Command không bao giờ tạo document của player khác nên không ghi được
document thiếu đó, và không store nào kiểm lại lần đọc lúc commit. Vì vậy mọi commit **có chuyển claim** đọc lại, **sau khi stage
replace của marker**, các key của counterparty mà bundle read thấy thiếu; nay có document → `StaleReadException` → runner chạy lại
command trên dữ liệu mới (tối đa 3 round, sau đó `CONCURRENT_UPDATE`). Bảo đảm: với writer tạo document thiếu **và ghi marker đó
trong cùng transaction** (tạo tài khoản: ghi lại anchor mapping + insert profile), hai bên được tuần tự hoá — store local: commit
nguyên tử và kiểm version của marker đã đọc; Couchbase: ghi đã stage chặn transaction khác, replace kiểm CAS, đọc trong transaction
trả nội dung của attempt đã commit trước khi unstage (chưa chạy trên cluster). Thứ tự "stage rồi mới đọc lại" là bắt buộc: với
`UseGetMulti` replace lấy CAS lúc stage chứ không phải lúc đọc claim. Không bảo đảm với writer tạo document mà không ghi marker.
Chi phí: thêm một lần đọc chỉ khi counterparty có document thiếu; commit không chuyển claim và take-over thường không đọc thêm.

### Outbox theo entry (semantic với data team — FR-013..FR-015)

- `OutboxEntry.PlayerId` tuỳ chọn (JSON `playerId`, chỉ ghi khi có); delivery dùng player của entry, không có thì player của receipt.
  Receipt không dùng nó giữ nguyên byte (golden 024).
- `AddOutbox(kind, payload, forPlayerId)`, `AnalyticsOutbox.AddAnalyticsEvent(ctx, type, fields, forPlayerId)`,
  `AddAudit(..., targetPlayerId)`; `forPlayerId` phải là actor hoặc counterparty (khác → `InvalidOperationException` → `INTERNAL`).
- Analytics: record mang `userID` = player của entry, không `actorId` (mục 27, 028/BC-7). Projection `gm_audit` lưu `playerId` = player
  đó (purge của player đó ẩn danh nó) và giữ `actorId` (audit GM cần actor; không phải file analytics).

### Adapter outbox (semantic với code adapter — FR-060..FR-064)

- `AdapterOutbox` (singleton DI): `StageAsync(ITransactionContext tx, AdapterOutboxBatch batch)` trong transaction của adapter,
  `RelayAsync(batch, ct)` sau commit (best effort, lỗi để sweeper; không ném vì relay). `AdapterOutboxBatch(playerId, operation,
  batchId)` với `AddOutbox(kind, payload, forPlayerId?)` và `AddAnalyticsEvent(type, fields, forPlayerId?)` (cùng luật field như
  `AnalyticsOutbox`).
- Carrier: document dạng receipt, id `ReceiptIds.Compute("adapter", playerId, operation, batchId)` (cùng batch id = cùng carrier, chèn
  chỉ khi chưa có: idempotent), `actorType = System`, `resultCode = OK`, không result, không aggregate, `outboxPending = true`, entry id
  `<receiptId>:<n>`. `playerId` phải là player id (`^[A-Za-z0-9_-]{1,64}$`, khác → `ArgumentException` ở constructor của batch; review
  r1 m7). Luật (vi phạm → `InvalidOperationException` trước mọi ghi): `operation` dạng `<module>.<name>` và không phải command
  đã đăng ký; 1..16 entry; kind đã đăng ký với relay; kích thước ≤ `ReceiptMaxBytes` (mục 22); `forPlayerId` chỉ là player của batch.
- Purge và hết hạn xử lý carrier như receipt của `playerId` (slice 019). Chọn: command trước; ngoài command mà cần bền thì
  `AdapterOutbox`; `IAnalyticsEmitter.TryEmit` vẫn best effort (analytics guide, consumer guide §21.4).
- Luật kiến trúc: adapter outbox không phải receipt writer của command (không aggregate, namespace id riêng).

### Details lỗi `subject` / `retry` (semantic với client — FR-080, FR-081)

- Core `ErrorDetails`: `subject=target` = lỗi nói về player mà request nhắm tới (không phải session đang gọi); `retry=new_request` =
  attempt **này** không commit gì và gửi lại cùng request id không bao giờ thành công (một attempt trước cùng id vẫn có thể đã commit:
  client làm mới state trước khi báo thất bại; review r1 m3).
- `GameServerException.RetryWithNewRequestId = true` → `ExceptionMiddleware` gộp `retry=new_request` vào details của exception (không
  có thì không thêm). `GameServerException.AboutTarget = true` (review r1 m1) → gộp `subject=target` cùng cách; một
  `CommandOutcome.Reject` mã non-200 đặt thẳng `subject=target` trong details. Framework không đặt `subject=target` ở đâu: mọi lỗi về
  player kia của take-over (`LINK_HOLDER_*`, `LINK_NOT_CONFLICTED`) là mã nghiệp vụ HTTP 200, không tới luật session của SDK. Response
  của command (`CommandResponse`) không đổi. SDK cũ bỏ qua key lạ (hành vi như trước).

### Breaking (slice 028 — so với `v0.8.0` + 025..027)

- 028/BC-3: `OutboxDelivery.PlayerId` là player của entry khi entry nêu player (consumer outbox tự viết đọc nó là "player mà entry
  nói tới"); command không có counterparty không đổi.
- 028/BC-5: `OutboxEntry`, `AccountLoginWrite` thêm member (hình record), constructor `CommandDescriptor` thêm tham số tuỳ chọn: biên
  dịch lại (tương thích source). `ICommandContext` thêm member mặc định; store tự viết không đổi. `LoginCompletion` (identity adapters):
  constructor thêm tham số `DefaultDisplayNames` (DI dựng: không đổi gì; tự `new` thì lỗi compile — lấy từ DI hoặc truyền vào),
  `CompleteAsync` thêm tham số tuỳ chọn cuối `bool verifyMapping = false` (binary: biên dịch lại) (review r1 m4).
- 028/BC-7: record analytics của entry có `playerId` riêng không có `actorId` (mục 27).
