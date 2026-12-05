# Module template

> Đúng với framework v0.7.0 (phát hành 2026-11-04) + nhánh `017-gm-api-contract` (phát hành v0.8.0).

Khung 2 project của một module (mục 4.2 tài liệu yêu cầu). Template được build cùng `GameServer.slnx` để
luôn khớp API hiện hành.

1. Copy `Template.Module` và `Template.Module.Adapters`, rồi sửa đường dẫn `ProjectReference` tới framework:
   - **trong repo framework** (`modules/<YourModule>/`): `../../../src/...` của template vẫn đúng;
   - **trong repo game** (framework là submodule `framework/`, `GameServerRoot` khai trong `Directory.Build.props` của game):
     `$(GameServerRoot)src/GameServer.Platform.Web/GameServer.Platform.Web.csproj` (adapter) và
     `$(GameServerRoot)src/GameServer.Core/GameServer.Core.csproj` (nếu project nghiệp vụ tham chiếu Core trực tiếp).
     Xem `docs/guides/consumer-guide.md` mục 3.
2. Đổi tên namespace, `ModuleName`, `AggregateId`, `Operation`, `package`/`csharp_namespace` trong `.proto`, và dải error
   code: template dùng 90000–90099 (framework giữ chỗ); **module của game chọn dải trong 50000–89999**
   (`ErrorCodeBands.GameStart`–`GameEnd`), không chồng dải module khác.
3. Route: `TemplateRoutes.Earn` (`RouteDeclaration.Command(...)`, trong project nghiệp vụ) nằm trong
   `ModuleDescriptor.Routes`; adapter map từ khai báo (`MapPlayerCommand(TemplateRoutes.Earn, …)`). Đổi tên route theo luật
   `<area>.<route>` chữ thường; endpoint không khai → startup fail.
4. Wire mapper kèm kiểu message: `AddAggregateWireMapper<TemplateState, Wire.TemplateState>(…)`; member server giữ lại có
   chủ ý khai bằng `o => o.Hidden("…")`. Thêm test `WireConformance.CheckModules([new YourModule()]).ThrowIfFailed()`
   (`docs/guides/module-authoring.md` mục 8).
5. Config: khai mọi file module đọc trong `ConfigFiles` với luật của nó (template: `ConfigFileDeclaration.Optional("template.json",
   TemplateConfigRules.Points)`, luật `template.points` viết bằng `ConfigJson`) và mọi catalog trong `ConfigCatalogs` (ví dụ
   comment trong `TemplateModuleDefinition`); **không** đăng ký catalog trong `ConfigureServices` (catalog không khai báo vẫn lazy).
   Dùng `Required(...)` cho file bắt buộc. Test luật bằng `ConfigDeclarationCheck.Check(config, modules)`
   (`docs/guides/module-authoring.md` mục 4 và 8).
6. Trạng thái khởi đầu của tài khoản mới (FG-015): ví dụ comment `AccountInitializers` trong `TemplateModuleDefinition` —
   `IAccountInitializer` chạy một lần mỗi tài khoản, trong transaction tạo tài khoản; `Touches` không có `profile`, `profile` +
   touches của mọi initializer ≤ 4 aggregate, claim marker cộng lại ≤ 2 (kiểm khi startup); thuần như handler (có thể chạy lại);
   trả mã hoặc ném → không tạo gì, login trả `INTERNAL`, login sau thử lại. Test bằng
   `CommandContextDouble.ForAccountInitializer(name, modules)` + `CheckAccountCreation()` (`docs/guides/module-authoring.md`
   mục 4, consumer guide §13.2). Template không đăng ký initializer nào.
7. Route GM cho console generic (slice 017; template không có route GM): adapter thêm `IGmApiModule`; command GM map bằng
   `MapGmCommand(route, toDomain).WithSummary("…")`; luật body khai bằng DataAnnotations (`[property: Required]`, `[Range]`,
   `[StringLength]`, `[MinLength]`, `[MaxLength]`, `[Length]`, `[RegularExpression]`, `[Description]`; trên property hay tham
   số positional đều được kiểm) → server trả `400` có `errors`, GM document hiện cùng luật; luật nhiều field để trong
   `toDomain`. Giá trị chọn từ danh sách: `[GmOptions("<route GET GmApi>")]` + route trả `GmOptionList` (kiểm khi startup).
   Danh sách: `.ProducesGmPage<T>()`, `.WithGmQueryParameter(...)`; thao tác nguy hiểm `.WithGmConfirm(GmConfirm.Typed)`;
   mutation ngoài `MapGmCommand` cần `X-Request-Id` thì `.WithGmRequestId()`. Sinh lại `docs/api/gm-openapi.json` của game
   bằng `GmOpenApiSnapshot` (`docs/guides/module-authoring.md` mục 5.4, consumer guide §14).
8. Đăng ký ở host: `GameServerHost.Create(args).AddModules(g => g.AddModule<YourModule>())` (slice 021, `GameServer.Hosting`);
   module Dev (cheat) qua `.AddDevelopmentTools(dev => dev.AddModule<YourCheatModule>())`. Host ghép tường minh:
   `gameServer.AddModule<YourModule>()` (consumer guide mục 4).
9. Sinh code Unity cho route, section và `.proto` của module bằng `tools/GameServer.WireGen` (`docs/guides/module-authoring.md`
   mục 9; repo game: `docs/guides/consumer-guide.md` mục 10).
10. Viết PCR `docs/pcr/<your-module>.md` (aggregate, command → Touches/Reads, error codes, capability thay được, route và
   section, file config và luật, account initializer, route GM và luật body).

Chi tiết: `docs/guides/module-authoring.md`; repo game: `docs/guides/consumer-guide.md`.
