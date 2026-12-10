# Container: image tham chiếu và hợp đồng vận hành của host game

> Slice 021 (FG-038, FG-037). Tệp: `templates/container/host.Dockerfile`, `templates/container/dockerignore`.
> **[VERIFY]** Image tham chiếu **chưa từng build bằng Docker** trong repo framework (máy build không có Docker). Đã chạy ngoài
> Docker trên `samples/SampleHost`: `dotnet publish -c Release`, rồi `--check-config` cho `Dev`, `Beta`, `Uat`, `Live` (exit 0, không
> ghi file nào vào thư mục publish); đã kiểm switch lọc test `--filter-not-trait Category=RequiresGit` được chấp nhận. Game đầu
> tiên build bằng Docker ghi kết quả `docker build` / `docker run` (và cỡ image) vào trang này.
>
> **Chưa kiểm được khi không có Docker** (mỗi mục [VERIFY] cho tới khi một game ghi kết quả ở đây):
>
> | Mục | Rủi ro | Cách khác khi không đạt |
> | --- | --- | --- |
> | `docker build` / `docker run` của template | lệnh `RUN` hoặc đường dẫn sai trong Linux | sửa theo log build đầu tiên |
> | Tag `mcr.microsoft.com/dotnet/sdk:10.0.403` có trên MCR | `FROM` không tìm thấy image | `docker manifest inspect mcr.microsoft.com/dotnet/sdk:10.0.403` trước; zh-pvp thấy tag này ngày 2026-11-05 |
> | `RUN --mount=type=cache` cần **BuildKit** (Docker ≥ 23 mặc định, hoặc `DOCKER_BUILDKIT=1`, `docker buildx`) | Kaniko và builder cũ (một số cấu hình Auto DevOps) báo lỗi cú pháp `--mount` | bỏ `--mount=type=cache,…` ở hai lệnh `RUN` (restore NuGet mỗi lần build, chậm hơn nhưng đúng) và bỏ dòng `# syntax=` |
> | `dotnet test --solution … --filter-not-trait Category=RequiresGit` trong container | switch đi qua mọi project test (Microsoft.Testing.Platform) | đã kiểm trên một project ngoài Docker; nếu không qua: `--filter-not-method <tên test>` như zh-pvp |
> | `ASPNETCORE_HTTP_PORTS=8080` có sẵn trong `aspnet:10.0` | container nghe cổng khác | đặt `ENV ASPNETCORE_HTTP_PORTS=8080` trong stage `runtime` |

Trang này dành cho repo **game** (host dùng framework qua submodule `framework/`) và DevOps của game. Chi tiết từng setting:
`docs/html/03-deploy.html` (flavor, secret, Couchbase, probe, shutdown) và `docs/guides/environments-and-local-run.md` (§6.1
`--check-config`, §7.2 checklist deploy).

## 1. Dùng template

1. Chép `framework/templates/container/host.Dockerfile` ra gốc repo game thành `Dockerfile`, và
   `framework/templates/container/dockerignore` thành `.dockerignore`. Build context = **cả repo game** (solution, test của game,
   submodule `framework/`).
2. Đặt giá trị mặc định của các `ARG` (hoặc truyền `--build-arg`):

   | ARG | Ý nghĩa | Ví dụ |
   | --- | --- | --- |
   | `SDK_VERSION` | đúng `sdk.version` của `global.json` | `10.0.403` |
   | `SOLUTION` | solution của game | `ZhPvp.slnx` |
   | `HOST_PROJECT` | project host | `src/ZhPvp.Host/ZhPvp.Host.csproj` |
   | `HOST_ASSEMBLY` | tên assembly của host (`<tên>.dll` trong `/app`); khai ở **cả hai** stage | `ZhPvp.Host` |
   | `CHECK_FLAVORS` | flavor phải qua `--check-config` | `Dev Beta Uat Live` |
   | `TEST_FILTER` | test bỏ trong image (cần `.git`) | `--filter-not-trait Category=RequiresGit` |
   | `GIT_SHA` | commit, thành nhãn `org.opencontainers.image.revision` | `$(git rev-parse HEAD)` |

3. Build từ gốc repo game, submodule đúng tag:

   ```bash
   git submodule update --init
   git -C framework describe --tags --exact-match     # phải in tag game ghim — image không kiểm được (mục 2)
   docker build --build-arg GIT_SHA=$(git rev-parse HEAD) -t <game>-server:<git sha> .
   ```

**Không bao giờ** đặt file tên `Dockerfile` trong 3 cấp đầu của repo framework (test `ContainerTemplateTests`): pipeline tìm
Dockerfile kiểu `find . -maxdepth 3 -name Dockerfile` (ví dụ Auto DevOps của team zh-pvp) sẽ build nó từ checkout của game, với
context là thư mục chứa nó. Vì vậy template tên `host.Dockerfile`.

## 2. Các stage và bẫy đã đo (FG-038)

| Stage | Làm gì | Bẫy |
| --- | --- | --- |
| `build` | `mcr.microsoft.com/dotnet/sdk:${SDK_VERSION}`; `COPY . .`; `dotnet build $SOLUTION -c Release` (0 warning: `TreatWarningsAsErrors` qua `framework/build/GameServer.Consumer.props`) rồi `dotnet test --solution $SOLUTION -c Release --no-build $TEST_FILTER` | **Không có `.git`** trong context (`.dockerignore`): test hỏi git (tag submodule framework, file được track) không chạy được. Đánh dấu chúng `[Trait("Category", "RequiresGit")]` hoặc cho chúng skip khi không có `.git`; kiểm tag là việc của bước checkout trong pipeline. Test fail = không có image |
| publish | `dotnet publish $HOST_PROJECT -c Release -o /app` | **Không `--no-build`**: project framework không nằm trong solution game, nên build của solution dịch chúng ở cấu hình mặc định Debug, và publish `--no-build` sau đó lỗi `MSB3030` (đo 2026-11-05 ở zh-pvp). Publish của project tự build bản Release |
| check-config | `cd /app` rồi `dotnet $HOST_ASSEMBLY.dll --check-config` cho từng flavor của `CHECK_FLAVORS` | Content root = thư mục hiện tại, nên phải `cd /app`. Log / analytics trỏ ra `/tmp/check-config` rồi xoá, để không trạng thái nào của bước kiểm vào image (đo trên SampleHost: bước kiểm không ghi file nào) |
| `runtime` | `mcr.microsoft.com/dotnet/aspnet:10.0` (Ubuntu 24.04, có `tzdata`); `WORKDIR /app`; `COPY --from=build /app .`; `USER $APP_UID` | **User `app` = UID/GID 1654** (`APP_UID` của image .NET; `USER` dùng số để Kubernetes `runAsNonRoot` kiểm được, review m7): volume mount vào `/var/lib/gameserver` phải ghi được bởi 1654. **Cổng 8080**: `ASPNETCORE_HTTP_PORTS=8080` có sẵn trong image ([VERIFY] — chưa chạy container; zh-pvp đã kiểm bản publish với biến này nghe `http://[::]:8080`). `-alpine` / `-noble-chiseled`: không có dữ liệu múi giờ → exit 1 khi analytics bật ngoài Development/Test; `-noble-chiseled-extra` có nhưng không có shell cho `ENTRYPOINT` của template (đổi thành `["dotnet", "<Host>.dll"]`) |

Thêm:

- NuGet nằm trong cache mount của BuildKit (`id=gameserver-nuget`), không thành layer. Không có layer restore riêng từ csproj: nó
  phải chép từng csproj của framework theo đường dẫn, danh sách đổi mỗi lần bump.
- Build cần ra mạng `mcr.microsoft.com` và `api.nuget.org`.
- `.dockerignore` không bao giờ loại `framework/build/` (mọi project game import `framework/build/GameServer.Consumer.props`), `framework/src/`,
  `framework/proto/` hay file build ở gốc framework (`global.json`, `Directory.*.props`, `Directory.Build.targets`, `BannedSymbols.txt`).
  Loại `framework/samples/` (dự án Unity, `Library/` có thể nhiều GB) và `framework/gm-console/` (`node_modules`).
- Không có secret, certificate, flavor hay công tắc dev trong image: mọi thứ đặt lúc chạy (mục 4).
- Dòng log khởi động không có commit (không `.git` lúc build): đối chiếu bản đang chạy bằng tag image / nhãn `revision`.
- `COPY --from=build /app .` chép **mọi** file publish. Loại flavor của máy dev trong project host (bước bắt buộc của template):
  `<Content Update="appsettings.Local.json" CopyToPublishDirectory="Never" />` — khi đó `ASPNETCORE_ENVIRONMENT=Local` không khởi
  động được trong image. Mọi file flavor còn lại (kể cả `appsettings.Dev.json`) nằm trong image và **không được chứa secret thật**:
  mật khẩu staff seed GM của Dev, connection string, khoá… đặt bằng biến môi trường từ secret store lúc chạy (file chỉ giữ giá trị
  giả hoặc trống).

## 3. Bước `--check-config` (FG-037)

Một image, một binary, ba chế độ (đối số sau tên image tới thẳng host, `ENTRYPOINT` dùng `exec` nên `dotnet` là PID 1):

```bash
docker run --rm <image>                                  # phục vụ (flavor theo ASPNETCORE_ENVIRONMENT)
docker run --rm -e ASPNETCORE_ENVIRONMENT=Live <image> --check-config
docker run --rm -e ASPNETCORE_ENVIRONMENT=Live -v /srv/config-candidate:/mnt/config:ro <image> --check-config /mnt/config
docker run --rm -e ASPNETCORE_ENVIRONMENT=Live -e COUCHBASE_CONNECTIONSTRING=… -e COUCHBASE_USERNAME=… \
  -e COUCHBASE_PASSWORD=… <image> --provision
```

- Trong `docker build`: stage build đã chạy `--check-config` cho mọi flavor của `CHECK_FLAVORS`; config sai luật thì **không có
  image**.
- Trong pipeline, trước khi thay container: chạy lại image đích với flavor đích (không cần store, secret hay cổng; exit 0/1). Config
  mount riêng (thư mục chứa `base/` và `env/`): truyền đường dẫn sau switch.
- Kiểm gì / không kiểm gì, định dạng lỗi: `docs/guides/environments-and-local-run.md` §6.1. Exit 1 in
  `Game server startup validation failed:` và mỗi lỗi một dòng ` - …` trên stderr.

## 4. Biến môi trường theo flavor

Một image chạy mọi môi trường; môi trường = `ASPNETCORE_ENVIRONMENT` lúc chạy (đúng hoa thường: trên Linux
`appsettings.{Flavor}.json` phân biệt hoa thường). Tên biến = key cấu hình viết HOA, `:` → `_`
(quy tắc, tên cũ và service links của Kubernetes: `docs/guides/environments-and-local-run.md` §2.1). Danh sách đầy đủ theo flavor:
`docs/html/03-deploy.html` §3.4; chạy container một lần với flavor đích mà không đặt gì để thấy mọi biến còn thiếu (exit 1, không in
giá trị).

| Biến | Dev | Beta / Uat (Staging) | Live (Production) |
| --- | --- | --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Dev` | `Beta` / `Uat` | `Live` |
| `COUCHBASE_CONNECTIONSTRING`, `COUCHBASE_USERNAME`, `COUCHBASE_PASSWORD` | bắt buộc (file `Dev` ghi `couchbase://localhost`) | bắt buộc | bắt buộc, `couchbases://…` |
| `DATAPROTECTION_MASTERKEY` | khuyến nghị | bắt buộc | bắt buộc |
| `GM_OIDC_AUTHORITY`, `GM_OIDC_CLIENTID`, `GM_OIDC_CLIENTSECRET` | tuỳ chọn | bắt buộc | bắt buộc |
| `IDENTITY_GUESTPEPPER`, `IAP_*` | theo `03-deploy.html` §3.4 | bắt buộc | bắt buộc |
| service account Google (một trong ba): `IAP_GOOGLE_SERVICEACCOUNTJSON` (file key JSON hoặc base64; hoặc alias host khai báo), `IAP_GOOGLE_SERVICEACCOUNTJSONFILE` (đường dẫn file mount từ Secret), cặp `IAP_GOOGLE_SERVICEACCOUNTEMAIL` + `IAP_GOOGLE_SERVICEACCOUNTPRIVATEKEYPEM` | khi dùng verifier thật | bắt buộc, đúng một cách | bắt buộc, đúng một cách |
| `GAMESERVER_STAGING_ALLOWCHEATMODULE` | — (Dev đã có cheat) | `true` chỉ khi QA cần cheat: **mọi** player gọi được lệnh Dev, mỗi lệnh ghi record `dev_command`; test auth và staff seed vẫn tắt | **không đặt** (`true` → exit 1) |
| `GAMESERVER_HOSTING_FORWARDEDHEADERS_ENABLED` + `GAMESERVER_HOSTING_FORWARDEDHEADERS_KNOWNNETWORKS_0` / `GAMESERVER_HOSTING_FORWARDEDHEADERS_KNOWNPROXIES_0` | bắt buộc sau proxy | bắt buộc | bắt buộc |
| `OBSERVABILITY_INSTANCEID` | khi nhiều instance dùng chung volume (mục 5) | như Dev | như Dev |
| `OBSERVABILITY_LOGGING_DIRECTORY`, `GAMESERVER_ANALYTICS_DIRECTORY` | image đặt `/var/lib/gameserver/logs`, `/var/lib/gameserver/analytics` | như Dev | như Dev |

**Image mới ghi đè tên cũ của hai biến thư mục.** Image build từ template hiện tại đặt sẵn `OBSERVABILITY_LOGGING_DIRECTORY` và
`GAMESERVER_ANALYTICS_DIRECTORY` (template trước đặt tên cũ, hai dấu gạch dưới, của `Observability:Logging:Directory` và
`GameServer:Analytics:Directory`).
Manifest còn đặt một trong hai **tên cũ** thì giá trị đó **bị bỏ qua**: tên mới trong image thắng, host ghi log / analytics vào thư
mục của image cho tới khi manifest đổi sang tên mới. Host báo lúc khởi động
(`… is IGNORED: OBSERVABILITY_LOGGING_DIRECTORY is set too and wins, and the two variables hold different values`); đổi tên hai
biến này trong manifest cùng lúc với việc build lại image.

Secret chỉ qua secret store của DevOps (Kubernetes Secret, `--env-file` ngoài repo), không bao giờ trong file, manifest commit hay
log. Ngoài Development/Test, secret nằm trong file appsettings → exit 1 (OPS-08).

## 5. Volume

- `/var/lib/gameserver/logs` và `/var/lib/gameserver/analytics`: mount volume **bền, local/block** (không NFS/SMB: lock một-writer
  của analytics không tin được), ghi được bởi UID 1654 (`securityContext.fsGroup: 1654` hoặc `chown 1654`). Không mount thì
  dữ liệu nằm trong filesystem của container và mất khi container bị thay.
- Mỗi instance một bộ file theo `Observability:InstanceId` (mặc định `HOSTNAME`). Kubernetes: dùng **StatefulSet** (tên pod ổn
  định, volume theo pod) hoặc đặt `OBSERVABILITY_INSTANCEID` ổn định cho mỗi volume; hai process trùng instance id trên một thư mục
  → process thứ hai exit 1.
- Shipper (Vector, Fluent Bit, Filebeat) đọc từ volume, trễ ≤ 60 s (LOG-03). Dung lượng và retention: `03-deploy.html` §8.
- Key ring Data Protection nằm trong Couchbase: không cần volume cho nó.

## 6. Job provisioning

Trước lần rollout đầu của một môi trường và mỗi lần framework/game thêm collection hay index: chạy **cùng image** với
`--provision` bằng identity quản trị Couchbase (không phải identity runtime), ví dụ Kubernetes `Job` (`restartPolicy: Never`,
`backoffLimit: 0`):

| Exit | Nghĩa | Pipeline |
| --- | --- | --- |
| 0 | mọi collection / index đã có | tiếp tục rollout |
| 1 | cấu hình sai (flavor, setting Couchbase, secret trong file, switch sai) | dừng, sửa cấu hình |
| 2 | provisioning lỗi / quá `Couchbase:ProvisioningTimeoutSeconds` | chạy lại (idempotent) hoặc tăng timeout |

Không cần SSO GM, IAP, pepper, master key hay setting analytics; không nạp game config. Chi tiết và output: `03-deploy.html` §5.5.

## 7. Probe, cổng, shutdown

| Mục | Giá trị |
| --- | --- |
| Cổng | HTTP 8080 trong mạng nội bộ; TLS kết thúc ở ingress/proxy; forwarded headers bắt buộc (mục 4) |
| Liveness | `GET /health/live` (không check nào; không restart khi DB chết) |
| Readiness | `GET /health/ready`: 200 khi Healthy hoặc Degraded, 503 khi Unhealthy (store không trả lời, đang shutdown) |
| Startup | không cần probe riêng: host chỉ mở cổng sau validation, kiểm schema Couchbase, lock analytics và nạp key ring, nên `/health/live` trả 200 là đã qua khởi động (suy luận, `03-deploy.html` §7.1); `initialDelaySeconds` nhỏ + `failureThreshold` đủ cho thời gian khởi động đo được |
| Grace | `terminationGracePeriodSeconds` ≥ `GameServer:Hosting:ShutdownTimeoutSeconds` + 10 s = **≥ 35 s** mặc định (drain `DrainDelaySeconds` 5 s, rồi tới 25 s cho request đang chạy). Tăng timeout thì tăng grace theo. Không cần `preStop` sleep: readiness trả 503 ngay khi nhận SIGTERM |

Khung manifest (chỉ có tên, không có giá trị thật; [VERIFY] chưa áp dụng lên cluster):

```yaml
apiVersion: apps/v1
kind: StatefulSet
spec:
  template:
    spec:
      terminationGracePeriodSeconds: 40
      securityContext: { fsGroup: 1654 }
      containers:
        - name: server
          image: <registry>/<game>-server:<git sha>
          env:
            - { name: ASPNETCORE_ENVIRONMENT, value: Live }
          envFrom:
            - secretRef: { name: <game>-server-live }
          ports: [{ containerPort: 8080 }]
          livenessProbe: { httpGet: { path: /health/live, port: 8080 } }
          readinessProbe: { httpGet: { path: /health/ready, port: 8080 } }
          volumeMounts:
            - { name: data, mountPath: /var/lib/gameserver }
  volumeClaimTemplates:
    - metadata: { name: data }
      spec: { accessModes: [ReadWriteOnce], resources: { requests: { storage: 20Gi } } }
```

## 8. Cỡ image

- Bản publish framework-dependent của `samples/SampleHost` (6 module + cheat, `config/`): **13 MB** (đo 2026-12-03 trên Windows,
  gồm `.pdb`; host game cùng cỡ cộng assembly và config của game).
- Phần lớn image là `aspnet:10.0` (runtime .NET + ASP.NET Core trên Ubuntu 24.04) — [VERIFY] ghi số `docker image ls` của lần build
  đầu. Chiseled nhỏ hơn nhưng mất shell và (bản thường) dữ liệu múi giờ (mục 2).
- Stage `build` không vào image runtime; cache registry kiểu `mode=max` (nếu pipeline dùng) chứa cả layer của stage build, tức
  source: ai đọc được registry là đọc được source.

## 9. Checklist khi bump framework

- `SDK_VERSION` = `sdk.version` của `framework/global.json` (và `global.json` của game, kiểm bằng `RepositoryChecks.GlobalJsonMatches`).
- Diff `framework/templates/container/` của tag cũ và tag mới; mang thay đổi vào `Dockerfile` / `.dockerignore` của game.
- Ghi kết quả `docker build` / `docker run` / `--check-config` đầu tiên (và mọi mục [VERIFY] ở trên đã kiểm) vào trang này qua
  framework.
