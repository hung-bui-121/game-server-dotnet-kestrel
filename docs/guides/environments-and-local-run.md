# Môi trường (flavor) và chạy local

> Đúng với framework v0.7.0 (phát hành 2026-11-04) + slice 018 (GM console, phát hành v0.8.0).

Một bản build chạy ở mọi môi trường; môi trường được chọn bằng **flavor** = tên môi trường của host. Hướng dẫn này gồm:
chọn flavor, biến môi trường bắt buộc, chạy local một lệnh, file store, cấu hình Couchbase, TLS, quyền RBAC và lệnh
provisioning, file analytics (mục 7), request log và console (mục 8), phiên bản đang chạy (mục 9). Hợp đồng vận hành (switch, exit code, tiền tố output): `docs/pcr/platform.md` mục 17
(analytics: mục 18). Nhiều instance, tải và
drill sự cố trên Couchbase thật: `docs/guides/local-real-env-testing.md`.

## 1. Flavor

| Flavor (tên môi trường của host) | `GameServer:DeploymentEnvironment` | `GameServer:EnvironmentId` | `GameServer:Store` | Dữ liệu | Công cụ dev |
| --- | --- | --- | --- | --- | --- |
| `Local` | Development | `local` | `File` | thư mục `FileStore:Folder` (mẫu: `../_database/dbbase`) | bật |
| `Dev` | Development | `dev` | `Couchbase` | bucket của team, replicas 0 trên một node | bật |
| `Beta` | Staging | `beta` | `Couchbase` | bucket riêng; IAP sandbox | tắt |
| `Uat` | Staging | `uat` | `Couchbase` | bucket riêng; IAP sandbox | tắt |
| `Live` | Production | `live` | `Couchbase` | cluster riêng (DAT-01), bắt buộc TLS | tắt |

"Công cụ dev" = xác thực thử nghiệm qua header `X-Test-Player`, module cheat, seed staff GM, tài liệu GM OpenAPI, verifier
IAP và identity provider giả. Chỉ có ở Development/Test. Endpoint và command profile Dev (cheat) chỉ chạy khi development tools
được phép (local, dev, test); beta, uat, live bị framework chặn ở ba lớp (khởi động, pipeline, runner — mục "Kiểm tra khi
khởi động" bên dưới).

**Chọn flavor**: đặt `ASPNETCORE_ENVIRONMENT` (hoặc `DOTNET_ENVIRONMENT`) = `Local`, `Dev`, `Beta`, `Uat` hoặc `Live`.
Viết đúng hoa thường: trên Linux tên file phân biệt hoa thường. Launch profile và script local đặt sẵn giá trị này
(mục 3). Host nạp cấu hình theo thứ tự, nguồn sau ghi đè nguồn trước:

```text
appsettings.json  <  appsettings.{Flavor}.json  <  biến môi trường  <  dòng lệnh (--urls, --Section:Key=value, …)
```

- `appsettings.json` của host mẫu là phần chung, không chứa giá trị riêng của flavor nào (không deployment environment, environment
  id, store, seed staff hay secret). Mọi giá trị của flavor nằm trong `appsettings.{Flavor}.json`.
- Game có thể thêm flavor riêng: tạo `appsettings.<Tên>.json` đặt `GameServer:DeploymentEnvironment` (và `GameServer:EnvironmentId`
  không trùng các id chuẩn ở bảng trên).
- Overlay config game: `config/env/<DeploymentEnvironment>`. **Beta và uat dùng chung overlay `Staging`** (quyết định của owner);
  overlay riêng theo `EnvironmentId` chưa có.

**Kiểm tra khi khởi động** (trước khi nhận traffic; mọi lỗi của một lần khởi động được báo **cùng lúc**, host thoát với code 1):

- `GameServer:DeploymentEnvironment` phải là Development, Staging, Production hoặc Test (không phân biệt hoa thường, được chuẩn hoá).
  Không đặt → chỉ dùng tên môi trường của host khi tên đó chính là một deployment environment. Giá trị sai hoặc thiếu
  **không bao giờ** thành Development (fail-closed): thông báo nêu key, các giá trị hợp lệ, file `appsettings.<Tên>.json` mong
  đợi (có tìm thấy không) và bảng flavor.
- `GameServer:EnvironmentId` là id chuẩn (`local`, `dev`, `beta`, `uat`, `live`) thì `GameServer:DeploymentEnvironment` phải đúng
  giá trị của bảng (ví dụ `live` với Development → lỗi nêu cả hai key).
- Store `InMemory` và `File` chỉ được dùng ở Development/Test.
- Profile Dev (slice 013): ngoài Development/Test mỗi endpoint Dev và mỗi command Dev đã đăng ký (kể cả module `ServiceOnly()`,
  `GameServer:Hosting:MapPlayerApi=false`, command không có route, chế độ `--provision`) là một lỗi nêu endpoint hoặc
  module + operation, deployment environment, environment id và cách sửa (chỉ `AddModule<CheatModule>()` khi
  `AllowsDevelopmentTools`). Route Dev map sau `UseGameServer` vẫn bị pipeline trả 403 `FORBIDDEN` trước khi xác thực (một
  Warning trong log), và runner từ chối command Dev (`FORBIDDEN`), cả khi replay.
- Secret (mục 2) không được nằm trong file cấu hình nào ngoài Development/Test.
- Thiếu secret của module (SSO GM, pepper, master key Data Protection, khoá IAP) và setting Couchbase được báo chung trong cùng
  một danh sách.
- Khoá IAP được kiểm khi khởi động (từ T055): ngoài Development/Test, `Iap:UseFakeVerifier=true` là lỗi. Khi dùng verifier thật
  (mặc định ngoài Development/Test, hoặc `Iap:UseFakeVerifier=false` ở Development) mỗi key thiếu trong `Iap:Google:PackageName`,
  `Iap:Apple:BundleId`, `Iap:Apple:RootCertificateBase64` là một lỗi nêu biến môi trường; root Apple phải là certificate DER
  base64. Service account Google đặt **đúng một** trong ba cách (slice 023): file key JSON (hoặc base64 của nó) trong
  `Iap:Google:ServiceAccountJson` hay alias của host (`new IapModule(o => o.GoogleServiceAccountJsonKeys("MY_VAR"))`), đường
  dẫn file key trong `Iap:Google:ServiceAccountJsonFile`, hoặc cặp `Iap:Google:ServiceAccountEmail` +
  `Iap:Google:ServiceAccountPrivateKeyPem`. Không đặt cách nào → **một** lỗi nêu mọi cách (alias trước); đặt hơn một → một lỗi
  nêu các key đã đặt; giá trị hỏng → một lỗi nêu key (và đường dẫn) cùng loại lỗi. Private key phải là RSA ký được. Thông báo
  nêu key, không bao giờ nêu giá trị. Chế độ `--provision` không kiểm IAP (trừ kiểm OPS-08 file chứa JSON).
- Giá trị sai kiểu (ví dụ `COUCHBASE_KVTIMEOUTMS=abc`) → lỗi `[configuration] Failed to convert configuration value … at
  '<key>' …` trong cùng báo cáo, thoát 1 (không còn exception không xử lý).

**Beta và uat không có công cụ dev**: không xác thực thử nghiệm, không seed staff, không GM OpenAPI, không verifier IAP giả,
không pepper/master key dev, không store InMemory/File (chặt hơn OPS-09, vì beta/uat có tester bên ngoài và receipt sandbox
thật). Cheat bị framework chặn ở beta/uat/live dù host lỡ đăng ký module cheat (slice 013), **trừ** khi vận hành bật công tắc
Staging (slice 021, FG-039):

- `GameServer:Staging:AllowCheatModule` = `true` (biến môi trường `GAMESERVER_STAGING_ALLOWCHEATMODULE=true`) ở beta hoặc uat:
  host đăng ký module cheat (điều kiện `AllowsDevProfile`), **mọi player** của deployment đó gọi được command cheat bằng bearer
  của mình (không cần GM). Khởi động ghi một Warning `[security] Dev-profile commands are enabled in Staging by
  GameServer:Staging:AllowCheatModule …`; mỗi command cheat đã commit ghi record analytics `dev_command` (audit).
- Xác thực thử nghiệm, seed staff GM, GM OpenAPI, verifier IAP giả, pepper dev và store InMemory/File **vẫn tắt** ở Staging dù
  công tắc bật.
- Ở live (Production) công tắc bật là lỗi khởi động một dòng; ở local/dev nó không có tác dụng (cheat luôn có).
- Tắt (mặc định, xoá biến) trước khi beta/uat có người chơi ngoài QA: mọi player khi đó tự cộng tài nguyên được.

**Môi trường dev phải giới hạn mạng**: flavor `Dev` bật xác thực thử nghiệm (header `X-Test-Player` mạo danh mọi player), cheat
và seed staff GM có mật khẩu commit trong repo (`dev-only-change-me`). Chỉ cho truy cập từ mạng nội bộ / VPN, không bao giờ
mở ra Internet.

## 2. Biến môi trường bắt buộc theo flavor

Secret luôn đến từ biến môi trường (hoặc secret provider), không bao giờ từ file commit (OPS-08). Tên biến = key cấu hình
viết HOA toàn bộ với `:` thay bằng `_` (mục 2.1).

| Flavor | Bắt buộc từ môi trường |
| --- | --- |
| local | không có |
| dev | `COUCHBASE_PASSWORD` (đặt một lần làm biến môi trường **user**) |
| beta, uat | `COUCHBASE_CONNECTIONSTRING`, `COUCHBASE_USERNAME`, `COUCHBASE_PASSWORD`, `DATAPROTECTION_MASTERKEY`, `GM_OIDC_AUTHORITY`, `GM_OIDC_CLIENTID`, `GM_OIDC_CLIENTSECRET`, `IDENTITY_GUESTPEPPER`, khoá IAP (`IAP_GOOGLE_PACKAGENAME`, service account Google theo **một** cách: `IAP_GOOGLE_SERVICEACCOUNTJSON` (file key hoặc base64, hay alias của host), `IAP_GOOGLE_SERVICEACCOUNTJSONFILE` (đường dẫn), hoặc cặp `IAP_GOOGLE_SERVICEACCOUNTEMAIL` + `IAP_GOOGLE_SERVICEACCOUNTPRIVATEKEYPEM`; `IAP_APPLE_BUNDLEID`, `IAP_APPLE_ROOTCERTIFICATEBASE64`), khoá provider khi bật (`IDENTITY_PROVIDERS_PLAYGAMES_CLIENTID`, `IDENTITY_PROVIDERS_PLAYGAMES_CLIENTSECRET`) |
| live | như beta/uat; `COUCHBASE_CONNECTIONSTRING` phải là `couchbases://…` (thêm `COUCHBASE_TRUSTCERTIFICATEPATH` khi dùng CA riêng) |
| lần chạy provisioning (mọi flavor Couchbase) | chỉ `COUCHBASE_CONNECTIONSTRING`, `COUCHBASE_USERNAME`, `COUCHBASE_PASSWORD` của identity quản trị (mục 5.5) |

Secret mặc định (`GameServer:SecretKeys`, không được có giá trị trong file nào ngoài Development/Test):

| Key cấu hình | Biến môi trường |
| --- | --- |
| `Identity:GuestPepper` | `IDENTITY_GUESTPEPPER` |
| `Couchbase:Password` | `COUCHBASE_PASSWORD` |
| `Iap:Google:ServiceAccountPrivateKeyPem` | `IAP_GOOGLE_SERVICEACCOUNTPRIVATEKEYPEM` |
| `Iap:Google:ServiceAccountJson` | `IAP_GOOGLE_SERVICEACCOUNTJSON` (mới ở slice 023; alias của host được module IAP tự kiểm như vậy) |
| `DataProtection:MasterKey` | `DATAPROTECTION_MASTERKEY` |
| `Gm:Oidc:ClientSecret` | `GM_OIDC_CLIENTSECRET` |
| `Identity:Providers:PlayGames:ClientSecret` | `IDENTITY_PROVIDERS_PLAYGAMES_CLIENTSECRET` (mới ở slice 011) |

Thiếu khoá IAP trong bảng → host không khởi động (mục 1). Thông báo lỗi của `CouchbaseSettingsCheck` và của IAP nêu sẵn tên
biến (`COUCHBASE_PASSWORD`, `IAP_GOOGLE_PACKAGENAME`, …); lỗi của module khác (SSO GM, pepper) nêu key cấu hình — dùng bảng
trên để đổi sang tên biến. Test repository kiểm mọi `samples/SampleHost/appsettings*.json` không chứa secret
nào ở trên, kể cả file local/dev.

### 2.1 Quy tắc đặt tên biến môi trường

Mọi biến môi trường framework đọc, ghi trong tài liệu hay in ra đều **viết HOA toàn bộ, chỉ dùng một dấu gạch dưới** giữa các
phần — không bao giờ hai dấu gạch dưới liền nhau.

- **Ánh xạ**: lấy key cấu hình, thay mỗi `:` bằng `_`, viết hoa. `Couchbase:KvTimeoutMs` → `COUCHBASE_KVTIMEOUTMS`;
  phần tử thứ 0 của mảng `GameServer:RequestLog:ExcludedPaths` → `GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0`. Các từ trong cùng một phần
  của key **không** tách ra (`KvTimeoutMs` → `KVTIMEOUTMS`, không phải `KV_TIMEOUT_MS`). Key cấu hình không phân biệt hoa
  thường nên tên viết hoa vẫn bind đúng property.
- **Biến nào được đọc**: mọi biến có tên dạng `CHỮ_HOA_VÀ_SỐ` nối bằng một `_` (ít nhất hai phần, bắt đầu bằng chữ cái; không
  `_` ở đầu, ở cuối, không `__`) đều thành key cấu hình với `_` → `:` — giống provider biến môi trường của .NET đọc mọi biến.
  Biến không ứng với key nào (`DOTNET_ROOT`, `GAMESERVER_PERF`, …) bị binder bỏ qua. `ASPNETCORE_ENVIRONMENT`,
  `ASPNETCORE_URLS`, `ASPNETCORE_HTTP_PORTS` là biến của ASP.NET Core, giữ nguyên.
- **Thứ tự ưu tiên** (sau thắng trước): `appsettings.json` < `appsettings.{Flavor}.json` < biến tên cũ (hai dấu gạch dưới) <
  biến tên mới (viết hoa) < dòng lệnh (`--Couchbase:KvTimeoutMs=3000`). `AddGameServer` chèn nguồn tên mới ngay sau nguồn
  biến môi trường của .NET, trước khi bind bất kỳ option nào; host tự đọc cấu hình **trước** `AddGameServer` thì gọi
  `builder.Configuration.AddUppercaseEnvironmentVariables()` trước.
- **Tên cũ vẫn chạy**: dạng .NET cũ — các phần nối bằng hai dấu gạch dưới, hoa thường tuỳ ý — vẫn được đọc. Mỗi biến như vậy host in
  **một cảnh báo** lúc khởi động (log `GameServer.Startup` khi phục vụ; dòng `warning: …` trên stderr với `--check-config`,
  `--provision`, `--aggregate-census`, `--upgrade-aggregates`) nêu tên cũ và tên mới cần đổi; khi đặt cả hai, **tên mới thắng**.
  Cảnh báo chỉ nêu tên, không bao giờ in giá trị. Đổi tên dần theo nhịp của bạn; hết cảnh báo là đã đổi xong.
- **Giới hạn**: tên mới không ghi được phần của key **tự nó chứa `_`** hoặc ký tự khác chữ và số: category log
  `GameServer.Requests` trong `Observability:Logging:LevelOverrides`, tên job có `.` hoặc `-` trong `GameServer:Jobs:Settings`
  (job dựng sẵn duy nhất, `identity.account-purge`, vì thế vẫn **không** có tên mới), id có ký tự như vậy trong
  `DataProtection:PreviousMasterKeys`. Id và tên job chỉ gồm chữ và số thì ghi được: khoá của hai từ điển này được so **không
  phân biệt hoa thường** (`DATAPROTECTION_PREVIOUSMASTERKEYS_K1` là id `k1`, `GAMESERVER_JOBS_SETTINGS_SWEEP_ENABLED` là job
  `sweep`); vì vậy `DataProtection:MasterKeyId` chỉ khác một id cũ ở hoa thường, hoặc hai job chỉ khác nhau ở hoa thường, làm
  host exit 1 lúc khởi động. Từ điển riêng của game mà phân biệt hoa thường thì tên viết hoa tạo khoá viết hoa. Các key không
  ghi được đặt bằng dòng lệnh (`--Section:Key=value`) hoặc file cấu hình (secret: file mount từ secret store, ngoài repo).
- **Linux phân biệt hoa thường tên biến**: `COUCHBASE_PASSWORD` và `Couchbase_Password` là hai biến khác nhau, chỉ tên viết hoa
  được đọc.
- **Đặt cả tên cũ lẫn tên mới của cùng một key**: tên mới thắng, biến tên cũ **bị bỏ qua**. Cảnh báo của biến đó nói rõ
  (`… uses the old name form (double underscore) and is IGNORED: <TÊN_MỚI> is set too and wins`), thêm
  `and the two variables hold different values` khi hai giá trị khác nhau (so sánh, không in giá trị). Hay gặp khi image đã đặt
  sẵn tên mới còn manifest vẫn đặt tên cũ (xem `container.md`, hai biến thư mục log và analytics).
- **Key gốc đọc bằng tên dạng biến môi trường** (rủi ro chung): host nào tự đọc một key **gốc** có tên VIẾT_HOA nối bằng một `_`
  — ví dụ `configuration["MY_SECRET_JSON"]`, đặt bằng biến `MY_SECRET_JSON` — thì từ bản này biến đó **cũng** thành key phân cấp
  `My:Secret:Json` (do `UppercaseEnvironmentVariablesProvider` của framework cấp). Thường vô hại (không option nào bind key đó),
  nhưng sai khi key phân cấp ấy có nghĩa khác: trùng một option thật, hoặc host có bước kiểm "key này không được đặt từ nguồn nào"
  hỏi từng provider (`configuration.Providers`, `TryGet`). Cách loại trừ, một dòng, gọi trước hay sau `AddGameServer` đều được và có
  hiệu lực ngay (provider nạp lại), miễn là trước khi có gì đọc hay kiểm key phân cấp:

  ```csharp
  var gameServer = builder.AddGameServer();
  gameServer.ExcludeFromEnvironmentVariableMapping("MY_SECRET_JSON");
  // hoặc: builder.Configuration.ExcludeFromEnvironmentVariableMapping("MY_SECRET_JSON");
  ```

  Biến bị loại trừ chỉ còn là key gốc cùng tên (provider biến môi trường của .NET vẫn cấp), không sinh key phân cấp nào; tên so
  không phân biệt hoa thường. Alias khai qua `IapModuleOptions.GoogleServiceAccountJsonKeys(...)` được `AddModule` tự loại trừ
  (module khai key gốc của mình qua `IRootConfigurationKeysModule`), nên alias kiểu `IAP_GOOGLE_SERVICEACCOUNTJSON` không đồng thời
  đặt `Iap:Google:ServiceAccountJson` ("set more than one way"). Các key trong `GameServer:SecretKeys` **không** được tự loại trừ.
  Bước kiểm theo từng provider của host có thể nhận ra provider của framework qua kiểu public
  `UppercaseEnvironmentVariablesProvider`.

**Kubernetes — service links**: với mỗi Service trong namespace, Kubernetes tự chèn vào pod các biến `<SERVICE>_SERVICE_HOST`,
`<SERVICE>_SERVICE_PORT`, `<SERVICE>_PORT`, `<SERVICE>_PORT_<N>_TCP…` (tên Service viết hoa, `-` → `_`). Service tên
`couchbase` sinh `COUCHBASE_PORT=tcp://…`, `COUCHBASE_SERVICE_HOST=…`, tức các key `Port` và `Service:Host` dưới section `Couchbase`.
Đã rà mọi option của framework (`GameServer`, `Couchbase`, `FileStore`, `Observability`, `Identity`, `Gm`, `Iap`,
`DataProtection`): **không** option nào có property tên `Port` hay `Service`, nên các biến này không đè lên key thật nào của
framework và bị bỏ qua. Va chạm chỉ có thể xảy ra với option riêng của game có property `Port`/`Service` ngay dưới một section
trùng tên Service, hoặc khi tên Service trùng đường dẫn tới một section kiểu từ điển (ví dụ Service tên
`dataprotection-previousmasterkeys`). Khuyến nghị đặt `enableServiceLinks: false` trong pod spec của game server (host không
dùng các biến này; tìm Service qua DNS) để loại hẳn khả năng đó.

## 3. Chạy local

Không cần Couchbase: flavor `Local` dùng file store (mục 4) ở `samples/_database/dbbase` (gitignore), cổng `5080`.

### 3.1 Script (cách chính)

```powershell
./tools/local/run-local.ps1                    # Windows PowerShell 5.1 hoặc PowerShell 7
./tools/local/run-local.ps1 -Port 5090 -Reset  # cổng khác, bắt đầu với store rỗng
```

```bash
tools/local/run-local.sh                       # bash: macOS, Linux, Git Bash
tools/local/run-local.sh --port 5090 --reset
```

Không tham số, script chạy host mẫu `samples/SampleHost` với launch profile `local` (hành vi slice 011). Host do
`tools/GameServer.LocalRun describe` đọc (launch profile, flavor, cổng, thư mục data/log, `global.json`; chỉ đọc, không ghi
file nào của host); script in dòng `run-local: host project … (profile …, flavor …)`, build host (Debug), chạy
`dotnet run --no-build --project <file project> --launch-profile <profile> -- --urls …` từ thư mục project (thư mục có thể chứa file project khác), chờ `GET /health/ready` = 200 (tối đa
60 s), in khối URL rồi tiếp tục hiện log của host. Host mẫu giữ khối URL của slice 011, thêm dòng `GM console` (slice 018):

```text
Local game server is ready (flavor Local, data ../_database/dbbase)
  Player API   http://localhost:5080/          (routes /api/v1/..., /v1/time)
  Health       http://localhost:5080/health/ready
  GM UI        http://localhost:5080/gm/v1/ui  (staff admin / dev-only-change-me)
  GM console   http://localhost:5173  (cd gm-console; npm ci; npm run dev)
  GM OpenAPI   http://localhost:5080/gm/v1/openapi/gm.json
Press Ctrl+C to stop.
```

| Tuỳ chọn PowerShell / bash | Mặc định | Tác dụng |
| --- | --- | --- |
| `-HostProject <path>` / `--host-project <path>` | `samples/SampleHost/SampleHost.csproj` của framework | file project của host, hoặc thư mục chứa đúng một `*.csproj`; đường dẫn tương đối tính từ thư mục hiện tại |
| `-LaunchProfile <name>` / `--launch-profile <name>` | `local` | profile trong `Properties/launchSettings.json` của host: flavor (`ASPNETCORE_ENVIRONMENT`, bắt buộc) và cổng mặc định |
| `-Name <text>` / `--name <text>` | `Local game server` (host mẫu), còn lại là tên project | tiêu đề của khối URL |
| `-Port <n>` / `--port <n>` | cổng của URL `http://` đầu tiên trong profile; không có → 5080 kèm dòng `Note` | host nhận `--urls http://localhost:<n>` |
| `-Reset` / `--reset` | tắt | host nhận `--FileStore:ResetOnStart=true`: **host** xoá nội dung thư mục store sau khi đã khoá nó (mục 4.3) |
| `-Lan` / `--lan` | tắt | nghe mọi interface (`http://0.0.0.0:<n>`) để điện thoại cùng mạng kết nối; in cảnh báo đỏ và các địa chỉ IPv4 LAN |

Dòng `GM console` là console web của slice 018 (GM-2): trong thư mục `gm-console/` chạy `npm ci` rồi `npm run dev` (Node
22.20), mở `http://localhost:5173` (dùng `localhost`, không dùng `127.0.0.1`), đăng nhập `admin` / `dev-only-change-me`.
Flavor `Local` và `Dev` của host mẫu đã đặt `Gm:Cors:AllowedOrigins = ["http://localhost:5173"]` và
`Gm:Console:BaseUrl = "http://localhost:5173/"`. Trang `/gm/v1/ui` vẫn còn ở Development/Test (404 ở beta, uat, live).
Vòng lặp đầy đủ, cấu hình theo môi trường và deploy host tĩnh: `docs/guides/gm-console.md`.

| Exit code | Ý nghĩa (thông báo nêu nguyên nhân và cách sửa) |
| --- | --- |
| 0 | dừng bằng Ctrl+C sau khi host dừng êm |
| 2 | tham số sai, hoặc host không hợp lệ: không có project / thư mục có 0 hay nhiều `*.csproj`, thiếu `Properties/launchSettings.json`, profile không tồn tại (liệt kê các profile có), profile thiếu `ASPNETCORE_ENVIRONMENT`, JSON hỏng (file, dòng, vị trí), không có `global.json` phía trên host |
| 3 | không tìm thấy .NET SDK của `global.json` gần nhất phía trên host (tìm ở `PATH` rồi `~/.dotnet10`; version đọc từ file đó) |
| 4 | cổng đang bận — nêu cổng và `-Port` / `--port` (kiểm trước khi build) |
| 5 | build lỗi (host, hoặc tool `tools/GameServer.LocalRun`) |
| 6 | host thoát trước khi sẵn sàng (thông báo của host in ngay phía trên: thư mục đang bị host khác khoá, file hỏng, cấu hình sai, …) — kèm 20 dòng cuối của file log mới nhất trong thư mục log của host |
| 7 | quá 60 s chưa sẵn sàng — in 20 dòng cuối của file log mới nhất trong thư mục log của host (`Observability:Logging:Directory`, mặc định `logs`), dừng host |
| khác | exit code của host sau khi đã sẵn sàng |

Ghi chú:

- **Ctrl+C**: readiness chuyển 503, host drain (`GameServer:Hosting:DrainDelaySeconds`, 5 s), commit đang chạy hoàn tất, thoát 0.
  Script chờ tối đa 35 s rồi kill cả cây process. Không đường nào để lại host chạy sau khi script thoát. Chạy lại giữ nguyên dữ
  liệu (player, phiên, cookie GM).
- **Mỗi lần chạy đều build** (~30 s trên máy dev kể cả khi không có gì đổi, 15 project) trước khi khởi động host (~9 s tới ready).
  Muốn bỏ bước build: dùng launch profile (mục 3.2).
- Script kiểm readiness qua `127.0.0.1` (với `-Lan` host chỉ bind `0.0.0.0`, không bind `::1`).
- `-Lan`: danh sách IPv4 gồm cả adapter ảo (Hyper-V/WSL, ví dụ `172.25.x.x`) — chọn địa chỉ của card Wi-Fi/LAN thật. Host cũng
  ghi một cảnh báo khi Development nghe trên địa chỉ không phải loopback. Chỉ dùng trên mạng tin cậy, dừng ngay khi test xong.
- Hai script cùng thư mục dữ liệu: script thứ hai thoát 6 với thông báo `[filestore] the data folder '…' is used by another host`
  (host thứ hai từ chối trong ≤ 5 s sau khi khởi động).
- Flavor `Local` và `Dev` in một dòng mỗi request (và mỗi log vận hành từ Information) lên console, ngoài file log (mục 8).
- `run-local.sh` cần bit thực thi (`git add --chmod=+x`); không có thì chạy `bash tools/local/run-local.sh`.
- `run-local.sh` cần bash ≥ 4.4 để kill host sau 35 s khi Ctrl+C không dừng được; bash cũ hơn (macOS mặc định 3.2) in một
  cảnh báo lên stderr lúc bắt đầu và chỉ dừng graceful (`brew install bash` để có bản mới).
- Trên Windows, `bash` trong `C:\Windows\System32` là trình khởi động WSL; dùng Git Bash (`C:\Program Files\Git\bin\bash.exe`).
- Kiểm lặp lại được: `RunLocalScriptTests` (exit 2 và 4, mỗi lần chạy test; khởi động/dừng host mẫu và host fixture khi
  `GAMESERVER_SCRIPT_TESTS=1`, Windows) và `LocalRunDescribeTests` (quy tắc đọc host).

#### 3.1.1 Chạy host của game (consumer)

Từ repo game có framework là submodule `framework/`:

```powershell
framework/tools/local/run-local.ps1 -HostProject src/ZhPvp.Host -LaunchProfile local -Name "ZhPvp"
```

```bash
framework/tools/local/run-local.sh --host-project src/ZhPvp.Host --launch-profile local --name "ZhPvp"
```

Script đọc của host (không bao giờ ghi): `Properties/launchSettings.json` (cho phép comment), `appsettings.json` +
`appsettings.{flavor}.json` + biến môi trường (biến của profile thắng biến kế thừa, như `dotnet run --launch-profile`) để lấy
`FileStore:Folder` (thư mục data: khối URL, `-Reset`) và `Observability:Logging:Directory` (thư mục log: tail khi lỗi), tính
từ thư mục project; version SDK từ `global.json` gần nhất phía trên host. Output build của tool nằm trong
`framework/tools/GameServer.LocalRun/bin|obj` (gitignore).

Khối URL của host không phải host mẫu chỉ có các dòng không phụ thuộc host:

```text
ZhPvp is ready (flavor Local, data E:/game/.local/data)
  Project      E:/game/src/ZhPvp.Host/ZhPvp.Host.csproj (profile local)
  Base URL     http://localhost:5180/
  Health       http://localhost:5180/health/ready
Press Ctrl+C to stop.
```

Thêm dòng `Note` khi profile không có URL `http://`, `, started empty` với `-Reset`, khối cảnh báo LAN với `-Lan` ("the
development tools of this host … are reachable from the network"). Exit code như bảng trên; wrapper của game dùng 8 trở lên
cho kiểm tra riêng (ví dụ 8 = submodule chưa init) rồi gọi script của framework. Contract:
`specs/013-consumer-readiness/contracts/run-local-cli.md`.

### 3.2 IDE và `dotnet run` (launch profile)

`samples/SampleHost/Properties/launchSettings.json`:

| Profile | Flavor | URL | Ghi chú |
| --- | --- | --- | --- |
| `local` (mặc định, profile đầu tiên) | `Local` | `http://localhost:5080` | IDE vẫn mở `/gm/v1/ui` (trang GM tĩnh, chỉ có ở Development/Test); cùng thư mục dữ liệu với script |
| `dev-couchbase` | `Dev` | `http://localhost:5080` | Couchbase local, bucket `gameserver-dev`; mật khẩu từ biến môi trường user `COUCHBASE_PASSWORD` (profile không chứa mật khẩu) |

```powershell
dotnet run --project samples/SampleHost                                  # profile local
dotnet run --project samples/SampleHost --launch-profile dev-couchbase   # Couchbase local
```

`dotnet run --launch-profile` dùng thư mục project làm working directory và content root (đã kiểm), nên `../_database/dbbase`
luôn là `samples/_database/dbbase`.

**Đổi cổng**: `--urls` thắng tất cả (`dotnet run --project samples/SampleHost -- --urls http://localhost:5090`). `Urls` trong
`appsettings.Local.json` thắng `ASPNETCORE_URLS` (biến có tiền tố host là nguồn thấp nhất), nên sửa `applicationUrl` của launch
profile **không** đổi được cổng — profile và file local giữ cùng một URL (test kiểm).

### 3.3 Nhiều instance trên Couchbase ("môi trường thật")

`tools/local/start-hosts.ps1 -Count 2` chạy instance trên `5080`, `5081`, … với flavor `Dev` (script đặt
`ASPNETCORE_ENVIRONMENT=Dev` rồi khôi phục giá trị cũ; các biến `GAMESERVER_STORE`, `COUCHBASE_*` và `--urls` của script vẫn
ghi đè file dev). Chi tiết, tải và drill: `docs/guides/local-real-env-testing.md`.

### 3.4 Client Unity

Mặc định `serverUrl` của client mẫu (`SampleGameClient`, `SmokeBuild.cs`, `sdk/unity/ci/smoke-build.ps1`) là
`http://localhost:5080/`. Thiết bị thật: chạy với `-Lan`, đặt `serverUrl` = địa chỉ LAN in ra.

## 4. File store (flavor local)

Store của flavor `Local`: chính `InMemoryDocumentStore` (cùng semantic transaction, kiểm bằng bộ conformance) được nạp từ một
thư mục lúc khởi động và **ghi xuống đĩa mọi thay đổi trước khi nó được nhìn thấy**. Bị từ chối ngoài Development/Test (thông báo
nêu store, môi trường và cách sửa; thư mục không bị tạo hay khoá). File store **không** thay cho test Couchbase.

| Key | Mặc định | Quy tắc |
| --- | --- | --- |
| `FileStore:Folder` | — | bắt buộc khi `GameServer:Store` = `File`; đường dẫn tương đối tính từ content root; trên Windows đường dẫn document dài nhất phải ≤ 259 ký tự (kiểm khi khởi động) |
| `FileStore:ResetOnStart` | false | truyền trên dòng lệnh (`--FileStore:ResetOnStart=true`, script `-Reset`) |

### 4.1 Cấu trúc thư mục

```text
<Folder>/
├── store.json                         {"format":"gameserver-file-store","version":1}
├── .lock                              khoá độc quyền khi host chạy; OS nhả khi process thoát hoặc crash
├── journal.json                       chỉ tồn tại giữa commit point và lúc áp xong commit nhiều document
└── g_<gameId>/
    └── <collection>/
        └── <tên mã hoá>.json          một document: {"key", "expiresAtUtc" (ISO-8601 UTC hoặc null), "content"}
```

- Mỗi document một file JSON (UTF-8, thụt lề, đọc được). Tên file: ký tự `[a-z0-9._-]` giữ nguyên, byte khác → `%XX` (hex hoa),
  tên thiết bị Windows (`con`, …) mã hoá ký tự đầu; tên mã hoá dài hơn 120 ký tự → `~<base32(sha256(key))>` (khoá thật nằm trong
  trường `key`).
- Commit một document: ghi file tạm → rename. Commit nhiều document: ghi `journal.json.tmp` → rename thành `journal.json`
  (**commit point**) → áp từng file → xoá journal. Khởi động: xoá `*.tmp`, replay `journal.json` nếu còn → mọi commit hoặc có đủ
  hoặc không có gì.
- Phiên, phiên GM, key ring Data Protection, lease, purge record, receipt, projection đều là document của store → giữ qua restart
  (token player và cookie GM cũ vẫn dùng được).

### 4.2 Giới hạn

| Mục | Hành vi |
| --- | --- |
| Truy vấn | Không có N1QL / Query Workbench; truy vấn GM và job chạy trên bản in-memory |
| Sửa tay | Chỉ khi host **đã dừng**; sửa lúc host chạy không được nạp (không hot reload) và bị ghi đè ở lần ghi sau của key đó |
| Độ bền | Ghi và flush xuống OS, **không fsync**: chịu được mọi kiểu process chết (Ctrl+C, kill), **không** chịu được mất điện / OS crash; file bị cắt dở → khởi động lỗi, nêu tên file |
| File hỏng | JSON sai, `key` không khớp tên file, `content` không phải object, `expiresAtUtc` sai, tên file lạ → khởi động lỗi, nêu 20 file đầu và số còn lại; không bỏ qua im lặng. Sửa hoặc xoá file khi host dừng, hoặc reset |
| Hết hạn | Document hết hạn không bao giờ được trả về; file của nó bị xoá ở **lần khởi động sau** (không có sweeper chạy nền) |
| Đọc nhiều key | Snapshot, login và refresh của replay đọc mọi key của một lần đọc **nguyên tử** (một lock). Couchbase đọc song song từng key, mỗi section nhất quán ở rev của nó, nên một snapshot có thể trộn hai commit — local không tự tái hiện điều đó. Test tái hiện bằng `host.Store.Faults.InterleaveNextGetMany(afterKeys, action, collection)` (slice 022, FG-031; consumer guide §5.3) |
| Một host | `.lock` mở `FileShare.None`: host thứ hai trên cùng thư mục thoát 1 ngay (`[filestore] the data folder '…' is used by another host. Stop it, or run this host with another FileStore:Folder.`); crash không để lại khoá |
| Định dạng | Thư mục không rỗng mà không có `store.json`, hoặc `store.json` khác format/version → khởi động lỗi, hướng dẫn reset |
| Đĩa đầy | Lỗi **trước** commit point = transaction thất bại bình thường (`INTERNAL`, không ghi gì), readiness vẫn healthy. Lỗi **sau** commit point → store chuyển trạng thái faulted (mọi lần ghi sau đều lỗi, `/health/ready` unhealthy, LogError nêu file); restart → replay journal |
| Hiệu năng | Đo 2026-10-30 (Windows 11, SSD, ổ D:): nạp 10 000 document 546 ms; 500 commit 6 document: p50 22,8 ms, p95 44,8 ms. Trong `%TEMP%` trên C: p95 82 ms — antivirus quét mỗi lần ghi + rename (~3,5 ms so với ~0,8 ms) |

### 4.3 Reset

- `-Reset` (script) hoặc `--FileStore:ResetOnStart=true`: **sau khi lấy khoá**, host xoá mọi thứ trong thư mục trừ `.lock` rồi tạo
  lại `store.json`. Host đang chạy giữ khoá nên chặn được reset. Từ chối (khởi động lỗi, không xoá gì) khi thư mục không phải thư
  mục store và không rỗng, là gốc ổ đĩa, thư mục user profile, content root hoặc thư mục cha của nó, hoặc có mục `.git`.
- Xoá thư mục bằng tay khi host dừng cũng là reset.

### 4.4 Bảo mật và antivirus

- `_database/` chứa **key ring Data Protection không mã hoá** (Development không có master key), phiên player, credential guest và
  cookie GM giải mã được. Không chia sẻ, không commit (đã gitignore), không copy sang máy khác.
- Windows Defender quét mỗi file mới làm commit chậm 3–5 lần. Giữ thư mục dữ liệu ngoài đường dẫn bị quét (không để trong
  `%TEMP%` trên C:), hoặc thêm exclusion (PowerShell admin): `Add-MpPreference -ExclusionPath <repo>\samples\_database`.

## 5. Couchbase (flavor dev, beta, uat, live)

### 5.1 Key cấu hình

| Key | Mặc định | Giới hạn / quy tắc |
| --- | --- | --- |
| `Couchbase:ConnectionString` | — (bắt buộc; **không còn** mặc định `couchbase://localhost`) | `couchbase://h1[,h2…][?params]` hoặc `couchbases://…` (TLS), ít nhất một host; danh sách seed phân tách bằng dấu phẩy |
| `Couchbase:Username` | — (bắt buộc) | identity của deployment |
| `Couchbase:Password` | — | bắt buộc ở **mọi** môi trường, kể cả Development (flavor `Dev` đọc biến môi trường user); chỉ từ môi trường (`COUCHBASE_PASSWORD`) |
| `Couchbase:BucketName` | — (bắt buộc) | một bucket cho mỗi môi trường (DAT-01) |
| `Couchbase:KvTimeoutMs` | 2500 | 100 .. 1000 × min(`GameServer:Limits:PlayerTimeoutSeconds`, `GameServer:Limits:GmTimeoutSeconds`) = 10 000 mặc định. Timeout commit durable vẫn là `GameServer:Transactions:KvDurableTimeoutSeconds` |
| `Couchbase:QueryTimeoutMs` | 20000 (SDK: 75 000) | 100 .. 1000 × `GameServer:Limits:GmTimeoutSeconds` = 30 000 mặc định. Player API không query; query phục vụ trang GM và job |
| `Couchbase:TrustCertificatePath` | null (trust store của hệ thống) | file X.509 đọc được (PEM hoặc DER), tương đối tính từ content root; cảnh báo khi connection string không dùng TLS |
| `Couchbase:Compression` | true | nén Snappy body KV — **thực sự bật** từ slice 011 (trước đó SDK không có thuật toán nén nên không nén gì) |
| `Couchbase:CompressionMinSizeBytes` | 32 | 0 .. 20 971 520 |
| `Couchbase:NumKvConnections` | 2 | 1 .. 32 |
| `Couchbase:MaxKvConnections` | 5 | `Couchbase:NumKvConnections` .. 64 |
| `Couchbase:UseGetMulti` | false | không đổi (PCR mục 2) |
| `Couchbase:ProvisionOnStartup` | Development: true; còn lại false | false → kiểm schema khi khởi động (mục 5.5) |
| `Couchbase:ProvisioningTimeoutSeconds` | 600 | 30 .. 7200; giới hạn một lần provisioning (cả câu lệnh `CREATE INDEX`) |

Scope luôn là `g_<gameId>` (không cấu hình). Giá trị ngoài khoảng, thiếu key bắt buộc, scheme sai, file CA không đọc được →
khởi động lỗi; thông báo nêu key và khoảng hợp lệ (không in connection string).

### 5.2 Ánh xạ từ `database_settings.json` (cấu hình tham chiếu của owner)

| Tham chiếu | Framework | Ghi chú |
| --- | --- | --- |
| `dbbase.bucketName` | `Couchbase:BucketName` | |
| `dbbase.serverIp` | `Couchbase:ConnectionString` | `couchbase://ip1,ip2`; `couchbases://` cho TLS |
| `dbbase.operationTimeOut` (2000) | `Couchbase:KvTimeoutMs` | |
| `dbbase.compressThreshold` (2048) | `Couchbase:CompressionMinSizeBytes` | với `Couchbase:Compression` = true |
| `dbbase.bucketType: couchbase` | — | không phải setting của app; transaction cần bucket loại Couchbase, ops tạo |
| `dbbase.bucketType: memcached` | — (bỏ) | bucket memcached đã deprecated và không chạy được transaction |
| `dbbase.moxiPort` | — (bỏ) | Moxi không còn trong Couchbase Server; SDK bootstrap từ connection string trên cổng chuẩn |
| `dbcache` (memcached) | — (bỏ, owner quyết định) | không có nơi dùng |
| `localFolder` | `FileStore:Folder` | chỉ flavor local |

Key cũ còn trong cấu hình (`Couchbase:ServerIp`, `Couchbase:OperationTimeOut`, `Couchbase:CompressThreshold`, `Couchbase:MoxiPort`,
`Couchbase:BucketType`, `Couchbase:DbCache`, `dbbase:*`, `dbcache`; không phân biệt hoa thường) → **cảnh báo** khi khởi động nêu key
thay thế, không bao giờ lỗi. Ví dụ: `[couchbase] legacy setting dbbase:operationTimeOut is ignored: renamed: use Couchbase:KvTimeoutMs (FR-015).`

### 5.3 TLS và CA

- TLS bật theo scheme `couchbases://`. Production + `couchbase://` → **lỗi**; Staging → cảnh báo; Development/Test → không gì.
  Không có công tắc bỏ qua.
- `Couchbase:TrustCertificatePath`: CA này trở thành **root tin cậy duy nhất** cho cả kết nối KV và HTTP (trust store của OS không
  được dùng); tên host vẫn được kiểm. Chỉ có tác dụng với `couchbases://`.
- File phải là **root CA** (certificate tự ký của CA). Trỏ vào intermediate → chuỗi không tới được root tin cậy (`PartialChain`)
  → mọi kết nối bị từ chối. Node phải gửi kèm intermediate trong handshake: host **không** tải certificate thiếu qua AIA
  (`DisableCertificateDownloads`, không có I/O mạng trong handshake).
- Chưa kiểm trên cluster có TLS (cluster local không có TLS). **Điều kiện bắt buộc trước mọi lần cutover Live**: chạy hai test
  opt-in trên một cluster TLS có CA riêng (`COUCHBASE_TLS_CONNSTR` + `COUCHBASE_CA_PATH`) và cả hai phải pass:
  `CouchbaseSettingsIntegrationTests.Tls_trusts_the_configured_ca_and_refuses_another` và
  `CouchbaseProvisioningTests.Production_provisions_without_runtime_secrets_and_serves_on_the_data_only_identity_over_tls`.

### 5.4 Quyền RBAC

| Identity | Dùng ở | Role |
| --- | --- | --- |
| Data-only (runtime) | mọi instance API của beta/uat/live | trên scope `[bucket:g_<gameId>]`: `Data Reader`, `Data Writer`, `Query Select`, `Query Insert`, `Query Update`, `Query Delete` |
| Quản trị (provisioning) | chỉ bước `--provision` của pipeline | trên **bucket** (scope chưa tồn tại ở lần chạy đầu): `Bucket Admin`, `Query Manage Index`, `Data Reader`; thêm `Query System Catalog` (role cấp cluster). Cú pháp: `bucket_admin[b]`, `query_manage_index[b]`, `data_reader[b]`, `query_system_catalog` |

- Couchbase 7.6 ghi role theo scope là `data_reader[bucket:scope]`; dạng `[bucket:scope:*]` bị từ chối.
- Đã kiểm (EE 7.6.12): user data-only chạy được host Staging với provisioning tắt (readiness 200); user đó chạy `--provision` → exit 2
  ngay mục đầu (`FAILED scope g_x: CouchbaseException (HTTP 403)` — không liệt kê được scope).
- Bộ role quản trị ở trên đã kiểm bằng user hạn chế (T055, `CouchbaseProvisionerRolesTests`): scope mới → exit 0, chạy lại → mọi
  mục `present`. Bỏ từng role → exit 2: thiếu `Data Reader` → `FAILED collection g_x.txn_meta: AuthenticationFailureException`
  (bước chờ đọc KV); thiếu `Query Manage Index` → `FAILED index …: AuthenticationFailureException … [13014]`; thiếu
  `Query System Catalog` → `FAILED index …: not in system:indexes after CREATE INDEX (… needs the Query System Catalog role …)`;
  thiếu `Bucket Admin` → `FAILED scope g_x: CouchbaseException (HTTP 403)`.

### 5.5 Provisioning

Ngoài Development, instance API **không** tạo schema. Bước pipeline chạy chính binary của host với `--provision` và identity quản
trị, trước khi deploy:

```bash
ASPNETCORE_ENVIRONMENT=Live \
COUCHBASE_CONNECTIONSTRING=couchbases://cb1.live,cb2.live COUCHBASE_USERNAME=gs-provisioner \
COUCHBASE_PASSWORD="$PROVISIONER_PASSWORD" \
dotnet SampleHost.dll --provision
```

```powershell
# local, flavor dev (bucket gameserver-dev)
dotnet run --project samples/SampleHost --launch-profile dev-couchbase -- --provision
```

- Cần: flavor hợp lệ, `GameServer:Store` = `Couchbase`, connection string, user, password, bucket. **Không** cần SSO GM, IAP, pepper,
  master key. Không chạy web server, job hay sweeper. Không bao giờ tạo bucket, không xoá hay sửa gì.
- Switch `--provision` không phân biệt hoa thường; `--provision=<giá trị>`, `-provision`, `/provision` bị từ chối (thoát 1): provider
  cấu hình sẽ đọc chúng thành key và host sẽ chạy server thay vì provisioning.
- Secret (`Couchbase:Password`, …) nằm trong file JSON ngoài Development/Test → thoát 1, như khi chạy server (OPS-08).
- Thứ tự: scope → `txn_meta` → các collection khác → chờ collection trả lời KV → index (framework, module, index tham chiếu của purge)
  → chờ mọi index `online` → kiểm lại.
- Output: mỗi mục một dòng tiền tố `provision:` (`created`, `present`, `created (online after N s)`), cuối cùng
  `provision: done: X created, Y present`. Lỗi: `provision: FAILED <loại> <tên>: <nguyên nhân không chứa credential>` và
  `provision: stopped after N items; fix the cause and run again (idempotent)`.
- **Idempotent**: chạy lại chỉ tạo phần còn thiếu (mục có sẵn báo `present`, không bị sửa); sau khi lỗi, chạy lại tiếp tục từ chỗ
  còn thiếu. Index trùng tên nhưng khác định nghĩa vẫn báo `present` (không phát hiện lệch định nghĩa).
- Cluster manager bận (HTTP 503, gặp khi nhiều scope được provision cùng lúc): mỗi lệnh quản trị — liệt kê scope, tạo scope, tạo
  collection — thử lại tối đa 8 lần, chờ 0,5 s rồi gấp đôi, tối đa 5 s (~22 s). Lỗi khác không thử lại.
- **Index outbox của sweeper đổi tên (bản sau `v0.8.1`)**: `--provision` tạo `ix_receipts_outbox_due` (không chứa receipt
  dead-letter) và **không xoá** `ix_receipts_outbox_pending` của các bản trước; khi index cũ còn tồn tại, lần chạy in
  `provision: index ix_receipts_outbox_pending on receipts unused (…): left in place`. **Index mới mới chỉ được kiểm trên một cluster local
  một node** (`CouchbaseOutboxIndexTests`: planner chọn nó cho câu query của sweeper, kể cả khi index cũ còn tồn tại, và dead
  letter không bị fetch); phiên bản server khác có thể lập plan khác, và sweeper không có index khớp thì mọi lần sweep đều lỗi. Vì vậy, một lần cho mỗi môi trường, sau khi `--provision` báo index mới `online`:
  1. Chạy EXPLAIN câu lệnh của sweeper (đúng nguyên văn `CouchbaseDocumentStore.PendingOutboxStatement`) với query context
     `<bucket>`.`g_<gameId>` và ba tham số tên: `$before`, `$now` (chuỗi thời gian, ví dụ `"2026-12-08T00:00:00.000Z"`) và
     `$limit` (số nguyên, `100`):
     ```
     EXPLAIN SELECT META(r).id AS id, r AS doc FROM receipts AS r WHERE r.outboxPending = true AND r.committedAtUtc < $before AND IFMISSINGORNULL(r.outboxDeadLetter, false) = false AND (r.outboxNextAttemptAtUtc IS MISSING OR r.outboxNextAttemptAtUtc IS NULL OR r.outboxNextAttemptAtUtc <= $now) ORDER BY r.committedAtUtc LIMIT $limit
     ```
  2. **Chỉ khi** index scan của plan ghi `ix_receipts_outbox_due`: xoá index cũ bằng tay
     ``DROP INDEX `ix_receipts_outbox_pending` ON `<bucket>`.`g_<gameId>`.`receipts`;``.
  3. Plan ghi `ix_receipts_outbox_pending` hoặc primary scan: **giữ cả hai index** và báo plan cho người giữ framework (kèm plan
     của cùng câu lệnh với `FROM receipts AS r USE INDEX (ix_receipts_outbox_due)`). Sweeper khi đó chạy như trước khi nâng cấp
     (đúng, nhưng mỗi sweep fetch từng dead letter). Nếu index cũ **không tồn tại** (scope được provision lần đầu bằng bản này)
     thì không có gì để giữ: tạo nó bằng tay đúng như định nghĩa của `v0.8.1`, rồi chạy lại bước 1 và kiểm plan ghi tên nó:
     ``CREATE INDEX `ix_receipts_outbox_pending` ON `<bucket>`.`g_<gameId>`.`receipts`(committedAtUtc) WHERE outboxPending = true;``.

  Scope mới tạo không có index cũ: vẫn chạy bước 1 trước khi tin sweeper, vì ở đó không có index cũ làm đường lui cho tới khi
  bước 3 tạo nó.
- Index ở trạng thái `error` (build lỗi) → exit 2 ngay, gợi ý `DROP INDEX` rồi chạy lại (provisioner không sửa index có sẵn). Chờ
  index `online` bị giới hạn bởi `Couchbase:ProvisioningTimeoutSeconds` (cả khi provision lúc khởi động ở Development).

| Exit code | Ý nghĩa |
| --- | --- |
| 0 | mọi thứ đã có (tạo lần này hoặc trước đó) |
| 1 | cấu hình sai (deployment identity, setting Couchbase, quy tắc registry, secret trong file, switch viết sai) hoặc store không phải Couchbase (`[provision] --provision needs GameServer:Store=Couchbase; …`) |
| 2 | provisioning lỗi hoặc quá `Couchbase:ProvisioningTimeoutSeconds` (hoặc Ctrl+C / SIGTERM); sửa nguyên nhân rồi chạy lại |

Thời gian: build index của một scope mới khi cluster đang tải có thể vượt 600 s mặc định (đo dưới tải của cả bộ test: 23–88 s mỗi
index; `gameserver-dev` thiếu 12 mục: 98 s). Gặp exit 2 vì timeout thì **chạy lại** (an toàn, tiếp tục), hoặc tăng
`COUCHBASE_PROVISIONINGTIMEOUTSECONDS` (tối đa 7200).

**Kiểm schema khi khởi động** (`Couchbase:ProvisionOnStartup` = false, mặc định ngoài Development): trước khi nghe cổng, host đọc thử
mọi collection bắt buộc bằng identity runtime (chỉ cần quyền đọc KV). Thiếu collection → thoát 1 trước khi nghe cổng:

```text
 - [couchbase] scope g_sample in bucket sample-live is missing collections txn_meta, pa_wallet. Fix: run the
   provisioning command (<host> --provision) with an administrative credential (DAT-07).
```

`<host>` được in đúng nguyên văn (thay bằng lệnh chạy host của bạn). Index không được kiểm khi khởi động (cần quyền catalog);
báo cáo provisioning là nguồn đúng. Flavor `Dev` (Development) vẫn tự provision khi khởi động theo mặc định.

### 5.6 Outbox: key cấu hình (mọi flavor)

| Key | Mặc định | Khoảng | Ý nghĩa |
| --- | --- | --- | --- |
| `GameServer:Outbox:InlineRelayEnabled` | `true` | bool | relay receipt ngay sau commit |
| `GameServer:Outbox:SweeperEnabled` | `true` | bool | sweeper của instance (test host của kit đặt `false`) |
| `GameServer:Outbox:SweepIntervalSeconds` | 30 | 1..3600 | chu kỳ sweeper |
| `GameServer:Outbox:MinAgeSeconds` | 10 | 0..3600 | sweeper bỏ qua receipt trẻ hơn |
| `GameServer:Outbox:BatchSize` | 100 | 1..1000 | receipt mỗi lần sweeper hỏi store |
| `GameServer:Outbox:SweepBudgetSeconds` | 20 | 1..600 | một lượt quét lấy tiếp batch trong thời gian này, khi batch vừa rồi đầy và relay được ít nhất một receipt |
| `GameServer:Outbox:MaxRelayAttempts` | 10 | 1..100 | số lần thất bại trước dead letter |
| `GameServer:Outbox:RetryDelaySeconds` | 30 | 1..3600 | backoff đầu (gấp đôi mỗi lần) |
| `GameServer:Outbox:MaxRetryDelaySeconds` | 3600 | `RetryDelaySeconds`..86400 | trần backoff |
| `GameServer:Outbox:FinishQueueCapacity` | không đặt: 2048 trên Couchbase, 0 trên InMemory/File | 0..65536 | hàng đợi hoàn tất receipt không có entry outbox sau khi command trả lời; `0` = hoàn tất trước khi trả lời |

- **Kiểm lúc khởi động** (và trong `--check-config`): giá trị ngoài khoảng → host không khởi động, mỗi key một dòng
  `[deployment] GameServer:Outbox:<Key> is <v>; allowed <min>..<max> (OPS-05).` Trước đây giá trị sai chỉ lộ lúc chạy.
- **Hàng đợi hoàn tất** (`ReceiptFinisher`): command mà receipt không có entry outbox được trả lời trước, expiry của receipt được
  đặt sau đó bởi hàng đợi của instance; receipt có entry vẫn relay trước khi trả lời. Receipt gặp hàng đầy, hoặc còn trong hàng khi
  instance dừng, vẫn pending và sweeper hoàn tất sau `MinAgeSeconds`. Rollback không cần deploy code:
  `GAMESERVER_OUTBOX_FINISHQUEUECAPACITY=0` (hành vi `v0.8.1`).
- **Không** đặt `GAMESERVER_OUTBOX_SWEEPERENABLED=false` cùng hàng đợi khác 0 trên môi trường thật: receipt bị hàng đợi bỏ sẽ không
  bao giờ được hoàn tất (không expiry, nằm lại trong `receipts`). Host vẫn khởi động nhưng in **một cảnh báo** lúc phục vụ
  (`[outbox] GameServer:Outbox:SweeperEnabled=false with a finish queue of <n> receipts …`, log `GameServer.Startup`); sửa bằng
  bật sweeper hoặc `GAMESERVER_OUTBOX_FINISHQUEUECAPACITY=0`.
- **Metric cần theo dõi**: `outbox_finish_queue_dropped_total{reason}` (`full`: hàng đầy kéo dài → tăng sức chứa hoặc xem latency
  store; `stopping`: bình thường khi deploy), `outbox_unreadable_receipts_total` > 0 (receipt pending không đọc được: dòng Error nêu
  key; sửa hoặc xoá document — nó tự dead-letter sau `MaxRelayAttempts`), `outbox_dead_letter_total` > 0.
- **Lần đọc store thất bại tạm thời** (Couchbase timeout, temporary failure, request bị SDK huỷ) trả 503 `REQUEST_TIMEOUT`
  (retryable, `retry_after_ms` 1000) với một dòng Warning thay vì 500 `INTERNAL`: cảnh báo theo tỉ lệ `REQUEST_TIMEOUT` trong
  `http_errors_total{code}`, không chỉ theo `INTERNAL`.

## 6. Exit code của host

| Code | Chạy bình thường | `--provision` | `--check-config` (slice 021) | `--aggregate-census` / `--upgrade-aggregates` (slice 026) |
| --- | --- | --- | --- | --- |
| 0 | dừng êm sau khi phục vụ | mọi thứ đã có | config sạch: một dòng `Config check: OK (<label>, <n> files, <r> rules, <c> catalogs)` trên stdout | census xong; upgrade: lượt không ghi gì và không document nào `unreadable`, `conflict` hay `skipped` (`upgrade: complete`) |
| 1 | cấu hình sai hoặc bị từ chối trước traffic: lỗi validation (cả giá trị sai kiểu), file store bị khoá / hỏng / sai format / không đọc-ghi được (I/O, quyền), scope Couchbase thiếu collection, switch `--provision` viết sai | cấu hình sai, secret trong file, switch viết sai hoặc store không phải Couchbase | config lỗi (mọi lỗi một lần), deployment identity sai, switch viết sai hoặc ghép với switch khác | cấu hình sai, switch viết sai/ghép, id không đăng ký |
| 2 | — | provisioning lỗi hoặc timeout | — | — |
| 3 | — | — | — | upgrade: lượt đã ghi document, chưa chứng minh xong — chạy lại (vòng `until exit 0` tiếp tục) (review r1 m2) |
| 4 | — | — | — | upgrade: lượt không ghi gì nhưng còn document `unreadable`, `conflict` hay `skipped` — sửa nguyên nhân hoặc chờ rồi chạy lại |
| 5 | — | — | — | store lỗi giữa lượt (`… stopped, the store failed: …`) — sửa nguyên nhân rồi chạy lại |
| 6 | — | — | — | bị dừng bằng Ctrl+C hoặc SIGTERM (Kubernetes Job) giữa hai document (`… interrupted (Ctrl+C or SIGTERM) …`) — chạy lại |
| khác | lỗi runtime không xử lý (mặc định .NET) | lỗi không xử lý | lỗi không xử lý | lỗi không xử lý |

### 6.1 Kiểm config không phục vụ: `--check-config [<path>]` (slice 021, FG-037)

Chạy chính binary của host (trong image, trong pipeline, trước khi thay container) để kiểm game config mà không cần store hay
secret:

```bash
dotnet SampleHost.dll --check-config                      # config của content root (GameServer:ConfigPath), flavor theo ASPNETCORE_ENVIRONMENT
dotnet SampleHost.dll --check-config /mnt/config-candidate  # thư mục config khác (chứa base/ và env/), tương đối với thư mục hiện tại
```

- Chạy: deployment identity, manifest và file, luật registry (kể cả công tắc Staging), file bắt buộc, luật khai báo của mọi module,
  catalog, cỡ bundle `GetConfig` (khi player API được map). Mỗi lỗi một dòng như báo cáo startup, cảnh báo config in
  `warning: …` trên stderr.
- Không làm: mở store (không cần `Couchbase:*`), kiểm nguồn secret, kiểm options của module (SSO GM, pepper, IAP, master key),
  chạy `IStartupCheck` (có thể cần store hoặc secret — kiểm nội dung config bằng luật khai báo), map endpoint, start hosted service,
  mở cổng. Đo trên máy dev: < 2 s cho cả process của SampleHost.
- Đường dẫn: tham số ngay sau switch (không bắt đầu bằng `-` và không chứa `=`) thay `GameServer:ConfigPath`; dạng `key=value`
  (ví dụ `--check-config GameServer:EnvironmentId=beta`) vẫn là cấu hình, không phải đường dẫn. `--check-config=<x>`, `-check-config`,
  `/check-config`, hai lần, hoặc ghép với `--provision` / `--export-wire-contract` → exit 1 một dòng.

Code 1 in ra stderr `Game server startup validation failed:` rồi mỗi lỗi một dòng ` - <lỗi>`, ví dụ thiếu flavor:
`dotnet SampleHost.dll` không đặt `ASPNETCORE_ENVIRONMENT` (tên môi trường mặc định của .NET là Production) → lỗi
`GameServer:EnvironmentId`, store in-memory, master key, pepper và SSO GM cùng lúc, không bao giờ chạy như Development.

Trong test, dưới `LocalFlavorFactory<Program>` của kit: A startup failure throws GameServerStartupException from
StartServer()/CreateClient() with the report as Violations (the real host prints it and exits 1). Không có gì in ra stderr; dispose
factory sau một lần start lỗi không ném và vẫn xoá thư mục gốc của nó (slice 015 T071 G3).

### 6.2 Census và nâng aggregate hàng loạt: `--aggregate-census`, `--upgrade-aggregates` (slice 026, FG-030, FG-062)

Chạy chính binary của host, cùng flavor và cấu hình với server (store, `Couchbase:*`, identity runtime: census cần đọc, upgrade cần
đọc và ghi), như một process riêng:

```bash
dotnet SampleHost.dll --aggregate-census                   # mọi aggregate đã đăng ký, thứ tự ordinal
dotnet SampleHost.dll --aggregate-census progress,guide    # chỉ các id này
dotnet SampleHost.dll --upgrade-aggregates progress        # bắt buộc có id
```

- Chạy: validation như `--provision` (luật registry không config game, khai báo, nguồn secret, `IStartupCheck`), mở store, rồi mỗi
  aggregate một lượt quét key `pa_<id>` (slice 025 `ScanKeysAsync`, `GameServer:Aggregates:Maintenance:PageSize` key mỗi lần đọc,
  mặc định 500). Không map endpoint, không hosted service, job hay cổng.
- Census (chỉ đọc): `census progress: 1200 documents; schemaVersion 1=40, 2=1160; carrying guide=40; unreadable 0` (`none` khi rỗng;
  `carrying` = document source còn mang entry `splits` cho target; `unreadable` = envelope hỏng), rồi một dòng nhắc luật thời điểm.
  Tối đa `GameServer:Aggregates:Maintenance:MaxCensusDocumentsPerSecond` document đọc mỗi giây (mặc định 1000, 1..10000; mỗi trang chờ
  tới lượt rồi mới đọc — traffic thật dùng chung store, review r1 m6).
- Upgrade **đọc** theo cùng giới hạn đó (`MaxCensusDocumentsPerSecond`; sau `v0.8.1`): trước đây chỉ lượt ghi bị giới hạn, nên lượt
  xác nhận (không ghi gì) đọc cả collection nhanh hết mức store trả lời. Lượt xác nhận trên N document mất ít nhất
  N / `MaxCensusDocumentsPerSecond` giây (1 triệu document, mặc định: khoảng 17 phút).
- Upgrade: mỗi document cũ hơn code hoặc còn entry `splits` một transaction — ghi ở version code, lưu target chưa có document với state
  split, bỏ entry; không receipt, outbox hay analytics. Tối đa `GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond` document **ghi** mỗi
  giây (mặc định 100, 1..10000). Một trang giữ Couchbase range scan dừng `PageSize / rate` giây, dừng quá lâu (đo: 330 s) scan hết hạn
  và lượt dừng exit 5 (PCR platform §17); host kiểm lúc khởi động `PageSize / MaxDocumentsPerSecond` và
  `PageSize / MaxCensusDocumentsPerSecond` ≤ 30 s, vượt → một dòng `[deployment] … Fix: …` (review r1 m1). Xung đột với traffic thật đọc lại, tối đa 3 vòng (`conflict`); player đang bị xoá, hoặc không có
  `profile` khi phải lưu target, bị bỏ qua (`skipped`); document hỏng, upgrader ném hoặc document **mới hơn** code là `unreadable`.
  Dòng: `upgrade progress: scanned 1200; written 40; materialized guide=38; rewritten none; current 1160; unreadable 0; conflict 0; skipped 0`
  (`rewritten`: target đã lưu ở version cũ được ghi lại trong transaction của source, r3 close review n1). Id là
  split target → thêm một dòng: target chưa lưu chỉ đến từ source (`--upgrade-aggregates <source>`).
- **Khi nào là xong.** Lượt quét là một pass không thứ tự trên dữ liệu store đã ghi xuống đĩa (Couchbase range scan đọc snapshot trên
  đĩa của mỗi vbucket): document ghi ngay trước hoặc trong lượt có thể không có trong lượt đó, và instance còn chạy code cũ vẫn ghi
  document cũ. Vì vậy upgrade chỉ in `upgrade: complete: …` sau một lượt **không ghi gì**; còn ghi thì in `upgrade: not complete: …` —
  chạy lại. Lượt xác nhận (và census dùng làm cổng gỡ upgrader hay `SplitFrom`, consumer guide §20) bắt đầu sau khi **mọi** instance
  chạy code mới **và** store đã ghi xuống đĩa mọi thay đổi trước đó: Couchbase — hàng đợi ghi đĩa (disk write queue) của bucket về 0 trên
  UI/REST, hoặc chờ vài phút sau khi instance code cũ cuối cùng dừng; local File/in-memory ghi ngay.
- Chạy lại luôn an toàn (idempotent, mỗi document quyết định theo chính transaction của nó); Ctrl+C hoặc SIGTERM dừng giữa hai
  document, exit 6. Exit code ở bảng mục 6: script chạy lại khi exit 3 (lượt còn ghi), dừng ở 0 (xong) hoặc mã khác (đọc dòng lỗi).
- Tín hiệu thứ hai (Ctrl+C hoặc SIGTERM lần nữa) **không** ép thoát: process vẫn chờ transaction của document đang chạy kết thúc. Grace
  period của Kubernetes (`terminationGracePeriodSeconds`) phải dài hơn một transaction expiration (`GameServer:Transactions:ExpirationSeconds`,
  mặc định 10 s) cộng thời gian dispose host; ngắn hơn thì SIGKILL cắt giữa transaction (Couchbase dọn transaction dở, lượt sau làm lại
  document đó) và không có dòng `interrupted` hay exit 6 (026 review r2 m3).
- Switch viết sai (`--aggregate-census=…`, `-…`, `/…`), hai lần, ghép với nhau hoặc với `--provision` / `--export-wire-contract` /
  `--check-config`, `--upgrade-aggregates` không có id → exit 1 một dòng `[aggregates] …`.

## 7. Analytics (slice 012)

Host mẫu ghi file analytics JSONL (login, payment, và từ slice 019 ledger của economy) bằng `gameServer.AddAnalyticsFiles()`. Hợp đồng record: PCR platform mục 18;
hướng dẫn cho data team: `docs/guides/analytics.md`.

### 7.1 Cấu hình theo flavor

| Flavor | `GameServer:Analytics:Enabled` | `GameServer:Analytics:TimeZone` | Thư mục (`GameServer:Analytics:Directory`, mặc định `analytics` dưới content root) |
| --- | --- | --- | --- |
| `Local` | `true` | `Asia/Ho_Chi_Minh` | `samples/SampleHost/analytics` (git bỏ qua) |
| `Dev` | `true` | `Asia/Ho_Chi_Minh` | `analytics` dưới content root |
| `Beta`, `Uat`, `Live` | `true` | `Asia/Ho_Chi_Minh` | `analytics` dưới content root = **trong filesystem của container**: đặt lúc deploy vào volume bền (mục 7.2) |

Key còn lại (mặc định thường đủ): `GameServer:Analytics:QueueCapacity` (10 000), `GameServer:Analytics:DeliveryTimeoutMs`
(500), `GameServer:Analytics:ResumeTrackerCapacity` (200 000), `GameServer:Analytics:LowDiskBytes` (1 GiB),
`GameServer:Analytics:ErrorWindowSeconds` (300), `GameServer:Analytics:RetainLocalDays` (không đặt = server không xoá file; đặt = xoá file cũ của mọi instance của game trong thư mục, slice 025; bỏ qua với một Error khi thư mục có marker `.{gameId}.{environmentId}.deployment` của deployment khác).
Biến môi trường: `GAMESERVER_ANALYTICS_<KEY>` (tên key viết hoa). Không key nào là secret.

### 7.2 Checklist deploy

- **Múi giờ**: `GameServer:Analytics:TimeZone` (tên IANA, ví dụ `Asia/Ho_Chi_Minh`) bắt buộc ở beta/uat/live; tên lạ hoặc id
  Windows (`SE Asia Standard Time`) → exit 1 nêu key và cách sửa.
- **Dữ liệu múi giờ trong image** ([VERIFY] V2, kiểm 2026-10-31 bằng Docker): `mcr.microsoft.com/dotnet/aspnet:10.0` (Ubuntu
  24.04 từ .NET 10, không còn Debian) có `tzdata` → được. `aspnet:10.0-alpine` và `aspnet:10.0-noble-chiseled` **không có**
  dữ liệu múi giờ (mọi tên trừ `UTC` báo không tìm thấy → exit 1); dùng `aspnet:10.0-noble-chiseled-extra` hoặc cài `tzdata`.
  Không chạy `InvariantGlobalization` trên Windows.
- **Sink bắt buộc**: `GameServer:Analytics:Enabled=true` mà host không đăng ký sink nào (không gọi `AddAnalyticsFiles()`) →
  beta/uat/live exit 1 với thông báo nêu cách sửa (`AddAnalyticsFiles()` hoặc `GameServer:Analytics:Enabled=false`). Host có
  module economy (slice 019): `Enabled=false` cũng không được ngoài Development/Test — ledger chỉ còn ở analytics, startup fail
  với dòng `[economy] the ledger is written to analytics, which is not active …`.
- **Volume**: thư mục analytics trên persistent volume riêng mỗi pod, hoặc shipper (Vector, Fluent Bit, Filebeat) trễ ≤ 60 s
  theo chính sách LOG-03. Chỉ volume local/block: lock một-writer không đáng tin trên NFS/SMB. Shipper coi file của ngày UTC
  trước là hoàn chỉnh, có thể tail file hôm nay, phải bỏ qua dòng không parse được. `Directory` mặc định (`analytics`, tương
  đối) nằm **trong filesystem của container** và mất khi container bị thay: mount volume bền rồi trỏ thư mục vào đó lúc deploy,
  ví dụ `GAMESERVER_ANALYTICS_DIRECTORY=/var/lib/gameserver/analytics` + `volumeMounts.mountPath: /var/lib/gameserver/analytics`.
  Flavor mẫu cố ý không đặt đường dẫn tuyệt đối (giống thư mục log `Observability:Logging:Directory`): đường mount thuộc
  manifest deploy.
- **Instance id**: hai process dùng chung thư mục phải có `Observability:InstanceId` khác nhau (mặc định `HOSTNAME` → tên máy);
  trùng → process thứ hai exit 1 nêu `Observability:InstanceId`. Kubernetes **Deployment**: `HOSTNAME` = tên pod, đổi mỗi lần
  restart → mỗi lần một bộ file mới. `GameServer:Analytics:RetainLocalDays` (slice 025) dọn file cũ của **mọi** instance của
  game trong thư mục, nên file của pod cũ trên volume dùng lại cũng được dọn; một thư mục analytics cho mỗi deployment (beta và
  uat, hay game `x` và `x-y`, không dùng chung: marker `.{gameId}.{environmentId}.deployment` của deployment khác làm retention dừng,
  một Error mỗi lượt). Vẫn nên dùng **StatefulSet** (tên pod ổn định, volume theo pod) hoặc đặt
  `Observability:InstanceId` rõ ràng, ổn định cho mỗi volume, để số file không tăng theo số lần restart.
- **Đĩa treo**: sink ghi file đồng bộ, không theo cancellation; I/O bị treo chặn dispatcher và ngân sách drain lúc dừng
  (`GameServer:Hosting:ShutdownTimeoutSeconds`) **không giới hạn** được trường hợp này — process dừng khi orchestrator kill
  (`terminationGracePeriodSeconds`). Payment vẫn an toàn (receipt chờ sweeper của instance khác); login trong hàng đợi mất.
- **`Enabled` giống nhau trên mọi instance** của một deployment (instance tắt ack entry payment do instance bật commit mà
  không ghi record).
- **Dung lượng**: ≈ 0,4 GB mỗi triệu login mỗi ngày (chưa nén); payment không đáng kể; `ledger` (slice 019) một record mỗi thay
  đổi resource (~400–500 byte mỗi dòng, chưa nén) — ước theo số lệnh có grant/debit mỗi ngày.
- **Xoá tài khoản**: file analytics nằm ngoài purge (slice 019 FR-015). Giữ file trên volume của server ngắn nhất có thể
  (`GameServer:Analytics:RetainLocalDays` sau khi shipper đã đẩy) và xử lý yêu cầu xoá ở kho dữ liệu: `docs/guides/analytics.md`
  mục 8. Readiness `analytics` Degraded khi còn
  dưới `GameServer:Analytics:LowDiskBytes`.
- **Metric cần cảnh báo**: `analytics_sink_errors_total` > 0, `analytics_events_dropped_total{event="login"}` kéo dài > 5 phút,
  `analytics_delivery_failures_total` kéo dài, `analytics_queue_entries` > 50 % capacity, `outbox_dead_letter_total` > 0.
- `--provision` không cần setting analytics, không tạo thư mục, lock hay file.
- Image tham chiếu, volume, probe và bước `--check-config` trong pipeline: `docs/guides/container.md` (slice 021).

### 7.3 Rolling deploy, rollback, dead letter

- **Rolling deploy** (từ build trước 012): an toàn. Receipt mới mang entry outbox kind `analytics`; instance cũ quét phải
  receipt đó ghi "No outbox consumer for kind analytics", tính một attempt và backoff; instance mới giao.
- **Rollback toàn bộ về build trước 012**: receipt còn chờ lúc đó (relay inline vừa lỗi) bị build cũ thử lại và **dead-letter sau
  `GameServer:Outbox:MaxRelayAttempts` (10, ≈ 3 h)**. Sau khi roll-forward, re-drive (dưới). Receipt đã relay không bị ảnh hưởng.
- **Receipt dead-letter (mọi nguyên nhân)**: record payment thiếu cho tới khi re-drive. Chưa có công cụ (endpoint GM/ops hoãn
  sang slice ops-readiness); re-drive thủ công trên Couchbase (đã chạy thử trong integration test, 2026-10-31):

  ```sql
  UPDATE `<bucket>`.`g_<gameId>`.`receipts` r
  SET r.outboxDeadLetter = false, r.outboxAttempts = 0
  UNSET r.outboxNextAttemptAtUtc
  WHERE r.outboxPending = true AND r.outboxDeadLetter = true
    AND ANY e IN r.outbox SATISFIES e.kind IN ["analytics", "ledger"] END;
  ```

  Câu `UPDATE` này là cơ chế re-drive cho **mọi** dead letter của outbox, không riêng analytics (framework không có chế độ re-drive
  riêng): với dead letter của kind khác (consumer của game), đổi danh sách kind trong dòng `ANY … END`, hoặc bỏ dòng đó để re-drive
  tất cả sau khi đã sửa nguyên nhân. Đặt `outboxDeadLetter = false` đưa receipt trở lại index `ix_receipts_outbox_due` của sweeper
  (dead letter không nằm trong index đó, mục 5.5).

  `ledger`: entry của receipt `v0.7.0` (projection ledger cũ). Dead letter `v0.7.0` chỉ có entry `ledger` (collection `ledger`
  lỗi lúc đó) cũng được re-drive: từ slice 019 consumer tương thích `LegacyLedgerOutboxConsumer` giao chúng thành event
  analytics `ledger` (PCR economy).

  Sweeper sau đó relay chúng; projection insert-if-absent và bản sao analytics (payment, ledger) bị dedupe ở downstream theo
  `eventId`. Câu lệnh chỉ chạm các field bookkeeping mà relay tự cập nhật ngoài transaction, và chỉ trên receipt dead-letter
  (không command nào ghi chúng nữa). Từ slice 019 relay thành công còn bỏ outbox và đặt expiry của receipt
  (`ReceiptRetentionHours` sau commit; receipt re-drive muộn nhận expiry tối thiểu 1 s): dead letter là receipt duy nhất không
  bao giờ tự hết hạn. Receipt `v0.7.0` đã relay trước khi nâng cấp không có expiry: câu lệnh tuỳ chọn ở release note 019.

### 7.4 Chạy local

Flavor `Local` ghi vào `samples/SampleHost/analytics/` (git bỏ qua). Instance id = tên máy, nên hai host local dùng chung thư
mục cần `--Observability:InstanceId=...` khác nhau. Test chạy host mẫu (`WebApplicationFactory<Program>`) đặt thư mục tạm riêng.

## 8. Request log và console (slice 013)

Framework ghi **một event mỗi HTTP request** (category `GameServer.Requests`, trừ `/health/live`, `/health/ready`): method, route
template, profile, operation, actor, request id, trace id, status, result code (code client nhận được), replayed, not-modified,
aborted, thời gian. Không bao giờ có body, query string, giá trị header, cookie, token, password hay IP. Hợp đồng đầy đủ (thuộc
tính, level, outcome feature cho middleware của game): `docs/pcr/platform.md` mục 13.

### 8.1 Cấu hình theo flavor

| Flavor | Request event (`GameServer:RequestLog:Enabled`) | Console (`Observability:Logging:Console:Enabled`) |
| --- | --- | --- |
| `Local`, `Dev` (Development) | bật — key không đặt, theo deployment environment | `true` trong file flavor của host mẫu |
| test host (Development/Test) | bật (test logger bắt event) | tắt (`LocalFlavorFactory` ép `false`) |
| `Beta`, `Uat` (Staging) | **tắt** — key không đặt; đặt `true` để bật (một Warning khi start, kèm ước lượng dung lượng) | không đặt (tắt) |
| `Live` (Production) | **tắt** — cùng switch | không đặt (tắt) |

Key khác:

- `GameServer:RequestLog:ExcludedPaths` — mảng path không ghi, ngoài hai health probe (prefix theo segment, không phân biệt hoa
  thường; tối đa 50 mục, mỗi mục bắt đầu bằng `/`, ≤ 200 ký tự, không `?`). Biến môi trường: `GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0`.
- `Observability:Logging:LevelOverrides:GameServer.Requests` — level theo deployment: `Warning` = chỉ 4xx/5xx/abort (request
  thành công và business reject ở HTTP 200 là Information), `Fatal` = coi như tắt.
- `Observability:Logging:Console:MinimumLevel` (`Information`) và `Observability:Logging:Console:BufferSize` (1 000): console có
  queue riêng, đầy thì bỏ event (đếm `log_dropped_total`), không bao giờ chặn request — kể cả khi cửa sổ console bị dừng
  (QuickEdit) hoặc stdout bị redirect mà không ai đọc. File log không đổi khi bật console.

Giá trị sai (path không bắt đầu bằng `/`, level sai, buffer < 1) → startup report, exit 1.

### 8.2 Dung lượng trước khi bật ở Staging/Production

~300–400 B mỗi event trong file (≈ 13–17 GB/instance/ngày ở 500 request/s, ≈ 1,3–1,7 GB ở 50 request/s, chưa nén). Giới hạn file
mặc định (`Observability:Logging:FileSizeLimitBytes` 100 MiB × `Observability:Logging:RetainedFileCountLimit` 30 ≈ 3 GiB/instance)
chỉ giữ ~4–5 giờ log vận hành ở 500 request/s. Trước khi đặt `GameServer:RequestLog:Enabled=true`: nâng hai giới hạn đó (và
dung lượng volume log), hoặc ship file log ra ngoài; cân nhắc `LevelOverrides:GameServer.Requests=Warning` để chỉ giữ lỗi.

### 8.3 Đọc console local

```text
08:15:02.123 INF POST /api/v1/counter/increment (counter.increment) player=p_7f3a9c1e2b4d req=1a2b3c4d -> 200 OK 12.4 ms
08:15:03.010 INF POST /api/v1/iap/purchase (iap.purchase) player=p_7f3a9c1e2b4d req=9f8e7d6c -> 200 ALREADY_GRANTED replayed 3.1 ms
08:15:04.500 WRN GET /api/... req=0c1d2e3f -> 404 NOT_FOUND 0.4 ms
```

`req=` là 8 ký tự đầu của `X-Request-Id` (tìm cùng request trong file log bằng `RequestId`). Game muốn hành vi riêng theo request
(metric, cảnh báo) dựng trên `HttpContext.RequestOutcome()` trong middleware đặt trước `UseGameServer` (PCR mục 13), không parse
body response.

## 9. Phiên bản đang chạy (slice 013)

Framework khai một version SemVer duy nhất (`GameServerFrameworkVersion` trong `Directory.Build.props`, bằng `version` của
package Unity `sdk/unity/com.gameserver.client/package.json`), đóng vào mọi assembly của framework: assembly và file version
`0.7.0.0`, informational version `0.7.0+{git sha}`. Version của game là `<Version>` của project host (entry assembly). Đọc ở ba
chỗ:

| Ở đâu | Nội dung |
| --- | --- |
| Dòng log khi start (Information, category `GameServer.Startup`, sau khi validation qua; không có ở `--provision`) | `Starting sample 0.7.0+9c1e… on framework 0.7.0+9c1e…: environment local (Development), instance host-1.` |
| OpenTelemetry resource | `service.version` = version game, `gameserver.framework.version` = version framework, `service.instance.id` = instance id (như tên file log) |
| GM `GET /gm/v1/ops/version` (permission `ops.read`) | `gameId`, `environmentId`, `instanceId`, `gameVersion`, `frameworkVersion` của instance trả lời; sau load balancer gọi lại để thấy instance khác (`docs/pcr/gm.md`) |

Endpoint Public và health probe (`/health/live`, `/health/ready`, `/v1/time`) không bao giờ lộ version. Trong code:
`GameServerVersion.Framework` / `FrameworkInformational`, `GameServerRuntimeInfo` (singleton, cũng là
`GameServerBuilder.Runtime`). Phát hành: annotated tag `v{GameServerFrameworkVersion}` (ví dụ `v0.7.0`); props và
`package.json` tăng cùng lúc (`VersionTests` fail nếu lệch).
