# PCR — Unity client SDK

Gói UPM `com.gameserver.client` (slice 006, version 0.7.0 — lockstep với contract `.proto` của server và với version framework
`GameServerFrameworkVersion`, slice 013; `VersionTests` kiểm hai giá trị bằng nhau). Nguồn: SDK-01..04,
API-09/10, IDN-10, GATE-02, TIME-01, CFG-03; slice 014 (FG-021, FG-026, FG-028): code sinh từ catalog của server, typed
accessor của section; slice 015 (FG-019, FG-024): version config client, cache config bền, nén `GetConfig`; slice 016 (FG-013, FG-022, FG-029): cờ người
chơi mới, request id của caller, pending store, section không đọc được; slice 020 (FG-047c, phát hành v0.8.0): `SendQueryAsync`. Đúng với framework v0.7.0 (phát hành / released 2026-11-04).

## Gói (semantic với client)

| Thành phần | Nội dung |
| --- | --- |
| `Runtime/Core` | `GameServerClient`, `SectionStore`, `SectionKey`/`SectionKey<T>`/`SectionTable`/`SectionRead`, `GameServerError`, transport/clock/delay/session/config interfaces, `HttpClientTransport` |
| `Runtime/Unity` | `UnityWebRequestTransport`, `UnityConfigCache` (chỉ biên dịch trong Unity, `#if UNITY_5_3_OR_NEWER`) |
| `Runtime/Core` (slice 015) | `PersistentConfigCache` (public), `ConfigCacheFormat`, `CacheFileOps`, `AssemblyInfo` (internal; `InternalsVisibleTo("GameServer.Client.Tests")`) — mục "Cache config bền" |
| `Runtime/Generated` | code **commit**, sinh bởi WireGen (`sdk/GameServer.Client/wiregen.json`, mục "Code sinh" dưới): protoc C# của `core.proto`, `identity.proto`, `economy.proto`, `iap.proto` và `FrameworkRoutes.cs`, `FrameworkSections.cs`. Build `sdk/GameServer.Client` không ghi vào gói (slice 014, BC-6) |
| `Runtime/Plugins/Google.Protobuf.dll` | 3.36.2 netstandard2.0 = version server pin (API-09); auto-referenced |
| `Runtime/Plugins/System.Runtime.CompilerServices.Unsafe.dll` | 4.5.2 netstandard2.0 — phụ thuộc của Google.Protobuf mà profile Unity không có trên Android (V7: thiếu thì IL2CPP build fail "Unable to resolve reference") |
| `Runtime/link.xml` + `Editor/LinkXmlProvider.cs` | preserve `Google.Protobuf` và `GameServer.Client`; provider đưa link.xml cho Unity linker (Unity không tự đọc link.xml trong package). **Game phải tự preserve assembly chứa message proto của game** (KestrelDemo: `Assets/link.xml` → `SampleGame.Client`) |
| `Runtime/Unity/UnityWebRequestTransport` | gọi từ main thread; huỷ (`CancellationToken`) được chuyển về main thread để `Abort`; lỗi khi khởi tạo request → `TransportException`, tài nguyên được dispose |
| Client mẫu | **không** nằm trong gói: project Unity 6 `samples/SampleGame/KestrelDemo` tham chiếu gói bằng `file:` (login → config → battle → shop, log trên màn hình); code sinh bởi WireGen (`samples/SampleGame/wiregen.json`) ở
`Assets/SampleGame/Generated`: `SampleGame.cs`, `SampleCounter.cs`, `SampleGameRoutes.cs`, `SampleGameSections.cs`; script
dùng `SampleGameRoutes.BattleStart`/`BattleEnd`/`ShopBuy`, `Sections.Register(SampleGameSections.Table)` và
`Sections.Get(FrameworkSections.Wallet)`. `serverUrl` mặc định `http://localhost:5080/` = cổng của flavor local (slice 011; `SmokeBuild.cs` và `smoke-build.ps1` dùng cùng giá trị) |

Yêu cầu: Unity 2021.3+ (C# 9, .NET Standard 2.1). Code SDK giữ C# 9, không `record`/`init`. `.meta` được commit (cài qua git URL).

## Hành vi (semantic)

- **Header**: mọi request có `X-Request-Id` (UUID), `X-Client-Version`, `X-Platform`, `X-Build-Id` (tên = `GateHeaders` của server);
  request cần session có `Authorization: Bearer <token>`; token không bao giờ nằm trong body.
- **Command**: body serialize **một lần**, mọi lần retry gửi lại đúng mảng bytes đó cùng `X-Request-Id` **và cùng token** (đọc một lần
  trước vòng retry) → server replay, một hiệu ứng. Khi server đã trả lời, `SendCommandAsync` **không ném lỗi**: refetch section thất bại
  → `SectionsStale = true`, result không đọc được → `ResultUnreadable = true` (game retry bằng request mới sẽ áp dụng hai lần).
  `CommandResult.Result` được parse cho **mọi answer đã commit** (`OK`, hoặc code nghiệp vụ có receipt từ
  `CommandOutcome.Commit(result, code)`, ví dụ `PURCHASE_PARKED`, `BATTLE_EXPIRED`; replay trả lại result đã commit); null khi câu
  trả lời là từ chối (không receipt, server không gửi result) hoặc khi bytes không đọc được (v0.8.0 gate F1; trước đó chỉ `OK`).
- **Login không tự retry** khi kết quả không chắc (mất response, timeout, 503, 500): server không khử trùng login và mỗi login thu hồi
  phiên cũ, một bản trùng đến muộn sẽ làm phiên client đang giữ bị `SESSION_REPLACED`. Chỉ retry câu trả lời chứng minh không có gì
  được commit: `RATE_LIMITED` (guest và provider) và, **chỉ guest login**, 409 `CONCURRENT_UPDATE` (slice 022: đã trả lời nên không
  có bản trùng muộn, chỉ mapping có thể đã ghi; cùng bytes, `retry_after_ms`, `MaxRetries`, `MaxRetryAfter`). Provider login không
  retry 409 (code Play Games dùng một lần). `NETWORK_ERROR` → game gọi login lại.
- **Commit theo mã** (slice 022, FG-034): `ErrorCodes.IsDefinitelyNotCommitted(code)` / `GameServerError.IsDefinitelyNotCommitted`
  = true chỉ cho mã mà server trả lời lần thử này trước hoặc thay cho mọi commit của nó (allow-list: `BAD_REQUEST`,
  `UNAUTHENTICATED`, `FORBIDDEN`, `NOT_FOUND`, `METHOD_NOT_ALLOWED`, `PAYLOAD_TOO_LARGE`, `UNSUPPORTED_MEDIA_TYPE`, `RATE_LIMITED`,
  `MAINTENANCE`, `UPDATE_REQUIRED`, `IDEMPOTENCY_PAYLOAD_MISMATCH`, `CONCURRENT_UPDATE`, `ACCOUNT_SUSPENDED`, `ACCOUNT_DELETED`,
  `SESSION_REPLACED`, `IDENTITY_CONFLICT`, `SWITCH_ACCOUNT`, `CSRF_FAILED`, `IDENTITY_PROOF_INVALID`, `PROVIDER_UNAVAILABLE`,
  `AGGREGATE_VERSION_AHEAD`, `AGGREGATE_UNREADABLE`, `STORE_UNAVAILABLE`, `AGGREGATE_TOO_LARGE`, `COMMAND_OUTPUT_TOO_LARGE`); mọi mã
  khác (`OK`, `COMMIT_UNKNOWN_RETRY`, `INTERNAL`, `REQUEST_TIMEOUT`, `NETWORK_ERROR`, `INVALID_RESPONSE`, mã lạ) = không rõ (false).
  `ErrorCodes.IsDefinitelyNotCommitted(code)` nói về **một lần thử**; `GameServerError.IsDefinitelyNotCommitted` nói về **cả lời
  gọi SDK** (mọi lần thử cùng request id, review r1 C1): true chỉ khi mã nằm trong allow-list **và** không lần thử trước nào của
  lời gọi mất response hoặc nhận mã không rõ (`COMMIT_UNKNOWN_RETRY`, `REQUEST_TIMEOUT`, 502 của proxy) —
  `GameServerError.EarlierAttemptMayHaveCommitted` cho biết điều đó. Khi đó entry chờ của command được giữ (resend cùng id sẽ
  replay). `ResendPendingAsync`, và `SendCommandAsync` với id của game còn trong kho chờ, bắt đầu ở trạng thái không rõ (review r2
  C1): entry tồn tại vì một lời gọi trước (có thể ở lần chạy app trước) không rõ kết quả. Gửi lại id đang chờ qua
  `SendCommandAsync` (review r3): ghi lại giữ thời điểm của lần gửi đầu; id `Expired` hoặc `OtherPlayer` bị từ chối
  (`InvalidOperationException`), cùng id khác bytes/route bị từ chối (`ArgumentException`), trước mọi request. Chưa có session
  (review r4 m1): ném `UNAUTHENTICATED` phía client trước, entry giữ nguyên; với id đang chờ, lỗi đó có `IsDefinitelyNotCommitted`
  false. Login không bao giờ gửi lại lần thử không rõ, nên với login nghĩa của mã là nghĩa của cả lời gọi. Mã nghiệp vụ trong
  `CommandResult.Code` có thể đã commit (`CommandOutcome.Commit(result, code)`): `CommandResult.Committed` = `ReceiptId` khác rỗng
  (review r1 M1); false = câu trả lời này là từ chối, còn `CommandResult.EarlierAttemptMayHaveCommitted` true thì lần thử/lời gọi
  trước cùng id vẫn có thể đã commit (review r2 m1). Hằng mới: `Internal`, `Forbidden`, `NotFound`,
  `MethodNotAllowed`, `PayloadTooLarge`, `UnsupportedMediaType`, `IdempotencyPayloadMismatch`, `CsrfFailed`, `StoreUnavailable`,
  `AggregateTooLarge`; mọi hằng có XML doc (HTTP, retryable, nghĩa commit). Test guard: mọi mã của `CoreErrorCodes` và mọi mã
  non-200 của Identity, Iap, Economy, Gm nằm trong allow-list hoặc danh sách "có thể đã commit" của SDK.
- **Retry** (request idempotent, mặc định 4 lần sau lần đầu): lỗi mạng/không có response, mã `retryable` (`COMMIT_UNKNOWN_RETRY`,
  `CONCURRENT_UPDATE`, `RATE_LIMITED`, `REQUEST_TIMEOUT`), response không phải Protobuf của server (200 HTML của proxy/captive portal,
  502/503/504). Chờ `max(200 ms × 2^n ≤ 5 s ± 20 %, retryAfterMs)`; `retryAfterMs` > `MaxRetryAfter` (30 s) → kết thúc ngay, game
  quyết định. Hết lượt → `GameServerException(NETWORK_ERROR | mã cuối)`. Options sai (BaseUrl không kết thúc `/`, jitter ngoài 0..1…) →
  `ArgumentException` khi tạo client.
- **200 phải là Protobuf** của server; login không có token hoặc command không có `code` → `INVALID_RESPONSE`, không tạo phiên.
- **Không retry**: mã nghiệp vụ (HTTP 200 + `code` ≠ OK → `CommandResult.Code`), lỗi 4xx, và các mã có sự kiện dưới đây.
- **Provider** (slice 009): `LoginWithProviderAsync(ProviderCredential, switchAccount = false)` — như login guest (không retry khi
  mơ hồ), gửi kèm token hiện có để server trả `SWITCH_ACCOUNT` (phiên giữ nguyên) thay vì rời player hiện tại; game hỏi người chơi
  rồi gọi lại với `switchAccount: true` và **proof mới** (mã Play Games dùng một lần). `LinkProviderAsync(credential)` là command
  (retry cùng bytes, server replay mà không xác minh lại): `OK` (`AlreadyLinked`), `PROVIDER_ALREADY_LINKED`; ném
  `IDENTITY_CONFLICT` (409, details `provider`) khi identity thuộc player khác — không merge. `IDENTITY_PROOF_INVALID` → lấy proof mới;
  `PROVIDER_UNAVAILABLE` → thử lại sau (link tự retry cùng bytes: với mã Play Games dùng một lần, retry có thể kết thúc bằng
  `IDENTITY_PROOF_INVALID` → lấy mã mới). Lỗi `ACCOUNT_DELETED`/`ACCOUNT_SUSPENDED` từ `LoginWithProviderAsync` nói về tài khoản
  đích: SDK vẫn phát `AccountBlocked` nhưng **không xoá** phiên hiện tại.
- **Xoá tài khoản** (slice 010, PRIV-01): `RequestAccountDeletionAsync()` là command (retry cùng bytes). `OK` → SDK xoá phiên và
  section, phát `AccountBlocked` với mã `ACCOUNT_DELETED` (`CodeNumber = -1`, `HttpStatus = 0` — quy ước lỗi do client dựng) và
  `Details["purgeAfter"]` (`GameServerClient.PurgeAfterDetail`, `yyyy-MM-ddTHH:mm:ssZ`). `GameServerException(ACCOUNT_DELETED)` từ
  lời gọi này **cũng** nghĩa là xoá đã commit (retry sau khi mất response): phiên và section đã xoá, `Details["purgeAfter"]` có
  ngày xoá. Mọi `ACCOUNT_DELETED` khác (login, request) mang `purgeAfter` khi tài khoản đang chờ/đang purge; game hiển thị ngày và
  hướng dẫn liên hệ hỗ trợ (huỷ chỉ do GM). Sau purge, credential cũ đăng nhập thành player mới.
- **Sự kiện**: `SessionReplaced` (xoá token; **không** tự đăng nhập lại), `AccountBlocked` (`ACCOUNT_SUSPENDED`, `ACCOUNT_DELETED` —
  xoá token, `SWITCH_ACCOUNT` — giữ token), `Maintenance`, `UpdateRequired`, `ConfigVersionChanged(version)`, `Sections.SectionChanged(id)`,
  `Sections.AvailabilityChanged(id)`, `Sections.SectionsReset(reset)` (mục "Sự kiện của section store").
  Handler của game ném lỗi → SDK bắt, báo qua `HandlerFailed`, xử lý request không bị ảnh hưởng; handler của `HandlerFailed` ném lỗi
  thì bị bỏ qua (review r1 M2).
- **Section** (API-10): login áp dụng thành một lô (xoá, ghi, đánh dấu, rồi mới phát sự kiện); snapshot chỉ ghi khi `rev` ≥ rev cục bộ (snapshot đến muộn không làm lùi); update `full` áp dụng nếu `newRev ≥ rev` cục bộ;
  một snapshot không nhất quán chéo section: trên Couchbase các section của nó có thể đến từ hai commit khác nhau (đọc song song), nên game không suy section này từ section kia của cùng snapshot; vì `Set` không lùi, update của command và snapshot lệch đến theo thứ tự nào cũng kết thúc ở rev mới nhất (slice 022, FG-031; local store tái hiện bằng `StoreFaultInjector.InterleaveNextGetMany`);
  update không `full` chỉ áp khi `baseRev = rev` và `newRev = baseRev + 1`, nếu không SDK gọi snapshot cho đúng section đó.
- **Thời gian**: `ServerNow` = mốc giờ server tại trung điểm round trip + thời gian trôi trên **đồng hồ monotonic** của máy (đổi giờ
  máy không ảnh hưởng). Giữ mẫu có round trip nhỏ nhất; mẫu tệ hơn > 1,5× (+50 ms) bị bỏ.
- **Config** (slice 015, BC-4): `ServerConfigVersion` = `config_version` không rỗng cuối cùng (version server, chỉ để đối chiếu receipt);
  `ClientConfigVersion` (mới) = `client_config_version` khi server gửi, nếu không thì `config_version` (server trước 015). Login,
  snapshot, command và error envelope cập nhật cả hai. `ConfigOutdated` và `ConfigVersionChanged(version)` theo version **client**
  (sự kiện một lần mỗi version mới): sửa file chỉ server không còn làm client tải lại. `RefreshConfigAsync` gửi `Config.Version`;
  `not_modified` → không tải (cache giữ theo version khác được đánh khoá lại một lần bằng chính file của nó); có file → lưu dưới
  version client của response. Server trả `not_modified` cho cả version server mà SDK trước 0.7.0 giữ.
- **Nén** (slice 015): SDK không đặt `Accept-Encoding` và không có bộ giải nén; server chỉ nén khi request xin. `HttpClientTransport`
  với `HttpClient` không có `AutomaticDecompression` không gửi header → identity. Kết quả theo nền tảng ở bảng "Nén theo nền tảng".

## Cache config bền (semantic với client — slice 015, FG-019, SDK-02)

`PersistentConfigCache : IConfigCache` (`Runtime/Core`, C# 9, netstandard2.1, không phụ thuộc UnityEngine), opt-in:

```csharp
var client = new GameServerClient(options, new UnityWebRequestTransport(), config: UnityConfigCache.Create(environmentName));
```

`UnityConfigCache.Create(environmentName)` = `new PersistentConfigCache(Path.Combine(Application.persistentDataPath,
"gameserver-config", environmentName))`; tên môi trường phải là tên thư mục đơn (1–64 ký tự `a-z`, `0-9`, `.`, `_`, `-`; không bắt đầu hay kết thúc bằng `.`;
không phải tên thiết bị Windows `con`, `prn`, `aux`, `nul`, `com1`–`com9`, `lpt1`–`lpt9`; **cùng một luật trên mọi nền tảng**, sai →
`ArgumentException`, `null` → `ArgumentNullException`) — **một thư mục cho mỗi môi trường server** (local, dev, beta, live không
dùng chung cache). Luật nằm ở `PersistentConfigCache.FolderNameProblem(string)` (**public** từ slice 022, FG-032, `Runtime/Core`;
`public const int PersistentConfigCache.MaxFolderNameLength = 64`; overload hai tham số vẫn internal), không dùng
`Path.GetInvalidFileNameChars()`; `localhost:5080` bị từ chối ở mọi nơi (dùng `localhost-5080`). Game đặt tên trong settings của
client (vd. `local`, `live`), không suy ra từ URL. Trên iOS thư mục được loại khỏi backup iCloud/iTunes
(`UnityEngine.iOS.Device.SetNoBackupFlag` trên **thư mục**, vì `File.Replace` tạo file mới và mất cờ đặt trên file; kiểm ở T058). Thành viên:
`FileName` (`gameserver-config.bin`), `Folder`, `Version`, `Files`, `LoadProblem`, `WriteProblem`, `Store(version, files)`.

- **Container v1** (một file mỗi thư mục, little-endian): magic `GSCC`, format version `1` (u16), reserved (u16), độ dài payload
  (u32), payload (version UTF-8 1..256 byte, số file, mỗi file: tên UTF-8 1..1024 byte + nội dung), SHA-256 của payload. Format
  khác = version format khác; version không biết → cache rỗng. Không mã hoá (config client-visible vốn được gửi cho mọi client).
- **Load** (constructor): đọc `gameserver-config.bin`, nếu thiếu hoặc hỏng thì thử `gameserver-config.bin.tmp` hợp lệ; mọi file
  hỏng (rỗng, cắt, thừa byte, sai magic, format lạ, hash sai, UTF-8 sai, tên trùng, không đọc được) → cache rỗng và
  `LoadProblem` nêu lý do; **không bao giờ ném** vì I/O hay format. Độ dài được so với số byte còn lại (không cấp phát theo độ dài
  giả).
- **Store**: bộ nhớ trước (SDK thấy version mới ngay), rồi ghi temp + `Flush(true)` + `File.Replace` (main có) / `File.Move` (main
  chưa có); chết process ở bất kỳ bước nào → lần start sau load bản cũ hoặc bản mới, không bao giờ trộn. Ghi lỗi → giữ trong bộ
  nhớ, `WriteProblem` có lý do, không ném. Store trùng version và nội dung với file đang có → bỏ qua. Giữ một version.
- Tên file config từ server chỉ là dữ liệu trong container, không bao giờ thành đường dẫn. Thư mục chỉ chứa `gameserver-config.bin`
  (và `.tmp` khi đang ghi).
- **Luồng**: không thread-safe; dùng từ main thread (như `GameServerClient`). Ngân sách (SC-006): load và save 1 MiB ≤ 50 ms
  ngoài Unity — đo trên ổ C: (`%TEMP%`, nơi `persistentDataPath` nằm trên Windows): save p95 11–15 ms, load p95 5–9 ms.
- Với cache: lần mở app thứ hai có config trước login; khi version client không đổi (kể cả khi sửa file chỉ server), không tải gì.

**Nén theo nền tảng** (V8, slice 015):

| Nền tảng | `Accept-Encoding` mặc định | Nhận được | Kiểm |
| --- | --- | --- | --- |
| Editor (Windows), Unity 6000.3.22f1 | `deflate, gzip` | gzip, giải nén trước `downloadHandler.data` | T008 (probe), T051 (KestrelDemo E2E: bundle gzip 494 B, parse đúng) — **đạt** |
| Windows player (Mono) | `deflate, gzip` | gzip, giải nén | T008 — **đạt** |
| Android IL2CPP | — | — | T058 — **chờ** (thiết bị, owner) |
| iOS IL2CPP | — | — | T058 — **chờ** (macOS, owner) |

`br` không được Unity gửi cũng không giải được (`Unrecognized content-encoding`), nên server không bao giờ gửi `br` cho Unity. Nhánh
R13 (SDK tự giải gzip) **không** cần cho Editor/Windows: không có `ConfigBody.cs` trong gói. Nền tảng nào gửi `Accept-Encoding`
mà không giải → đặt `GameServer:ConfigCompression=false` cho deployment phục vụ nền tảng đó.

**File mới của gói** (slice 015, `.meta` viết tay, GUID mới, gói vẫn `0.7.0`): `Runtime/Core/AssemblyInfo.cs`
`3e6695fab49449a29555de642e16ecf5`, `CacheFileOps.cs` `bf7415ae02eb4819bcbd4c71c53c1c09`, `ConfigCacheFormat.cs`
`6c6977f541934d66b0d8df4f353e1eb8`, `PersistentConfigCache.cs` `b40d338fb610404aaa389a71317a5e30`, `Runtime/Unity/UnityConfigCache.cs`
`861c6bc8a2c54ea788e6dd388633d9d8`.

## Code sinh từ wire contract (semantic với client — slice 014, FG-021, FG-026, FG-028)

Nguồn: catalog của SampleHost (flavor Local, PCR platform mục 20) qua `--export-wire-contract`, cùng protoc pin của framework.
Mọi file sinh có header `<auto-generated>` "Generated by GameServer.WireGen (framework 0.7.0) …" (route/section) hoặc header
của protoc, UTF-8 không BOM, LF; không timestamp, path, user, máy.

**Layout `Runtime/Generated/`** (`by-root`: protoc output nằm dưới thư mục của proto trong root của nó):

| File | Nội dung |
| --- | --- |
| `gameserver/core/v1/Core.cs` | `core.proto` (root `proto/`, lồng theo thư mục), namespace `GameServer.Protocol.Core.V1` |
| `Identity.cs`, `Economy.cs`, `Iap.cs` | `identity.proto`, `economy.proto`, `iap.proto` (root = thư mục `Protos` của module, nên phẳng) |
| `FrameworkRoutes.cs` | route player-facing của framework (origin `framework`, surface `PlayerApi`/`Host`, profile Player/Public/Dev, không service-only; **không** `gm.*`, không health probe `/health/live`, `/health/ready` — route `Host` không version chỉ dành cho load balancer) |
| `FrameworkSections.cs` | section client-visible của framework: typed key, id và `Table` |

**`FrameworkRoutes`** (namespace `GameServer.Client`; giá trị tương đối với `BaseUrl`, không có `/` đầu; mỗi route có
`…Method` ngay sau nó; thứ tự ordinal theo tên route):

| Member | Giá trị | `…Method` |
| --- | --- | --- |
| `CheatGrant` | `api/v1/cheat/grant` | `POST` (profile Dev: chỉ server Development/Test) |
| `IapPurchase` | `api/v1/iap/purchase` | `POST` |
| `IdentityLink` | `api/v1/identity/link` | `POST` |
| `IdentityLoginGuest` | `api/v1/identity/login/guest` | `POST` |
| `IdentityLoginProvider` | `api/v1/identity/login/provider` | `POST` |
| `IdentityLogout` | `api/v1/identity/logout` | `POST` |
| `IdentityRequestDeletion` | `api/v1/identity/delete-account` | `POST` |
| `IdentitySetDisplayName` | `api/v1/identity/display-name` | `POST` |
| `PlatformConfig` | `api/v1/config/get` | `POST` |
| `PlatformReceipt(string receiptId)` | `"api/v1/player/receipts/" + Uri.EscapeDataString(receiptId)` | `GET` |
| `PlatformSnapshot` | `api/v1/player/snapshot` | `POST` |
| `PlatformTime` | `v1/time` | `GET` |

Helper có tham số nhận tham số theo thứ tự template, tên như trong template (keyword C# thêm `@`), mỗi giá trị qua
`Uri.EscapeDataString`. Hằng route của `GameServerClient` giữ nguyên giá trị và được định nghĩa từ code sinh:
`LoginRoute` = `IdentityLoginGuest`, `ProviderLoginRoute` = `IdentityLoginProvider`, `LinkRoute` = `IdentityLink`,
`LogoutRoute` = `IdentityLogout`, `DeleteAccountRoute` = `IdentityRequestDeletion`, `SnapshotRoute` = `PlatformSnapshot`,
`ConfigRoute` = `PlatformConfig`, `TimeRoute` = `PlatformTime`. `Runtime/Core` và `Runtime/Unity` không có literal route
nào (`SdkRouteTests`: member ↔ catalog, giá trị cũ, quét literal).

**`FrameworkSections`**: `Inventory` (`SectionKey<GameServer.Modules.Economy.Protocol.V1.InventoryState>`) / `InventoryId =
"inventory"`, `Profile` (`…Identity.Protocol.V1.ProfileState`) / `ProfileId = "profile"`, `Wallet`
(`…Economy.Protocol.V1.WalletState`) / `WalletId = "wallet"`, `Table` (ba key trên). Section không kiểu ở server (mapper
không có message type) chỉ sinh `XId` với comment "(registered without its message type: no parser)".

**Typed accessor (`SectionStore`, additive — API cũ giữ nguyên):**

- `SectionKey` (id + `Parser`), `SectionKey<T>` (sealed, `TypedParser`), `SectionTable(params SectionKey[])` (id trùng trong
  một bảng → `ArgumentException`), `SectionRead` { `Absent`, `Unknown`, `Parsed` }.
- Constructor của `SectionStore` đăng ký `FrameworkSections.Table`. `Register(table)`: game đăng ký bảng của mình
  (`GameSections.Table`) **một lần** sau khi tạo client; cùng id + cùng kiểu message lặp lại → không làm gì; cùng id khác kiểu →
  `ArgumentException` và không key nào của bảng được đăng ký. `Clear()` xoá section và mọi dấu unavailable, giữ bảng, phát sự
  kiện (mục "Sự kiện của section store").
- `IsKnown(id)`; `Get<T>(SectionKey<T>)` → message đã parse hoặc null khi chưa có; `TryRead(id, out IMessage? message)` →
  `Absent` (chưa nhận), `Unknown` (không bảng nào biết id: giữ raw trong `All`/`TryGet`, **không bao giờ** parse — server mới hơn
  client), `Parsed`.
- `Get<T>(id, parser)`, `TryGet`, `RevOf`, `Set`, `Apply`, `HandlerFailed` không đổi; id lạ vẫn được lưu raw. `SectionChanged`
  phát thêm cho section bị xoá và section được giữ (slice 022, mục "Sự kiện của section store").

**Cặp version (semantic với consumer):** `Grpc.Tools` 2.84.0 (protoc `libprotoc 35.1`) sinh code; `Google.Protobuf` 3.36.2
chạy code đó (`Runtime/Plugins/Google.Protobuf.dll` = version pin CPM của server). `VersionTests` (Architecture) so product
version của dll (phần trước `+`) với `Google.Protobuf` trong `Directory.Packages.props` và pin `Grpc.Tools` của WireGen với CPM;
WireGen so `frameworkVersion`/`protobufVersion` của export và `Grpc.Tools`/`Google.Protobuf` của host consumer với pin của nó
(lệch → exit 1, nêu hai version và bên phải đổi). Đổi một version = đổi cả cặp cùng commit.

**`.meta` (gói UPM):** mọi file và thư mục dưới `sdk/unity/com.gameserver.client/` có `.meta` commit (gói cài qua git URL là
read-only; qua `file:` Unity sẽ tự tạo GUID ngẫu nhiên). File sinh mới trong gói cần `.meta` viết tay (mẫu `MonoImporter` của
`Iap.cs.meta`, GUID mới duy nhất): `FrameworkRoutes.cs.meta` `bd61226bd3304be08b906085cc633b4e`, `FrameworkSections.cs.meta`
`a3b2b6d27b8d450fac078e2d5ef0d744`. `UnityPackageMetaTests` kiểm: mỗi mục có `.meta`, GUID đã ghi không đổi, GUID không trùng,
`package.json` `0.7.0`, tên asmdef. WireGen không bao giờ đọc, ghi hay xoá `.meta`; trong project Unity (KestrelDemo, client
game) Unity tạo `.meta` khi import và game commit nó (tool in "new file … commit .meta").

**Sinh lại (BC-6):** `sdk/GameServer.Client/GameServer.Client.csproj` không còn `Grpc.Tools`/`<Protobuf>` (trước: build SDK sinh
cả `sample_game.proto` vào KestrelDemo). Lệnh từ root framework:

```text
dotnet run --project tools/GameServer.WireGen -- generate --config sdk/GameServer.Client/wiregen.json
dotnet run --project tools/GameServer.WireGen -- generate --config samples/SampleGame/wiregen.json
```

`verify` thay `generate` thì không ghi gì, exit 2 khi file commit lệch; `CommittedOutputTests` chạy `verify` cho hai config này
và config của consumer fixture trong mọi build framework, nên gói và client mẫu không thể lệch catalog.

## Login, request id, pending store và section không đọc được (semantic với client — slice 016, FG-013, FG-022, FG-029)

### Login

- `LoginResponse.IsNewPlayer` (field 8, member sinh): `true` chỉ khi login này tạo player; retry của login đầu bị mất response trả
  `false` (server đã commit). Với server trước 016 luôn `false`. Chỉ để hiển thị.
- **Login thất bại: đã ghi gì** (slice 022, FG-034; cùng bảng với PCR identity và consumer guide §13.1). Mapping identity được ghi
  ngoài và trước transaction profile, nên tồn tại sau mọi login đầu thất bại sau bước đó (login sau dùng lại nó):

  | Mã (HTTP) | Login đã ghi gì | Retry của login đầu | SDK tự retry login |
  | --- | --- | --- | --- |
  | `RATE_LIMITED` (429), `BAD_REQUEST` (400), `UNAUTHENTICATED` (401), `IDENTITY_PROOF_INVALID` (401), `PROVIDER_UNAVAILABLE` (503) | không gì (trả lời trước mapping hoặc ngay sau khi đọc mapping) | `is_new_player = true` trừ khi một login khác của cùng identity đã commit ở giữa | `RATE_LIMITED` (guest và provider) |
  | `ACCOUNT_SUSPENDED` (403), `ACCOUNT_DELETED` (401), `SWITCH_ACCOUNT` (409) | không gì (trước transaction profile hoặc trong attempt bị rollback) | — (tài khoản đã có) | không |
  | `AGGREGATE_VERSION_AHEAD` (503), `AGGREGATE_UNREADABLE` (500) | của `profile`: không gì (đọc trước transaction hoặc load trong attempt bị rollback); login đầu, aggregate của một initializer không đọc được (`AccountWriter.cs:142-147`): **chỉ mapping** | — (tài khoản đã có); login đầu: `is_new_player = true` trừ khi một login khác của cùng identity đã commit ở giữa | không |
  | `CONCURRENT_UPDATE` (409) | **chỉ mapping** (login đầu): transaction profile hết hạn hoặc thua 3 vòng race, mapping guest biến mất, claim provider đua/hết hạn | `is_new_player = true` trừ khi một login khác của cùng identity đã commit ở giữa | **guest: có** (cùng bytes, `retry_after_ms`, tối đa 2 lần — mỗi lần tính vào giới hạn login theo thiết bị — và trong `MaxRetries`); provider: không (code Play Games dùng một lần) |
  | `COMMIT_UNKNOWN_RETRY` (503) | **có thể đã commit** profile (epoch + 1; login đầu: tạo tài khoản, initializer, receipt) | có thể `false` | không |
  | `INTERNAL` (500) | transaction fail, initializer lỗi, hoặc claim provider mơ hồ/lỗi (claim chạy trước transaction profile): tối đa mapping; **sau** commit profile (ghi session, đọc section): profile **có thể đã commit** | có thể `false` | không |
  | `REQUEST_TIMEOUT` (503) | **có thể đã commit**: transaction profile không nhận token của request, ghi session và đọc section thì có | có thể `false` | không |
  | `NETWORK_ERROR`, `INVALID_RESPONSE` (SDK) | không rõ | có thể `false` | không (game gọi lại) |
- **Login sections là một snapshot đầy đủ**: mọi section client-visible kèm `rev`; client boot trên đó, không cần gọi snapshot
  thứ hai (FG-013). Section server không đọc được bị bỏ và liệt kê (dưới).

### Request id

- `GameServerClient.NewRequestId()` → UUID chữ thường dạng D.
- Overload `SendCommandAsync(route, request, parser, string? requestId, ct = default)`: tham số thứ tư **bắt buộc** (`null` = SDK
  sinh), nên mọi lời gọi ba/bốn tham số cũ giữ overload cũ (VERIFY V1: Unity 6000.3.22f1 `-langversion:9.0` và Roslyn C# 9:
  `(r, q, p)`, `(r, q, p, default)`, `(r, q, p, ct)` → overload cũ; `(r, q, p, "id")`, `(r, q, p, null)` → overload mới, không
  CS0121). UUID dạng D mọi hoa thường được chuẩn hoá về chữ thường; giá trị khác (rỗng, dạng `N`, có ngoặc, 37 ký tự) →
  `ArgumentException` trước mọi lời gọi mạng và ghi đĩa. Mọi lần thử gửi cùng id và cùng bytes; cùng id + bytes sau đó (kể cả sau
  khi app khởi động lại) replay command đã commit trong replay window.
- `CommandResult.RequestId` (constructor bốn tham số cũ đặt `""`); `GameServerError.RequestId` có cả trên lỗi do SDK dựng của lời
  gọi (`NETWORK_ERROR`, `INVALID_RESPONSE`); overload `GameServerError.Client(code, message, retryable, requestId)`.

### Pending store

- Opt-in `GameServerClientOptions.PendingCommands` (mặc định null = không ghi gì); `PendingCommandMaxAge` mặc định 23 h, hợp lệ
  trong (0, 168 h]; giữ dưới `GameServer:Commands:ReplayWindowHours` của server (24 h) — quá window, gửi lại sẽ chạy như mới.
- Có store: command được ghi `(id, player của session, route, bytes chính xác, ServerNow)` **trước** lần thử đầu; xoá khi server
  trả command response với mã bất kỳ, hoặc error envelope không retryable (ví dụ `IDEMPOTENCY_PAYLOAD_MISMATCH`); **giữ** khi không
  rõ kết quả (không response, `INVALID_RESPONSE`, mã retryable ở lần cuối như `COMMIT_UNKNOWN_RETRY` hoặc `AGGREGATE_VERSION_AHEAD`,
  huỷ) và khi server từ chối xác thực (`UNAUTHENTICATED`, `SESSION_REPLACED`, `ACCOUNT_*` trừ `ACCOUNT_DELETED`: request bị chặn
  trước khi command chạy, entry chờ được gửi lại sau lần login kế tiếp; slice 016 T082). `ACCOUNT_DELETED` là câu trả lời cuối và
  xoá entry: không lần login nào của account đó chạy được nó nữa (T082 vòng 2). Login, logout, snapshot, config và time không đụng store. Lỗi đĩa
  không bao giờ chặn command: entry giữ trong bộ nhớ, `WriteProblem` nói lý do.
- Sau khi khởi động lại: `client.PendingCommands` (một **snapshot chỉ đọc**, không phải mảng để ghi vào: gửi lại hoặc bỏ entry
  ngay trong `foreach` trên nó là an toàn, nhưng kiểm tra entry còn trong danh sách trước khi gửi lại vì câu trả lời của lần gửi
  trước có thể đã xoá nó; đọc lại để có danh sách hiện tại), `StatusOf(entry)` = `OtherPlayer` (player khác hoặc chưa có session), `Expired` (≥ `PendingCommandMaxAge` theo **đồng
  hồ server**, đổi giờ máy không làm thay đổi) hoặc `Resendable`; `ResendPendingAsync(entry, parser)` gửi bytes đã lưu với id đã
  lưu tới route đã lưu (command đã commit trả `Replayed` với receipt gốc), ném `InvalidOperationException` cho entry không
  resendable hoặc không còn trong store; `DiscardPendingCommand(id)` bỏ một entry (id lạ bị bỏ qua). SDK **không bao giờ** tự gửi
  lại.
- **Lần gửi lại bị từ chối (FG-067; 022 review r2 C1, BC-5 — có chủ ý):** entry tồn tại vì một lời gọi trước chưa rõ kết quả, nên
  `ResendPendingAsync` (và `SendCommandAsync` với id còn trong store) bắt đầu với "lời gọi trước có thể đã commit". Câu trả lời của
  lần gửi lại: (1) **command response HTTP 200 với mã bất kỳ** — kể cả mã từ chối nghiệp vụ của game khai báo HTTP 200 — **xoá**
  entry như lần gửi đầu (`CommandResult.Committed` false, `EarlierAttemptMayHaveCommitted` true); (2) error envelope có
  `retry=new_request` **xoá** entry; (3) mọi error envelope khác, kể cả không retryable (`FORBIDDEN`, `BAD_REQUEST`,
  `UPDATE_REQUIRED`, mã module khai báo HTTP khác 200, …) **giữ** entry. Lý do của (3): phần lớn các mã đó được trả trước khi
  server tra receipt (xác thực, cổng, đọc body, quyền của actor), nên không chứng minh lời gọi trước chưa commit; envelope không
  cho SDK biết server đã tra receipt hay chưa, và một lời từ chối sau khi tra receipt vẫn có thể do chính commit của lần thử trước
  gây ra khi lần đó còn đang chạy. SDK vì vậy không tự xoá. Game quyết định từ state: làm mới state (snapshot/section), rồi
  `DiscardPendingCommand(id)` — gọi được **bất cứ lúc nào**, không phải chờ `Expired`. Không bỏ entry khi lỗi là mã cổng hoặc mã
  xác thực (gửi lại sau khi qua cổng / login lại), và với command mà mất kết quả là mất tiền thật (mua IAP) thì chỉ bỏ sau khi
  state đã cho thấy kết quả.
- **`PersistentPendingCommandStore(folder)`**: một file `{requestId}.pending` mỗi entry. Container v1: magic `GSPC`, version `1`
  (u16), reserved, độ dài payload (u32), payload (requestId 36 byte = tên file, playerId 1..128, route 1..512,
  `recordedAtServerUtcMs` i64, body 0..1 MiB, các chuỗi có tiền tố độ dài u32), rồi SHA-256 của payload; little-endian. **Luật
  version**: format là semantic với client; thay đổi = version mới, file version lạ bị bỏ qua (xoá và nêu trong `LoadProblem`).
  Ghi `{id}.pending.tmp` → `Flush(true)` → `File.Move` sang `{id}.pending` (`File.Replace` khi cùng id ghi lại); xoá bằng
  `File.Delete` không flush. Load xoá file tạm còn sót, bỏ qua, xoá và nêu file hỏng trong `LoadProblem` (`"{file}: {reason}"`), để
  nguyên file có tên không đúng dạng entry chữ thường (Windows khớp pattern không phân biệt hoa thường, VERIFY V9), không bao giờ
  ném vì đĩa. Tên file chỉ từ id đã kiểm, không bao giờ từ dữ liệu server; session token không bao giờ được ghi.
- Unity: `UnityPendingCommandStore.Create(environmentName)` → `persistentDataPath/gameserver-pending/{environmentName}` (luật tên
  của `UnityConfigCache`, cờ no-backup của iOS trên thư mục).
- **Kiểm tên trong Editor** (slice 022, FG-032): `UnityConfigCache.NameProblem(name)` và `UnityPendingCommandStore.NameProblem(name)`
  (chỉ trong Unity) chuyển tiếp tới `PersistentConfigCache.FolderNameProblem(name)` / `PersistentPendingCommandStore.FolderNameProblem(name)`
  (Core, public): null khi hợp lệ, ngược lại thông điệp truyền vào `ArgumentException` của factory tương ứng (`ArgumentException.Message` còn nối thêm tên tham số) (`config cache` /
  `pending command store`); `null` → `ArgumentNullException`. Hai factory dựng exception từ chính `NameProblem` (`ConfigCacheNameTests`
  kiểm source). Game gọi trong `OnValidate` với tên đúng như truyền cho `Create` (kể cả hậu tố), không chép luật.
- **Luồng**: đồng bộ trên thread gọi (main thread của Unity), không thread-safe, **một client mỗi thư mục**.

| Process chết… | Lần khởi động sau liệt kê | Gửi lại cho |
| --- | --- | --- |
| trước khi `Record` xong (chỉ file tạm hoặc chưa có gì) | không có (file tạm bị xoá) | — (request chưa đi: không có gì chạy) |
| sau `Record`, trước khi request tới server | entry | chạy một lần |
| sau khi server commit, trước response | entry | `replayed = true`, receipt id gốc |
| sau response, trước khi `Remove` xong | entry | replay (commit) hoặc lại đúng từ chối đó (từ chối không có receipt) |
| sau `Remove` | không có | — |

Số đo (VERIFY V8, entry 4 KiB, 200 lần sau warm-up): T007 (.NET 10, `Flush(true)`): ghi p50 3,08 / p95 6,09 ms, xoá p95 1,52 ms trên
C: (`%TEMP%`, ổ của `persistentDataPath` trên Windows — ổ tham chiếu của SC-008); D: (ổ repository) ghi p95 32,24 ms, xoá p95
0,46 ms (chỉ ghi lại). T061 (`PendingCommandStorePerformanceTests`, `GAMESERVER_PERF=1`, C:): ghi p50 2,29 / p95 5,56 ms, xoá p95
0,26 ms. `Flush(true)` được giữ (không fallback). Ghi không copy body thêm lần nào ngoài payload (T082). Số đo trên thiết bị là
T069 (owner): nếu p95 của ghi trên thiết bị mục tiêu chậm nhất vượt khoảng 8 ms thì chuyển sang `Flush(false)` và sửa bảng crash
(mất điện ngay sau `Record` khi đó có thể mất entry).

### Section không đọc được

- `LoginResponse.unavailable_sections` (field 9), `SnapshotResponse.unavailable_sections` (5), `CommandResponse.unavailable_sections`
  (10): `{id, code, code_number}`. SDK đánh dấu section: `Sections.Unavailable` / `IsUnavailable(id)`, kiểu
  `UnavailableSectionState` (`Id`, `Code`, `CodeNumber`), event `AvailabilityChanged(id)`; section bị đánh dấu **giữ bản tốt cuối**;
  `Set`/`Apply` kế tiếp của nó xoá dấu **sau khi** đã lưu bản mới (handler của `AvailabilityChanged` đọc được bản mới), `Clear()`
  xoá mọi dấu và phát `AvailabilityChanged` cho từng dấu bị xoá (slice 022).
- **Luật cùng player**: login của **cùng** player giữ bản của các section nó liệt kê là unavailable; login của player khác bắt đầu
  từ store rỗng. Login cùng player chỉ phát `AvailabilityChanged` khi có thay đổi: section vẫn unavailable cùng mã thì không phát,
  section đã đọc lại được thì phát một lần (slice 016 T082). Bản được giữ phát `SectionChanged` (bản không đổi, slice 022).

### Sự kiện của section store (semantic với client — slice 022, FG-033)

- **Bất biến**: mọi thay đổi có mặt hay nội dung của một section phát `SectionChanged(id)`, kể cả khi bị xoá (`TryGet` = false,
  `Get` = null, `TryRead` = `Absent`) và khi login cùng player giữ bản tốt cuối của section nó liệt kê là unavailable (bản không
  đổi). Read model chỉ nghe sự kiện luôn bằng store; không cần đọc lại store sau login.
- **Một lô**: login (guest, provider), logout, xoá tài khoản đã commit và `Clear()` áp dụng mọi thay đổi trước (xoá, ghi, dấu), rồi
  mới phát: `SectionChanged` theo id thay đổi (id bị xoá theo thứ tự ordinal, rồi section của login theo thứ tự wire, rồi id được
  giữ theo ordinal; mỗi id một lần — id bị xoá rồi ghi lại bởi cùng login chỉ phát một lần), rồi `AvailabilityChanged` theo dấu
  thay đổi (ordinal; dấu không đổi mã không phát, luật T082), rồi `SectionsReset` một lần. Token và player id đã là của login mới
  khi sự kiện đầu chạy; logout và xoá tài khoản xoá phiên trước khi xoá section.
- **`SectionsReset(SectionStoreReset)`**: `Removed` (id bị xoá, ordinal), `Kept` (id login cùng player giữ, ordinal; rỗng với login
  player khác và `Clear()`), `PlayerChanged` (false chỉ với login cùng player). Hook cho read model nạp lại cả khối.
- **Handler**: danh sách sự kiện được tính trước khi handler đầu chạy; handler luôn đọc store hiện tại. Handler ném lỗi → bắt, báo
  qua `HandlerFailed` (handler của `HandlerFailed` ném lỗi thì bị bỏ qua, review r1 M2), các handler và sự kiện còn lại vẫn chạy. `Clear()` hay login gọi từ trong handler phát lô riêng của nó ngay;
  lô ngoài chạy tiếp các id còn lại.
- Login thất bại (mọi exception) không đổi store và không phát gì. `SESSION_REPLACED` xoá token, không xoá section (không đổi).
  Snapshot (`RefreshSectionsAsync`) và update của command không bao giờ xoá section.
- Ba mã (`ErrorCodes`): `COMMAND_OUTPUT_TOO_LARGE` (23, mã nghiệp vụ trong `CommandResult.Code`, `Response.Details` có `part`/
  `bytes`/`limit`), `AGGREGATE_VERSION_AHEAD` (24, 503, retryable: SDK retry cùng bytes và id với delay 1000 ms rồi mới ném
  `GameServerException`), `AGGREGATE_UNREADABLE` (25, 500, không retry). `CommandResponse.details` (field 11) mang details của mọi
  từ chối HTTP 200.
- Tương thích: SDK trước 016 với server này bỏ qua field mới (section hỏng chỉ đơn giản vắng mặt); SDK này với server trước 016:
  `IsNewPlayer = false`, danh sách unavailable và `details` rỗng.

## Query chỉ đọc (semantic với client — slice 020, FG-047c, FR-040, FR-041)

- `GameServerClient.SendQueryAsync<TResult>(string route, IMessage request, MessageParser<TResult> resultParser, CancellationToken ct = default)`
  (`Runtime/Core/GameServerClient.Queries.cs`, C# 9, không UnityEngine) gửi tới route query (hằng số sinh có summary
  `query <op>`, mục "Code sinh"). Cần phiên (`RequireToken`, như command).
- Retry như một lần đọc (`RetryMode.Idempotent`): lỗi transport và mã retryable, cùng bytes và cùng request id trong một lời gọi;
  mỗi lời gọi một request id mới (`NewRequestId()`, chỉ để tương quan — server không replay query). **Không** ghi vào pending
  store, **không** cập nhật section nào (`QueryResponse` không có section).
- `QueryResult<TResult>`: `Response` (`QueryResponse`), `Code`, `IsOk`, `Value` (null khi bị từ chối), `Details`. Mã nghiệp vụ
  (HTTP 200) là kết quả, không ném; mã HTTP khác, lỗi transport hết retry → `GameServerException` như `SendCommandAsync`;
  response thiếu `code` hay `result` không parse được → `GameServerException` `INVALID_RESPONSE`.
- Handler query không bao giờ trả `SESSION_REPLACED`/`ACCOUNT_DELETED`/`ACCOUNT_SUSPENDED`/`SWITCH_ACCOUNT`/`MAINTENANCE`/
  `UPDATE_REQUIRED` (server đổi thành `INTERNAL`, PCR platform mục 26), nên query về người khác không làm SDK xoá phiên, khoá tài
  khoản hay báo bảo trì; các mã này chỉ đến từ middleware khi chính phiên của caller hết hiệu lực hay gate đóng, như mọi route.
- `QueryResponse` (`core.proto`, additive): `code` 1, `result` 2, `server_time_utc_ms` 3 (SDK cập nhật đồng hồ server như
  command), `details` 4. Version gói không đổi (lockstep, bump lúc phát hành vòng).
- Ví dụ: `tests/ConsumerFixture/client/Assets/FixtureClientUsage.cs` (`CardTitleAsync`), test
  `tests/GameServer.Client.Tests/QueryClientTests.cs`.

## Purchase của store (semantic với client — slice 023, FG-042)

`IapPurchases` (`Runtime/Core/IapPurchases.cs`), C# 9 / netstandard2.1:

- `ShouldAcknowledge(CommandResult<IapPurchaseResult> result)` = `result.Committed || result.Code == ErrorCodes.AlreadyGranted`:
  true cho `OK`, `PURCHASE_PARKED` (committed, có receipt) và `ALREADY_GRANTED`; false cho mọi lần từ chối (`INVALID_RECEIPT`,
  `PRODUCT_NOT_CONFIGURED`, `QUANTITY_LIMIT_EXCEEDED`, …). Một code nghiệp vụ mới mà có receipt cũng là committed → true.
- Với `PURCHASE_PARKED`, `result.Result` (`IapPurchaseResult`) có `parked` (quà được giữ) và `parked_id` (entry trong section
  `iap`), `granted` rỗng; test `tests/GameServer.Client.Tests/CommittedResultClientTests.cs`.
- `ShouldAcknowledge(GameServerException exception)`: luôn false (lỗi ném không bao giờ chứng minh server đã giữ tiền).
- `RATE_LIMITED` của route purchase (`Iap:VerifyPerPlayerPerMinute`, PCR iap "Verifier"): trả lời trước khi gọi store, không commit gì
  (`IsDefinitelyNotCommitted` = true), retryable. SDK gửi lại cùng request id sau `retry_after_ms` khi nó ≤ `MaxRetryAfter` (30 s);
  server áp dụng giới hạn theo cửa sổ 30 giây nên `retry_after_ms` không vượt 30 000 (chỉ khi game hạ `MaxRetryAfter` thì SDK mới
  ném `RATE_LIMITED`). Entry pending **không** bị xoá (code retryable không phải câu trả lời
  cuối), nên game gửi lại sau bằng `ResendPendingAsync`; không acknowledge. Test: `PendingCommandClientTests.An_unknown_outcome_keeps_the_entry`
  (dòng `RATE_LIMITED`), `IapPurchasesTests.A_thrown_error_is_never_acknowledged`.
- Hằng `ErrorCodes.PurchaseParked`, `ProductNotConfigured`, `AlreadyGranted` (XML doc: nghĩa commit và luật acknowledge).
  `IsDefinitelyNotCommitted` không đổi (mọi code mới là HTTP 200; `PURCHASE_PARKED` commit).
- Section `FrameworkSections.Iap` (`IapState`: `parked`, `purchase_counts`) và route `FrameworkRoutes.IapDeliverParked` do WireGen sinh.
- `GrantedTo(result)`: `details["granted_to"]` của `ALREADY_GRANTED` (`IapPurchases.GrantedToThisPlayer` = `this_player`: restore của
  chính người chơi; `GrantedToOtherPlayer` = `other_player`: tài khoản khác giữ, hiện đường support), null cho answer khác hay khi
  server không biết. Cả hai đều acknowledge.
- `AccountToken(playerId)` (FG-041): UUID chữ thường suy ra từ player id, giống `IapAccountToken.For` của server (vector chung
  `p_vector` → `ca2578f0-99bc-8e7a-9bb4-6d8ae52eeaa2`). Truyền khi mở purchase để server với `Iap:AccountBinding=IfPresent` từ chối
  purchase cho tài khoản khác: Unity IAP 5 — Google `SetObfuscatedAccountId(token)` (Google Play configuration), Apple
  `appAccountToken` (Guid, `new Guid(token)`) — **[VERIFY] V32** tên API theo bản Unity IAP của game. Hằng
  `ErrorCodes.PurchaseAccountMismatch` (không acknowledge).

## Chuyển liên kết danh tính và details lỗi (semantic với client — slice 028, FG-047, FR-080..FR-085)

| Member | Ý nghĩa |
| --- | --- |
| `GameServerClient.GetLinkConflictAsync(string conflictTicket, CancellationToken)` → `QueryResult<LinkConflictResult>` | tóm tắt tài khoản đang giữ identity (`identity.link_conflict`): OK có `summary` (message của game), `pending_deletion_until_utc_ms`, `conflict_ticket` gắn lại epoch hiện tại của người giữ với **cùng hạn** (không gia hạn, review r1 M1: hết hạn → `state=expired`, link lại bằng code mới); mã nghiệp vụ trả trong `QueryResult` (không ném). Chỉ đọc: gửi lại tự do, không vào pending store. Bọc `QueryResult` (FR-085 viết `LinkConflictResult`) để game thấy mã |
| `GameServerClient.TakeOverLinkAsync(string conflictTicket, string? requestId = null, CancellationToken)` → `CommandResult<TakeOverLinkResult>` | command `identity.take_over_link`: `already_linked`, `former_holder_purge_after_utc_ms`; luật request id và pending store như mọi command (gửi lại cùng id sau kết quả không biết → replay) |
| `LinkConflicts.TicketOf(GameServerError)` → `string?`, `LinkConflicts.TicketDetail` (`conflict_ticket`) | ticket của `IDENTITY_CONFLICT` từ `LinkProviderAsync`; null với lỗi khác hoặc server không phát được ticket (server cũ, đọc holder lỗi) |
| `ErrorCodes.LinkNotConflicted` (`LINK_NOT_CONFLICTED`, details `state` = `changed` / `expired` / `unlinked` / `self`), `LinkHolderSuspended`, `LinkHolderPurging` | mã nghiệp vụ HTTP 200, không commit |
| `GameServerError.RetryWithNewRequest` (bool) | details `retry=new_request`: attempt này không commit gì, gửi lại cùng request id không bao giờ thành công (attempt trước cùng id có thể đã commit — review r1 m3) |
| `FrameworkRoutes.IdentityLinkConflict`, `IdentityTakeOverLink` (sinh) | route |

Luật (semantic):

- **`subject=target` (FR-080, D-I [DEFAULT]):** lỗi có details `subject=target` nói về player mà request nhắm tới, không phải session
  này: trên **mọi** route SDK không xoá session, không phát `AccountBlocked` / `SessionReplaced` / `Maintenance` / `UpdateRequired`, chỉ
  ném `GameServerException` bình thường. Không có detail đó → hành vi như trước (kể cả luật riêng của login provider). Server đặt nó
  qua `GameServerException.AboutTarget` (review r1 m1); framework không có lỗi non-200 nào về player khác (mã của take-over là HTTP 200).
- **`retry=new_request` (FR-082):** vòng retry không bao giờ gửi lại lỗi đó với cùng request id, kể cả mã retryable. Pending store coi
  đó là câu trả lời cuối (xoá entry) **kể cả sau một attempt trước có thể đã commit** (`COMMIT_UNKNOWN_RETRY`, mất response): gửi lại
  không bao giờ thành công, nhưng attempt trước có commit hay không vẫn không biết (server verify bằng chứng trước khi tìm receipt).
  `EarlierAttemptMayHaveCommitted` của lỗi vẫn true: game làm mới state (snapshot, profile) trước khi báo thất bại (review r1 m3). Server đặt nó trên `IDENTITY_PROOF_INVALID` của `identity.link` và login provider: lấy code mới, gửi request id mới.
- SDK `v0.8.0` với server mới: hai key là details lạ, hành vi như trước.
- File mới `Runtime/Core/LinkConflicts.cs` (+ `.meta`); API ghim từng dòng trong `SdkPublicApiTests.The_slice_028_additions_are_public`.
  Test: `ErrorDetailsClientTests` (luật), `ProviderClientTests` (conflict → ticket → summary → take-over, response đầu bị cắt → gửi lại
  cùng `X-Request-Id` → replay).

## Nghiệm thu

| Mục | Trạng thái |
| --- | --- |
| Hành vi SDK với server thật (TestServer): retry cùng bytes, COMMIT_UNKNOWN_RETRY, takeover, gate, config, rev | test tự động `tests/GameServer.Client.Tests` |
| Biên dịch trong Unity 2022.3.62f2 (SDK + Editor hook + sample) | đạt (batch mode, 26/10/2026) |
| CI-02 IL2CPP smoke build Android arm64, stripping High — Unity 2022.3.62f2 (project tạm) | **đạt** 26/10/2026 (APK 9,3 MB, 0 lỗi) sau khi thêm `System.Runtime.CompilerServices.Unsafe.dll` |
| CI-02 IL2CPP smoke build Android arm64, stripping High — Unity 6000.3.22f1 (KestrelDemo) | **đạt** 26/10/2026 (APK development 39 MB, 0 lỗi). E2E trong Unity 6 batch mode qua UnityWebRequest với SampleHost thật (`smoke-build.ps1 -E2E`): login, GetConfig, StartBattle/EndBattle OK, Buy trả mã nghiệp vụ, wallet rev 1 — **đạt** |
| KestrelDemo sinh bằng WireGen (slice 014) — Unity 6000.3.22f1 | **đạt** 03/11/2026: `smoke-build.ps1 -CompileOnly` exit 0; `-E2E` với SampleHost thật exit 0 (login, config, StartBattle/EndBattle OK, Buy trả mã nghiệp vụ, wallet rev 1); không `.meta` nào được tạo hay đổi dưới `sdk/unity` |
| KestrelDemo với cache bền và nén (slice 015) — Unity 6000.3.22f1 Editor | **đạt** 04/11/2026: `-CompileOnly` 0 lỗi/cảnh báo; `-E2E` ba lần exit 0: lần 1 `config downloaded sample-1+9b25b8b6bc0b` (gzip), lần 2 `config from cache sample-1+9b25b8b6bc0b` (không gọi `GetConfig`), lần 3 sau khi sửa `shop.json` `config downloaded sample-1+523717009cea` (đường `File.Replace`); thư mục cache chỉ có `gameserver-config.bin` |
| KestrelDemo với request id và pending store (slice 016 T068) — Unity 6000.3.22f1 Editor (Mono) | **đạt** 04/11/2026: `-CompileOnly` 0 `error CS`/`warning CS` với overload thật (V1); run A qua proxy cắt response battle end (`-e2eDevice t068`): `new player: True`, `EndBattle → pending {id}` sau 5 lần thử, thư mục `gameserver-pending/local` có đúng một `{id}.pending` (173 B); run B thẳng SampleHost: `new player: False`, `pending {id} Resendable`, `resent {id}: replayed=True`, thư mục rỗng, một phần thưởng battle trong ledger cho command đó (V9 Editor) |
| Pending store trong Windows player (slice 016 T068, V9) | **đạt** 04/11/2026: probe tạm Win64 (Mono, development) ghi ba entry 4 KiB (3 file `.pending` 4227 B), nạp lại 3 entry bằng store mới, xoá cả ba → thư mục rỗng, `LoadProblem`/`WriteProblem` null; probe đã xoá |
| Android IL2CPP arm64, stripping High với gói 016 (T068) | **đạt** 04/11/2026: `smoke-build.ps1` exit 0, `[smoke] result=Succeeded errors=0`, APK development 54 MB (`Build/KestrelDemo.apk`) |
| Thiết bị thật Android + iOS với slice 015 + 016 (T069, cùng 015 T058) | **chưa** — owner: năm lần khởi động (cài mới, khởi động lại, response battle end bị cắt, gửi lại, config mới), bước trong `specs/016-login-command/tasks.md` T069 |
| Thiết bị thật Android + iOS (ACC-18) | **chưa** — thủ công: chạy SampleHost, mở KestrelDemo, đặt `serverUrl` trên object `SampleGameClient`, cài APK (`Build/KestrelDemo.apk`) lên máy cùng mạng, kiểm login/battle/shop/retry/config |
| iOS IL2CPP build | **chưa** — Unity 6 trên máy chưa cài module iOS; cần macOS + Xcode |

Chạy CI-02: `sdk/unity/ci/smoke-build.ps1 -Unity "<Unity 6>\Editor\Unity.exe"` (`-Setup` tạo lại scene demo, `-CompileOnly` chỉ biên dịch).
Project không được đang mở trong Editor; trên Windows giữ đường dẫn project ngắn (MAX_PATH).
