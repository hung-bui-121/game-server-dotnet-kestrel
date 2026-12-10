# Viết module cho Game Server Framework

> Đúng với framework v0.7.0 (phát hành 2026-11-04) + nhánh `017-gm-api-contract` (phát hành v0.8.0).

Hướng dẫn này dùng `modules/Sample.Counter` làm ví dụ đầy đủ. Template rỗng ở `templates/module/`. Module viết trong repo
game (framework là submodule): xem thêm [consumer-guide.md](consumer-guide.md).

## 1. Hai project

| Project | Chứa | Tham chiếu |
| --- | --- | --- |
| `MyModule` | state aggregate, command/result (domain), handler, policy, error codes, `ModuleDescriptor` | chỉ `GameServer.Core` |
| `MyModule.Adapters` | `IGameModule` + `IPlayerApiModule`/`IGmApiModule`, `.proto`, mapping wire ↔ domain, wire mapper, service implementation, startup check (`IStartupCheck`) | module + `GameServer.Platform.Web` |

Arch test chặn project nghiệp vụ tham chiếu HTTP, Couchbase, Protobuf hoặc `GameServer.Platform` (ARC-01). Vì vậy startup
check nằm ở project `.Adapters`: `IStartupCheck`, `StartupCheckResult` và `GameConfigStatus` ở `GameServer.Platform`. Khai báo
file, luật và catalog (`ConfigFiles`, `ConfigCatalogs`, `ConfigJson`) ở `GameServer.Core`, nên nằm ở project nghiệp vụ.

## 2. Aggregate

```csharp
public sealed record MyState { public long Points { get; init; } }

public static PlayerAggregateDescriptor<MyState> Descriptor { get; } =
    new("mything", schemaVersion: 1, clientVisible: true, createDefault: () => new MyState());
```

- Id `[a-z][a-z0-9_]{1,31}`, lưu ở collection `pa_mything`, key = `playerId`.
- Tăng `schemaVersion` thì thêm một `IAggregateUpgrader` cho mỗi bước (`DelegateAggregateUpgrader`). Slice 026: command chạm
  document cũ ghi lại nó ở version code dù handler không đổi state (write-back, `GameServer:Aggregates:WriteBackUpgrades`, mặc định
  bật, không bao giờ đổi kết quả command); `--aggregate-census` / `--upgrade-aggregates` đếm và nâng phần còn lại (consumer guide §20,
  PCR platform mục 6).
- Tách một phần sang aggregate mới (slice 026, FG-062): source bump version với upgrader bỏ phần đó; target khai
  `SplitFrom = new AggregateSplit("source", sourceSchemaVersion: n, initialState: s => …)` (`initialState` thuần, nhận state source
  tại version n, null = mặc định). Khi target chưa có document, mọi reader và command thấy state split ở rev 0; command của target
  không cần chạm/đọc source. Không chuỗi split, không split `profile`. Gỡ `SplitFrom` chỉ khi census không còn source ở version ≤ n
  và không còn entry `splits` (luật gỡ, consumer guide §20.2); gỡ sớm thì mọi lần ghi source còn mang entry thất bại `split_failed`
  (không mất entry). Bản đầu khai split deploy bằng recreate hoặc blue/green, không rolling, không rollback về code trước split
  (luật deploy của split, PCR platform mục 6).
- `ICommandContext.Presence(id)` → `AggregatePresence(Exists, Rev, FromSplit)` cho aggregate trong Touches/Reads (trạng thái trước
  các `Set` của lần chạy); context không hỗ trợ ném `NotSupportedException`.
- Client-visible thì adapter phải đăng ký wire mapper **kèm kiểu message** (mục 5.2):
  `services.AddAggregateWireMapper<MyState, Wire.MyState>("mything", s => new Wire.MyState { ... })`.
- Document lưu là `{schemaVersion, rev, updatedAtUtc, state}` (slice 019: không còn game/env/player/aggregate id, không
  `createdAtUtc`). State dạng compact (tuỳ chọn, slice 019): `new(...) { StateFormat = StateFormat.Compact }` bỏ member bằng
  default của kiểu và lưu `DateTimeOffset` thành Unix ms. Chỉ bật khi `StorageConformance.Check<MyState>().ThrowIfFailed()`
  qua trong test của module (member có initializer khác default, ví dụ `= 1`, đọc lại sai; member `required` bị startup từ
  chối). Startup chạy cùng round trip; state có member kiểu check không tự tạo được giá trị mẫu thì đặt
  `CompactSample = () => new MyState { /* mọi member có giá trị */ }` trên descriptor (review r2 m2). Chi tiết: PCR platform mục 25.

## 3. Command

```csharp
public static CommandDescriptor Descriptor { get; } = new("mything.earn", touches: ["mything"], reads: ["profile"]);

public sealed class EarnHandler(IMyPolicy policy) : ICommandHandler<EarnCommand, EarnResult>
{
    public ValueTask<CommandOutcome<EarnResult>> HandleAsync(EarnCommand request, ICommandContext ctx)
    {
        var state = ctx.Get<MyState>("mything");
        if (!policy.Allows(request)) return ValueTask.FromResult(CommandOutcome<EarnResult>.Reject(MyErrors.NotAllowed));
        ctx.Set("mything", state with { Points = state.Points + request.Amount });
        ctx.AddOutbox("mything_log", new { request.Amount });
        return ValueTask.FromResult(CommandOutcome<EarnResult>.Ok(new EarnResult(state.Points + request.Amount)));
    }
}
```

Luật của handler: chỉ dùng `ICommandContext`; không gọi HTTP/DB; có thể chạy lại nhiều lần; chỉ `Set` aggregate
trong `Touches`; dùng `ctx.Now` (không `DateTime.UtcNow`, `DateTime.Today`, `TimeZoneInfo.Local` — analyzer chặn); hiệu
ứng "một lần" dùng `ctx.TryClaimAsync(collection, key)` (collection đó phải khai trong `Collections` kèm `Deletion`, xem
mục 4). Reject → không ghi gì, không receipt. `CommandOutcome.Commit(result, code)` commit và trả `code`: `code` phải có
trong catalog (mã core hoặc `ErrorCodeSet` của một module đã `AddModule`, đúng instance đã khai), HTTP 200; nếu không,
command trả `INTERNAL` và không commit gì (receipt lưu code theo tên). Mã HTTP ≠ 200 thì dùng `Reject`. `AGGREGATE_TOO_LARGE` và
`COMMAND_OUTPUT_TOO_LARGE` cũng không commit được (client đọc chúng là "không commit gì"; slice 022 review r1 m8).
Result (đã encode) lớn hơn `GameServer:Commands:ResultCompactMaxBytes` hoặc receipt lớn hơn
`GameServer:Commands:ReceiptMaxBytes` → runner từ chối bằng `COMMAND_OUTPUT_TOO_LARGE` (HTTP 200, `details` `part`/`bytes`/`limit`),
không commit gì (slice 016, FG-016; giới hạn và chi phí: PCR platform §22). Kiểm trong unit test bằng
`CheckCommit(outcome, encodeResult)` (mục 8).

**Command có scope theo request (slice 024, FG-057).** `Touches`/`Reads` của descriptor là **bound**: mọi aggregate một request
*có thể* cần. Khi phần cần thật sự chỉ biết từ request và config (một gói chỉ có tiền tệ không cần đọc `inventory`), thêm một
`ICommandScopeResolver<TRequest>` thuần và đăng ký `.ScopedBy<T>()`; runner chỉ đọc, kiểm và commit scope đó:

```csharp
public static CommandDescriptor Bound { get; } = new("mything.open_pack", touches: ["wallet", "inventory", "mything"], reads: ["profile"]);

public sealed class OpenPackScope : ICommandScopeResolver<OpenPackCommand>
{
    // Chỉ request và config: không store, đồng hồ, ngẫu nhiên. Gọi một lần mỗi lần thực thi, không bao giờ khi replay.
    public CommandScope Resolve(OpenPackCommand request, IGameConfig config) =>
        PackRules.HasItems(config, request.PackId)
            ? new CommandScope(Touches: ["wallet", "inventory", "mything"], Reads: [])
            : new CommandScope(Touches: ["wallet", "mything"], Reads: []);
}

Command.Define<OpenPackCommand, OpenPackResult>(Bound).HandledBy<OpenPackHandler>().ScopedBy<OpenPackScope>()
```

Scope phải nằm trong bound (Touches 1..4 thuộc Touches của bound; Reads thuộc Touches ∪ Reads của bound, không trùng Touches); sai →
500 `INTERNAL` trước khi đọc gì, một dòng Error `… is outside its declared bound … Fix: …`. Handler `Get`/`Set` ngoài scope → DAT-11 /
DAT-09 (message nêu scope và bound). Resolver không thấy state của player: scope phụ thuộc state thì giữ bound (PCR platform §2).
Constructor của resolver theo luật query handler (startup từ chối store, runner, writer, provider).

### 3.1 Query chỉ đọc (slice 020 — FG-048)

Thao tác chỉ xem (hồ sơ người chơi khác, bảng thông tin) là **query**, không phải command: không transaction, không receipt,
không outbox, không ghi.

```csharp
public static QueryDescriptor Descriptor { get; } =
    new("mything.card", reads: ["profile", "mything"], target: QueryTarget.AnyPlayer);

public sealed class CardHandler : IQueryHandler<CardQuery, CardResult>
{
    public async ValueTask<QueryOutcome<CardResult>> HandleAsync(IQueryContext ctx, CardQuery request, CancellationToken ct)
    {
        var profile = await ctx.ReadAsync<ProfileState>(request.PlayerId, "profile", ct);
        var state = await ctx.ReadAsync<MyState>(request.PlayerId, "mything", ct);
        if (!profile.IsAvailable || !state.IsAvailable) return QueryOutcome<CardResult>.Reject(MyErrors.PlayerUnavailable);
        return QueryOutcome<CardResult>.Ok(new CardResult(profile.State.DisplayName, state.State.Points));
    }
}
```

Luật: tên query chung không gian tên với command (`mything.card` không được trùng command nào); `Reads` 1..8 aggregate đã
đăng ký; `QueryTarget.Self` (mặc định) chỉ đọc caller (kể cả aggregate server-only), `AnyPlayer` đọc người khác nhưng mọi
aggregate trong `Reads` phải client-visible (sai → startup fail). Đọc ngoài `Reads` hay đọc người khác với `Self` → `INTERNAL`.
Một request của query `AnyPlayer` đọc (hoặc hỏi trạng thái) tối đa `maxOtherPlayers` người chơi khác phân biệt — mặc định 20, khai
trên descriptor tới 100: `new("mything.board", reads: [...], target: QueryTarget.AnyPlayer, maxOtherPlayers: 50)`; vượt → client
nhận `BAD_REQUEST` (caller và id sai dạng không tính; ngoài 1..100 → startup fail). Lần đọc store hết giờ trả `REQUEST_TIMEOUT`
(503, retryable): đừng bắt trong handler.
Người chơi không tồn tại, id sai dạng, đang chờ xoá hay đã purge đều là `Unavailable` (một giá trị, không lộ có tồn tại hay
không): trả mã của game. **Không bao giờ** trả `SESSION_REPLACED`/`ACCOUNT_DELETED`/`ACCOUNT_SUSPENDED`/`SWITCH_ACCOUNT`
(SDK xoá phiên hay khoá tài khoản của caller) hay `MAINTENANCE`/`UPDATE_REQUIRED` (sự kiện toàn app), kể cả từ `toDomain`, và không
reject với `OK`: framework đổi thành `INTERNAL`. State của người chơi khác đến **không có** các member mà wire mapper khai `Hidden`
(về giá trị mặc định; member hidden `required` hay không có default → startup fail). Constructor của handler không được nhận
store, `PlayerSnapshotReader`, writer, runner hay `IServiceProvider` (startup fail): đọc qua `IQueryContext`. Đăng ký `Queries = [Query.Define<CardQuery, CardResult>(CardHandler.Descriptor).HandledBy<CardHandler>()]`
trong descriptor (mục 4). Chi tiết: consumer guide §16, PCR platform §26.

### 3.2 Command đổi player khác (slice 028 — FG-047)

Một command có thể đọc và ghi aggregate của **một** player thứ hai (counterparty) trong cùng transaction, chuyển claim giữa hai
player và ghi outbox / analytics cho player kia. Ví dụ thật: `identity.take_over_link` (`src/GameServer.Modules.Identity/LinkTakeOverHandler.cs`).

```csharp
public static CommandDescriptor Descriptor { get; } = new(
    "identity.take_over_link",
    touches: [IdentityAggregates.Profile],
    maxClaimMarkers: 1,
    profile: SecurityProfile.Player,
    counterpartyTouches: [IdentityAggregates.Profile]); // 0..2 id; Touches + CounterpartyTouches ≤ 4

// Resolver: thuần trên request (không store, clock, I/O); null = không có counterparty.
public sealed class TakeOverCounterparty : ICounterpartyResolver<TakeOverLinkCommand>
{
    public string? Resolve(TakeOverLinkCommand request) => request.Ticket?.HolderId;
}

// Descriptor của module
Command.Define<TakeOverLinkCommand, TakeOverLinkResult>(TakeOverLinkHandler.Descriptor)
    .HandledBy<TakeOverLinkHandler>()
    .WithCounterparty<TakeOverCounterparty>();
```

Trong handler:

```csharp
var moved = await context.ReassignClaimAsync(IdentityCollections.Identities, key, holderId, callerId); // Reassigned, Missing, OtherOwner, AlreadyNewOwner
var holder = context.GetCounterparty<ProfileState>(IdentityAggregates.Profile);                      // null: không có document
// ... quyết định trên những gì vừa đọc (mỗi attempt chạy lại) ...
context.Set(IdentityAggregates.Profile, newCaller);
context.SetCounterparty(IdentityAggregates.Profile, newHolder);                                       // chỉ document đã tồn tại
context.AddAnalyticsEvent(IdentityLink, receiverFields);
context.AddAnalyticsEvent(IdentityLink, giverFields, holderId);                                       // forPlayerId: record của player kia
```

Luật (PCR platform §28): id resolve một lần mỗi lần chạy, không bao giờ khi replay; id = caller hay id sai dạng → `INTERNAL`.
Counterparty **không** qua guard (ban, deletion) và **không** bị lease: handler tự kiểm trạng thái của player kia từ state đọc được (ví dụ
take-over từ chối holder bị ban, đang purge). Không `SetCounterparty` lên document không tồn tại (không tạo dữ liệu của player khác).
Receipt không lưu id hay aggregate của counterparty; record analytics của player kia mang `userID` của nó, không `actorId`.
`ReassignClaimAsync` tính vào `MaxClaimMarkers`; hai owner phải là actor và counterparty. Không vừa scoped (mục trên) vừa counterparty.
`GetCounterparty` trả state **chưa lọc** của player kia (cả member hidden và giá trị bộ lọc client-state 027 bỏ đi): không bao giờ trả
nó (hay một phần) trong result cho actor, không đưa vào analytics hay outbox của actor; cần cho actor xem thì lọc như
`OtherPlayerStates` (query của player khác) làm (review r1 m5).

Test bằng kit (`tests/GameServer.Platform.Web.Tests/LinkTakeOverKitTests.cs`): seed state của counterparty và claim nó đang giữ, chạy
handler, đọc những gì nó sẽ ghi cho cả hai player, claim nó chuyển và outbox của mỗi player, rồi kiểm luật commit:

```csharp
var context = CommandContextDouble.Create(TakeOverLinkHandler.Operation, new IdentityModule())
    .AsPlayer(Caller)
    .At(Now)
    .WithCounterparty(Holder)
    .Seed(IdentityAggregates.Profile, new ProfileState { Identities = ["guest:caller"] })
    .SeedCounterparty(IdentityAggregates.Profile, new ProfileState { SessionEpoch = 3, Identities = ["guest:holder", Key] })
    .SeedClaim(IdentityCollections.Identities, Key, Holder);
var ticket = new LinkConflictTicket(Caller, Key, "pgs", Holder, 3, Now.AddMinutes(5));
var handler = new TakeOverLinkHandler(new LinkTakeOverPolicy(FormerHolderPolicy.RequestDeletion, GraceDays: 30), []);

var outcome = await handler.HandleAsync(new TakeOverLinkCommand(ticket), context);

outcome.IsOk.ShouldBeTrue();
context.Written<ProfileState>(IdentityAggregates.Profile)!.Identities.ShouldBe(["guest:caller", Key]);
var holder = context.WrittenCounterparty<ProfileState>(IdentityAggregates.Profile)!;
holder.Identities.ShouldBe(["guest:holder"]);
holder.SessionEpoch.ShouldBe(4);
context.ReassignedClaims.ShouldBe([new RecordedReassignment(IdentityCollections.Identities, Key, Holder, Caller)]);
context.Outbox.Select(e => (e.Kind, e.PlayerId)).ShouldBe([(AnalyticsOutbox.Kind, null), (AnalyticsOutbox.Kind, Holder)]);
context.CheckCommit(outcome).ShouldBeEmpty();
```

Double áp cùng luật và message như runner (id ngoài `CounterpartyTouches`, owner không hợp lệ, `forPlayerId` lạ). Từ chối thì
`context.Writes` và `context.CounterpartyWrites` rỗng.

## 4. Descriptor và đăng ký

```csharp
public static class MyErrors
{
    // Khai ErrorCode TRƯỚC ErrorCodeSet liệt kê nó: static field khởi tạo theo thứ tự khai báo.
    // Ví dụ dùng dải của template (90000–90099). Module của game chọn dải trong 50000–89999 (ErrorCodeBands).
    public static readonly ErrorCode NotAllowed = new(90001, "MYTHING_NOT_ALLOWED", 200, false, "Not allowed.");

    public static ErrorCodeSet All { get; } = new(90000, 90099, NotAllowed);
}

public ModuleDescriptor Describe() => new()
{
    Name = "my.module",
    DependsOn = ["identity"],
    Permissions = ["mything.read"],
    Aggregates = [Descriptor],
    Commands = [Command.Define<EarnCommand, EarnResult>(EarnHandler.Descriptor).HandledBy<EarnHandler>()],
    Routes = [MyRoutes.Earn],                       // mục 5
    ErrorCodes = MyErrors.All,
    OutboxProjections = [new OutboxProjection("mything_log", "mything_log")],
    // Log giữ lịch sử, player id được ẩn danh khi xoá tài khoản (PRIV-01, FR-019).
    Collections = [new CollectionSpec("mything_log", Deletion: DeletionTreatment.Anonymize)],
};
```

- Dải error code không được chồng nhau:

  | Dải | Chủ |
  | --- | --- |
  | 0–999 | core |
  | 10000–10099 | `sample.counter` |
  | 11000–11099 | `economy` |
  | 12000–12099 | `iap` |
  | 13000–13099 | `gm` |
  | 14000–14099 | `identity` |
  | 40000–40099 | `sample.game` |
  | **50000–89999** | **module của game** (`ErrorCodeBands.GameStart`–`GameEnd`); mỗi module game chọn một dải con |
  | 90000–90099 | template (`template.module`), ví dụ trong tài liệu |
  | 90000–99999 | framework giữ chỗ (`ErrorCodeBands.FrameworkReservedStart`–`FrameworkReservedEnd`) |

  Module của framework (core, built-in, sample, template) không bao giờ dùng dải game: `ErrorCodeBandTests` fail, nêu tên
  module và dải. Chồng dải, trùng tên/số → startup fail. `ErrorCodeSet` có phần tử null (khai `ErrorCode` dưới set) →
  `AddModule` ném `TypeInitializationException`, bên trong là `ArgumentException` nêu cách sửa.
- Mọi collection trong `Collections` và mọi collection đích của `OutboxProjections` phải có đúng một `Deletion`
  (`NoPlayerData`, `Anonymize`, `Remove`, `ModuleStep` + `DeletionSteps`), nếu không startup fail; `pa_*` do platform xoá
  (slice 010 — `docs/pcr/platform.md` mục 16).
- Kind outbox `analytics` do framework giữ chỗ (slice 012): projection/consumer cùng kind → startup fail. Event analytics
  từ command: `ctx.AddAnalyticsEvent(...)` (`docs/guides/analytics.md`); envelope tự thêm `operation` và `actorId` (actor khác
  player) — đừng đặt field cùng tên; type có thể khai `Omit = AnalyticsFieldOmission.Empty` để bỏ field rỗng (slice 025,
  `docs/pcr/platform.md` mục 27).
- **`OutboxProjection(kind, collection)` lưu gì**: sau khi command commit, relay (inline, hoặc sweeper sau đó) chép mỗi entry
  `ctx.AddOutbox(kind, payload)` của kind đó thành **một document** trong `collection`, key `{kind}::{entryId}` (entry id =
  `{receiptId}:{n}`), ghi bằng insert-if-absent nên relay lại không tạo bản thứ hai. Document có `entryId`, `kind`, `gameId`,
  `environmentId`, `receiptId`, `playerId` (player của command), `actorId`, `operation`, `committedAtUtc` và `payload` (JSON của
  object truyền vào `AddOutbox`, camelCase). Module không tự ghi collection này.
- **Projection không hết hạn** và mỗi entry là một document: dùng nó cho dữ liệu GM/purge phải đọc trong database. Nhật ký/
  audit của game chỉ để phân tích (vd. trail kiểu `zhpvp_audit`) nên ghi bằng `ctx.AddAnalyticsEvent(...)` như ledger của
  economy (slice 019, FG-017): cùng độ bền at-least-once, không tốn database, không cần deletion treatment.
- **`Anonymize` tìm player id thế nào**: khi xoá tài khoản, purge tìm các document của collection có field `PlayerField` (mặc
  định `playerId`, đường dẫn có dấu chấm, ví dụ `CollectionSpec(..., PlayerField: "owner.id")`) bằng player bị xoá, rồi thay
  **mọi** chuỗi JSON đúng bằng player id ở bất kỳ đâu trong document (kể cả trong `payload`) bằng id ẩn danh; tên property và
  chuỗi chỉ chứa một phần id không bị đổi. Document projection ở trên có sẵn `playerId` ở gốc, nên `Anonymize` với
  `PlayerField` mặc định là đủ; payload nhắc tới một player khác thì giữ nguyên.

Host: `builder.AddGameServer().AddModule<IdentityModule>().AddModule<MyModule>();` — host đầy đủ (chạy bằng
`app.RunGameServerAsync(mode)`, slice 011) xem `samples/SampleHost/Program.cs`.

### Config: file, luật và catalog (slice 015 — FG-018)

Module khai **mọi** file config nó đọc trong descriptor; framework kiểm chúng ở khối đầu tiên của `UseGameServer`, một dòng mỗi
lỗi (module, file, row/key/path, fix), trước mọi traffic. Ví dụ của template (`templates/module/Template.Module/TemplateModuleDefinition.cs`):

```csharp
// Every config file the module reads, with its content rules (checked at every start, FG-018). Use Required(...) for a
// file the module cannot work without.
ConfigFiles = [ConfigFileDeclaration.Optional(ConfigFile, TemplateConfigRules.Points)],

// A typed catalog built once from the files before traffic; handlers take it from DI. Declare it here, never register
// it in ConfigureServices (an undeclared catalog stays lazy and its faults surface on the first request). The file is
// optional, so the build runs without it too and must return an empty catalog then, here with MyCatalog (your catalog type):
// ConfigCatalogs = [ConfigCatalogDeclaration.Of(c => c.Config.HasFile(ConfigFile) ? MyCatalog.Load(c.Config) : MyCatalog.Empty, ConfigFile)],
```

```csharp
public static class TemplateConfigRules
{
    /// <summary>Rule <c>template.points</c>: <c>maxPoints</c> is an integer of at least 1.</summary>
    public static ConfigRule Points { get; } = new("template.points", CheckPoints);

    private static void CheckPoints(ConfigContext context) =>
        ConfigJson.RequiredInteger(
            context.Json(TemplateModuleDefinition.ConfigFile),
            "maxPoints",
            ConfigLocation.WholeFile,
            context.Problems,
            min: 1,
            fix: "set the most points a player may hold, at least 1");
}
```

- `RequiredConfigFiles` = file bắt buộc **không** luật (vẫn dùng được). `ConfigFiles` = `ConfigFileDeclaration.Required(name,
  rules…)` hoặc `Optional(name, rules…)` (file vắng → luật không chạy; template dùng `Optional` để host không có `template.json`
  vẫn start). `ConfigCatalogs` = `ConfigCatalogDeclaration.Of<T>(build, files…)`; file của catalog là bắt buộc trừ khi module
  khai nó `Optional`; file `Optional` vắng thì catalog **vẫn được build**: build tự quyết catalog rỗng (`c.Config.HasFile(file)`
  false → catalog rỗng). Build ném hoặc trả null → một dòng lỗi, host không start (không bao giờ lazy).
- Luật viết bằng `ConfigJson` (`RequiredString`, `RequiredInteger`, `OptionalInteger`, `OptionalBoolean`, `TryGetObject`, `TryGetArray`,
  `RequireObject`, `PathOf`) để câu chữ giống mọi module (`'maxPoints' is missing`, `… must be an integer of at least 1, found
  "5"`); báo qua `context.Problems.Error/Warning(ConfigLocation…, problem, fix)`, **không ném** (luật ném → một dòng "rule threw").
  "Số nguyên JSON" là `TryGetInt64` (`1.0`, `1e3`, `"5"` là lỗi). Luật đọc lỏng file của module khác (ví dụ
  `ResourceReferences.Read(context)` cho `resources.json`) chỉ so với row hợp lệ. Dòng **cấp** resource (grant, reward) gọi
  `CheckLine(line, "quantity", at, problems, capAtMaxQuantity, fix, unknownFix, retiredFix)` với `retiredFix` (slice 027: resource
  `"retired": true` → `resource '{id}' is retired in resources.json. Fix: {retiredFix}.`); dòng giá / debit bỏ trống `retiredFix`
  (debit một resource retired vẫn hợp lệ). `IsRetired(resource)` cho luật tự viết (ví dụ grant khởi đầu của `account.json`).
- Thứ tự tham số của `ConfigJson`: element JSON, tên property, vị trí, `problems`, rồi `out value` (của `TryGetObject`/
  `TryGetArray`), `fix` luôn cuối và tuỳ chọn (viết `fix: "…"`; bỏ trống → `set '{property}' to {type}`). Câu chữ:
  `'{property}' is missing`, `'{property}' is null`, `'{property}' must be {type}, found {kind}`. Vị trí:
  `ConfigLocation.WholeFile`, `Row(n)` (**đếm từ 1**: row đầu là `Row(1)`; `PathOf` đếm từ 0 như JSON path), `Key(key)`,
  `Path("$.a.b")`, `.InFile(file)`. Bảng đủ và một luật row-array hoàn chỉnh (`economy.resources`): consumer guide §12.2.
- Catalog là class thường có hàm build tĩnh trên `IGameConfig` (ví dụ `ResourceCatalog.Load(config)` =
  `config.GetFile<ResourcesFile>(file)`). `GetFile<T>` bind bằng `GameServerJson.Options` (mặc định web của System.Text.Json:
  tên camelCase, không phân biệt hoa thường, enum là chuỗi camelCase, số đọc được từ chuỗi), nên luật chặt hơn binding. Build
  báo lỗi qua `c.Problems` rồi trả null; build ném → dòng `the build threw …`; trả null mà không báo gì → dòng `the build
  returned no catalog …`; cả hai làm host không start (consumer guide §12.3).
- **Khai mọi catalog.** Catalog khai báo được platform build một lần và đăng ký vào DI; module **không** đăng ký nó trong
  `ConfigureServices` (test `ConfigCatalogArchitectureTests` bắt lỗi này ở module của framework, sample và template). Catalog
  không khai báo vẫn lazy: lỗi của nó chỉ lộ ở request đầu tiên đọc nó. Host/test đăng ký instance của kiểu đó (trước hoặc sau
  `AddModule`) thì instance đó thắng.
- Dữ liệu suy ra từ config (bảng tra, index) chỉ để trong catalog khai báo, không trong singleton tự dựng (seam FG-020).
- Startup check của module đọc config qua `GameConfigStatus` (`TryGetConfig`, `TryGetCatalog<T>`, `DeclarationsPassed`),
  không nhận `IGameConfig`, không dựng lại catalog bằng `Load` (PCR platform §17, §21). Đăng ký trong `ConfigureServices` của
  adapter (hoặc ở host): `services.AddSingleton<IStartupCheck, MyCheck>()`, trong `IServiceCollection` (đăng ký chỉ trong
  container builder của bên thứ ba không được thấy và không chạy). Mỗi chuỗi thêm vào `result.Errors`/`Warnings` là một dòng
  của báo cáo, in nguyên văn: viết theo định dạng `[{check hoặc module}] {problem}. Fix: {fix}.` Ví dụ:
  `tests/ConsumerFixture/src/Fixture.Game/NotesResultSizeCheck.cs`.
- Định dạng dòng và thứ tự: PCR platform §21.

### Trạng thái khởi đầu của tài khoản: account initializer (slice 016 — FG-015)

`IAccountInitializer` (namespace `GameServer.Accounts`) ghi trạng thái khởi đầu của tài khoản mới **trong chính transaction
tạo tài khoản**: profile và mọi thứ initializer ghi cùng commit, hoặc không có gì. Ví dụ đầy đủ (comment) ở
`templates/module/Template.Module/TemplateModuleDefinition.cs`; ví dụ chạy được ở
`tests/ConsumerFixture/src/Fixture.Game/FixtureWelcomeInitializer.cs` và `samples/SampleGame/SampleGame/SampleAccountInitializer.cs`.

```csharp
public sealed class MyStartingState : IAccountInitializer
{
    public ValueTask<ErrorCode?> InitializeAsync(ICommandContext context)
    {
        context.Set("mything", new MyState { Points = 10 });
        return ValueTask.FromResult<ErrorCode?>(null);   // null = OK
    }
}

// ModuleDescriptor:
AccountInitializers = [AccountInitializerRegistration.Of<MyStartingState>("my.starting_state", ["mything"])],
```

- **Đăng ký**: chỉ cần `ModuleDescriptor.AccountInitializers`, **không** đăng ký DI. Tên gồm các đoạn chữ thường nối bằng dấu
  chấm (`^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$`), bắt đầu bằng đoạn đầu của tên module và dấu chấm (module `my.module` →
  `my.starting_state`, module `fixture` → `fixture.welcome`), duy nhất trong deployment. Initializer được tạo mỗi attempt từ
  root provider (`ActivatorUtilities`, constructor injection như handler), nên chỉ dependency của constructor phải có trong DI.
  Chạy theo thứ tự đăng ký module rồi thứ tự trong danh sách, trên một context chung; chỉ chạy ở lần login đầu tiên không thấy
  profile.
- **Ngân sách touches**: `Touches` là các aggregate được đọc và ghi, **không bao giờ** `profile`. `profile` + hợp touches của mọi
  initializer ≤ 4 aggregate (`CommandDescriptor.MaxTouches`); tổng claim marker của mọi initializer ≤ 2. `Get`/`Set` ngoài
  touches ném thông báo của runner có tên initializer (`Command 'identity.create_account (initializer my.starting_state)' wrote
  aggregate '…' which is not declared in Touches (DAT-09).`). Sai khai báo → startup fail, một dòng mỗi lỗi (016/BC-9).
- **Luật thuần**: như handler — transaction có thể chạy lại nhiều lần; chỉ đọc context (`Config`, `Now`, `NewId`, `NewSeed`) và
  catalog từ DI; không I/O, không clock, không random riêng. `NewId`/`NewSeed` gắn với tên initializer: hai initializer cùng
  `purpose` nhận giá trị khác nhau; mọi attempt của một lần login nhận cùng giá trị.
- **Khi lỗi**: trả mã, ném exception hoặc vi phạm luật commit (kích thước aggregate, audit entry, kích thước receipt) → không
  ghi gì (không profile, aggregate, claim, receipt), login trả 500 `INTERNAL`, một dòng Error category `GameServer.Accounts`
  (`Account creation of player {id} failed: … Nothing was created; the next login retries.`, không bao giờ có message của
  exception; error middleware không ghi thêm dòng nào), metric `account_initializer_failures_total{initializer, result}` và
  `account_creations_total{result="failed"}`. Login kế tiếp của cùng credential tạo lại từ đầu. Lỗi store trong lời gọi
  context (ví dụ đọc claim) không tính là initializer ném: nó là lỗi store của transaction login (016/BC-10). Claim có key rỗng,
  hoặc trong collection không module nào khai báo (hay `receipts`, `pa_*`), bị chặn trước lần đọc đó như một luật tạo tài khoản
  có tên initializer (`Command 'identity.create_account (initializer {name})': …`, `result="rule"`); runner kiểm tra y hệt trước
  lần đọc claim của command.
- **Receipt**: chỉ khi initializer có hiệu ứng (đổi aggregate, giữ claim, thêm outbox) thì có một receipt
  `identity.create_account` (actor `system`, actor id = player); outbox của nó (event analytics `ledger` của grant, slice 019) được
  relay như command, receipt hết hạn như mọi receipt (`ReceiptRetentionHours`).
- Tài khoản tạo trước khi đăng ký initializer **không** được seed về sau (không backfill): giữ command "init" cũ cho chúng, hoặc
  xoá dữ liệu dev/test trước khi ra mắt.
- **Test bằng kit** (không host): `CommandContextDouble.ForAccountInitializer(name, modules…)` chạy initializer sau view của
  account writer (actor system cho `p_test`, touches ở state mặc định, operation `identity.create_account`);
  `CheckAccountCreation()` trả các dòng luật của writer, rỗng = creation commit (ví dụ: consumer guide §13.2,
  `tests/ConsumerFixture/tests/Fixture.Tests/FixtureInitializerTests.cs`).

## 5. Route và endpoint

### 5.1 Khai báo route

Mỗi route HTTP được khai **một lần**, dạng dữ liệu, trong project nghiệp vụ (cạnh command, không ASP.NET, không Protobuf)
và liệt kê trong `ModuleDescriptor.Routes` (mục 4):

```csharp
public static class MyRoutes
{
    public const string EarnTemplate = "/api/v1/mything/earn";

    public static RouteDeclaration Earn { get; } = RouteDeclaration.Command(EarnHandler.Descriptor, EarnTemplate);
}
```

- `RouteDeclaration.Command(descriptor, template, name?, condition?)`: `POST` chạy command; tên = operation
  (`mything.earn`), profile và permission lấy từ `CommandDescriptor`. Route không phải command:
  `RouteDeclaration.Get/Post/Put/Delete(name, template, profile, surface = PlayerApi, permission, condition)`; probe nhận
  mọi method: `AnyMethod`.
- `RouteDeclaration.Query(descriptor, template, name?, condition?)` (slice 020): `POST` chạy query, profile Player, tên =
  operation; `Kind = RouteKind.Query`. Unity thấy summary `query <op>` (mục 9).
- Luật đặt tên: `<area>.<route>` chữ thường, `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$`, tối đa 64 ký tự, duy nhất trong host.
  Tên quyết định tên member sinh cho Unity (tách theo `.` và `_`, viết hoa chữ đầu mỗi phần: `mything.earn` →
  `GameRoutes.MythingEarn`, lớp theo `routesClass` của `wiregen.json`, mục 9) và có trong request log (`RouteName`); đổi tên
  là breaking change với client.
- Template có `/` đầu và segment version (`/v{n}/`). Route player-facing (client gọi) chỉ dùng tham số `{name}` đơn giản
  (kể cả trong segment, `{id}.json`): không constraint, optional, default hay catch-all; mỗi khai báo một method.
- Route có `condition: "x"` chỉ được map khi condition `x` đúng; module đăng ký nó bằng
  `services.AddRouteCondition("x", sp => …)`. Có sẵn: `development_tools` (server Development/Test).
- Route trong `PublicEndpoints` phải khai profile `Public`, nếu không startup fail (014/BC-5).

### 5.2 Map từ khai báo và wire mapper

```csharp
public void MapPlayerApi(IEndpointRouteBuilder routes) =>
    routes.MapPlayerCommand<Wire.EarnRequest, EarnCommand, EarnResult>(MyRoutes.Earn, ToDomain, r => new Wire.EarnResult { Points = r.Points });

// Endpoint không phải command (MyRoutes.Status = RouteDeclaration.Post("mything.status", "/api/v1/mything/status", SecurityProfile.Player)):
routes.MapDeclared(MyRoutes.Status, (HttpContext http) => { /* … */ }).AsPlayerEndpoint();

// Section client-visible: wire mapper kèm kiểu message, khai cái server giữ lại có chủ ý.
services.AddAggregateWireMapper<MyState, Wire.MyState>("mything", ToWire, o => o.Hidden("Internal.Note"));
```

- `MapPlayerCommand`/`MapDevCommand`/`MapGmCommand(declaration, …)` lấy method, template, operation, permission từ khai
  báo. `MapDeclared(declaration, handler)` map method + template; vẫn gọi helper `As*Endpoint()` đúng profile đã khai.
  Endpoint do thư viện map (`MapHealthChecks`) gắn khai báo bằng `.WithDeclaration(route)`.
- `MapPlayerQuery<TWire, TRequest, TResult>(declaration, toDomain, toWire)` (slice 020, `GameServer.Platform.Web.Queries`):
  map route query, trả `QueryResponse`. Map route query bằng `MapPlayerCommand` (hay ngược lại) ném `ArgumentException`;
  route khai mà chưa map hoặc map lệch loại → startup fail (mục 5.3).
- `o.Hidden("Member", "Nested.Member")`: member của state không bao giờ gửi cho client (tên member C# nối bằng `.`, phần tử
  collection/value của dictionary trong suốt). `o.MayStayDefault("field")`: field proto mà giá trị có nghĩa có thể là
  default (enum 0), tên field proto nối bằng `.`. Đường dẫn không tồn tại → startup fail nêu aggregate và path.
- Overload một kiểu `AddAggregateWireMapper<TState>(id, Func<TState, IMessage>)` đã obsolete (CS0618 = lỗi build với
  `TreatWarningsAsErrors`): section vẫn chạy nhưng có Warning lúc startup và Unity không có parser.
- Một aggregate một mapper: đăng ký lần hai cùng id → startup fail. Game thay mapper của framework bằng
  `ConfigureExtensions(e => e.ReplaceWireMapper<TState, TWire>(id, map, o => …))` (mục 6). Mapper thay **thừa hưởng** các member
  hidden của mapper bị thay (gộp với `o.Hidden(…)` của nó): quên khai lại thì `Ban`/`Deleted`/`Identities` của `profile` vẫn bị bỏ
  khỏi state người chơi khác trong query; map một member hidden thừa hưởng lên wire thì conformance check báo.
- Khi cái client không được thấy phụ thuộc dữ liệu runtime chứ không phải member (slice 027 review r1: resource `clientVisible: false`
  của economy, ở bất kỳ member nào), đăng ký thêm một client state filter:
  `services.AddClientStateFilter<MyState>("mything", sp => { var catalog = sp.GetRequiredService<MyCatalog>(); return s => Strip(s, catalog); })`.
  Platform áp nó trước mọi mapper của aggregate (kể cả `ReplaceWireMapper`): section lúc login, snapshot, `updates`, replay và state
  của người chơi khác trong query; chính người chơi qua query và GM không bị lọc. Filter không được sửa state nó nhận (trả instance mới,
  hoặc chính nó khi không bỏ gì) và được tạo lúc startup, sau pha config (catalog config đã có). Startup fail khi id không phải aggregate
  client-visible, `TState` không phải state của aggregate, hoặc factory ném (027 review r2 m1). `QueryContextDouble` và
  `WireConformance` không áp filter: kiểm nó qua host.

### 5.3 Kiểm tra endpoint lúc startup

Mọi endpoint phải có đúng một profile (`AsPlayerEndpoint`, `AsGmEndpoint(permission)`, `AsPublicEndpoint` +
allowlist, `AsDevEndpoint` — chỉ khi development tools được phép: local, dev, test; chặt hơn OPS-09) và route có
`/v{n}/`. Validation wire nằm trong `ToDomain` (ném `GameServerException(CoreErrorCodes.BadRequest)`). Operation truyền cho
`MapPlayerCommand`/`MapDevCommand`/`MapGmCommand` phải là command đã khai trong `Commands` của một module đã `AddModule`,
nếu không startup fail: `[endpoint POST /api/v1/mything/earn] runs command 'mything.earn' which no registered module
declares. …`. Profile của route phải đúng profile của command (`MapPlayerCommand` ↔ Player, `MapDevCommand` ↔ Dev,
`MapGmCommand` ↔ Gm) và permission truyền cho `MapGmCommand` phải đúng `CommandDescriptor.Permission`, nếu không startup
fail.

Host so mọi endpoint đã map với catalog route ở mọi môi trường và không phục vụ khi có lỗi (exit 1, mỗi lỗi một dòng nêu
cách sửa): endpoint chưa khai, template/method/profile/command/permission khác khai báo, route khai mà không map. Endpoint
map **sau** `UseGameServer` (trực tiếp trên `app`, trong `MapGroup`) cũng được kiểm cùng luật trước khi server nhận kết
nối. Ví dụ:

```text
[endpoint POST /api/v1/mything/earn] is not declared in the route catalog. Fix: declare it in the module's ModuleDescriptor.Routes (or GameServerBuilder.DeclareRoutes for a host endpoint) and map it from the declaration (FG-026).
```

Endpoint host tự map (ngoài module) khai bằng `gameServer.DeclareRoutes(...)` trước `Build()` (consumer guide §4).

### 5.4 Route GM cho console generic (slice 017)

Console GM generic (GM-2..GM-4) dựng menu, form, danh sách và hộp xác nhận **chỉ từ GM document** (OpenAPI của mọi
`/gm/**`, route `GET /gm/v1/console/openapi.json`, permission `gm.access`, mọi môi trường). Module không viết frontend; nó
khai route, body và metadata để document mô tả đủ. Ví dụ đầy đủ (lấy từ consumer fixture,
`tests/ConsumerFixture/src/Fixture.Game/FixtureGmNote.cs` + `FixtureModule.MapGmApi`):

```csharp
using System.ComponentModel.DataAnnotations;   // [Required], [Range], [StringLength], …
using GameServer.Actors;                       // SecurityProfile
using GameServer.Commands;                     // CommandDescriptor, ICommandHandler, Command.Define
using GameServer.Errors;                       // GameServerException, CoreErrorCodes
using GameServer.Modules;                      // ModuleDescriptor, IGameModule
using GameServer.Platform.Web.Commands;        // IGmCommandBody, MapGmCommand
using GameServer.Platform.Web.Endpoints;       // GmOptions, GmOption, GmOptionList, GmConfirm, GmHttp, ProducesGmPage, WithGm…
using GameServer.Platform.Web.Routing;         // IGmApiModule, MapDeclared, AsGmEndpoint
using GameServer.Routing;                      // RouteDeclaration, RouteSurface
using Microsoft.AspNetCore.Http;               // WithSummary, Produces
using Microsoft.AspNetCore.Routing;            // IEndpointRouteBuilder

// Project nghiệp vụ / adapter: permission, command, body, route.
public static class FixturePermissions
{
    public const string NoteEdit = "fixture.note.edit";            // khai trong ModuleDescriptor.Permissions
}

public sealed record SetNoteCommand(string Text, string? Preset, string Reason);

public sealed record SetNoteResult(string Text, int Saves);

public sealed record SetNoteBody(
    [property: Required, StringLength(SetNoteHandler.MaxTextLength)] string? Text,
    [property: GmOptions("fixture.note_presets")] string? Preset,
    string? Reason) : IGmCommandBody;

public sealed class SetNoteHandler : ICommandHandler<SetNoteCommand, SetNoteResult>
{
    public const string Operation = "fixture.note_set";
    public const int MaxTextLength = 140;

    public static CommandDescriptor Descriptor { get; } = new(
        Operation,
        touches: [FixtureModuleDefinition.NotesAggregate],
        profile: SecurityProfile.Gm,
        permission: FixturePermissions.NoteEdit);

    public ValueTask<CommandOutcome<SetNoteResult>> HandleAsync(SetNoteCommand request, ICommandContext context)
    {
        var before = context.Get<NotesState>(FixtureModuleDefinition.NotesAggregate);
        var after = before with { Text = request.Text, Saves = before.Saves + 1 };
        context.Set(FixtureModuleDefinition.NotesAggregate, after);
        context.AddAudit(FixturePermissions.NoteEdit, Operation, request.Reason, before, after);   // đúng một audit
        return ValueTask.FromResult(CommandOutcome<SetNoteResult>.Ok(new SetNoteResult(after.Text, after.Saves)));
    }
}

public static class FixtureNotePresets
{
    public static GmOptionList All { get; } = new(
    [
        new GmOption("apology", "Apology for an incident"),
        new GmOption("welcome", "Welcome back"),
    ]);

    public static bool Contains(string value) => All.Items.Any(o => string.Equals(o.Value, value, StringComparison.Ordinal));
}

public static partial class FixtureRoutes
{
    public const string NoteSetTemplate = "/gm/v1/players/{playerId}/note";
    public const string NotePresetsTemplate = "/gm/v1/fixture/note-presets";

    public static RouteDeclaration NoteSet { get; } = RouteDeclaration.Command(SetNoteHandler.Descriptor, NoteSetTemplate);

    public static RouteDeclaration NotePresets { get; } =
        RouteDeclaration.Get("fixture.note_presets", NotePresetsTemplate, SecurityProfile.Gm, RouteSurface.GmApi, FixturePermissions.NoteEdit);
}

// ModuleDescriptor (Describe()): command, permission và CẢ HAI route (command + option route).
public static ModuleDescriptor Describe() => new()
{
    Name = "fixture",
    Commands = [Command.Define<SetNoteCommand, SetNoteResult>(SetNoteHandler.Descriptor).HandledBy<SetNoteHandler>()],
    Permissions = [FixturePermissions.NoteEdit],
    Routes = [FixtureRoutes.NoteSet, FixtureRoutes.NotePresets],
    // … aggregate, config, … như mọi module
};

// Adapter (module implement IGmApiModule): map từ khai báo.
public void MapGmApi(IEndpointRouteBuilder routes)
{
    routes.MapGmCommand<SetNoteBody, SetNoteCommand, SetNoteResult>(
            FixtureRoutes.NoteSet,
            body => body.Preset is { } preset && !FixtureNotePresets.Contains(preset)
                ? throw new GameServerException(CoreErrorCodes.BadRequest, "preset is not one of fixture.note_presets.")
                : new SetNoteCommand(body.Text!, body.Preset, body.Reason!))
        .WithSummary("Set the note of the player (fixture GM command).");

    routes.MapDeclared(FixtureRoutes.NotePresets, () => GmHttp.Json(FixtureNotePresets.All))
        .Produces<GmOptionList>()
        .WithSummary("List the note presets a GM may pick.")
        .AsGmEndpoint(FixturePermissions.NoteEdit);
}
```

- **Command GM**: `MapGmCommand(route, toDomain)` (overload khai báo) + `.WithSummary("…")` (tiếng Anh, một câu). Command
  tự có trong document: request body (`$ref` tới body), tham số path `playerId`, header `X-Request-Id` bắt buộc, `200` =
  `GmCommandResponse`, `operationId` = tên route, tag = area (phần trước dấu `.` đầu), `x-gm-kind: command`,
  `x-gm-operation`, `x-gm-target: player`, `x-gm-confirm`.
- **DataAnnotations trên body** — khai một lần, server kiểm **trước** `toDomain` (cả `MapGmCommand` và
  `GmHttp.ReadJsonAsync<T>`) và document hiện cùng luật: `[Required]`, `[Range]`, `[StringLength]`, `[MinLength]`,
  `[MaxLength]`, `[Length]`, `[RegularExpression]`, và `[Description]` (chỉ hiện trong document, không kiểm gì). Viết
  `[property: Range(1, 10)]` hay `[Range(1, 10)]` trên tham số positional đều được: **cả hai được kiểm** (một lần walk qua
  contract System.Text.Json, cả object lồng nhau và phần tử list object tới độ sâu 3). Khai **mọi** property của body là nullable (`string?`, `int?`): field
  thiếu đến bước kiểm dưới dạng `null`. Có `[Required]` → bắt buộc (document bỏ `null` khỏi `type`); không có `[Required]` →
  tuỳ chọn (`[Range]` trên `null` qua). Sau bước kiểm, `toDomain` được dùng `!` cho field `[Required]`. Value type **không**
  nullable (`long Delta`, `int Count`, `bool`, enum) được đọc từ JSON luôn bắt buộc, có hay không `[Required]`: server kiểm
  property **có mặt** trong JSON (thiếu số đọc thành 0) và document liệt kê nó trong `required`, kể cả trong object lồng. Muốn
  tuỳ chọn: nullable (`int?`), hoặc cho tham số constructor giá trị mặc định (`int Weight = 3`); member tính toán chỉ-get
  (`bool HasX => …`) không bao giờ bắt buộc.
  `[RegularExpression("p")]` khớp **toàn bộ** chuỗi và cho `""` qua (như .NET), document ghi `pattern: "^(?:p)?$"`; viết `p` sao
  cho có cùng nghĩa trong regex .NET và JavaScript (console kiểm bằng JavaScript). Attribute có tham số sai (regex hỏng, toán
  hạng `[Range]` không đổi được kiểu) làm startup fail với một dòng. Body vi phạm → `400 BAD_REQUEST` Problem Details như cũ cộng member `errors` (JSON path → messages,
  ví dụ `{"text":["The field text must be a string with a maximum length of 140."]}`); `reason` của `IGmCommandBody` luôn
  1..500 ký tự, không chỉ khoảng trắng (cùng `errors`). Luật nhiều field (ví dụ "ít nhất một trong level, xp, stage") giữ
  trong `toDomain`: trả 400 **không** có `errors`, document không thể hiện. `ValidationAttribute` tự viết được server kiểm
  nhưng document không hiện: ưu tiên bộ chuẩn ở trên. Ví dụ tham chiếu của framework: `SetProgressionBody` của sample
  (`samples/SampleGame/SampleGame.Adapters/SampleGameModule.cs`).
- **Lựa chọn**: `[GmOptions("<route name>")]` trên property (hoặc list → `x-gm-options` trên `items`) trỏ tới một route GM
  trả `GmOptionList` (`{ "items": [{ "value", "label" }] }`). Route đó phải là `GET`, surface `GmApi`, được map trên host
  (không service-only, condition đúng), nếu không startup fail:
  `[endpoint POST /gm/v1/players/{playerId}/note] body SetNoteBody property 'preset' names option route '…', which is not a GM GET route of this host. Fix: …`.
  `[GmOptions]` chỉ là trình bày: server vẫn kiểm giá trị gửi lên (ví dụ trên kiểm preset trong `toDomain`). Permission
  của option route phải là **cùng permission với command** nó phục vụ hoặc `gm.access` (`RouteDeclaration.Get(..., permission)`
  và `AsGmEndpoint(permission)` cùng giá trị), nếu không startup fail — ai chạy được command thì tải được lựa chọn
  (framework: `identity.ban_scopes` = `player.ban`, `economy.resource_options` = `gm.access`).
- **Danh sách phân trang**: `.ProducesGmPage<T>()` (trên `RouteHandlerBuilder` của `MapDeclared`) = `Produces<GmPage<T>>` +
  `x-gm-paged` + tham số `pageSize` (bắt buộc, 1..200) và `cursor` (tuỳ chọn) mà `GmHttp.ReadPageRequest`/`QueryAsync` đọc.
  Item là document lưu trả nguyên → `ProducesGmPage<JsonObject>()`. Tham số query handler tự đọc:
  `.WithGmQueryParameter("displayName", required: true, maxLength: 64, minLength: 1)` (handler giữ kiểm tra của nó).
- **Xác nhận**: mọi mutation (method khác GET) có `x-gm-confirm: simple`; thao tác nguy hiểm (ban, xoá, điều chỉnh tài
  nguyên…) thêm `.WithGmConfirm(GmConfirm.Typed)`. `typed` = console bắt người thao tác gõ lại mục tiêu: `playerId` khi
  `x-gm-target: player`, còn với `global` thì tên thao tác (`operationId`) — chi tiết hộp thoại là của GM-3. Dùng được trên
  command (`MapGmCommand`) và action (`MapDeclared` POST/PUT/DELETE); trên GET bị bỏ qua (query không bao giờ xác nhận).
- **Request id**: mutation GM map **ngoài** `MapGmCommand` mà đòi `X-Request-Id` (idempotency) thêm `.WithGmRequestId()`
  để document khai header bắt buộc.
- **Sinh lại document của game**: chạy test snapshot của game (test gọi `GmOpenApiSnapshot.DiffAsync`, ví dụ
  `FixtureGmOpenApiTests`) với `UPDATE_OPENAPI=1` (lệnh ở consumer guide §14.3), xem diff, chạy lại không có biến (phải
  pass), commit `docs/api/gm-openapi.json`.

## 6. Override của game

```csharp
gameServer.ConfigureExtensions(x => x
    .ReplacePolicy<IMyPolicy, GamePolicy>()
    .ReplaceHandler<EarnCommand, EarnResult, GameEarnHandler>("mything.earn")
    .ReplaceWireMapper<MyState, Wire.MyState>("mything", GameToWire, o => o.Hidden("Internal.Note")));
```

Gọi sau `AddModule` của module gốc. Handler thay thế vẫn chạy trong pipeline chung (auth, gate, idempotency,
transaction). `ReplaceHandler` giữ **descriptor** của command gốc (Touches, Reads, số claim): handler thay thế không đọc được
aggregate mà descriptor không khai báo. Module cần cho game đọc thêm aggregate thì cho một hook có descriptor theo instance, như
IAP: `new IapModule(o => o.UseGrantResolver<T>(reads: [...]))` (slice 023, PCR iap "Resolver"), thay vì để game thay cả handler;
game cần **ghi** state của mình trong purchase thì `UseSelfGrantingResolver<T>(mayTouch, mayRead)` (slice 024, PCR iap "Resolver tự
cấp", consumer guide §17.6): bound khai một lần, scope theo request (§3).
`ReplaceHandler` của command có scope (`ScopedBy`, slice 024) giữ cả **scope resolver**: handler thay thế chạy trong scope của request
(bound vẫn là descriptor gốc), nên `Get`/`Set` ngoài scope là DAT-11/DAT-09 → `INTERNAL`. Ví dụ: thay `iap.purchase` trên host có
resolver tự cấp của IAP (slice 024 BC-2) — khai thêm aggregate qua `mayTouch`/`mayRead` hoặc đừng thay handler.

## 7. Dùng module như service

`AddModule<MyModule>(m => m.ServiceOnly())` đăng ký service mà không map endpoint (ARC-04).

## 8. Test

Test kit của framework là project `src/GameServer.TestKit` (namespace `GameServer.TestKit`): `TestHost`,
`LocalFlavorFactory<TEntryPoint>`, `CommandContextDouble`, `QueryContextDouble` + `QueryCheck` (slice 020), `TestGameConfig`,
`ProtobufHttp`, `IdentityHttp`, `TestStores`, `GmBrowser`. Store in-memory và tiêm lỗi nằm trong `GameServer.Platform.LocalStore`
(`InMemoryDocumentStore`, `StoreFaultInjector`, `StoreFault`; slice 021), clock giả và sink analytics trong `GameServer.Platform.Testing`
(`FakeClock`, `InMemoryAnalyticsSink`). `GAMESERVER_TEST_STORE=File` chạy cùng test trên file store (slice 011).

Store local đọc mọi key của một snapshot **nguyên tử**; Couchbase đọc song song, nên một snapshot có thể có section của hai commit
khác nhau (PCR platform §4). Test tái hiện bằng `host.Store.Faults.InterleaveNextGetMany(afterKeys, action, collection)` (slice
022, FG-031): `afterKeys` key đầu của lần đọc nhiều key kế tiếp được đọc trước `action` (vd một command commit), phần còn lại đọc
sau. Ví dụ: consumer guide §5.3; `tests/GameServer.Platform.Web.Tests/SnapshotInterleaveHttpTests.cs`.

**Trong repo framework** (module ở `modules/` hoặc `samples/`, test trong `GameServer.slnx`): test project dưới `tests/`
link `tests/Shared/*.cs` và gọi `SampleTestHost.StartAsync(...)` (mặc định Identity + `Sample.Counter`, config mẫu)
— xem `tests/Sample.Counter.Tests`.

**Trong repo game** (framework là submodule, xem [consumer-guide.md](consumer-guide.md) mục 5): test project tham chiếu
kit, không link file nào của `tests/Shared`:

```xml
<ProjectReference Include="$(GameServerRoot)src/GameServer.TestKit/GameServer.TestKit.csproj" />
<ProjectReference Include="../../src/Fixture.Game/Fixture.Game.csproj" />
<ProjectReference Include="../../src/Fixture.Host/Fixture.Host.csproj" />
```

Handler test với `CommandContextDouble` (không host, store, DI; cùng luật truy cập với runner; ví dụ copy từ
`tests/ConsumerFixture/tests/Fixture.Tests/SaveNoteHandlerTests.cs`):

```csharp
private static CommandContextDouble Context() =>
    CommandContextDouble.Create(SaveNoteHandler.Operation, new IdentityModule(), new FixtureModule()).AsPlayer("p_1").WithConfig(Rules);

[Fact]
public async Task Save_replaces_the_note_and_the_runner_would_commit_it()
{
    var context = Context().Seed(FixtureModuleDefinition.NotesAggregate, new NotesState { Text = "old", Saves = 1 });

    var outcome = await new SaveNoteHandler().HandleAsync(new SaveNote("new"), context);

    context.CheckCommit(outcome).ShouldBeEmpty();
    outcome.Result.ShouldBe(new SaveNoteResult("new", 2));
    context.Written<NotesState>(FixtureModuleDefinition.NotesAggregate).ShouldBe(new NotesState { Text = "new", Saves = 2 });
}
```

- `Create(operation, modules…)`: truyền mọi module có aggregate mà command `Touches`/`Reads` (ví dụ `new IdentityModule()`
  cho `profile`). Cấu hình (`AsPlayer`, `AsGm`, `At`, `WithConfig`, `Seed`, `SeedClaim`) trước lần gọi handler đầu tiên.
- `CheckCommit(outcome)` trả các lỗi mà runner sẽ báo khi commit (code không có trong catalog, code commit ≠ HTTP 200,
  aggregate vượt `HardBytes`, thiếu audit GM); rỗng = runner sẽ commit. `CheckCommit(outcome, encodeResult)` kiểm thêm
  giới hạn resultCompact **và kích thước receipt** (`ReceiptMaxBytes`, đo bằng receipt builder của runner từ actor, request id,
  receipt id, config, `At`, revision đã seed, claim và outbox; chỉnh giới hạn bằng `WithCommandSettings`): consumer guide
  §13.4. `Writes` bỏ qua `Set` không đổi state.
- Command có scope (`ScopedBy`, slice 024): `WithScope(new CommandScope(touches, reads))` hoặc `WithScopeOf(resolver, request)`
  (resolve khi double "đóng băng", với config của `WithConfig`). Không gọi một trong hai thì double chạy trên **bound**
  (`BoundDescriptor` = `Descriptor`), runner thì sẽ thu hẹp. Có scope: `Get`/`Set` ngoài scope ném message DAT-11/DAT-09 của runner,
  `CheckCommit`/`PreviewCommit` theo Touches hiệu lực; scope ngoài bound ném `InvalidOperationException` với đúng dòng của runner.
- Host test: `TestHost.StartAsync(modules: b => b.AddModule<IdentityModule>().AddModule<MyModule>())` (mặc định chỉ
  Identity, config rỗng; tham số `config:` nhận một `IGameConfig`, ví dụ `TestGameConfig.FromJson(...)`, thay cho config trên
  đĩa); flavor thật của host game: `new LocalFlavorFactory<Program>()` (thư mục tạm riêng, xoá khi dispose). Startup lỗi →
  `TestHost.StartAsync` và `LocalFlavorFactory.StartServer()`/`CreateClient()` ném `GameServerStartupException`, `Violations`
  là báo cáo. Host trên port thật: `LocalFlavorOptions.Settings["Urls"]` (port trống, không dùng port của flavor),
  `Settings["GameServer:ConfigPath"]`, rồi `factory.UseKestrel()` + `factory.StartServer()` (consumer guide §12.4).

**Luật config trong test** (slice 015, không host): `ConfigDeclarationCheck.Check(config, modules…)` cho đúng các dòng mà host
in khi khởi động (ví dụ từ `tests/ConsumerFixture/tests/Fixture.Tests/FixtureConfigTests.cs`):

```csharp
var config = TestGameConfig.FromJson(new Dictionary<string, string> { [FixtureModuleDefinition.RulesFile] = notes }, "fixture-test");

var report = ConfigDeclarationCheck.Check(config, new IdentityModule(), new FixtureModule());

report.Passed.ShouldBeFalse();
```

`Errors`, `Warnings`, `Passed`, `ThrowIfFailed()`, `Catalog<T>()`/`TryGetCatalog<T>()`, `AddCatalogsTo(services)` (dựng
services cho test không có host). `FromJson` phải có **mọi** file `Required` của các module truyền vào (thiếu → dòng
`required config file … is missing`): thêm một file `Required` vào module thì sửa luôn các test kit dựng config bằng `FromJson`.

Unit test của startup check: `TestGameConfigStatus.NotLoaded()`, `.Failed()` hoặc `.From(report)` (đúng status host công bố
cho config và module đó), ví dụ `tests/ConsumerFixture/tests/Fixture.Tests/FixtureStartupCheckTests.cs`:

```csharp
var report = ConfigDeclarationCheck.Check(TestGameConfig.FromDirectory(dir), new IdentityModule(), new FixtureModule());
var result = new StartupCheckResult();

new NotesResultSizeCheck(TestGameConfigStatus.From(report), new GameServerOptions()).Check(result);

result.Errors.ShouldBeEmpty();
```

Test gọi SDK: tham chiếu `sdk/GameServer.Client/GameServer.Client.csproj` với `Aliases="sdk"` và `extern alias sdk;` (SDK và
server biên dịch cùng kiểu protocol sinh ra, thiếu alias → CS0433), dùng `HttpClientTransport` trên `factory.CreateClient()`,
`LoginGuestAsync`, rồi `RefreshConfigAsync()` khi `ConfigOutdated`. Test project ghim danh sách tham chiếu thì thêm SDK (kèm
alias) vào danh sách cho phép. Ví dụ: `tests/ConsumerFixture/tests/Fixture.Tests/FixtureSdkConfigTests.cs` (consumer guide §12.4).

**Test conformance của wire mapper** (bắt buộc cho module có aggregate client-visible): mapper quên một member thì Unity
nhận giá trị default mà không có lỗi nào. `WireConformance` (kit, không host, không store, không test framework) dựng state
mẫu từ JSON contract của state, map, rồi đổi từng member một: field proto còn default → `FieldAtDefault`, member đổi mà
wire không đổi → `MemberNotOnWire`, member khai `Hidden` mà lại lên wire → `HiddenMemberOnWire`.

```csharp
[Fact]
public void The_wire_mappers_pass() =>
    WireConformance.CheckModules([new IdentityModule(), new MyModule()]).ThrowIfFailed();
```

`ThrowIfFailed()` ném `WireConformanceException`, mỗi finding một dòng `[aggregate {id}] {problem}: {path} — {fix}`. Sửa
mapper, hoặc khai `o.Hidden(...)`/`o.MayStayDefault(...)` ở chỗ đăng ký (mục 5.2). Member kit không tự điền được
(`object`, interface) → `MemberNotFillable`: cấp giá trị bằng `new WireConformanceOptions().WithMemberValue(id, path,
value)` (hoặc cả state mẫu bằng `WithSampleState(id, state)`). Bảng giá trị mẫu và cách đổi: consumer guide §5.5. Trong
repo framework, module của framework/sample/template được kiểm trong `tests/GameServer.Platform.Web.Tests/WireConformanceTests.cs`.

**Test handler query** (slice 020) với `QueryContextDouble` + `QueryCheck` (không host, store, DI; bọc chính context của
runner nên luật `Reads`, target, id sai dạng và thông điệp giống runner; ví dụ copy từ
`tests/ConsumerFixture/tests/Fixture.Tests/CardTitleHandlerTests.cs`):

```csharp
var context = QueryContextDouble.Create(CardTitleHandler.Operation, new IdentityModule(), new FixtureModule())
    .AsPlayer("p_1")
    .Seed("p_2", FixtureModuleDefinition.CardAggregate, new CardState { Title = "Knight" });

var report = await QueryCheck.RunAsync(new CardTitleHandler(), context, new CardTitleQuery("p_2"));

report.IsOk.ShouldBeTrue();
```

Người chơi khác `Active` khi có seed (hoặc aggregate bị `Break`), `Unavailable` khi không, trừ khi `WithStatus(playerId, status)`
nói khác. `report.Code` là mã client nhận (`INTERNAL` cho vi phạm luật, exception khác hay mã tài khoản), `report.Violations`
là thông điệp của runner, `report.Reads` các aggregate đã đọc theo thứ tự.

## 9. Sinh code Unity

Route, section và message `.proto` của module được sinh sang C# cho Unity bằng `tools/GameServer.WireGen` (không sửa file
nào của framework, không cần item MSBuild nào: file sinh ra được commit):

- **Trong repo framework** (module ở `modules/` hoặc `samples/`, client mẫu KestrelDemo): thêm `.proto` của module vào
  `protos[]` của `samples/SampleGame/wiregen.json`, rồi chạy

  ```text
  dotnet run --project tools/GameServer.WireGen -- generate --config samples/SampleGame/wiregen.json
  ```

  File sinh nằm ở `samples/SampleGame/KestrelDemo/Assets/SampleGame/Generated/` (`SampleGameRoutes.cs`,
  `SampleGameSections.cs`, một file C# mỗi proto). Commit chúng cùng `.meta` Unity tạo khi mở project.
  `CommittedOutputTests` chạy `verify` của config này trong mỗi lần test framework.
- **Trong repo game**: `wiregen.json` riêng của game (consumer guide §10.3), `dotnet run --project
  framework/tools/GameServer.WireGen -c Release -- generate --config <file>`, `verify --no-build` trong CI.

Thêm route vào module là đổi file client: chạy lại `generate` (không thì `verify` và test codegen của game fail). Test codegen
của fixture (`FixtureCodegenTests`) chạy tool đã build **cùng configuration với lần chạy test**
(`tools/GameServer.WireGen/bin/<configuration>/net10.0/`): build nó trước, từ gốc framework, bằng `dotnet build
tools/GameServer.WireGen -c Release` khi chạy test với `-c Release` như consumer guide §5 (build cả solution với cùng `-c` cũng
được). Thiếu tool thì test fail với dòng `… GameServer.WireGen.dll is missing. Build the tool with the configuration of this
test run first: dotnet build tools/GameServer.WireGen -c Release …`.

Client dùng hằng sinh ra thay vì chuỗi copy: `client.SendCommandAsync(SampleGameRoutes.CounterIncrement, …)`,
`client.Sections.Register(SampleGameSections.Table)` một lần, `client.Sections.Get(SampleGameSections.Counter)`.

Cập nhật PCR của module (`docs/pcr/<module>.md`): aggregate, bảng command → Touches/Reads, error codes, capability
thay được, bảng route (tên, method, template, profile) và section (message, hidden member).
