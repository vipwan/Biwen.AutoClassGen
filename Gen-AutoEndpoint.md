# AutoEndpoint 自动注册 Minimal API

在 ASP.NET Core 项目中，用 `[AutoEndpoint]` 标记静态类，用 `[HttpGet]` 等特性选择需要公开的方法。生成器在编译时收集路由，生成当前程序集内可见的 `MapAutoEndpoints()` 扩展方法，无需在启动时扫描程序集。

## 快速开始

下面的示例使用 .NET 8 或更高版本的 Web SDK 项目。项目需要引用包含 AutoEndpoint 的生成器和配套的 Biwen.AutoClassGen.Attributes。普通 SDK 项目还需要引用共享框架 `Microsoft.AspNetCore.App`。

```csharp
using Biwen.AutoClassGen;
using Biwen.AutoClassGen.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapAutoEndpoints();
app.Run();

[AutoEndpoint("/api/items", Tag = "Items")]
public static class ItemEndpoints
{
    [HttpGet("{id:int}", Name = "GetItem")]
    public static IResult Get(int id) => Results.Ok(new { id });

    [HttpPost]
    public static IResult Create([FromBody] CreateItem input) =>
        Results.Ok(new { name = input.Name });
}

public sealed record CreateItem(string Name);
```

在处理程序所在项目调用一次 `app.MapAutoEndpoints()`，也可在路由组上调用，例如 `app.MapGroup("/v1").MapAutoEndpoints()`。两者选一种。生成器只收集当前编译项目的端点。类库可以自行提供公开的包装方法，供宿主调用。

## 路由与参数

- 类必须是顶层、非泛型的 `public` 或 `internal` 静态类。处理方法应为 `public static` 或 `internal static`。不需要 `partial`。
- 支持 `Microsoft.AspNetCore.Mvc` 下的 `HttpGet`、`HttpPost`、`HttpPut`、`HttpPatch`、`HttpDelete`、`HttpHead` 和 `HttpOptions`。未标注的方法不会注册。
- 类前缀和方法模板按路径拼接，忽略首尾斜杠。上例注册 `GET /api/items/{id:int}` 和 `POST /api/items`。方法模板以 `/` 开头也会保留类前缀。不支持 MVC 的 `~/`、`[controller]` 或 `[action]` 替换。
- 可设置 `Tag` 和 HTTP 特性的 `Name`，分别生成 `WithTags` 和 `WithName`。端点名称在应用中应唯一。
- 生成代码将原始方法委托传给 `MapMethods`。参数绑定和返回值处理采用 Minimal API 规则，可用 `[FromRoute]`、`[FromQuery]`、`[FromBody]`、`[FromServices]`、`CancellationToken` 及异步返回值。无需调用 `AddControllers()`。
- 如需 AutoInject 注入服务，请在 `builder.Build()` 之前调用项目生成的 `AddAutoInject()`。在处理方法上通过 `[FromServices]` 接收服务。

## 授权

默认不额外添加授权要求。需要保护整组端点时，设置 `[AutoEndpoint("/api/reports", Policy = "ReadReports")]`，并在宿主中配置认证、授权和对应策略。`Policy = ""` 使用默认策略。生成器不会创建策略或认证方案。

单个方法可直接标注 `[Authorize]`。方法上的 `[AllowAnonymous]` 会允许匿名访问，请谨慎使用。类级授权特性不会自动传递给方法，因此生成器对此报告错误。MVC 控制器过滤器不适用于这些 Minimal API 端点。

## 运行仓库示例

在仓库根目录执行：

```sh
dotnet run --project Biwen.AutoClassGen.TestConsole --no-launch-profile -- --endpoints
```

在另一个 PowerShell 窗口调用：

```powershell
Invoke-RestMethod http://127.0.0.1:5088/api/greetings/Biwen
Invoke-RestMethod http://127.0.0.1:5088/api/greetings -Method Post -ContentType application/json -Body '{"name":"Codex"}'
```

两次响应的 `message` 分别为 `Hello Biwen` 和 `Hello Codex`。按 Ctrl+C 停止。省略 `--endpoints` 时运行原来的控制台示例。

- [端点定义](Biwen.AutoClassGen.TestConsole/Endpoints/GreetingEndpoints.cs)
- [服务注册和启动入口](Biwen.AutoClassGen.TestConsole/Program.cs)
- [HTTP 集成测试与诊断测试](AutoClassGenTest/AutoEndpointTests.cs)

## 编译诊断

| 编号 | 含义 |
| --- | --- |
| BWE001 | 类、方法、授权位置或框架引用不满足要求。检查是否存在 HTTP 特性、方法重载、泛型方法、引用参数或 async void。 |
| BWE002 | 生成的端点中出现相同 HTTP 方法和路径模板，或重复的端点名称。 |
| BWE003 | AutoEndpoint 方法的任一参数标注了 `[FromBody]` 时，`[HttpGet]` 会触发编译错误。需要请求体时改用 `[HttpPost]`，保留 GET 时可改用 `[FromQuery]`。 |
| BWE004 | 多个参数标注了 `[FromBody]`。将字段合并到一个请求 DTO，或将部分参数改为查询参数。 |
| BWE005 | `[FromBody]` 与 `[FromForm]` 或隐式表单参数（`IFormFile`、`IFormFileCollection`、`IFormCollection`）混用。上传文件并提交字段时，统一使用表单绑定。 |
| BWE006 | 单个参数指定了多个绑定来源，例如 `[FromQuery, FromHeader]`。请只保留一个。分析器也检查 `[FromServices]`、`[FromKeyedServices]` 和 `[AsParameters]`。 |

BWE003 至 BWE006 均为编译错误，仅检查 AutoEndpoint 中显式注册的 HTTP 方法。多个表单字段可以共存。分析器不会把未标注的普通复杂参数推断为请求体。

路径冲突按规范化后的模板文本忽略大小写比较。参数名不同但匹配范围重叠的模板、手写路由以及其他程序集中的路由仍需在应用层检查。
