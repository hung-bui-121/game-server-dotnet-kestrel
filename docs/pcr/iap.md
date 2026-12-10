# PCR — iap

Module framework `iap` (slice 003, version 0.3.0 từ slice 024; slice 012: event analytics `payment`). Nguồn: IAP-01, IAP-02, ECO-08,
SMP-04, ANA-01.

Đúng với framework v0.7.0 (phát hành 2026-11-04) + nhánh `019-storage-footprint` (phát hành v0.8.0; ledger IAP, mục kích thước receipt)
+ nhánh `023-iap` (phát hành v0.8.0; purchase parked và các mục slice 023 bên dưới) + nhánh `024-iap-grant-resolver` (phát hành
v0.8.0; resolver tự cấp, mục "Resolver tự cấp") + nhánh `027-economy` (phát hành v0.8.1; resource retired: luật `iap.products`,
output của resolver, entry parked, resolver tự cấp).

## Luồng

`POST /api/v1/iap/purchase` (Player, `X-Request-Id`) → adapter gọi `IStoreReceiptVerifier` **trước** transaction →
command `iap.purchase` (Touches `wallet`, `inventory`, `iap` từ slice 023; 1 claim marker) cấp quà theo `iap.json`, hoặc — sản phẩm
do resolver tự cấp của game bán (slice 024) — bằng code game (mục "Resolver tự cấp").

Thứ tự trong handler (slice 023 FR-042, slice 024 FR-025): verify hợp lệ (`INVALID_RECEIPT`) → `plan` = `Plan(store, productId)`
của resolver tự cấp nếu có → `plan` null **và** sản phẩm không có trong `iap.json` → `PRODUCT_NOT_CONFIGURED` → account binding
(`PURCHASE_ACCOUNT_MISMATCH`, mục "Chủ của claim") → claim (`ALREADY_GRANTED` + `granted_to`) → hai nhánh:

- **`plan` khác null — nhánh tự cấp (slice 024):** `GrantAsync` của resolver ghi quà qua context; `Reject(code)` → không commit gì;
  `Ok` → tăng `purchaseCounts` → record `payment`. Không bao giờ park.
- **`plan` null — nhánh `iap.json` (023, không đổi):** resolver chỉ đọc của game nếu có (mục "Resolver") → kiểm **mọi** grant vừa
  cùng lúc (`EconomyOperations.Fits`, PCR economy) → vừa: cấp như trước; không vừa: **park** (mục "Purchase không vừa") → tăng
  `purchaseCounts` → record `payment`. Không có lần từ chối nào sau claim, trừ danh sách parked đầy (FR-005).

| Store | External reference | Claim key | Ledger |
| --- | --- | --- | --- |
| google | `purchaseToken` | `extref::iap_google::{token}`; token > 226 byte → `extrefh::iap_google::{sha256 hex}` | `sourceType = iap`, `orderId` |
| apple | `transactionId` | `extref::iap_apple::{transactionId}` | `sourceType = iap`, `orderId = transactionId` |

Claim key: PCR economy "Claim key" (giới hạn 246 byte của key Couchbase, đo 2026-10-31).

## Catalog `iap.json`

`{products: {"{store}:{productId}": {grants: [{resource, quantity}]}}}` — không client-visible.

## Lỗi

Mọi code `iap.purchase` có thể trả (slice 023 FR-010). Cột "Acknowledge / finish?" là việc client làm với purchase của store
(Google `acknowledge`/`consume`, Apple `finish()`); SDK: `IapPurchases.ShouldAcknowledge(result)` (PCR unity-sdk).

| Code | HTTP | Commit? | Khi | Acknowledge / finish? |
| --- | --- | --- | --- | --- |
| `OK` | 200 | có (receipt) | đã cấp quà | **có** |
| `PURCHASE_PARKED` (12003) | 200 | **có** (receipt): claim, entry parked, `payment` | quà không vừa `maxQuantity`; giữ trong section `iap` | **có**; báo "chờ chỗ trống", gọi `iap.deliver_parked` khi có chỗ |
| `ALREADY_GRANTED` (11005) | 200 | không (lần này) | external reference đã được claim trước đó; `details.granted_to` = `this_player` / `other_player` (vắng khi không biết, slice 023) | **có** (server đã giữ claim); `other_player` → chỉ đường support |
| `PURCHASE_ACCOUNT_MISMATCH` (12006) | 200 | không | chỉ với `Iap:AccountBinding=IfPresent`: account token của purchase là của người chơi khác (trước claim) | không |
| `INVALID_RECEIPT` (12001) | 200 | không | store từ chối: giả, bị thu hồi, sai sản phẩm hay môi trường | không |
| `PRODUCT_NOT_CONFIGURED` (12004) | 200 | không | store xác nhận nhưng `iap.json` không có sản phẩm (trước slice 023 là `INVALID_RECEIPT`); log Error | không (sửa config; store đưa lại purchase) |
| `QUANTITY_LIMIT_EXCEEDED` (11003) | 200 | không | **chỉ** khi quà không vừa **và** đã có `IapState.MaxParked` = 20 entry parked (log Error + `iap_parking_full_total`), hoặc quà **không bao giờ** vừa: tổng một resource > `maxQuantity` kể cả từ số dư 0 (review r1 M1; log Error + `iap_purchase_never_fits_total`, không park) | không (store đưa lại hoặc hoàn tiền) |
| mã từ chối của resolver tự cấp (slice 024 FR-026; ví dụ `QUANTITY_LIMIT_EXCEEDED`) | 200 | **không**: claim, state, outbox rollback; không receipt, không park | `GrantAsync` trả `IapSelfGrantOutcome.Reject(code)` (thường: quà vượt cap); log Warning + `iap_self_grant_rejected_total{code}` | **không** (`ShouldAcknowledge` = false); store đưa lại purchase, cấp khi có chỗ — nhưng Google tự hoàn tiền sau 3 ngày không acknowledge: game hiện lời nhắc "dọn chỗ" ngay khi resolver từ chối (review 024 S2) |
| `STORE_UNAVAILABLE` (12002) | 503, retryable | không (ném trước runner, slice 022) | store không trả lời / lỗi tạm thời | không; gửi lại cùng request id |
| `RATE_LIMITED` (7) của route purchase và của route game gọi `IapVerification.VerifyAsync` | 429, retryable, `retry_after_ms` = phần còn lại của cửa sổ 30 giây (tối đa 30 000) | không (ném trước khi gọi store và trước runner) | người chơi đã bắt đầu hơn nửa `Iap:VerifyPerPlayerPerMinute` (30; 1..1000) lần verify Google trong một cửa sổ 30 giây trên instance này; chỉ với verifier có gọi store (mục "Verifier") | không; gửi lại cùng request id sau `retry_after_ms` (pending command giữ nguyên entry) |
| core: `BAD_REQUEST` (thiếu field, store lạ), `RATE_LIMITED`, `MAINTENANCE`, `INTERNAL`, `COMMIT_UNKNOWN_RETRY`, `REQUEST_TIMEOUT`, … | PCR platform | consumer guide §9 | | không; kết quả chưa biết → gửi lại pending command cùng id trước |

Sự thật về store (ngoài framework, **[VERIFY] V30**, đối chiếu tài liệu Google Play Billing / StoreKit trước khi phát hành):
Google Play hoàn tiền purchase không được acknowledge trong 3 ngày (consume = acknowledge) và đưa lại purchase chưa acknowledge cho
app; App Store không có acknowledge và không tự hoàn tiền: `finish()` chỉ gỡ transaction khỏi hàng đợi, transaction chưa finish
được đưa lại mỗi lần mở app. Vì vậy **không bao giờ** acknowledge sau một lần từ chối hay một kết quả chưa biết.

## Verifier

| Verifier | Khi dùng | Ghi chú |
| --- | --- | --- |
| Fake | Development/Test (mặc định); bị chặn ở môi trường khác | `valid:{ref}` (order `GPA.{ref}`) / `noorder:{ref}` (hợp lệ, không order id — slice 012) / `unavailable` / khác = invalid; **mọi** purchase hợp lệ là test (`IsTest = true`), không có giờ store |
| Apple JWS | Staging/Production | ES256, chuỗi `x5c` tới `Iap:Apple:RootCertificateBase64` (Apple Root CA G3), OID Apple, `bundleId`, `productId`, `environment` (Production chỉ nhận Production), không `revocationDate` — [VERIFY] V21 |
| Google Play | Staging/Production | service account JWT → token (cache), `purchases.products.get`, `purchaseState = 0`, test purchase bị từ chối ở Production — [VERIFY] V20; timeout `Iap:StoreTimeoutSeconds` = 10 s |

**Giới hạn verify theo người chơi (`Iap:VerifyPerPlayerPerMinute`, mặc định 30, cho phép 1..1000).** Mỗi lần verify là một lời gọi
ra store, tính vào quota API của deployment. `IapVerification.VerifyAsync` đếm theo player id của request hiện tại **trước** khi
gọi verifier — nên route `POST /api/v1/iap/purchase` **và mọi route của game** verify bằng helper này (với `IStoreReceiptVerifiers`
của module) dùng chung một ngân sách cho mỗi người chơi:
vượt giới hạn → `RATE_LIMITED` (429, `retry_after_ms`), store không được gọi, không có transaction, không commit gì. Giới hạn của
một phút được áp dụng theo **cửa sổ cố định 30 giây với nửa giới hạn** (làm tròn lên, tối thiểu 1; mặc định 15 mỗi 30 giây;
`FixedWindowCounter`, `IapVerifyLimiter.PerWindow`), để `retry_after_ms` **không bao giờ vượt 30 000** — `MaxRetryAfter` mặc định
của Unity SDK đã phát hành là 30 s, lớn hơn thì SDK ném lỗi thay vì chờ. Giới hạn lẻ vì vậy phục vụ nhiều hơn giá trị của nó một
lần mỗi phút. **Chỉ đếm store mà verify có gọi ra ngoài** (`IStoreReceiptVerifier.CallsStore`, mặc định true: Google). Apple verify
bằng chữ ký tại chỗ (`CallsStore = false`) nên restore nhiều purchase trên iOS không bao giờ bị từ chối; verifier fake
(Development/Test — không có quota để bảo vệ) cũng `false`. Đếm **theo instance**: ngân sách thật = giới hạn × số instance.
Request id mà purchase **đã commit** không bị đếm (replay chạy trước `toDomainAsync`); bản trùng gửi khi lần đầu còn đang chạy
chưa là replay nên **bị đếm** và verify. Request `BAD_REQUEST` (thiếu field, store lạ) không bị đếm: helper kiểm request trước,
rồi mới đếm, rồi mới gọi store. `retry_after_ms` luôn nằm trong 1 000..30 000, kể cả khi đồng hồ bị lùi (phần còn lại của cửa sổ
khi đó dài hơn cửa sổ nên bị chặn ở 30 000).

**Route mua riêng của game cũng bị giới hạn, không cần sửa game.** Giới hạn nằm trong `IapVerification.VerifyAsync` (không còn
ở riêng route purchase): helper không nhận player id, nên module lấy người chơi đã xác thực của request hiện tại qua
`IHttpContextAccessor` (module IAP tự đăng ký). Hệ quả cho game có route riêng (zh-pvp: `store.iap_purchase`): route đó **có thể
trả 429 `RATE_LIMITED`** kèm `retry_after_ms` ở nơi verifier thật phục vụ; client xử lý như route của framework (chưa commit gì,
gửi lại cùng request id). Request id đã commit vẫn không bị đếm vì `MapPlayerCommand` với `toDomainAsync` replay trước khi gọi
mapper. Không bị đếm: lời gọi helper ngoài request của người chơi (không có `HttpContext`, hoặc actor là GM), và route của game
dùng một `IStoreReceiptVerifiers` do game tự viết thay cho của module (route purchase của framework thì vẫn đếm trong trường hợp
đó). **Verifier test của game**: một `IStoreReceiptVerifier` do game tự viết mà không override `CallsStore` thì nhận mặc định
`true` và **bị giới hạn** — override thành `false` trong fake của test, hoặc nâng `Iap:VerifyPerPlayerPerMinute` ở host test.

**Giới hạn theo người chơi không chặn tổng quota**: nhiều
tài khoản guest (mỗi tài khoản một ngân sách) cùng gọi thì tổng lời gọi store không bị key này chặn. Chặn duy nhất còn lại là
giới hạn login theo IP của identity, và nó chỉ từ chối login **thất bại** (`Identity:FailedLoginPerIpPerMinute`; lượng login theo
IP `Identity:LoginPerIpWarnPerMinute` chỉ tăng metric cảnh báo, không chặn) — nếu đó là rủi ro: theo dõi quota ở phía store và
giới hạn tạo tài khoản ở ingress. SDK: `RATE_LIMITED` là "chắc chắn chưa commit"
và retryable — SDK gửi lại cùng request id sau `retry_after_ms` (luôn ≤ `MaxRetryAfter` mặc định 30 s; game hạ `MaxRetryAfter`
xuống thấp hơn thì SDK ném lỗi); entry pending được giữ và `IapPurchases.ShouldAcknowledge(exception)` = false, nên purchase
không bị mất.

**Lựa chọn verifier là public (slice 023 — FG-044, FR-020..FR-025).**

| Phần | Project | Ý nghĩa |
| --- | --- | --- |
| `IStoreReceiptVerifiers` | business (`GameServer.Modules.Iap`) | singleton do `IapModule` đăng ký: `Find(store)`, `Stores` (`apple`, `google`), `UsesFakeVerifiers`. Implementation `StoreVerifiers` internal; endpoint `iap.purchase` dùng nó |
| `iapOptions.UsesFakeVerifier(GameServerOptions)` | adapter (`IapOptions`) | luật duy nhất: `UseFakeVerifier ?? IapOptions.AllowsFakeVerifier(gameServer)`; validator và `StoreVerifiers` cùng gọi |
| `IapOptions.UsesFakeVerifier(bool? useFakeVerifier, GameServerOptions gameServer)` (slice 024 FR-057) | adapter (`IapOptions`, static) | cùng luật cho code host chạy **trước** khi options được bind (giá trị thô của `Iap:UseFakeVerifier`); phương thức instance gọi nó |
| `IapOptions.AllowsFakeVerifier(GameServerOptions)` | adapter | = `AllowsDevelopmentTools` (Development/Test); **không** mở rộng bởi `GameServer:Staging:AllowCheatModule` (slice 021): Staging luôn dùng store thật, `Iap:UseFakeVerifier=true` ở Staging làm start fail (test `StoreVerifierChoiceTests`) |
| `FakeStoreReceiptVerifier` | adapter | constructor **internal** (BC-4); hằng payload vẫn public. Chỉ module tạo, chỉ ở Development/Test |
| `IapVerification.VerifyAsync(verifiers, store, productId, receiptPayload, ct)` | business | `BAD_REQUEST` (product id rỗng / > 128, payload rỗng, store lạ) và `StoreUnavailableException` → `STORE_UNAVAILABLE` 503 với `retry_after_ms` = `IapVerification.StoreRetryAfterMs` (2000), y như route purchase (route gọi chính hàm này); `RATE_LIMITED` 429 theo `Iap:VerifyPerPlayerPerMinute` cho verifier có `CallsStore` (đoạn "Giới hạn verify theo người chơi") |

**Route game tự verify** (ví dụ `tests/SampleGame.Tests/StoreVerifierChoiceTests.cs`, `VerifyProbeModule`): gọi helper **chỉ trong
`toDomainAsync`** của `MapPlayerCommand` — trước runner — để `STORE_UNAVAILABLE` vẫn nghĩa là "không commit gì" (slice 022):

```csharp
routes.MapPlayerCommand<IapPurchaseRequest, MyCommand, MyResult>(
    MyRoutes.Redeem,
    async (request, http) => new MyCommand(await IapVerification.VerifyAsync(
        http.RequestServices.GetRequiredService<IStoreReceiptVerifiers>(),
        request.Store, request.ProductId, request.ReceiptPayload, http.RequestAborted)),
    MyWire.ToWire);
```

Không gọi helper trong handler (I/O trong transaction, và `STORE_UNAVAILABLE` sau khi đã có thể commit sẽ sai nghĩa). Nơi duy nhất
ném `STORE_UNAVAILABLE` trong `src/` là `IapVerification` (grep, slice 023 T025).

## Kiểm khi khởi động (slice 011, T055)

`IapOptionsValidator` (`ValidateOnStart`, gộp vào báo cáo khởi động duy nhất; chế độ `--provision` không chạy):

| Điều kiện | Lỗi |
| --- | --- |
| ngoài Development/Test và `Iap:UseFakeVerifier=true` | `[module iap] Iap:UseFakeVerifier is true in '<env>'. …` |
| `Iap:VerifyPerPlayerPerMinute` ngoài 1..1000 (kiểm cả khi verifier fake phục vụ) | `[module iap] Iap:VerifyPerPlayerPerMinute must be 1..1000. Fix: set IAP_VERIFYPERPLAYERPERMINUTE in that range (default 30).` |
| dùng verifier thật (mặc định ngoài Development/Test, hoặc `Iap:UseFakeVerifier=false`) và thiếu `Iap:Google:PackageName`, `Iap:Apple:BundleId` hoặc `Iap:Apple:RootCertificateBase64` | một lỗi mỗi key: `[module iap] <key> is not set. Fix: set the environment variable <KEY_NAME> (IAP-01).` |
| dùng verifier thật và **không cách nào** đặt service account Google (slice 023) | **một** lỗi nêu mọi cách, alias của host trước, mỗi key bằng tên biến môi trường: `[module iap] the Google service account is not set. Fix: set exactly one of these environment variables: <alias…> or IAP_GOOGLE_SERVICEACCOUNTJSON (the JSON key file of the service account, or its base64), IAP_GOOGLE_SERVICEACCOUNTJSONFILE (the path of that file), or the pair IAP_GOOGLE_SERVICEACCOUNTEMAIL and IAP_GOOGLE_SERVICEACCOUNTPRIVATEKEYPEM (IAP-01).` |
| đặt **hơn một** cách (kể cả alias + `Iap:Google:ServiceAccountJson`, hay JSON + một nửa cặp) | `[module iap] the Google service account is set more than one way: <các biến đã đặt>. Fix: keep exactly one of them (IAP-01).` |
| chỉ đặt một nửa cặp email + PEM | `[module iap] <key còn thiếu> is not set. Fix: set the environment variable <KEY_NAME> (IAP-01).` |
| JSON (hay alias) không dùng được | `[module iap] <key> is not a usable service account key file: <lý do>. Fix: …` — lý do: `the value is neither JSON nor base64`, `the content is not a JSON object`, `its "type" is not "service_account"`, `its "client_email" / "private_key" is missing, empty or not a string`, `its "private_key" is not a PEM RSA private key` |
| file không đọc được hoặc không dùng được | `[module iap] Iap:Google:ServiceAccountJsonFile ('<path>') is not a usable service account key file: the file cannot be read. …` (hoặc một lý do ở dòng trên) |
| PEM của cặp không import được bằng `RSA.ImportFromPem` hoặc không ký được (ví dụ public key) | `[module iap] Iap:Google:ServiceAccountPrivateKeyPem is not a PEM RSA private key. …` |
| root Apple không phải base64 của certificate DER | `[module iap] Iap:Apple:RootCertificateBase64 is not a base64 DER X.509 certificate. …` |

**Service account Google (slice 023 — FG-045, FR-030..FR-036).** Đặt **đúng một** trong ba cách:

| Cách | Key | Giá trị |
| --- | --- | --- |
| JSON | `Iap:Google:ServiceAccountJson` (biến `IAP_GOOGLE_SERVICEACCOUNTJSON`), hoặc alias của host | nội dung file key Google Cloud cấp, hoặc base64 / base64url của nó (bỏ qua khoảng trắng và xuống dòng, padding tuỳ ý, chấp nhận UTF-8 BOM) |
| File | `Iap:Google:ServiceAccountJsonFile` | đường dẫn file key (secret mount), đọc **một lần** khi khởi động; nội dung như cách JSON |
| Cặp | `Iap:Google:ServiceAccountEmail` + `Iap:Google:ServiceAccountPrivateKeyPem` | như trước |

File key hợp lệ: JSON object, `type` = `service_account` khi có, `client_email` và `private_key` khác rỗng, `private_key` là PEM RSA
private key ký được. Chỉ dùng `client_email` (thành `iss` của assertion OAuth) và `private_key`; `token_uri` của file bị bỏ qua
(`Iap:Google:TokenUri` là nguồn duy nhất) **[DEFAULT]**. Validator và verifier dùng chung một lần đọc (cùng instance options).

**Alias (code, không phải cấu hình):** `new IapModule(o => o.GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64"))`
— các key thêm cho cách JSON, đọc theo thứ tự trước `Iap:Google:ServiceAccountJson`; key gốc với một dấu `_` là tên biến môi
trường của chính nó, và `AddModule` loại nó khỏi ánh xạ biến môi trường của framework
(`ExcludeFromEnvironmentVariableMapping`), nên alias có tên trùng dạng biến của một key `Iap:Google:*`
(`IAP_GOOGLE_SERVICEACCOUNTJSON`) vẫn chỉ là **một** cách đặt, không thành "set more than one way". Alias rỗng, trùng (không phân biệt hoa thường) hoặc trùng một key `Iap:Google` của module →
`ArgumentException`. Constructor không tham số vẫn còn.

**OPS-08:** `Iap:Google:ServiceAccountJson` nằm trong `GameServer:SecretKeys` mặc định; ngoài ra `IapSecretSourcesCheck` (startup
check của module, chạy cả `--provision`) kiểm mọi alias và key JSON chưa có trong `SecretKeys` (game đã thay danh sách vẫn được
kiểm) với đúng câu của `DeploymentChecks`: `[deployment] secret '<key>' is present in <file>. …`. Một key một file một dòng.

**Không lộ secret:** dòng lỗi nêu key, đường dẫn file và loại lỗi, không bao giờ một phần giá trị; thông báo của parser JSON và
crypto không bao giờ được đưa ra (test `GoogleServiceAccountSecretHygieneTests`: sentinel trong mọi field, cả cách JSON, base64,
file, không có trong violation, exception, log). `GooglePlayReceiptVerifier` tạo trực tiếp từ options (constructor public) ném
`InvalidOperationException` với cùng câu khi options không cho service account dùng được.

Thông báo nêu key, không bao giờ nêu giá trị. Trước T055 verifier được tạo khi cần: thiếu khoá chỉ lộ ra ở lần mua đầu tiên
(`UseFakeVerifier=true` ở Production → 500 mỗi request). `Iap:Apple:RootCertificateBase64` (Apple Root CA G3) giờ là bắt buộc
khi dùng verifier thật.

Server không acknowledge/consume ở P0 (client làm sau khi nhận thành công). Refund/revoke (IAP-03) là P0.5.

**Resolver tự cấp (slice 024 FR-050..FR-052):** `IapSelfGrantingProductsCheck` (startup check của module, chỉ khi có resolver tự cấp)
kiểm từng sản phẩm `Products` liệt kê; các dòng ở mục "Resolver tự cấp" → "Kiểm khi khởi động". Chạy ở chế độ serve;
`--provision` không load config nên chỉ có một warning "did not run"; `--check-config` không chạy `IStartupCheck` nào (slice 021).

## Event analytics `payment` (slice 012 — ANA-01, FR-007..FR-014)

Hợp đồng record, file và dedupe: PCR platform mục 18 và `docs/guides/analytics.md`. Phần của module iap:

- Handler `iap.purchase` gọi `ctx.AddAnalyticsEvent(IapAnalytics.Payment, IapAnalytics.Fields(purchase))` **sau** các grant, trong
  cùng transaction (entry outbox kind `analytics`, index = số grant). Chỉ dùng API Core (ARC-01). Replay, `ALREADY_GRANTED`,
  `INVALID_RECEIPT`, `PRODUCT_NOT_CONFIGURED`, parking đầy, store lỗi → không có entry (từ chối thì rollback cả outbox). Purchase
  parked (slice 023) **có** record `payment` (index 0, không ledger); `iap.deliver_parked` chỉ ghi ledger, không ghi `payment`.
- `transactionID` (`IapAnalytics.TransactionId`): `apple:{transactionId}`; `google:{orderId}`; Google không có `orderId` →
  `google:h:{32 hex}` = 32 hex đầu của SHA-256(UTF-8(purchase token)). **Không bao giờ là purchase token** (LOG-05); SHA-256 thường
  (token entropy cao, ổn định qua instance/môi trường, không secret, không xoay vòng).
- **Purchase token của Google không vào log hay trace (sau `v0.8.1`).** Token là một đoạn đường dẫn của URL
  `purchases.products.get`. HttpClient `iap-google` đăng ký không có logging của HttpClient (`RemoveAllLoggers()`; handler mặc định
  ghi URL request ở mức Information), và request mang `OutboundHttpTelemetry.RedactedUrl` nên span HttpClient của `AddObservability`
  ghi `url.full = …/tokens/REDACTED`. Game tự gọi API có secret trong URL làm theo cùng hai bước.
- Field theo store: `isTest` (Google `purchaseType = 0`; Apple `environment ≠ Production` = Sandbox/Xcode/LocalTesting; verifier giả
  luôn `true`), `purchaseCategory` (Google `purchaseType` 0/1/2 → `test`/`promo`/`rewarded`; không có = purchase thường),
  `storePurchaseTimeUtc` (Google `purchaseTimeMillis` — int64 dạng chuỗi; Apple `purchaseDate` — ms; thiếu/không parse được → bỏ).
  [VERIFY] V5/V6 đã đối chiếu tài liệu Google Play Developer API v3 (`purchases.products`, cập nhật 2026-09-28) và App Store
  Server API (`JWSTransactionDecodedPayload`) ngày 2026-10-31.
- `chargeTime` = `committedAtUtc` của receipt (giờ cấp của server), không phải giờ store.

`VerifiedPurchase` (semantic với verifier của game — tương thích source/binary): thêm init-only `IsTest`, `PurchasedAt`
(`DateTimeOffset?`), `PurchaseCategory` (`string?`); constructor, `Deconstruct`, `Invalid` không đổi; equality của record gồm
các property mới. **Verifier tự viết không đặt `IsTest` sẽ báo mọi purchase là thật.**

Kích thước receipt (DAT-04, 4 KiB): entry analytics ≤ 512 B, kể cả trường hợp xấu nhất (product id 128 ký tự, `orderId`,
category và giờ store — test). Mỗi entry ledger lặp lại purchase token, nên purchase nhiều grant với token dài
vốn đã gần giới hạn trước slice này: 3 grant + token 300 ký tự + product id 128 ký tự vẫn < 4 KiB (test, in-memory và
Couchbase). **Ngân sách 4 KiB tăng tuyến tính theo số grant × độ dài token**: mỗi grant thêm một entry ledger mang bản sao
purchase token (`externalReference`), nên product nhiều grant với token rất dài có thể vượt 4 KiB — giữ số grant mỗi product
nhỏ. Slice 019: entry ledger là event analytics `ledger` với `externalReference` = `transactionID` của record `payment`
(`apple:{id}`, `google:{orderId}` hoặc `google:h:{32 hex}`, độ dài cố định nhỏ), không còn bản sao token: chi phí mỗi grant
không phụ thuộc độ dài token nữa; token chỉ còn ở claim `extref_claims` (key). Claim key không còn giới hạn độ dài token: token dài hơn 226 byte dùng claim băm `extrefh::` (review T066; trước đó
token > 226 byte làm purchase lỗi `INTERNAL` trên Couchbase sau khi người chơi đã trả tiền).

**Cho slice iap-notifications (refund/void):** purchase Google không có `orderId` được ghi `transactionID = google:h:{hash}`;
record refund/void sau này mang `orderId` sẽ **không khớp** `transactionID` đó. Slice đó phải ghép theo hash của purchase
token (hoặc theo `receiptId`, hay `externalReference` của record analytics `ledger` — cùng `transactionID`), không theo `orderId`.

## Kiểm `iap.json` khi khởi động (slice 015 — FG-018, IAP-01)

Module khai `ConfigFileDeclaration.Required("iap.json", IapConfigRules.Products)` và catalog
`ConfigCatalogDeclaration.Of(c => IapCatalog.Load(c.Config), "iap.json")` (platform build và đăng ký, BC-8). Luật `iap.products`;
resource của grant được so với các row **hợp lệ** của `resources.json` (row hỏng không sinh dòng tham chiếu; thiếu file thì không
kiểm tham chiếu). Key sản phẩm lặp trong cùng object là lỗi loader (BC-2), luật không thấy hai key.

| Lỗi | Dòng |
| --- | --- |
| không có object `products` | `[module iap] config iap.json: 'products' must be an object, found {kind}. Fix: map "{store}:{productId}" keys to products (IAP-01).` |
| key sai dạng (store ∉ {`google`, `apple`}, product id 0 hoặc > 128 ký tự) | `[module iap] config iap.json key '{key}': the key must be "google:{productId}" or "apple:{productId}" with a product id of 1 to 128 characters. Fix: correct the key (IAP-01).` |
| sản phẩm không phải object | `[module iap] config iap.json key '{key}': the product must be an object, found {kind}. Fix: write each product as an object with "grants" (IAP-01).` |
| `grants` thiếu / rỗng | `[module iap] config iap.json key '{key}': 'grants' must be a non-empty array. Fix: list what the product grants (IAP-01).` |
| grant không phải object | `[module iap] config iap.json at $.products['{key}'].grants[{i}]: the grant must be an object, found {kind}. Fix: correct the grant (IAP-01).` |
| resource chưa định nghĩa | `[module iap] config iap.json at $.products['{key}'].grants[{i}]: resource '{resource}' is not defined in resources.json. Fix: add it to resources.json or correct the grant (ECO-07, IAP-01).` |
| resource retired (slice 027 FR-040; dòng resource lạ thắng) | `[module iap] config iap.json at $.products['{key}'].grants[{i}]: resource '{resource}' is retired in resources.json. Fix: grant a resource that is not retired, or set "retired": false (ECO-07, IAP-01, FG-056).` |
| resource `"ledger": false` (027 review r1 m2; `ResourceReferences.IsUnledgered`) | `[module iap] config iap.json at $.products['{key}'].grants[{i}]: resource '{resource}' has "ledger": false in resources.json, and a paid grant keeps its ledger record. Fix: grant a resource that keeps its ledger, or remove "ledger": false (ECO-06, IAP-01, FG-049).` |
| `quantity` ngoài 1..`maxQuantity` | `[module iap] config iap.json at $.products['{key}'].grants[{i}]: 'quantity' must be an integer from 1 to {maxQuantity} (maxQuantity of '{resource}'), found {value}. Fix: correct the grant (IAP-01).` |
| tổng các grant của một resource trong product > `maxQuantity` (slice 023 review r1 M1: purchase không bao giờ giao được; dòng có quantity sai không tính vào tổng) | `[module iap] config iap.json key '{key}': the grants of '{resource}' add up to {total}, more than its maxQuantity {maxQuantity}: the purchase could never be delivered. Fix: merge or lower the grants of that resource, or raise its maxQuantity (IAP-01).` |

`{"products": {}}` hợp lệ. BC-1: một `iap.json` có grant trỏ tới resource không tồn tại trước đây chỉ lộ khi mua; giờ startup fail.
Định dạng dòng chung: PCR platform §21.

## Route catalog và section (slice 014 — FG-026, FG-027, FG-028)

`IapRoutes` (`src/GameServer.Modules.Iap/IapRoutes.cs`) nằm trong business project cùng descriptor (`IapModel.cs`,
`IapModuleDefinition.Routes`); adapter map endpoint từ declaration. Bảng route lấy từ export của SampleHost
(`--environment Local --export-wire-contract`, format `gameserver.wire-contract/1`). Endpoint check lúc khởi động, quy
tắc đặt tên và điều kiện hosting: PCR platform mục 20. Unity: `FrameworkRoutes.IapPurchase`.

| Route | Method | Template | Profile | Operation | Permission | Condition |
| --- | --- | --- | --- | --- | --- | --- |
| `iap.purchase` | POST | `/api/v1/iap/purchase` | Player | `iap.purchase` | — | — |
| `iap.deliver_parked` | POST | `/api/v1/iap/parked/deliver` | Player | `iap.deliver_parked` | — | — |
| `iap.discard_parked` | POST | `/gm/v1/players/{playerId}/iap/parked/discard` | Gm | `iap.discard_parked` | `purchase.discard` | — |

Section `iap` (slice 023): aggregate `iap`, message `gameserver.iap.v1.IapState`, Unity `FrameworkSections.Iap`; quà vẫn vào section
`wallet`, `inventory` của PCR economy.

## Purchase không vừa: parked (slice 023 — FG-042, FR-001..FR-009)

Một purchase đã trả tiền mà quà vượt `maxQuantity` của một resource (Remove Ads mua lần hai bằng token mới, voucher thứ 101) trước
đây trả `QUANTITY_LIMIT_EXCEEDED` và rollback cả claim sau khi store đã lấy tiền. Từ slice 023 nó được **park**.

**Aggregate `iap`** (collection `pa_iap`, schema 1, compact, client-visible; Touches của `iap.purchase`, `iap.deliver_parked`,
`iap.discard_parked`; xoá theo key khi purge tài khoản như mọi `pa_*`):

| Field (state / wire) | Ý nghĩa |
| --- | --- |
| `parked[]` / `parked` | entry theo thứ tự park, tối đa `IapState.MaxParked` = 20 |
| `parked[].id` | `NewId("iap.parked")` của command purchase (ổn định qua retry / replay) |
| `store`, `productId` | purchase |
| `transactionId` | `transactionID` của record `payment` (`IapAnalytics.TransactionId`) — **không bao giờ** là purchase token |
| `orderId` | order id của store (wire: rỗng khi không có) |
| `grants[]` | quà của lúc mua (giá đã trả) |
| `parkedAtUtc` / `parked_at_utc_ms` | giờ server của command purchase |
| `reason` | `quantity_limit`; `resource_retired` (`IapState.RetiredResourceReason`, 027 review r1 n2) khi một grant là resource retired |
| `purchaseCounts` / `purchase_counts` | `"{store}:{productId}"` → số `iap.purchase` đã commit (cấp hay park) từ slice 023 (FR-045) |

**Client không thấy resource ẩn** (027 review r1 M2): result `iap.purchase` (`granted`, `parked`), result `iap.deliver_parked` (grants
của entry đã giao) và section `iap` (grants của entry parked, qua client state filter `AddClientStateFilter<IapState>` —
`IapClientViews`) bỏ grant của resource `"clientVisible": false`. Entry lưu trữ giữ nguyên mọi grant (byte không đổi); GM thấy đủ.
Replay trả byte result đã lưu, nên result commit trước khi đổi `clientVisible` vẫn có thể nêu grant giờ đã ẩn khi request đó được
replay, tối đa `GameServer:Commands:ReplayWindowHours` (027 review r2 n1).

**Vòng đời.**

0. `iap.purchase`, quà **không bao giờ** vừa (tổng một resource > `maxQuantity`, kể cả từ số dư 0; review r1 M1): không park —
   entry đó sẽ giữ tiền mãi mà không giao được. `QUANTITY_LIMIT_EXCEEDED`, không commit gì (client không acknowledge, store đưa lại
   hoặc hoàn tiền), log Error `iap purchase can never fit: …` + counter `iap_purchase_never_fits_total`. Với `iap.json` và resolver
   đã kiểm (cả hai từ chối tổng như vậy) nhánh này không xảy ra; nó giữ cho handler dựng từ catalog khác.
1. `iap.purchase`, quà không vừa (kiểm mọi grant cùng lúc, tổng theo resource, tràn `long` = không vừa): không cấp gì, thêm entry,
   commit claim + entry + `purchaseCounts` + record `payment` (tiền đã bị lấy), **không** có ledger. Trả
   `CommandOutcome.Commit(result, PURCHASE_PARKED)`: `IapPurchaseResult.granted` rỗng, `parked` = quà, `parked_id` (SDK:
   `CommandResult.Result`, có cho mọi answer đã commit, kể cả replay). Một product hai grant mà chỉ grant thứ hai không vừa → park
   cả product. Gửi lại cùng request id = replay `PURCHASE_PARKED`; request id mới = `ALREADY_GRANTED`. Receipt hết hạn (slice 019)
   rồi gửi lại cùng id → handler chạy lại → `ALREADY_GRANTED`.
2. `iap.deliver_parked` (Player, body rỗng `IapDeliverParkedRequest`): duyệt entry theo thứ tự; entry vừa (tất cả grant) → cấp với
   ledger source của purchase (`sourceType = iap`, `externalReference` = `transactionId`, `orderId`) và xoá entry; entry không vừa
   ở lại và **không chặn** entry sau. Kết quả: entry đã giao (`parked_id`, store, product, grants) và số còn lại. Luôn `OK`, kể cả
   khi không giao gì (vẫn có receipt; idempotent theo request id). Không có record `payment` thứ hai (FR-007). Hai lệnh song song:
   một commit, lệnh kia chạy lại trên state mới và giao 0 (hoặc `CONCURRENT_UPDATE` 409 khi hết lượt) — không bao giờ giao hai lần.
   Entry có resource đã bị xoá khỏi `resources.json` được giữ lại và log Warning; support discard nó. Entry có grant của một
   resource **retired** (slice 027 FR-042; kiểm ngay sau resource lạ) cũng được giữ, không chặn entry sau, và báo qua
   `IIapReporter.ParkedResourceRetired(playerId, parkedId, resource)` (thân mặc định rỗng); `IapReporter` log Warning
   `iap.deliver_parked kept parked purchase {ParkedId} of player {PlayerId}: resource '{Resource}' is retired in resources.json. Fix:
   support un-retires it to deliver, or refunds and discards it (GM iap.discard_parked) (PCR iap).` ở mỗi lần giao. Purchase
   `iap.json` cấp resource retired (chỉ khi luật bị bỏ qua, ví dụ catalog dựng tay trong test; FR-043): `Fits` trả false nên purchase
   park với `reason` = `resource_retired` (review r1 n2: support phân biệt với entry chờ chỗ), và lần giao giữ nó. Entry mà tổng một resource
   **giờ** vượt `maxQuantity` (cap bị hạ sau khi park, review r1 M1) cũng được giữ (không bao giờ tự discard), log Warning
   `iap.deliver_parked kept parked purchase {id} … more than its maxQuantity {max} now …` + counter `iap_parked_never_fits_total` ở
   **mỗi** lần giao (mỗi entry), để support thấy: nâng lại cap, hoặc hoàn tiền rồi discard. Hai báo cáo này đến từ mọi attempt của
   lệnh: attempt chạy lại sau xung đột ghi báo lại (review r1 m6, giữ nguyên: context không có callback sau commit).
3. `iap.discard_parked` (GM, permission `purchase.discard` của module `iap` — template Administrator có, EconomyOperator không; body
   JSON `{"parkedId", "reason"}`, cả hai bắt buộc; confirm typed): xoá entry, audit với `before` = entry, không cấp gì. Id lạ →
   `PARKED_PURCHASE_NOT_FOUND` (12005, 200), không ghi gì. Chưa có trang GM console (chỉ API + OpenAPI).
4. Danh sách đầy (20): purchase thứ 21 không vừa → `QUANTITY_LIMIT_EXCEEDED` như trước, không commit gì (client không acknowledge),
   log Error `iap purchase over cap and parking full: player …, product {store}:{productId}, transactionID …` (không token) và
   counter `iap_parking_full_total` (meter `GameServer.Iap`).

Không có giao tự động (lúc login hay lúc mua), không có tuỳ chọn clamp theo product ([DEFAULT], research R1).

**Quy trình support.** Người chơi báo "đã trả mà chưa nhận": GM xem section `iap` của người chơi (`gm.player`). Entry còn đó →
bảo người chơi dọn chỗ rồi nhận (client gọi `iap.deliver_parked`); nếu hàng không thể dùng nữa (Remove Ads mua hai lần): hoàn tiền
trong Play Console / App Store Connect theo `orderId` / `transactionId` rồi gọi `iap.discard_parked` với lý do (số ticket).

**Sản phẩm không có trong `iap.json`** (FR-009): purchase đã verify → `PRODUCT_NOT_CONFIGURED` **trước** claim, log Error
`iap purchase of a product missing from iap.json: {store}:{productId} …` (không token). Không park: sau khi sửa config, store đưa lại
purchase chưa acknowledge và nó được cấp (Google trong 3 ngày); park sẽ khiến client acknowledge và mất cơ hội đó.

**Logs và metric.** Báo cáo của handler đi qua `IIapReporter` (business project không có logger, ARC-01; module đăng ký
`IapReporter`): Error cho sản phẩm thiếu, parking đầy và purchase không bao giờ vừa; Warning cho entry có resource lạ, resource
retired (slice 027) hoặc vượt cap hiện tại. `IapMetrics` (`GameServer.Iap`): `iap_parking_full_total`, `iap_purchase_never_fits_total`, `iap_parked_never_fits_total`
(mỗi entry mỗi lần giao). Thành viên mới của `IIapReporter` có thân mặc định rỗng (implementation cũ vẫn biên dịch).

**Giới hạn đã biết: entry parked không được đối chiếu với hoàn tiền.** `iap.deliver_parked` không hỏi store purchase còn hiệu lực
không: purchase bị hoàn tiền (Google tự hoàn sau 3 ngày nếu client không acknowledge, hoặc hoàn tay) sau khi park vẫn được giao khi
người chơi dọn chỗ. Không có RTDN / Voided Purchases (IAP-03). Support ghép entry với đơn hoàn tiền theo `orderId` (entry giữ
`orderId` và `transactionId` của record `payment`) rồi `iap.discard_parked`. Vì vậy client phải acknowledge `PURCHASE_PARKED`
(`IapPurchases.ShouldAcknowledge`) và build client cũ chỉ acknowledge `OK` / `ALREADY_GRANTED` phải bị chặn bằng phiên bản client tối
thiểu **trước** khi server có slice 023 phục vụ (release notes 023, checklist bước 0).

## Resolver: game quyết định purchase cấp gì (slice 023 — FG-043, FR-040..FR-049)

| Phần | Project | Ý nghĩa |
| --- | --- | --- |
| `IIapGrantResolver.ResolveAsync(IapGrantRequest, IIapGrantContext)` | business | trả `null` (= grant của `iap.json`) hoặc danh sách grant khác rỗng |
| `IapGrantRequest(Purchase, CatalogGrants)` | business | purchase đã verify và grant cấu hình của product |
| `IIapGrantContext` | business | **chỉ đọc**: `Actor`, `Now`, `Config`, `Get<T>(aggregateId)` (`wallet`, `inventory`, `iap` + Reads khai báo, trạng thái trước purchase này), `PurchaseCount(store, productId)`, `NewSeed(purpose)` (namespace riêng `iap.grant_resolver:`). Không có `Set`, claim, outbox |
| `new IapModule(o => o.UseGrantResolver<T>(reads: [...]))` | adapter | một resolver mỗi deployment (gọi hai lần → `ArgumentException`; read rỗng, trùng hoặc là `wallet`/`inventory`/`iap` → `ArgumentException`); module đăng ký `T` transient, tạo mỗi attempt cùng handler |

- **Descriptor theo instance (FR-041):** `IapModule.Describe()` = `IapModuleDefinition.Describe(reads)`; `iap.purchase` có Reads =
  reads khai báo (`IapPurchaseHandler.Reading(reads)`), Touches và số claim không đổi. Aggregate lạ → dòng khởi động có sẵn
  `[module iap] command 'iap.purchase' references unknown aggregate '<id>'. …`. Đã kiểm (T041): kiểm endpoint lúc khởi động và
  export wire contract không đọc Reads của command (route chỉ mang operation, profile, permission; `WireCatalogBuilder` chỉ đọc
  Reads của query), nên descriptor khác `IapPurchaseHandler.Descriptor` chỉ ở Reads được chấp nhận (test HTTP khởi động và mua).
- **Khi nào chạy (FR-042):** sau claim, trước kiểm vừa: không bao giờ cho `INVALID_RECEIPT`, `PRODUCT_NOT_CONFIGURED`,
  `ALREADY_GRANTED` hay replay; grant của nó được cấp, hoặc park khi không vừa (FR-044), và là thứ receipt replay. Sản phẩm vẫn phải
  có trong `iap.json` (danh sách cho phép, FR-043 **[DEFAULT]**).
- **`PurchaseCount` (FR-045):** `IapState.purchaseCounts["{store}:{productId}"]`, tăng ở mọi `iap.purchase` commit (cấp hoặc park),
  đọc trước khi tăng: lần mua đầu = 0. **Purchase trước slice 023 không được đếm**: bonus lần đầu sẽ được cấp thêm một lần cho người
  đã mua trước khi nâng cấp (ghi trong release notes).
- **Output sai (FR-046):** danh sách rỗng, hơn `IapGrantRequest.MaxGrants` = 32 grant (review r1 m3), phần tử null, resource không
  có trong `resources.json`, resource retired (slice 027 FR-041: vấn đề `the retired resource '{id}'`), resource `"ledger": false` (vấn đề `the unledgered resource '{id}'`: hàng trả tiền giữ ledger, như luật `iap.json`), quantity < 1, hoặc tổng quantity của một resource > `maxQuantity` (review r1 M1: không bao giờ giao được) →
  `InvalidOperationException` `IAP grant resolver <FullName> returned <vấn đề> for '<store>:<productId>'. Fix: …` → runner trả
  `INTERNAL` (500) và log exception; không commit gì, claim còn trống: sửa xong, lần store đưa lại purchase thì được cấp. Client
  không acknowledge `INTERNAL`.
- **Không dùng `ReplaceHandler` cho việc này:** `ConfigureExtensions(x => x.ReplaceHandler(...))` thay handler nhưng giữ descriptor
  (không thêm Reads) và bắt game tự làm claim, ledger, payment, park.
- **Test:** kit — `CommandContextDouble.Create("iap.purchase", new EconomyModule(), <module có aggregate>, new IapModule(o =>
  o.UseGrantResolver<T>([...])))`, `Seed` aggregate, `new IapPurchaseHandler(catalog, resources, grantResolver: resolver)`,
  `PreviewCommit` (granted và parked) — `tests/SampleGame.Tests/IapGrantResolverHandlerTests.cs`; HTTP —
  `IapGrantResolverHttpTests` (in-memory và File). Resolver mẫu `tests/SampleGame.Tests/StageGrantResolver.cs` (chỉ trong test;
  sample host không đăng ký resolver).

## Resolver tự cấp (slice 024 — FG-057, FR-020..FR-052)

Game bán sản phẩm **từ bảng của chính nó** (giá, số lượng theo stage, sản phẩm mở khoá state game) mà vẫn dùng mọi phần của
framework: verify, claim, `ALREADY_GRANTED` / `granted_to`, account binding, `purchaseCounts`, record `payment`, ledger `iap`,
`ShouldAcknowledge`. Khác resolver chỉ đọc (mục "Resolver") ở chỗ code game **tự ghi** qua `ICommandContext` và sản phẩm **không** có
trong `iap.json`.

**Kiểu (business project, `IapSelfGrantingResolver.cs`).**

| Kiểu | Ý nghĩa |
| --- | --- |
| `IIapSelfGrantingResolver.Plan(store, productId, IGameConfig)` → `IapGrantPlan?` | chỉ đọc config, cùng câu trả lời mỗi lần gọi; `null` = sản phẩm không do resolver bán (nhánh `iap.json`) |
| `IIapSelfGrantingResolver.Products(IGameConfig)` → `IEnumerable<IapProductKey>` | mọi sản phẩm `Plan` trả lời (startup check) |
| `IIapSelfGrantingResolver.GrantAsync(IapSelfGrantRequest, ICommandContext)` → `ValueTask<IapSelfGrantOutcome>` | thuần như handler (CMD-04: chạy lại mỗi attempt); ghi qua context với `request.Ledger`; không claim, không ghi `iap` |
| `IapGrantPlan(Touches, Reads = null)` | aggregate purchase này ghi / chỉ đọc; 1..3 Touches, không bao giờ `iap` (framework thêm). Lấy Touches của quà bằng `EconomyAggregates.TouchesFor(resources, [...])` (PCR economy) |
| `IapSelfGrantRequest(Purchase, Plan, Ledger, PurchaseCount)` | `Ledger` = `LedgerSource("iap", transactionID của record payment, orderId hoặc null)` — nguồn ledger luôn là `iap`; `PurchaseCount` = số purchase đã commit của key, **trước** purchase này, đếm cả hai nhánh |
| `IapSelfGrantOutcome.Ok(granted)` / `.Reject(code, details?)` | `granted` = danh sách trả cho client (nhãn + số lượng, có thể rỗng); `Reject` = không commit gì |
| `IapProductKey(Store, ProductId)` | key của `Products` |

**Đăng ký (adapter).** `new IapModule(o => o.UseSelfGrantingResolver<T>(mayTouch: [...], mayRead: [...]))` — một mỗi deployment,
dùng chung được với `UseGrantResolver` và `GoogleServiceAccountJsonKeys`. `ArgumentException` khi: gọi hai lần, `mayTouch` rỗng, id rỗng
hay lặp (trong hoặc giữa hai danh sách), `iap` trong một danh sách, id của `mayRead` mà `iap.purchase` ghi (`wallet`, `inventory`, hay
một id trong `mayTouch`). Module đăng ký `T` transient, `IapPurchaseScopeSettings` singleton và startup check. Sample:
`samples/SampleHost/Program.cs` với `StagePackResolver` (`samples/SampleGame/SampleGame/`, bảng `stage_packs.json`, PCR sample-game).

**Bound và scope theo request (PCR platform §2 "Bound và scope theo request").** Chỉ khi có resolver tự cấp, `iap.purchase` được đăng ký với
`.ScopedBy<IapPurchaseScope>()` trên bound `IapPurchaseHandler.Bound(readOnlyReads, mayTouch, mayRead)`: Touches = `wallet`,
`inventory`, `iap` rồi các id mới của `mayTouch`; Reads = reads của resolver chỉ đọc rồi `mayRead`, mỗi id một lần và bỏ id đã ở
Touches (một read của resolver chỉ đọc mà `mayTouch` cũng có được load một lần, dạng touch, vẫn đọc được; khi đó purchase `iap.json`
load cùng tập aggregate như 023 nhưng theo thứ tự của bound — id được touch đứng trước mọi read — nên thứ tự key trong `schemaVersions`
của receipt có thể khác 023, ví dụ reads `[a, b]` với `b` trong `mayTouch` → `b, a`; câu trả lời, state, outbox, parking và replay
không đổi; review 024 N3, research R10). Hơn 4 Touches hay id lạ →
dòng khởi động có sẵn của registry. Không có resolver tự cấp: descriptor và registration y hệt 023 (không scope). `IapPurchaseScope`
(public, kit dùng được) cho mỗi request:

| Purchase | Scope |
| --- | --- |
| không hợp lệ (không hỏi `Plan`) hoặc `Plan` null | `wallet`, `inventory`, `iap` + reads của resolver chỉ đọc — đúng descriptor 023, nên receipt của purchase `iap.json` giống từng byte host không có resolver (FR-044, test golden) |
| `Plan` khác null | Touches của plan + `iap`, Reads của plan |
| plan Touches null / rỗng, hay `iap` trong Touches hoặc Reads | `InvalidOperationException` `IAP self-granting resolver <FullName> planned <vấn đề> for '<store>:<productId>'. Fix: plan 1 to 3 Touches (EconomyAggregates.TouchesFor) and the Reads it needs, never 'iap' (the framework adds it) (FG-057).` → `INTERNAL`, không đọc gì |

Scope ngoài bound (aggregate chưa khai trong `mayTouch` / `mayRead`, hay 5 Touches) → dòng của runner (DAT-09, PCR platform) →
`INTERNAL`. Plan **thiếu** một aggregate mà `GrantAsync` ghi → DAT-09 ở lần ghi, có hậu tố "outside this request's scope" →
`INTERNAL`, không commit gì; startup check không thấy được trường hợp này: dùng `TouchesFor` và một kit test mỗi sản phẩm.

**Hai nhánh cùng tồn tại (FR-040..FR-045).** Mỗi deployment có 0 hoặc 1 mỗi loại resolver. Mỗi sản phẩm đúng một nhánh, chỉ `Plan`
quyết định.

| Chủ đề | Nhánh `iap.json` (023, không đổi) | Nhánh tự cấp (024) |
| --- | --- | --- |
| Danh sách được bán | key trong `iap.json` | `Plan` khác null (và có trong `Products`) |
| Không ở đâu cả | `PRODUCT_NOT_CONFIGURED` (12004), trước claim | như vậy |
| Ai ghi resource | framework | resolver, qua context |
| Vượt cap | park (`PURCHASE_PARKED`); không bao giờ vừa / parking đầy → `QUANTITY_LIMIT_EXCEEDED` | `Reject(code)` của resolver; không bao giờ park |
| `iap.deliver_parked`, `iap.discard_parked` | giao / bỏ entry parked của nó | không liên quan |
| `purchaseCounts` / `PurchaseCount` | tăng khi commit | tăng khi commit; đưa cho resolver qua `IapSelfGrantRequest.PurchaseCount` (cùng key, đếm cả hai nhánh) |
| `ALREADY_GRANTED` + `granted_to` | từ claim | cùng claim (`extref::iap_{store}::{token}`), cùng câu trả lời; resolver không chạy |
| Account binding | trước claim | như vậy |
| `ShouldAcknowledge` | `OK`, `PURCHASE_PARKED`, `ALREADY_GRANTED` → true | `OK`, `ALREADY_GRANTED` → true; resolver từ chối → false |
| Nguồn ledger | `iap`, transactionID, order id | cùng `LedgerSource`, đưa cho resolver |
| `MaxGrants` (32) | output của resolver chỉ đọc | danh sách `granted` |
| Scope (khi có resolver tự cấp) | descriptor 023 | Touches của plan + `iap`, Reads của plan |
| Luật config `iap.json` | không đổi | không liên quan (`iap.json` không được có các sản phẩm này) |

**Thứ tự và kiểm output (FR-025..FR-029).** Thứ tự: mục "Luồng". Trên nhánh tự cấp: đọc `purchaseCounts` (trước purchase này) →
`GrantAsync(request, context bọc)` → kiểm outcome → `Ok`: tăng count (`Set("iap")`), rồi record `payment` **sau** mọi entry outbox
của resolver (index tất định qua các attempt), rồi `OK` với `granted` (không `parked`). Lập trình sai → `InvalidOperationException`
`IAP self-granting resolver <FullName> returned <vấn đề> for '<store>:<productId>'. Fix: … (FG-057).` → `INTERNAL`, claim còn trống:

| Vấn đề | Fix trong dòng |
| --- | --- |
| `Reject` với code HTTP ≠ 200, `OK`, `ALREADY_GRANTED` hay `PURCHASE_PARKED` (`the rejection code <Name> (HTTP <status>)`) — client sẽ acknowledge purchase không được commit | `reject with a business code (HTTP 200) other than OK, ALREADY_GRANTED and PURCHASE_PARKED, …` |
| `default(IapSelfGrantOutcome)` (`no outcome (default IapSelfGrantOutcome)`) | `return IapSelfGrantOutcome.Ok or .Reject` |
| `Plan` của handler khác scope của request (`a plan different from the request's scope (plan Touches […], Reads […]; scope Touches […], Reads […])`; so như tập, trước `GrantAsync`, qua `ICommandContext.Scope` — review 024 N4) | `Plan must be pure: answer from the store, the product id and the config only, the same on every call (…)` |
| `Plan` của handler null trong khi scope của request đến từ một plan (`no plan although the request's scope came from one (scope Touches […], Reads […]; the iap.json path's scope is Touches […], Reads […])`; handler so `ICommandContext.Scope` với scope của đường `iap.json` dựng từ cùng `IapPurchaseScopeSettings`, như tập, trước account binding và claim, dù `iap.json` có sản phẩm hay không — review 024 r2). Plan có scope trùng scope `iap.json` (Touches `wallet` + `inventory`, Reads đúng reads của resolver chỉ đọc) thì không phân biệt được: purchase đi đường `iap.json` trên đúng các aggregate đó | `Plan must be pure: …` |
| hơn 32 dòng (`<n> granted lines (at most 32)`), dòng null, dòng không có resource, quantity < 1 | `return at most 32 granted lines, each with a non-empty resource and a quantity of at least 1` |

`granted` **không** được so với `resources.json` ([DEFAULT]: nó là nhãn những gì game đã cấp, có thể là một unlock); danh sách rỗng
hợp lệ (sản phẩm chỉ đổi state game). Resolver ném → exception đi tiếp → `INTERNAL`, không commit gì.

**Context bọc (internal `IapSelfGrantContext`).** Chuyển mọi member tới context của command, trừ `Set` của `iap` →
`InvalidOperationException` `IAP self-granting resolver <FullName> wrote aggregate 'iap': the iap aggregate belongs to the framework
(purchase counts, parked purchases). Fix: keep game state in the game's own aggregates (FG-057).` Claim thứ hai của resolver → DAT-04
(`MaxClaimMarkers = 1`) → `INTERNAL`.

**Từ chối (FR-026, FR-029).** `Reject(code, details)` → `CommandOutcome.Reject`: claim, state, outbox rollback, không receipt, không
park; client không acknowledge (store đưa lại purchase: cùng token được cấp khi người chơi có chỗ — test HTTP). **Giới hạn (review
024 S2):** Google tự hoàn tiền purchase không được acknowledge trong 3 ngày (mục "Lỗi", V30), nên người chơi ở cap quá 3 ngày mất
purchase (được hoàn tiền, không nhận gì); Apple đưa lại và không tự hoàn tiền. Game nên hiện lời nhắc "dọn chỗ" khi nhận mã từ chối
của resolver. Dòng Warning của reporter nói cùng điều đó ("the store presents the purchase again or refunds it").
Resource retired (slice 027 FR-044, không đổi code): `EconomyOperations.Grant` / `GrantUpTo` trong `GrantAsync` trả
`RESOURCE_RETIRED`; resolver có thể `Reject` với mã đó (hoặc không bán sản phẩm nữa: bỏ nó khỏi `Products`). Hàng trả tiền giữ
ledger (027 review r1 m2): luật `iap.json` từ chối grant resource `"ledger": false`, nhưng không đọc được code của resolver — resolver chỉ
cấp resource có ledger cho thứ người chơi trả tiền. Framework kiểm phần nó thấy được: một dòng `granted` mà resolver báo, có tên là
resource của `resources.json` với `"ledger": false`, là lỗi lập trình → `IAP self-granting resolver <FullName> returned the unledgered
resource '{id}' for '<store>:<productId>'. Fix: …` → `INTERNAL`, không commit gì, claim còn trống. Dòng `granted` không phải resource
của catalog (nhãn của game) vẫn được phép; counter `"ledger": false` mà resolver tự cộng nhưng **không** báo trong `granted` không bị kiểm. Grant resource ẩn của resolver không có trong `granted` của result (M2).
`IIapReporter.SelfGrantRejected(playerId, store, productId, transactionId, code)` (thân mặc định rỗng); `IapReporter` log Warning
`iap purchase refused by the self-granting resolver: player …, product {store}:{productId}, transactionID …, answered {code} with
nothing committed (…)` (không token) và đếm `iap_self_grant_rejected_total{code}` (meter `GameServer.Iap`). Báo mỗi attempt (như 023
review r1 m6).

**Kiểm khi khởi động (FR-050..FR-052).** `IapSelfGrantingProductsCheck` tạo resolver từ DI và kiểm mỗi entry khác nhau của
`Products(config)`; mỗi vấn đề một dòng `[module iap] self-granting resolver {FullName}: product '{store}:{productId}' {problem}. Fix:
{fix} (FG-057).`:

| Vấn đề | `{problem}` | `{fix}` |
| --- | --- | --- |
| key không phải `google`/`apple` + product id 1..128 | `is not a valid product key` | `use store google or apple and a product id of 1..128 characters` |
| key null (product `<null>`) | `is a null product key` | `list every product as new IapProductKey(store, productId)` |
| `Plan` null | `has no plan (Plan returned null)` | `list in Products exactly the products Plan answers for` |
| plan sai (bảng scope ở trên) hay scope ngoài bound (dòng của runner, `CommandScopes`) | `plans a purchase scope the runner refuses: <dòng scope hoặc dòng runner>` | `plan only aggregates declared with UseSelfGrantingResolver (mayTouch, mayRead), at most 3 Touches, never 'iap'` |
| sản phẩm cũng có trong `iap.json` (FR-043 [DEFAULT]: hai nguồn giá cho một sản phẩm) | `is also in iap.json` | `sell each product one way: remove it from iap.json in the same config change, or stop listing it in the resolver (BC-3)` |
| key của `iap.json` mà `Products` không liệt kê nhưng `Plan` trả lời (lúc chạy `Plan` thắng, dòng `iap.json` thành chết — review 024 S1; check hỏi `Plan` một lần cho mỗi key như vậy) | `is also in iap.json (Plan answers for it although Products does not list it)` | như dòng trên |
| `Plan` của một sản phẩm ném (liệt kê, hay key `iap.json`; các sản phẩm khác vẫn được kiểm — review 024 N1) | `could not be planned: Plan threw {Exception}: {message}` | `Plan reads config only and must not throw` |

`Products` hay constructor của resolver ném → **một** dòng `[module iap] self-granting resolver {FullName}: the products could
not be checked: {Exception}: {message}. Fix: Products, Plan and the resolver's constructor read config only and must not throw
(FG-057).` Config chưa load (provision, hay lỗi config đã báo) → warning `… the per-product startup check did not run: the game config
is {State} …`. Config load được nhưng có lỗi (`GameConfigStatus.DeclarationsPassed` false: dòng luật, file bắt buộc hay catalog)
→ check không tạo resolver, chỉ warning `… the per-product startup check did not run: the game config has errors (reported above),
so a catalog the resolver takes may not be built. Fix: correct the config lines above; the check runs on the next start (FG-065).`
(trước đó: resolver nhận catalog không dựng được ném trong constructor và thêm dòng "could not be checked" cho một lỗi config đã
có dòng riêng); các dòng sản phẩm xuất hiện ở lần start sau khi sửa config. `--check-config` không chạy check này. Sản phẩm `Products` không liệt kê vẫn được runner kiểm lúc mua (FR-051).
Check hỏi `Plan` hai lần mỗi sản phẩm (dòng "no plan", rồi qua chính code scope của request) và một lần mỗi key `iap.json` chưa liệt
kê; `Plan` thuần, chỉ lúc khởi động.

**Constructor của resolver (review 024 N2).** Registry chỉ kiểm constructor của `IapPurchaseScope`, nhận resolver qua interface nên
không theo được; module đăng ký thêm `IapSelfGrantingResolverDependenciesCheck` áp luật của scope resolver / query handler
(`ConstructorDependencies`, PCR platform) lên kiểu cụ thể: mỗi tham số bị từ chối (store, runner, writer, provider, kể cả qua wrapper
hay constructor của lớp cụ thể) một dòng `[module iap] self-granting resolver {FullName} takes {Type} '{name}'…: Plan reads config only
(before the transaction) and GrantAsync writes only through its context. Fix: inject only services that never reach the store; write
through the ICommandContext GrantAsync receives (FG-057).` Không đọc config: chạy cả ở chế độ provision.

**Kit (một test mỗi sản phẩm).** Double dựng từ chính module của host, với scope của request
(`WithScopeOf(new IapPurchaseScope(settings, resolver), command)`) — ví dụ chạy được: consumer guide §17.6 (test
`GuideStagePackResolverTests`). `PreviewCommit(...).Commits` sai với DAT-09 nếu plan thiếu một aggregate mà `GrantAsync` ghi.

**Test.** Kit — `tests/SampleGame.Tests/IapSelfGrantingHandlerTests.cs` (scope, thứ tự, context bọc, kiểm outcome);
`IapSelfGrantingRegistrationTests` (bound, option, DI); `IapSelfGrantingStartupCheckTests` (mọi dòng); `IapSelfGrantingCoexistenceTests`
(golden 023 với resolver đăng ký, hai nhánh, count chung, claim chung, parked, hai attempt); HTTP — `IapSelfGrantingHttpTests` (sample
`stage_pack` / `stage_bundle`, in-memory và File; review 024: `GrantAsync` ném → `INTERNAL`, không commit gì, cùng token `OK` sau đó;
`Plan` không thuần → dòng "plan different from the request's scope"); receipt host = double — `ReceiptParityTests` (Platform.Web.Tests);
`ICommandContext.Scope` — `CommandContextScopeTests` (Platform.Tests).

## Chủ của claim, restore và account binding (slice 023 — FG-041, FR-050..FR-057)

**Chủ của claim (FR-050, FR-051).** Core: `ICommandContext.TryClaimWithOwnerAsync(collection, key)` (default interface member: context
cũ hay double viết tay vẫn biên dịch, trả `Unknown` cho marker đã có) → `ClaimOwner.Claimed` / `ThisPlayer` / `OtherPlayer` /
`Unknown`. `CommandContext` đọc `playerId` của marker nó đã load trong transaction (không thêm lần đọc nào); marker của tài khoản đã
xoá mang id ẩn danh → `OtherPlayer`; marker không có `playerId` → `Unknown`. `InitializerContext` chuyển tiếp (giới hạn claim của
initializer). Kit: `SeedClaim(collection, key, playerId)` (overload cũ không có player → `Unknown`).
`EconomyOperations.ClaimExternalAsync`. `iap.purchase` trả `ALREADY_GRANTED` với `details.granted_to` = `this_player` /
`other_player` (`IapGrantedTo`), vắng khi `Unknown`; tới client trong `CommandResponse.details` (SDK `IapPurchases.GrantedTo`).

**Restore = gửi lại (FR-052).** Không có route `iap.restore`. Purchase của chính người chơi được store đưa lại (Unity restore, cài
lại app) → gửi `iap.purchase` như mới → `ALREADY_GRANTED` + `this_player` → acknowledge / finish, quà đã ở tài khoản này.
`other_player` → vẫn acknowledge (server giữ claim, không cấp lại), hiện đường support: quà nằm ở tài khoản khác.

**Account binding (FR-053..FR-056).** `Iap:AccountBinding` = `Off` (mặc định **[DEFAULT]**) | `IfPresent` (không phân biệt hoa
thường; giá trị khác, kể cả số → một dòng khởi động `[module iap] Iap:AccountBinding is not a known mode. …`; option là chuỗi để
binder không ném). Với `IfPresent`, purchase có account token (`VerifiedPurchase.AccountToken`: Google `obfuscatedExternalAccountId`,
Apple `appAccountToken`, fake `bound:{token}:{ref}` — **[VERIFY] V32** tên field thật) khác `IapAccountToken.For(actor.PlayerId)`
(so không phân biệt hoa thường) → `PURCHASE_ACCOUNT_MISMATCH` **trước** claim: token rò rỉ không bị tài khoản khác claim, người chơi
đúng vẫn nhận được. Purchase không có token → kiểm như `Off`. Token không bao giờ vào analytics (record `payment` không đổi).

`IapAccountToken.For(playerId)` (business project) = 16 byte đầu của SHA-256(UTF-8 `"gameserver.iap.account:" + playerId`), nibble
version = 8 (RFC 9562), variant RFC 4122, UUID chữ thường 36 ký tự (Google cho tới 64). SDK `IapPurchases.AccountToken(playerId)`
cùng thuật toán; vector chung: `p_vector` → `ca2578f0-99bc-8e7a-9bb4-6d8ae52eeaa2` (test server `IapAccountBindingTests` và
`GameServer.Client.Tests.IapPurchasesTests`, hai test so cả SDK với server). Game truyền token khi mở purchase (PCR unity-sdk).

**Ngoài phạm vi (FR-057), nêu một lần ở đây:**

- Chuyển claim hay quyền lợi sang tài khoản khác: xem "FG-041: quy trình support" bên dưới (slice 028 đóng FG-041, thay ghi chú
  "slice K" của `v0.8.0`).
- Subscription (chỉ verify one-time product, `purchases.products`).
- Server-side acknowledge / consume (client làm, mục "Lỗi").
- Mode `Required` (từ chối purchase không có token).

### FG-041: quy trình support, không chuyển trong framework (slice 028 — decision D-L **[DEFAULT]**)

Slice 028 (chuyển liên kết danh tính) **không** chuyển purchase: take-over chỉ chuyển identity, purchase và claim `extref` ở lại tài
khoản cũ (bị xoá theo policy `RequestDeletion`). FG-041 đóng dưới dạng quy trình support:

1. Người chơi báo mất quà sau khi đổi tài khoản; support xác nhận chủ của purchase: `iap.purchase` gửi lại trả `ALREADY_GRANTED` +
   `granted_to = other_player`, GM xem `extref_claims` theo `playerId` (PCR gm).
2. Nếu chính sách cho phép: cấp bù cho tài khoản mới bằng GM `economy.adjust` (có audit, lý do ghi purchase token / order id); hoàn
   tiền thì làm trong store console.
3. Claim cũ giữ nguyên (purchase không bao giờ được cấp hai lần qua `iap.purchase`).

Khối xây dựng có sẵn nếu owner muốn một slice `iap.transfer` sau này: command counterparty (PCR platform §28), `ReassignClaimAsync`
(chuyển claim `extref` giữa hai player trong một transaction), audit / outbox theo player của entry (`AddAudit(..., targetPlayerId)`,
`forPlayerId`).
