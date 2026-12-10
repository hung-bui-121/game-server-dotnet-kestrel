# PCR — identity

Module framework `identity` (slice 002; version 0.10.0 sau slice 010; slice 012: event analytics `login`). Nguồn: IDN-01..12, BAN-01, SEC-02, SEC-13, PRIV-01.

Đúng với framework v0.7.0 (phát hành 2026-11-04) + nhánh `017-gm-api-contract` và `019-storage-footprint` (phát hành v0.8.0).

## Aggregate

| Aggregate | Collection | Schema | Client-visible | Wire |
| --- | --- | --- | --- | --- |
| `profile` | `pa_profile` | 1 | có | `ProfileState{display_name, session_epoch}` — `ban`, `deleted`, `identities` không gửi (khai `Hidden`, slice 014) |

State: `displayName`, `sessionEpoch`, `ban{reason, untilUtc, scope[], actor}`, `deleted{requestedAtUtc, purgeAfterUtc,
purgeStartedAtUtc?}` (`purgeStartedAtUtc` thêm ở slice 010, additive, `schemaVersion` vẫn 1), `identities[]`.

Index `ix_profile_deletion_due` trên `pa_profile(state.deleted.purgeAfterUtc, META().id) WHERE state.deleted.purgeStartedAtUtc
IS NOT VALUED` (chỉ chứa player đang chờ xoá; job purge, PERF-07).

## Collections ngoài transaction (CMD-05)

Tên collection `identities` công bố ở `IdentityCollections.Identities` (module business) để module gm tra mapping.

| Collection | Key | Nội dung | Expiry |
| --- | --- | --- | --- |
| `identities` | `guest:{localId}` | `{playerId, linkedAtUtc, providerAttributes.secretHash}` (ghi KV) | không |
| `identities` | `{provider}:{subject}` (`pgs:{playerId}`, `gamecenter:{teamPlayerId}`, adapter của game) | login lần đầu: `{playerId, linkedAtUtc, attributes}`; link: claim marker `{receiptId, playerId, attributes?}` — đều có `playerId`; **chỉ ghi trong transaction** (`ClaimStore` / claim của command) | không |
| `sessions` | player id (slice 019) | `{playerId, tokenHash, epoch, createdAtUtc, lastTouchAtUtc}` — một document mỗi player | `min(lastTouch + 30 d, created + 90 d)` |

Slice 019 (FR-023): mapping và claim marker không còn ghi bản sao của key (`mappingKey`, `claimKey`), `gameId`,
`environmentId`, cũng không ghi giờ của claim marker (`createdAtUtc`); document `v0.7.0` còn các field đó vẫn đọc như cũ (không
reader nào dùng chúng). Field giữ lại và người đọc: `playerId` (login, creation anchor, GM `by-mapping`, purge Remove/Anonymize
và index `_player_ref`), `providerAttributes.secretHash` (guest login), `receiptId` (nối marker với record analytics/audit của
command), `linkedAtUtc` (giờ liên kết duy nhất còn lưu của mapping tạo ngoài command), `attributes` (dữ liệu provider).

`sessionEpoch` tăng bằng `IPlayerAggregateWriter` (transaction, không receipt).

## Endpoint

| Route | Profile | Ghi chú |
| --- | --- | --- |
| `POST /api/v1/identity/login/guest` | Public (allowlist qua declaration Public trong catalog, slice 014), Protobuf, gated | `GuestLoginRequest{local_id, secret}` → `LoginResponse` |
| `POST /api/v1/identity/logout` | Player | xoá session của player **chỉ khi** nó còn giữ token này (CAS, slice 019); token đã bị thay không xoá gì |
| `POST /api/v1/identity/login/provider` | Public, Protobuf, gated | `ProviderLoginRequest{credential, switch_account}` → `LoginResponse`; gửi kèm `Authorization` của phiên đang có (nếu có) |
| `POST /api/v1/identity/link` | Player command `identity.link` | `LinkIdentityRequest{credential}` → `LinkIdentityResult{provider, already_linked}` |
| `POST /api/v1/identity/link-conflict` | Player, declared endpoint `identity.link_conflict` (query semantics, slice 028) | `LinkConflictRequest{conflict_ticket}` → `QueryResponse` (`result = LinkConflictResult{pending_deletion_until_utc_ms, summary, conflict_ticket}`), không receipt |
| `POST /api/v1/identity/link-take-over` | Player command `identity.take_over_link` (slice 028) | `TakeOverLinkRequest{conflict_ticket}` → `TakeOverLinkResult{provider, already_linked, former_holder_purge_after_utc_ms}` |
| `POST /api/v1/identity/delete-account` | Player command `identity.request_deletion` (slice 010) | `RequestAccountDeletionRequest{}` → `RequestAccountDeletionResult{requested_at_utc_ms, purge_after_utc_ms}` + update section `profile` |
| `POST /gm/v1/players/{playerId}/deletion/cancel` | GM command `identity.cancel_deletion`, `player.ban`, CSRF (slice 010) | `{reason}` → `GmCommandResponse` (`result = {before: DeletionInfo}`); xem PCR gm |

## Provider identity (slice 009 — IDN-03..06, IDN-11)

`ProviderCredential` = oneof `play_games{server_auth_code}` | `game_center{public_key_url, signature, salt, timestamp
(ms), team_player_id, game_player_id, bundle_id}` | `custom{provider, data}` (adapter của game). Server **không tin**
id trong credential; adapter xác minh với provider, trước mọi transaction.

| Mục | Giá trị (semantic) |
| --- | --- |
| Play Games v2 | POST `https://oauth2.googleapis.com/token` (`authorization_code`, client id/secret, `redirect_uri=""`) → GET `games/v1/players/me`; subject `playerId`; attributes `gamePlayerId`, `originalPlayerId` (nếu có, do Google trả). Mã dùng một lần. Chỉ `invalid_grant` (và 401/403 của `players/me`) là `IDENTITY_PROOF_INVALID`; Google từ chối OAuth client của server (`invalid_client`, `redirect_uri_mismatch`…) → log Error + `PROVIDER_UNAVAILABLE`, không tính vào giới hạn của player |
| Game Center | URL khoá công khai: https, host ∈ `PublicKeyHosts` (mặc định `static.gc.apple.com`), cổng mặc định, path `/public-key/…`, không query/fragment; **không theo redirect**. Chứng chỉ ≤ 16 KiB, chuỗi tới root pin (mặc định DigiCert Trusted Root G4 + DigiCert Trusted G4 Code Signing RSA4096 SHA384 2021 CA1), `O=Apple Inc.`, EKU code signing, còn hạn, không kiểm thu hồi; cache theo URL ≤ 24 h và ≤ hạn chứng chỉ; `|now − timestamp| ≤ 10 phút`; `bundle_id` ∈ cấu hình; RSA-SHA256 PKCS#1 trên `teamPlayerID ‖ bundleID ‖ timestamp(UInt64 BE) ‖ salt`; subject `teamPlayerID`; attributes `unverifiedGamePlayerId` (**client tự khai, không nằm trong chữ ký — không dùng để cấp quyền/thưởng**), `bundleId`. Chứng chỉ hết hạn / 404 → `IDENTITY_PROOF_INVALID`; chuỗi hay subject không khớp pin, 5xx, redirect → log Error + `PROVIDER_UNAVAILABLE` (pin cần cập nhật) |
| Thời hạn, bulkhead | mỗi lần xác minh (mọi lời gọi provider) ≤ `min(TimeoutSeconds, 0,8 × GameServer:Limits:PlayerTimeoutSeconds)`; tối đa `MaxConcurrentVerifications` (32) lần xác minh song song mỗi instance; vượt → `PROVIDER_UNAVAILABLE` |
| Giới hạn link | `LinkPerPlayerPerMinute` (10) mỗi player → 429; link dùng chung giới hạn IP với login (proof sai tính là lỗi) |
| Replay chữ ký Game Center | rủi ro chấp nhận: credential Game Center bị lộ (TLS bị phá ở client) dùng lại được trong ≤ 10 phút; không có cache chống replay |
| Mapping key | `{provider}:{subject}`; provider `[a-z][a-z0-9]{1,31}` ≠ `guest`; subject 1–128 ASCII in được, không khoảng trắng |
| Link (`identity.link`) | một transaction {claim mapping, `profile.identities`, receipt}. Đã link → OK `already_linked`; đã có identity khác cùng provider → `PROVIDER_ALREADY_LINKED` (business); mapping của player khác → **409 `IDENTITY_CONFLICT`** details `provider`, không receipt, không đổi gì. Hai player đua cùng identity → một thắng (ACC-03) |
| Retry link | request đã commit được replay **trước** khi xác minh (mã PGS không bị dùng lại); khác body → 409 `IDEMPOTENCY_PAYLOAD_MISMATCH` |
| Login provider | mapping có → player đó (độc lập guest credential, IDN-11); chưa có → player mới, mapping insert trong transaction, đua → player thắng. Rồi như guest: kiểm tra tài khoản → `sessionEpoch++` (+ key vào `identities`) → session → snapshot |
| `SWITCH_ACCOUNT` | phiên gửi kèm hợp lệ (đúng epoch) của player khác player kết quả, `switch_account = false` → **409** details `provider`, `account` = `existing` \| `new`; phiên hiện tại không đổi; token sai/hết hạn bị bỏ qua. Không merge |
| Lỗi | `IDENTITY_PROOF_INVALID` (401, tính vào giới hạn lỗi/IP), `PROVIDER_UNAVAILABLE` (503, retryable, `retryAfterMs` 2000), provider chưa bật / credential thiếu → 400 |
| Adapter của game | đăng ký `IIdentityProviderAdapter` (DI); hai adapter cùng provider, tên sai hoặc `guest` → startup fail |

Giới hạn đã biết: nếu tiến trình chết giữa insert mapping và cập nhật `profile` ở login provider đầu tiên, `identities`
của profile thiếu key cho tới lần login provider kế tiếp (login thêm lại); trong khoảng đó link chính identity đó trả
`IDENTITY_CONFLICT`.

## Quy tắc (semantic)

| Mục | Giá trị |
| --- | --- |
| `localId` | `^[A-Za-z0-9_-]{1,64}$` |
| Secret | 32–256 byte; lưu `HMAC-SHA256(pepper, secret)`; so sánh constant-time |
| Pepper | `Identity:GuestPepper` từ secret provider; thiếu ngoài Development/Test → startup fail |
| `playerId` | `p_` + 26 ký tự base32 (128-bit ngẫu nhiên) |
| Token | 256-bit, base64url, chỉ ở `Authorization: Bearer`; không log, không lưu dạng gốc |
| Session | một document session/player (key = player id, slice 019); login sau ghi đè; takeover qua epoch; touch lười khi > 24 h (CAS) |
| Thứ tự kiểm tra | token sai định dạng/không có session/hết hạn → `UNAUTHENTICATED` (401); token server này đã cấp (MAC đúng) mà session hiện tại không còn giữ (mọi login cũ hơn, bên thua của login đồng thời) → `SESSION_REPLACED` (401, slice 019: trước kiểm tra ban/xoá; review r2 M1); token giả (MAC sai) → `UNAUTHENTICATED` (review r1 M3); rồi `ACCOUNT_DELETED` (401, `details.purgeAfter` khi đang chờ/đang purge) → `ACCOUNT_SUSPENDED` (403, `details.until`) → epoch cũ hơn profile → `SESSION_REPLACED` (401) |
| Login provider (slice 010, đổi thứ tự) | kiểm tra tài khoản của player **được map** (`ACCOUNT_DELETED`, `ACCOUNT_SUSPENDED`) chạy **trước** kiểm tra `SWITCH_ACCOUNT` (trước đây `SWITCH_ACCOUNT` được trả trước) |
| Ban theo nhóm | `scope` chứa nhóm command (phần trước dấu chấm của operation) → command nhóm đó bị `ACCOUNT_SUSPENDED`; session giữ nguyên; retry của command đã commit vẫn replay |
| Recovery bằng `localId` | không có (IDN-12) |

## Vận hành (non-breaking)

| Tham số | Mặc định |
| --- | --- |
| Cache session/profile per instance (`Identity:CacheSeconds`) | 60 s → takeover/thu hồi ≤ 60 s |
| Login / `localId` / phút | 10 (chặn) |
| Login thất bại / IP / phút | 60 (chặn) |
| Login / IP / phút | 600 (chỉ metric `login_ip_burst_warnings_total`) |
| Metrics | `login_total{result}`, `login_ip_burst_warnings_total`, `session_replaced_total`, `account_deletion_requests_total`, `account_deletion_cancellations_total` (slice 010; chỉ lần thực thi mới, replay không đếm) |
| `Identity:Deletion:GraceDays` | 30 (1..90; ngoài khoảng → startup fail) — FR-010, TBD-04c |
| `Identity:Providers:UseFake` | mặc định true chỉ ở Development (`pgs` mã `fake:{id}`, `gamecenter` URL `fake:`); Test phải đặt rõ; true ngoài Development/Test → startup fail |
| `Identity:Providers:TimeoutSeconds` | 5 (1–30; bị chặn ở 80 % `PlayerTimeoutSeconds`) |
| `Identity:Providers:MaxConcurrentVerifications` / `LinkPerPlayerPerMinute` | 32 / 10 (1–1000) |
| `Identity:Providers:PlayGames` | `Enabled`, `ClientId`, `ClientSecret` (secret provider), `TokenUri`, `PlayersMeUri`; bật thiếu id/secret → startup fail |
| `Identity:Providers:GameCenter` | `Enabled`, `PublicKeyHosts[]` (`static.gc.apple.com`; chỉ host apple.com), `BundleIds[]` (bật mà rỗng → startup fail), `MaxTimestampSkewMinutes` 10 (1–10), `CertificateCacheHours` 24 (0–24), `TrustedRootsBase64[]`, `IntermediatesBase64[]` (sai định dạng → startup fail), `RequiredOrganization` `Apple Inc.` |

## Ban, unban, tên hiển thị (slice 008 — GM-07, BAN-01, PRF-01)

| Command | Profile | Touches | Ghi chú |
| --- | --- | --- | --- |
| `identity.ban` `{reason, untilUtc?, scope[]}` | Gm, `player.ban` | `profile` | `untilUtc` phải ở tương lai (400); bỏ `scope` = `[login]`, `scope: []` → 400; scope ≤ 10 phần tử, mỗi phần tử là `login` hoặc nhóm command có trong deployment (= tiền tố operation, vd. `shop`), nhóm không tồn tại → 400; scope có `login` → `sessionEpoch++` (phiên hiện có kết thúc ≤ 60 s và vẫn chết sau unban); audit before/after = ban cũ/mới |
| `identity.unban` `{reason}` | Gm, `player.ban` | `profile` | xoá `ban`; audit before/after |
| `identity.set_display_name` (`POST /api/v1/identity/display-name`, `SetDisplayNameRequest{display_name}` → `SetDisplayNameResult{display_name}`) | Player | `profile` | 2–20 ký tự (grapheme), chữ cái/dấu Unicode, chữ số, `_ - .`, khoảng trắng đơn ở giữa; mỗi từ bắt đầu bằng chữ/số; tối đa 3 dấu trên một ký tự; ký tự vô hình (U+115F, U+1160, U+3164, U+FFA0, U+034F, U+FE00–FE0F, U+180B–180D, U+17B4–17B5) bị từ chối; lưu dạng NFC (trả về trong `display_name`); không duy nhất. Sai định dạng → `DISPLAY_NAME_INVALID`; policy game từ chối → `DISPLAY_NAME_REJECTED` |

Kiểm tra ban (P0, giữ nguyên): login → `ACCOUNT_SUSPENDED` kèm `until` (ISO UTC hoặc `permanent`), ưu tiên trước
`SESSION_REPLACED`; ban nhóm chỉ chặn command của nhóm, không thu hồi phiên; ban hết hạn tự mở.

**Policy tên hiển thị (EXT-02):** `IDisplayNamePolicy.IsAllowed(name)` — nhận tên dạng NFKC (fullwidth/compat đã gập,
vd. `ｂａｄ` → `bad`); thuần, đồng bộ (chạy trong command, CMD-03);
mặc định chấp nhận; game đăng ký implementation riêng (vd. danh sách từ cấm).

Mã lỗi module identity (14000–14099): `DISPLAY_NAME_INVALID` (14000, business), `DISPLAY_NAME_REJECTED` (14001, business),
`PROVIDER_ALREADY_LINKED` (14002, business), `IDENTITY_PROOF_INVALID` (14003, 401), `PROVIDER_UNAVAILABLE` (14004, 503, retryable),
`DELETION_NOT_PENDING` (14005, 409), `DELETION_GRACE_OVER` (14006, 409, không retry) — slice 010.
Permission: `player.ban`. `Identity:CacheSeconds` 0–60 (PERF-08).

## Xoá tài khoản (slice 010 — PRIV-01, ACC-37)

| Mục | Giá trị (semantic) |
| --- | --- |
| Yêu cầu (`identity.request_deletion`) | Player, Touches `profile`; một transaction {`deleted = {now, now + GraceDays, null}`, `sessionEpoch + 1`, receipt}. Đã xoá → 401 `ACCOUNT_DELETED {purgeAfter}`, không receipt (cũng là câu trả lời cho retry sau khi mất response — xoá đã commit). Không bị chặn bởi ban theo nhóm command (kể cả nhóm `identity`); ban `login` → 403 `ACCOUNT_SUSPENDED` (xác thực thất bại trước). Instance phục vụ làm mới cache profile ngay (`afterExecute`); instance khác ≤ `Identity:CacheSeconds` |
| Sau yêu cầu | mọi token → 401 `ACCOUNT_DELETED` `{purgeAfter}` (`yyyy-MM-ddTHH:mm:ssZ`); login guest và provider → 401 `ACCOUNT_DELETED` (không session, không player mới, mapping không đổi); link identity của player này từ tài khoản khác → 409 `IDENTITY_CONFLICT` (giữ nguyên) |
| Huỷ (`identity.cancel_deletion`) | GM, `player.ban`, Touches `profile`; chỉ khi `deleted != null` (nếu không 409 `DELETION_NOT_PENDING`), `now < purgeAfter` và purge chưa bắt đầu (nếu không 409 `DELETION_GRACE_OVER`). Xoá `deleted`, epoch giữ nguyên (token cũ vẫn bị thu hồi), audit `player.ban` / `identity.cancel_deletion` before = `DeletionInfo`, after = null. Yêu cầu lại sau khi huỷ → grace mới |
| Đua huỷ ↔ bắt đầu purge | cả hai ghi `pa_profile`: đúng một transaction commit (kiểm trên Couchbase thật, cả hai thứ tự) |
| Purge (job `identity.account-purge`, mặc định 600 s) | job lấy tối đa `MaxPlayersPerRun`: record đến hạn tiếp tục/thử lại trước, rồi profile có `purgeAfter <= now` chưa bắt đầu; quyết định bắt đầu (`AccountPurgeStart.Decide`): đặt `purgeStartedAtUtc = now` cùng transaction insert purge record. Xoá: mọi `pa_*` khác, rồi `sessions`, `identities` (Remove), cuối cùng `pa_profile`; receipts/audit/claim/projection giữ dưới anonymous id (receipt vẫn hết hạn theo retention, slice 019). Chi tiết, cấu hình, metrics: PCR platform mục 16 |
| Bất biến "session ⇒ profile tồn tại" (R9, D9) | profile thiếu (đã purge) → bearer 401 `ACCOUNT_DELETED` **không** details khi session còn (hoặc còn cache); khi session đã bị purge xoá → token lạ, `UNAUTHENTICATED` (D2). Purge record không dùng để trả lời token |
| Login lần đầu (creation anchor) | profile mới chỉ được tạo khi mapping `identities/{mappingKey}` vẫn tồn tại và cùng `playerId`, mapping được ghi lại trong cùng transaction: login đua với purge (đã xoá mapping) → 401 `ACCOUNT_DELETED`, không tạo profile. Chi phí: thêm một ghi KV/transaction ở login **đầu tiên** của player |
| Sau purge | credential guest/provider cũ tạo **player mới** (mapping đã xoá) |
| Cửa sổ còn lại trong purge (review T054, minor 2) | các step Remove (`sessions`, `identities`, …) chạy **cuối**, ngay trước transaction cuối (xoá `pa_profile` + record `purged`): trong suốt purge, credential cũ vẫn bị từ chối `ACCOUNT_DELETED` cho tới khi `remove:identities` commit. Từ đó tới transaction cuối, login guest/provider bằng credential cũ không còn mapping nên **tạo player mới** — cùng kết quả như sau purge; purge tiếp tục không chạm player mới (Remove chỉ xoá document có player field = id cũ). Cửa sổ bình thường vài ms; kéo dài tới run sau nếu transaction cuối lỗi (backoff) — kiểm bằng test |
| Cache profile (review T054, M1) | profile thiếu **không** được cache (đọc lại mỗi lần): login đầu tiên đọc profile trước khi tạo, nếu login đó lỗi và retry thành công ở instance khác, instance đầu không được trả `ACCOUNT_DELETED` cho player mới. Chi phí: player đã purge còn session trong cache session (≤ 60 s) đọc store mỗi request |

## Event analytics `login` (slice 012 — ANA-01, FR-015..FR-019, owner Q10)

Hợp đồng record và file: PCR platform mục 18 và `docs/guides/analytics.md`. `LoginAnalytics` (singleton của module):

| `source` | Khi | Field |
| --- | --- | --- |
| `login` | cuối `LoginCompletion.CompleteAsync` (sau khi đọc snapshot thành công): guest, provider, switch đã xác nhận | `provider` (`guest`, `pgs`, `gamecenter`, provider của game), `isNewUser` = login này tạo player |
| `resume` | handler `PlayerBearer` ngay trước `Success` (session, profile, quyền truy cập, epoch đều hợp lệ): request **đầu tiên** của player trong **ngày local của deployment** trên **instance này** | `isNewUser = false`, không `provider` |

Quy tắc (semantic):

- Không record nào cho: login bị từ chối (đang xoá, đã purge, bị ban login, sai guest secret, bằng chứng provider sai, rate limit,
  `SWITCH_ACCOUNT` chưa xác nhận), link identity (là command), scheme Test (Development), cookie GM, endpoint Public. Login
  đánh dấu player "đã thấy hôm nay", nên request cùng ngày sau login không sinh `resume`.
- Request đã qua xác thực bearer nhưng bị từ chối sau đó (gate, quyền, body) **vẫn** tính `resume` (SD8: player đã hoạt động).
- "Ngày" = ngày local theo `GameServer:Analytics:TimeZone` (ranh giới là nửa đêm local, không phải 00:00 UTC). Nhiều instance,
  restart hoặc login lại → nhiều record một ngày là bình thường: data team đếm **ngày phân biệt**, không đếm record.
- Bộ nhớ: tập player đã thấy của ngày hiện tại ≤ `GameServer:Analytics:ResumeTrackerCapacity` (200 000 ≈ 25 MB); đầy → xoá sạch và
  tăng `login_resume_tracker_resets_total` (meter `GameServer.Identity`) — mỗi lần xoá cho tối đa một `resume` thừa mỗi player
  đang hoạt động; restart cũng vậy. Analytics inactive → không cấp bộ nhớ, không record.
- **JOB-02 — mất được chấp nhận:** record login/resume đi qua hàng đợi trong bộ nhớ (best effort): hàng đợi đầy, sink lỗi, dừng
  quá ngân sách drain hoặc crash làm mất record (đếm ở `analytics_events_dropped_total{event="login"}`, trừ crash). Login
  không bao giờ chờ hay thất bại vì analytics.

## Route catalog và section (slice 014 — FG-026, FG-027, FG-028)

Mỗi route của module khai đúng một lần (`RouteDeclaration`) trong `IdentityRoutes`
(`src/GameServer.Modules.Identity.Adapters/IdentityRoutes.cs`), liệt kê ở `ModuleDescriptor.Routes`; endpoint map từ
chính declaration (`MapPlayerCommand`/`MapGmCommand`, `MapDeclared(...).AsPublicEndpoint()`/`AsPlayerEndpoint()`). Hai
route login Public được allowlist qua declaration Public (không còn `PublicEndpoints`). Bảng route lấy từ export của
SampleHost (`--environment Local --export-wire-contract`, format `gameserver.wire-contract/1`). Endpoint check lúc khởi
động, quy tắc đặt tên và điều kiện hosting: PCR platform mục 20. Route player-facing có hằng số sinh trong
`FrameworkRoutes` của gói Unity (`identity.login_guest` → `FrameworkRoutes.IdentityLoginGuest`); route GM không sinh.

| Route | Method | Template | Profile | Operation | Permission | Condition |
| --- | --- | --- | --- | --- | --- | --- |
| `identity.ban` | POST | `/gm/v1/players/{playerId}/ban` | Gm | `identity.ban` | `player.ban` | — |
| `identity.ban_scopes` | GET | `/gm/v1/players/ban-scopes` | Gm | — | `player.ban` | — |
| `identity.cancel_deletion` | POST | `/gm/v1/players/{playerId}/deletion/cancel` | Gm | `identity.cancel_deletion` | `player.ban` | — |
| `identity.link` | POST | `/api/v1/identity/link` | Player | `identity.link` | — | — |
| `identity.login_guest` | POST | `/api/v1/identity/login/guest` | Public | — | — | — |
| `identity.login_provider` | POST | `/api/v1/identity/login/provider` | Public | — | — | — |
| `identity.logout` | POST | `/api/v1/identity/logout` | Player | — | — | — |
| `identity.request_deletion` | POST | `/api/v1/identity/delete-account` | Player | `identity.request_deletion` | — | — |
| `identity.set_display_name` | POST | `/api/v1/identity/display-name` | Player | `identity.set_display_name` | — | — |
| `identity.unban` | POST | `/gm/v1/players/{playerId}/unban` | Gm | `identity.unban` | `player.ban` | — |

Section (mapper typed `AddAggregateWireMapper<ProfileState, Wire.ProfileState>` trong `IdentityModule.cs`; Unity
`FrameworkSections.Profile` / `FrameworkSections.ProfileId`):

| Section | Message | Hidden (không lên wire) | May-stay-default |
| --- | --- | --- | --- |
| `profile` | `gameserver.identity.v1.ProfileState` | `Ban`, `Deleted`, `Identities` — chi tiết ban, yêu cầu xoá và mapping key liên kết chỉ dùng ở server (GM, flow tài khoản) | — |

`WireConformance` (TestKit) kiểm mapper mang mọi member không hidden lên wire và set mọi field proto
(`tests/GameServer.Platform.Web.Tests/WireConformanceTests.cs`).

## GM document: ban scope, xác nhận kiểu gõ (slice 017 — GM-1, FR-043, FR-044, FR-046)

- **Route `identity.ban_scopes`** `GET /gm/v1/players/ban-scopes` (Gm, `player.ban`, surface GmApi): trả `GmOptionList`
  `{items: [{value, label}]}` với `login` và nhóm command (phần đầu tên operation) của mọi command đăng ký trên host, thứ tự
  ordinal, `label = value`. Đoạn `ban-scopes` là literal nên thắng `/gm/v1/players/{playerId}` (player id do server sinh, không
  bao giờ là chữ này).
- **Một nguồn** (A9): singleton nội bộ `BanScopes` (dựng một lần từ `ModuleRegistry` lúc dùng lần đầu) dùng cho cả validation
  `scope` của `identity.ban` lẫn route trên, nên danh sách console hiện và giá trị server nhận không lệch nhau. Luật số lượng
  (≤ 10, không rỗng, loại trùng) vẫn viết tay trong `toDomain` (không biểu diễn được bằng annotation).
- **`BanBody.Scope`** có `[property: GmOptions("identity.ban_scopes")]` → `x-gm-options` trên `items` của `scope` trong GM
  document. Server vẫn kiểm từng giá trị.
- **Xác nhận kiểu gõ** (Q7): `identity.ban` và `identity.cancel_deletion` có `WithGmConfirm(GmConfirm.Typed)` → `x-gm-confirm:
  typed`; `identity.unban` = `simple`.
- Ba command GM có `summary`; body `BanBody`, `UnbanBody`, `CancelDeletionBody` trong document có request body đầy đủ,
  `required: ["reason"]`, luật `reason` (1..500, regex `\S`). `UnbanBody`, `CancelDeletionBody` không thêm annotation
  (chỉ có `reason`). Lỗi luật body → 400 `BAD_REQUEST` có `errors` (PCR gm).

## Login: người chơi mới, tạo tài khoản và lỗi đọc (slice 016 — FG-013, FG-015, FG-029, BC-3, BC-6, BC-7, BC-10)

| Mục | Giá trị (semantic) |
| --- | --- |
| `LoginResponse.is_new_player` (field 8) | `true` **chỉ** khi transaction của chính lần login này đã tạo player (attempt đã commit quyết định "tạo"). `false` cho player quay lại, kẻ thua của hai login đầu đua nhau cùng credential, takeover từ thiết bị thứ hai, `switch_account` chưa xác nhận (trả `SWITCH_ACCOUNT`, không tạo gì). `switch_account` đã xác nhận vào identity chưa có tài khoản tạo tài khoản đó và trả `true` |
| Response bị mất | login đầu đã commit nhưng response mất → lần retry là login bình thường (`false`, epoch + 1). Cờ chỉ để hiển thị; tiến độ onboarding phải nằm trong state của game |
| Analytics `isNewUser` | lấy từ cùng giá trị (trước đây hai login đầu đua nhau đều báo `true`) |
| Ghi profile | mọi login ghi profile qua `IAccountWriter` (Platform); mỗi attempt tự quyết "tạo hay cập nhật" từ cái nó đọc; login quay lại = cùng transaction như trước (một đọc, một replace) |
| Account initializer | chỉ chạy ở attempt tạo tài khoản, trong cùng transaction với profile (PCR platform §2, §22); lỗi → không tạo gì, login 500 `INTERNAL`, login sau thử lại; receipt `identity.create_account` chỉ khi có hiệu ứng (actor `system`, actor id = player, id receipt ở dòng log `Account {PlayerId} created: …` và danh sách receipt GM, không có trên wire) |
| Login sections | mọi section client-visible kèm `rev` = lần đọc boot của client (không cần snapshot thứ hai). Section không đọc được bị bỏ và liệt kê trong `LoginResponse.unavailable_sections` (field 9) |
| `profile` hỏng | login (guest và provider) và mọi request xác thực bearer trả `AGGREGATE_VERSION_AHEAD` (503, `retry_after_ms = 1000`) hoặc `AGGREGATE_UNREADABLE` (500), `details.aggregate = profile`; profile hỏng không bao giờ được cache, document sửa xong phục vụ ngay request sau. Profile chỉ có *mapper* ném thì chỉ bị liệt kê (server vẫn giữ state) |
| Lỗi store của login (BC-10) | commit mơ hồ → 503 `COMMIT_UNKNOWN_RETRY` (retryable, `retry_after_ms = 1000`); transaction hết hạn hoặc thua 3 vòng race insert → 409 `CONCURRENT_UPDATE` (retryable, `retry_after_ms = 200`); transaction fail → 500 `INTERNAL` (log `Request failed with INTERNAL: Login transaction failed for player {id}.`). Cái gì đã được ghi tuỳ mã: bảng "Login thất bại: đã ghi gì" dưới (slice 022 sửa câu cũ "không ghi gì trong mọi trường hợp", sai cho `COMMIT_UNKNOWN_RETRY`, `INTERNAL` sau commit và `REQUEST_TIMEOUT`) |
| `LoginResult` (BC-7) | thêm init property `IsNewPlayer`, `Unavailable`; `LoginCompletion.CompleteAsync`, `GuestLoginService.LoginAsync`, `ProviderLoginService.LoginAsync` thêm tham số tuỳ chọn cuối `string? correlationId = null` (request id của request, ghi vào receipt tạo tài khoản) |

### Login thất bại: đã ghi gì (slice 022 — FG-034, FR-010..FR-014)

Thứ tự ghi của một login: (W1) mapping identity — guest: `InsertAsync` KV **ngoài** mọi transaction, chỉ ở login đầu
(`GuestLoginService`); provider: claim trong transaction riêng (`ClaimStore`) — rồi (W2) **một** transaction profile (epoch + 1;
login đầu: tạo tài khoản, initializer, receipt; `AccountWriter`), rồi (W3) document session (KV), rồi đọc section. Mapping là
idempotent: login sau dùng lại nó, nên nó tồn tại sau **mọi** login đầu thất bại sau W1. Không đổi hành vi server.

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

Test: `LoginCommitStateTests` (Platform.Web: 409 hết hạn, 500 transaction fail, 503 `AmbiguousAfterCommit`, 500 sau commit qua
seam `LoginCompletion.AfterProfileWritten`; login đầu và login quay lại; in-memory và File), `AccountWriterTests` (3 vòng race).
`REQUEST_TIMEOUT` sau W2 không tái hiện được in-memory (đọc in-memory bỏ qua token) — phân loại theo code. Couchbase: transaction
hết hạn chưa tới commit point (`CbTransactionExpired`) — VERIFY ở round gate. SDK: `GameServerError.IsDefinitelyNotCommitted`
(PCR unity-sdk, mục Login).

## Session: một document mỗi player (slice 019 — FG-053, FR-040..FR-045)

| Mục | Giá trị (semantic) |
| --- | --- |
| Token | `{playerId}.{secret}`: player id (`p_` + 26 ký tự Crockford base32) + `.` + 32 byte base64url không padding (43 ký tự) = **72 ký tự** (bearer handler nhận ≤ 128). 32 byte = 16 byte ngẫu nhiên (nonce) + 16 byte đầu của `HMAC-SHA256(key, playerId + "." + base64url(nonce))` (review r2 M1): token tự chứng minh do server này cấp cho đúng player đó. Không lưu token, chỉ lưu `tokenHash` = hex SHA-256 của cả token |
| Khoá MAC | dẫn xuất HKDF-SHA256 (info `GameServer.Identity.SessionToken.v1`) từ `DataProtection:MasterKey` (PCR platform mục Data Protection), không thêm secret mới. Ký bằng master key hiện tại; kiểm tra với master key hiện tại và mọi `DataProtection:PreviousMasterKeys`. Dev/Test không có master key → khoá dẫn xuất từ chuỗi development cố định (như `GuestPepper`), local flavor/TestKit không cần cấu hình. Ngoài Dev/Test thiếu master key → startup fail (đã có). Khoá và token không bao giờ được log |
| Document | `sessions/{playerId}` = `{playerId, tokenHash, epoch, createdAtUtc, lastTouchAtUtc}`, expiry `min(lastTouch + 30 d, created + 90 d)`. `previousTokenHash` (do build review r1 ghi, chưa phát hành) được bỏ qua khi đọc và mất ở lần login sau (review r2 M1). `playerId` giữ lại vì purge tìm session theo field này (kể cả document `sessions/{hash}` cũ của `v0.7.0`); không có `gameId`/`environmentId` |
| Login | đọc document rồi Insert (chưa có) hoặc Replace CAS; document có `epoch` **cao hơn** epoch của login này (một login sau đã thắng) được giữ, token vừa cấp không bao giờ được lưu (token đó trả `SESSION_REPLACED`, review r2 M1). Đua CAS thử lại tối đa 5 lần, quá thì login lỗi (retry login lại) |
| Kiểm tra token | tách player id (sai định dạng → `UNAUTHENTICATED`); đọc `sessions/{playerId}`: không có, hoặc hết hạn → `UNAUTHENTICATED`; hash bằng `tokenHash` → kiểm tra profile như cũ (epoch, ban, xoá); khác và MAC đúng với một khoá (hiện tại hoặc cũ) → `SESSION_REPLACED` + `session_replaced_total`, **trước** kiểm tra ban/xoá (holder của token cũ không biết chi tiết ban/ngày xoá); khác và MAC sai → `UNAUTHENTICATED`. So sánh hash và MAC constant-time. Token giả `{playerId}.{random}` không có MAC đúng nên không biết player có session hay không (không có presence oracle, review r1 M3); token thật cũ bao nhiêu login vẫn là `SESSION_REPLACED` nên thiết bị đang chờ không login lại chiếm session của thiết bị đang chơi (review r2 M1: với chỉ `previousTokenHash`, token cũ hai login trả `UNAUTHENTICATED`) |
| Touch | lười (> `TouchAfterHours`), Replace CAS trên document đã đọc: session đã bị thay không bao giờ được touch |
| Logout | Remove CAS (`IKeyValueStore.RemoveAsync(StoredDocument)`) chỉ khi document còn `tokenHash` của token gửi lên; token đã bị thay → không xoá gì |
| Cache | theo `tokenHash` như trước (`Identity:CacheSeconds`); session bị thay ở instance khác bị từ chối chậm nhất sau thời gian cache (như kiểm tra epoch). Cache âm: token có MAC đúng mà store trả "đã bị thay" hoặc "không có session" được nhớ theo `tokenHash` trong cùng thời gian (mỗi login cấp token mới nên token đó không bao giờ hợp lệ lại) — client gửi lại token cũ tốn một lần đọc store mỗi cửa sổ cache, không phải mỗi request. Token MAC sai không bao giờ được nhớ (một lần đọc mỗi request); đọc store lỗi không nhớ gì; `CacheSeconds = 0` tắt cả hai cache |
| Token `v0.7.0` | không có `.` → `UNAUTHENTICATED`: mọi player login lại **một lần** sau nâng cấp. SDK không đổi: nó giữ token trong bộ nhớ (`InMemorySessionStore`) và trả `UNAUTHENTICATED` cho game như một session hết hạn; game login lại bằng credential đã lưu (game login mỗi lần khởi động như KestrelDemo không bao giờ gửi token cũ). Document `sessions/{hash}` cũ tự hết hạn theo TTL của nó (không job dọn); purge vẫn xoá chúng theo `playerId` |
| Đo (SC-004) | 5 login của một player = **1** document session (trước: 5), `research.md` R7 |

### Breaking (slice 019 — so với `v0.7.0`)

- Token cũ trả `UNAUTHENTICATED` (một lần login lại). Game nào tự lưu token (vd. trong save local) phải chấp nhận token mới
  dài 72 ký tự có dấu `.`.
- Mọi token server đã cấp mà session không còn giữ trả `SESSION_REPLACED` (như `v0.7.0`); token giả `{playerId}.{random}`
  trả `UNAUTHENTICATED` (review r1 M3, r2 M1). Game nên báo "đăng nhập ở thiết bị khác" cho `SESSION_REPLACED` thay vì tự login
  lại (login lại sẽ lấy session của thiết bị kia). Rotation `DataProtection:MasterKey`: giữ khoá cũ trong `PreviousMasterKeys`
  ít nhất `Identity:SessionAbsoluteDays` (90 ngày), nếu không token ký bằng khoá cũ đã bị thay trả `UNAUTHENTICATED`. Đổi khoá theo **hai bước** khi deploy cuốn chiếu: (1) deploy khoá mới chỉ trong `PreviousMasterKeys` ở mọi instance (ai cũng kiểm được token ký bằng nó); (2) đổi `MasterKey` sang khoá mới và đưa khoá cũ vào `PreviousMasterKeys`. Đổi một bước thì trong lúc cuốn chiếu instance còn cấu hình cũ trả `UNAUTHENTICATED` cho token đã bị thay ký bằng khoá mới (review r3 m2).
- `SessionService`: key là player id (`KeyOf(playerId)`), `ValidateAsync` trả `SessionValidation` (Valid/Replaced/Unknown),
  `RemoveAsync(playerId, tokenHash, …)` trả `bool`. Claim session của bearer giữ `tokenHash` thay vì key document.
- Store tự viết phải cài `IKeyValueStore.RemoveAsync(StoredDocument existing, …)` (CAS remove, PCR platform mục 25).

## Chuyển liên kết (slice 028 — FG-047 a/f/h/i, FG-054)

Luồng (US1): A link identity G mà B đang giữ → 409 `IDENTITY_CONFLICT` có `conflict_ticket` → A xem tóm tắt của B
(`identity.link_conflict`) → A xác nhận → command `identity.take_over_link` chuyển G sang A trong **một** transaction. Không merge dữ
liệu; không gửi lại credential ở bước take-over. Hướng dẫn cho game: consumer guide §21.

### Ticket (FR-020..FR-022)

| Mục | Giá trị (semantic) |
| --- | --- |
| Nội dung | `{callerId, mappingKey, provider, holderId, holderSessionEpoch, expiresAtUtc}` mã hoá xác thực bằng key ring Data Protection dùng chung, purpose `gameserver.identity.link-conflict.v2` (v1 tới review r1 M1: ticket v1 không mở được nữa), application name `gameserver:{GameId}:{EnvironmentId}` (instance khác cùng deployment mở được; environment khác thì không); base64url, tối đa 1024 ký tự |
| Hạn | `Identity:LinkConflict:TicketSeconds` (mặc định 300, 60..1800, kiểm khi khởi động) **[DEFAULT]**, tính từ 409 của `identity.link` (lúc credential được verify) và **không bao giờ gia hạn** (review r1 M1): tóm tắt chỉ gắn lại epoch, giữ nguyên hạn; hết hạn kiểm theo đồng hồ server |
| Mở | sửa byte, purpose khác, caller khác, thiếu field, holder = caller → coi như không có ticket (`state=changed`); > 1024 ký tự → 400 `BAD_REQUEST` trước mọi việc |
| Phát ở `identity.link` | endpoint filter bắt 409 `IDENTITY_CONFLICT`, đọc claim (`IdentityMappings`) và profile của holder (đọc mới), thêm details `provider` + `conflict_ticket` (`holderSessionEpoch` = 0 khi holder không còn profile). Đọc lỗi → 409 không ticket + một dòng Warning. Envelope không bao giờ chứa id của holder. Đường thành công và `PROVIDER_ALREADY_LINKED` không đổi |

### Tóm tắt `identity.link_conflict` (FR-030..FR-034)

- FR-034 `[VERIFY]` → **endpoint khai báo**, không phải query 020: query context trả `Unavailable` cho player đang chờ xoá và
  validator route query đòi query đã đăng ký. `RouteDeclaration.Post(..., Player)` + `MapDeclared(...).AsPlayerEndpoint()`, cùng wire
  `QueryResponse`, không runner, không receipt, không cần request id.
- Thứ tự (FR-031, claim trước hạn như take-over): ticket không mở được / caller khác → `LINK_NOT_CONFLICTED state=changed`; claim
  không còn → `unlinked`; claim là của A → `self`; hết hạn → `expired`; claim không phải holder của ticket → `changed`; mapping mồ côi
  (holder không có profile **và** ticket mang epoch 0: lần login đầu đã chèn mapping nhưng chưa tạo được tài khoản) → OK, tóm tắt
  trên state mặc định, không có ngày chờ xoá, ticket vẫn ở epoch 0; holder không có profile trong trường hợp còn lại hoặc purge đã
  bắt đầu → `LINK_HOLDER_PURGING`; holder bị ban (bất kỳ scope, còn hiệu lực) → `LINK_HOLDER_SUSPENDED`; còn lại OK. Mọi code HTTP 200
  trong `QueryResponse`; `result` rỗng khi không OK.
- OK (FR-032): `pending_deletion_until_utc_ms` (0 khi B không chờ xoá), `summary` = byte của game, `conflict_ticket` gắn lại epoch
  **hiện tại** của B và **giữ nguyên hạn** của ticket gửi lên (review r1 M1) — take-over sau đó chỉ từ chối thay đổi xảy ra sau khi
  người chơi đã xem; gọi tóm tắt bao nhiêu lần, bằng chứng credential cũng chỉ dùng được tối đa `TicketSeconds` sau khi verify.
- Hook game (FR-033): `ILinkConflictSummaryProvider { Reads; IMessage? Summarize(LinkConflictHolder) }`, tuỳ chọn
  (`services.AddSingleton<ILinkConflictSummaryProvider, T>()`). `LinkConflictHolder.Get<TState>(id)` trên các `Reads` đọc một lần
  bundle: aggregate client-visible đi qua `OtherPlayerStates` (bỏ member hidden + bộ lọc client-state 027, như query của player khác
  thấy); aggregate server-only được trao nguyên vẹn (game khai id = opt-in rõ ràng); thiếu document → state mặc định; id không khai →
  `InvalidOperationException`. Id lạ trong `Reads` → khởi động lỗi một dòng `reads unknown aggregate '{id}'`; check này tự tạo
  provider và **không tạo** khi game config không load hoặc có lỗi (catalog provider nhận có thể chưa được build; cùng lớp lỗi
  FG-065): báo cáo chỉ có dòng config, kèm một warning `… the Reads startup check did not run …` nếu có provider đăng ký; provision
  mode chỉ check khi mọi provider tạo được mà không cần config; có provider cần catalog → một warning và không provider nào được check. Provider ném lỗi hoặc
  byte > 4096 → 500 `INTERNAL`, một dòng log mỗi request. Không bao giờ trả id, tên hay ban của holder.

### Take-over `identity.take_over_link` (FR-040..FR-049)

| Mục | Giá trị (semantic) |
| --- | --- |
| Descriptor | Player, touches `profile`, `counterpartyTouches: [profile]`, `maxClaimMarkers: 1`, counterparty = holder của ticket (`TakeOverCounterparty`); nhóm command `identity` (ban theo nhóm `identity` chặn ở guard) |
| Mapper (FR-041) | mở ticket (không I/O ra ngoài, không credential, không bộ đếm IP / link); ticket không mở được → `Ticket = null` → handler trả `changed`. Mapper chạy cả khi replay (để giữ id holder cho hook sau) — kết quả replay không đổi |
| Quyết định (FR-042, FR-043) | `LinkTakeOverRules.Decide` (public, thuần), chạy lại ở mỗi attempt trên dữ liệu vừa đọc. Thứ tự: không ticket / ticket của caller khác → `changed`; claim của A → `already_linked` (thêm G vào profile A nếu thiếu: self-heal); không ai giữ → `unlinked`; hết hạn (`context.Now`) → `expired`; claim không phải holder của ticket → `changed`; A đã có identity khác của provider → `PROVIDER_ALREADY_LINKED`; mapping mồ côi (`LinkTakeOverRules.IsOrphanMapping`: holder không profile và ticket epoch 0) → chỉ còn kiểm "A đã yêu cầu xoá", bỏ qua luật game (luật cần profile của holder), rồi chuyển mà không ghi holder; holder không profile với ticket epoch khác 0 / purge đã bắt đầu → `LINK_HOLDER_PURGING`; epoch khác → `changed`; holder bị ban → `LINK_HOLDER_SUSPENDED`; A đã yêu cầu xoá → `ACCOUNT_DELETED` (details như xoá tài khoản); luật game; chuyển |
| Code | `LINK_NOT_CONFLICTED` 14007 (200, details `state` ∈ `unlinked`, `self`, `changed`, `expired`), `LINK_HOLDER_SUSPENDED` 14008 (200), `LINK_HOLDER_PURGING` 14009 (200); mọi từ chối không ghi gì, không receipt |
| Chuyển (FR-044) | `ReassignClaimAsync(identities, G, B, A)` (claim giữ `attributes`, thêm `reassignedAtUtc`) + profile A thêm G + profile B bỏ G, `SessionEpoch + 1`, `Deleted` theo policy. Mapping mồ côi: chỉ claim + profile A (command không bao giờ tạo dữ liệu của player khác), một event `identity_link` `receiver`, `former_holder_purge_after_utc_ms` = 0 |
| Policy (FR-045) | `Identity:LinkTakeOver:FormerHolder` = `RequestDeletion` (mặc định) **[DEFAULT]**: `Deleted {now, now + Identity:Deletion:GraceDays}` trừ khi B đã có (giữ nguyên ngày cũ); `Keep`: `Deleted` không đổi, **trừ khi** B không còn identity nào sau khi chuyển (không ai login lại được vào B) → B nhận yêu cầu xoá như `RequestDeletion` (ngày cũ được giữ) và `former_holder_purge_after_utc_ms` mang ngày purge; ngoại lệ này chỉ áp dụng khi profile của B **có liệt kê** G (G là identity cuối cùng trong danh sách) — profile không liệt kê G là danh sách thiếu, không chứng minh B hết identity, nên giữ nguyên theo `Keep`. Cả hai tăng epoch của B (mọi session của B kết thúc) |
| Luật game (FR-046) | `ILinkTakeOverRule { ErrorCode? Check(LinkTakeOverFacts) }` (thuần; facts = profile hai bên, provider, now); code trả về phải HTTP 200 (khác → `InvalidOperationException` → 500 `INTERNAL`) **[DEFAULT]**; liệt kê code trong `ErrorCodeSet` của module game (runner chỉ kiểm catalog khi commit, không khi từ chối) |
| Analytics (FR-047) | event `identity_link` v1, time field `activeTime`, field `{action = "take_over", role, provider, linkChangeId}`; `receiver` cho A, `giver` cho B (record của B mang `userID` của B, không actor id — quy tắc 025 FR-015); `linkChangeId = context.NewId("identity.take_over_link")` nối hai record; không bao giờ subject provider hay id của người kia **[DEFAULT]**. Commit cùng receipt (at-least-once) |
| Dấu vết người giữ cũ (review r1 m2) | **không** có dòng `gm_audit`: SEC-14 chỉ cho command GM ghi audit (`CommitRules.CheckAudit`), take-over là command Player. Dấu vết lâu dài: record analytics `identity_link` `role = giver` (`userID` = B, nối với record của A bằng `linkChangeId`, file analytics theo retention của game), claim `identities` của A mang `reassignedAtUtc` + `receiptId`, profile B mất key và tăng epoch (`Deleted` theo policy), dòng log Information bên dưới. Support tra "ai lấy Google của B" bằng analytics (`linkChangeId`) hoặc log; receipt của A hết hạn sau relay (slice 019) |
| Log, metric (FR-048) | một dòng Information mỗi lần chuyển đã commit: `Link take-over: {Provider} identity moved from player {HolderId} to player {CallerId}; policy {Policy}.`; `identity_link_take_over_total{result}` với `moved`, `already_linked` (từ chối: `command_results_total{operation, code}` của runner) |
| Sau commit (FR-049) | `ProfileCache.ReadFreshAsync` của A và B trên instance phục vụ: session của B kết thúc ngay ở đây; instance khác ≤ `Identity:CacheSeconds` |
| Resend | cùng request id → replay receipt (kể cả sau `COMMIT_UNKNOWN_RETRY`); request id mới sau khi đã chuyển → `already_linked = true` |

### Đua và bất biến (FR-050..FR-053)

- **Bất biến: một lần chuyển luôn ghi profile của người giữ cũ** (FR-052). Login, purge, ban GM hay take-over khác của B đều ghi
  `pa_profile` của B, nên xung đột ghi–ghi với take-over: một bên chạy lại trên kết quả của bên kia. Không dựa vào phát hiện xung
  đột đọc (Couchbase không có). Ngoại lệ duy nhất: mapping mồ côi không có profile để ghi. **Document mapping** — tạo tài khoản ghi
  lại anchor (010 R9), take-over thay nó — chỉ xếp thứ tự hai bên **từ lúc take-over đọc claim**: lần login đầu commit giữa bundle
  read (không có profile holder) và lần đọc claim để lại mapping đúng như lần đọc claim thấy, nên riêng mapping không đủ (review r2
  C1). Vì vậy runner, với mọi commit có chuyển claim, đọc lại **sau khi stage lần chuyển** các document của counterparty mà bundle
  read thấy thiếu, và chạy lại command (`StaleReadException`) nếu nay có document (PCR platform §Chuyển claim). Take-over commit
  trước → lần login đầu đang chạy trả `ACCOUNT_DELETED` (anchor chỉ player khác), lần login sau vào chủ mới; login commit trước →
  take-over chạy lại, thấy profile với epoch khác 0 → `changed`. Phần Couchbase của lập luận dựa trên giao thức transaction (ghi
  đã stage chặn transaction khác; đọc trong transaction trả nội dung của attempt đã commit trước khi unstage) và **chưa chạy trên
  cluster**.
- Login provider trở lại (FR-050, FR-051): attempt đọc mapping cùng profile trong một `GetManyAsync`
  (`AccountLoginWrite.VerifyAnchorOnUpdate`); mapping mất hoặc chỉ player khác → không ghi gì, 409 `CONCURRENT_UPDATE`
  (retryable, 200 ms) details `reason=identity_moved` **[DEFAULT]**, metric `login{result="identity_moved"}`; lần login sau vào chủ
  mới. Login guest không đổi (key đọc giữ nguyên, golden). Với `RequestDeletion` login đua thua thấy `ACCOUNT_DELETED`.
- Hai A cùng ticket song song → đúng một chuyển, bên thua `changed` và không bị đánh dấu xoá; cùng request id song song → một chuyển,
  một receipt.
- Purge (FR-053, FG-047 h): purge xoá mapping `identities` theo field `playerId`; claim đã chuyển chỉ chủ mới nên **sống sót** khi
  purge người giữ cũ. Purge đã bắt đầu → take-over `LINK_HOLDER_PURGING`.

### Tên hiển thị mặc định (FR-070..FR-074)

- `IDefaultDisplayName { string For(string playerId); }` (`TryAddSingleton`, mặc định `NoDefaultDisplayName` = `""`). Mỗi login (tạo mới
  và trở lại) của tài khoản có tên rỗng lưu `Normalize(For(playerId))` khi qua `DisplayNameRules` và `IDisplayNamePolicy`.
- Không hợp lệ (null, không normalize được, policy từ chối, `For` ném) → tên giữ rỗng, login thành công, một dòng Error mỗi process
  (tên kiểu provider, không có tên người chơi) + `identity_default_display_name_rejected_total`.
- Không đăng ký → transaction login giống từng byte (golden). Account initializer vẫn không ghi `profile`: tên khởi đầu đặt ở đây.

### Bằng chứng provider bị từ chối (FR-081, FR-082)

`IDENTITY_PROOF_INVALID` của `identity.link` và login provider mang details `retry=new_request` **[DEFAULT]**: bằng chứng dùng một lần
nên gửi lại cùng request id không bao giờ thành công. Nghĩa là attempt **này** không commit gì; một attempt trước cùng id (mất response)
có thể đã link — client làm mới state trước khi báo thất bại (review r1 m3). SDK không gửi lại và bỏ entry pending (PCR unity-sdk).
