using System.Net;
using System.Net.Http.Json;
using Biwen.AutoClassGen;
using Biwen.AutoClassGen.Analyzers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace AutoClassGenTest;

public partial class GeneratorRegressionTests
{
    /// <summary>
    /// 验证多请求体、表单与请求体混用及单个参数绑定冲突，并排除合法组合和未注册的辅助方法。
    /// </summary>
    [Theory]
    [InlineData("[HttpPost]", "[FromBody] string a, [Body] int b", "BWE004", "Body")]
    [InlineData("[HttpPut]", "[FromForm] string a, [Body] int b", "BWE005", "a")]
    [InlineData("[HttpPatch]", "[Body] int a, IFormFile? b", "BWE005", "b")]
    [InlineData("[HttpPost]", "IFormFileCollection a, [Body] int b", "BWE005", "a")]
    [InlineData("[HttpPost]", "[Body] int a, IFormCollection b", "BWE005", "b")]
    [InlineData("[HttpGet]", "[FromQuery, FromHeader] int a", "BWE006", "FromHeader")]
    [InlineData("[HttpPost]", "[Body, FromForm] string a", "BWE006", "FromForm")]
    [InlineData("[HttpPost]", "[FromServices, FromKeyedServices(\"a\")] object a", "BWE006", "FromKeyedServices(\"a\")")]
    [InlineData("[HttpPost]", "[Body] int a, [FromServices] IFormFile b, [FromQuery] int c", null, null)]
    [InlineData("[HttpPost]", "[FromForm] string a, [FromForm] string b, IFormFile c", null, null)]
    [InlineData("", "[Body] int a, [Body] string b", null, null)]
    public async Task AutoEndpointChecksParameterSources(string verb, string parameters, string? id, string? span)
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText($$"""
            #nullable enable
            using Biwen.AutoClassGen.Attributes;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            using Body = Microsoft.AspNetCore.Mvc.FromBodyAttribute;
            [AutoEndpoint]
            public static class Api
            {
                [HttpGet("health")] public static string Health() => "ok";
                {{verb}} public static int Handle({{parameters}}) => 1;
            }
            """, cancellationToken: ct);
        var compilation = CSharpCompilation.Create("Api", [tree], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([new AutoEndpointAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
        if (id == null)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(span, tree.GetText(ct).ToString(diagnostic.Location.SourceSpan));
    }

    /// <summary>
    /// 验证仅 AutoEndpoint 的 GET 方法使用 FromBody 时在 GET 特性上报错，支持别名和多动词标注。
    /// </summary>
    [Theory]
    [InlineData("[AutoEndpoint]", "[HttpGet]", "[FromBody]", "HttpGet")]
    [InlineData("[AutoEndpoint]", "[HttpPost, Get(\"items\")]", "[Body]", "Get(\"items\")")]
    [InlineData("[AutoEndpoint]", "[HttpGet]", "[FromQuery]", null)]
    [InlineData("[AutoEndpoint]", "[HttpPost]", "[FromBody]", null)]
    [InlineData("[AutoEndpoint]", "[HttpGet]", "[Custom.FromBody]", null)]
    [InlineData("", "[HttpGet]", "[FromBody]", null)]
    public async Task AutoEndpointChecksGetBodyBinding(string marker, string verbs, string binding, string? expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Biwen.AutoClassGen.Attributes;
            using Microsoft.AspNetCore.Mvc;
            using Get = Microsoft.AspNetCore.Mvc.HttpGetAttribute;
            using Body = Microsoft.AspNetCore.Mvc.FromBodyAttribute;
            namespace Custom { public class FromBodyAttribute : System.Attribute {} }
            {{marker}}
            public static class Api
            {
                {{verbs}}
                public static string Handle([FromQuery] int page, {{binding}} string input) => input;
            }
            """, cancellationToken: ct);
        var compilation = CSharpCompilation.Create("Api", [tree], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([new AutoEndpointAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
        if (expected == null)
        {
            Assert.Empty(diagnostics);
            return;
        }

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("BWE003", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(expected, tree.GetText(ct).ToString(diagnostic.Location.SourceSpan));
        Assert.Contains("input", diagnostic.GetMessage());
    }

    /// <summary>
    /// 通过本机 HTTP 请求验证路由、查询参数、服务注入、异步返回、JSON 请求体及未标注方法的隔离。
    /// </summary>
    [Fact]
    public async Task AutoEndpointServesOnlyExplicitHandlers()
    {
        var assembly = Generate(new AutoEndpointSourceGenerator(), """
            using Biwen.AutoClassGen;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Mvc;
            using System.Threading.Tasks;
            namespace Sample;

            [AutoEndpoint("/api/items/", Tag = "Items")]
            public static class Items
            {
                [HttpGet("/{id:int}", Name = "ReadItem")]
                public static Task<string> Read(int id, [FromQuery] int page, [FromServices] System.Version version)
                    => Task.FromResult($"{version.Major}:{id}:{page}");

                [HttpPost]
                public static string Create([FromBody] Input input) => input.Name;

                public static string Secret() => "not public";
            }
            public record Input(string Name);
            [AutoEndpoint("/reports", Policy = "ReadReports")]
            internal static class Reports
            {
                [HttpGet(Name = "Report")]
                internal static string Summary() => "summary";
            }
            public static class Entry
            {
                public static void Map(WebApplication app) => app.MapAutoEndpoints();
            }
            """);
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(new Version(3, 0));
        builder.Services.AddAuthorization(options => options.AddPolicy("ReadReports", policy => policy.RequireAuthenticatedUser()));
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        assembly.GetType("Sample.Entry")!.GetMethod("Map")!.Invoke(null, [app]);
        await app.StartAsync(ct);
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri(Assert.Single(app.Urls)),
            };
            Assert.Equal("3:42:2", await client.GetStringAsync("/api/items/42?page=2", ct));
            using var created = await client.PostAsJsonAsync("/api/items", new { Name = "sample" }, ct);
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            Assert.Equal("sample", await created.Content.ReadAsStringAsync(ct));
            using var hidden = await client.GetAsync("/api/items/secret", ct);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var wrongVerb = await client.DeleteAsync("/api/items/42", ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongVerb.StatusCode);
            var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints;
            var read = Assert.Single(endpoints, e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "ReadItem");
            Assert.Contains("Items", read.Metadata.GetMetadata<ITagsMetadata>()!.Tags);
            var report = Assert.Single(endpoints, e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "Report");
            Assert.Equal("ReadReports", report.Metadata.GetMetadata<IAuthorizeData>()!.Policy);
        }
        finally
        {
            await app.StopAsync(ct);
        }
    }

    /// <summary>
    /// 验证只修改方法体时复用注册代码，路由模板改变时更新映射。
    /// </summary>
    [Fact]
    public void AutoEndpointCachesRoutesAcrossBodyEdits()
    {
        var ct = TestContext.Current.CancellationToken;
        static SyntaxTree Parse(string route, int value) => CSharpSyntaxTree.ParseText($$"""
            using Biwen.AutoClassGen.Attributes;
            using Microsoft.AspNetCore.Mvc;
            [AutoEndpoint] public static class Api {
                [HttpGet("{{route}}")] public static int Get() => {{value}};
            }
            """);
        var tree = Parse("items", 1);
        var compilation = CSharpCompilation.Create("Routes", [tree], References);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new AutoEndpointSourceGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));
        driver = driver.RunGenerators(compilation, ct);
        var edited = Parse("items", 2);
        compilation = compilation.ReplaceSyntaxTree(tree, edited);
        driver = driver.RunGenerators(compilation, ct);
        var result = Assert.Single(driver.GetRunResult().Results);
        var outputs = result.TrackedOutputSteps.Values.SelectMany(steps => steps).SelectMany(step => step.Outputs);
        Assert.Equal(IncrementalStepRunReason.Cached, Assert.Single(outputs).Reason);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(edited, Parse("changed", 2)), ct);
        Assert.Contains("/changed", Assert.Single(driver.GetRunResult().GeneratedTrees).ToString());
    }

    /// <summary>
    /// 验证错误的端点定义、重复路由和重复端点名称会触发编译诊断。
    /// </summary>
    [Theory]
    [InlineData("public static string Helper() => null;", "BWE001")]
    [InlineData("[HttpGet] private static int Hidden() => 1;", "BWE001")]
    [InlineData("[HttpGet] public static T Generic<T>() => default;", "BWE001")]
    [InlineData("[HttpGet] public static int One() => 1; [HttpGet] public static int Two() => 2;", "BWE002")]
    [InlineData("[HttpGet(Name = \"Item\")] public static int One() => 1; [HttpPost(Name = \"Item\")] public static int Two() => 2;", "BWE002")]
    public void AutoEndpointReportsInvalidDefinitions(string methods, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Biwen.AutoClassGen.Attributes;
            using Microsoft.AspNetCore.Mvc;
            [AutoEndpoint("/api")] public static class Api { {{methods}} }
            """, cancellationToken: ct);
        var compilation = CSharpCompilation.Create("Invalid", [tree], References);
        var result = CSharpGeneratorDriver.Create(new AutoEndpointSourceGenerator()).RunGenerators(compilation, ct).GetRunResult();
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(expected, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }
}
