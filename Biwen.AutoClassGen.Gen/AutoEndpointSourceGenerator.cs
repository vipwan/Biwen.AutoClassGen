using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace Biwen.AutoClassGen;

[Generator]
public sealed class AutoEndpointSourceGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Biwen.AutoClassGen.Attributes.AutoEndpointAttribute";
    private static readonly DiagnosticDescriptor InvalidDefinition = new(
        "BWE001", "无效的端点定义", "{0}", "AutoEndpoint", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor Conflict = new(
        "BWE002", "端点冲突", "{0} 同时用于 {1} 和 {2}", "AutoEndpoint", DiagnosticSeverity.Error, true);

    private sealed record Route(string Verb, string Pattern, string Handler, string? Name, string? Tag, string? Policy);
    private sealed record Result(Route? Route, Diagnostic? Error);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var results = context.SyntaxProvider.ForAttributeWithMetadataName(AttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, ct) => ReadRoutes(ctx, ct).ToImmutableArray())
            .SelectMany(static (items, _) => items);

        context.RegisterSourceOutput(results.Where(static item => item.Error != null),
            static (spc, item) => spc.ReportDiagnostic(item.Error!));

        // 只在检查跨类冲突和生成统一注册入口时汇总，不保留语义模型。
        var routes = results.Where(static item => item.Route != null)
            .Select(static (item, _) => item.Route!)
            .WithTrackingName("AutoEndpoint.Route");
        context.RegisterSourceOutput(routes.Collect(), static (spc, items) => Emit(spc, items));
    }

    private static IEnumerable<Result> ReadRoutes(GeneratorAttributeSyntaxContext ctx, System.Threading.CancellationToken ct)
    {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var marker = ctx.Attributes[0];
        var prefix = marker.ConstructorArguments.FirstOrDefault().Value as string ?? "";
        var tag = NamedArgument(marker, "Tag");
        var policy = NamedArgument(marker, "Policy");
        Result Fail(ISymbol symbol, string message) =>
            new(null, Diagnostic.Create(InvalidDefinition, symbol.Locations.FirstOrDefault(), message));

        if (!type.IsStatic || type.ContainingType != null || type.IsGenericType || type.IsFileLocal)
        {
            yield return Fail(type, "AutoEndpoint 仅支持顶层、非泛型的 public 或 internal 静态类。");
            yield break;
        }
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Routing.IEndpointRouteBuilder") == null)
        {
            yield return Fail(type, "请引用 Microsoft.AspNetCore.App 以使用 Minimal API。");
            yield break;
        }
        if (type.GetAttributes().Any(a => a.AttributeClass?.AllInterfaces.Any(i =>
            i.ToDisplayString() is "Microsoft.AspNetCore.Authorization.IAuthorizeData" or
                "Microsoft.AspNetCore.Authorization.IAllowAnonymous") == true))
        {
            yield return Fail(type, "类级授权请使用 AutoEndpoint 的 Policy，或将授权特性标注在处理方法上。");
            yield break;
        }

        bool found = false;
        var handlerType = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var attribute in method.GetAttributes())
            {
                var verb = GetHttpVerb(attribute);
                if (verb == null) continue;
                found = true;
                if (method.MethodKind != MethodKind.Ordinary || !method.IsStatic || method.IsGenericMethod ||
                    method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) ||
                    method.ReturnsByRef || method.ReturnsByRefReadonly || (method.IsAsync && method.ReturnsVoid) ||
                    method.Parameters.Any(p => p.RefKind != RefKind.None) || type.GetMembers(method.Name).Length > 1)
                {
                    yield return Fail(method, $"端点 {method.Name} 必须是公开或内部的非泛型静态方法，不支持重载、引用参数、引用返回值或 async void。");
                    break;
                }

                var template = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";
                if (template.StartsWith("~/", StringComparison.Ordinal) || prefix.StartsWith("~/", StringComparison.Ordinal))
                {
                    yield return Fail(method, "请使用 Minimal API 路由模板，不支持 MVC 的 ~/ 前缀。");
                    continue;
                }
                var pattern = "/" + string.Join("/", new[] { prefix.Trim('/'), template.Trim('/') }.Where(s => s.Length > 0));
                yield return new Result(new Route(verb, pattern, $"{handlerType}.@{method.Name}",
                    NamedArgument(attribute, "Name"), tag, policy), null);
            }
        }
        if (!found) yield return Fail(type, "请至少为一个处理方法标注 [HttpGet]、[HttpPost] 等 HTTP 方法特性。");
    }

    internal static string? GetHttpVerb(AttributeData attribute) => attribute.AttributeClass?.ToDisplayString() switch
    {
        "Microsoft.AspNetCore.Mvc.HttpGetAttribute" => "GET",
        "Microsoft.AspNetCore.Mvc.HttpPostAttribute" => "POST",
        "Microsoft.AspNetCore.Mvc.HttpPutAttribute" => "PUT",
        "Microsoft.AspNetCore.Mvc.HttpDeleteAttribute" => "DELETE",
        "Microsoft.AspNetCore.Mvc.HttpPatchAttribute" => "PATCH",
        "Microsoft.AspNetCore.Mvc.HttpHeadAttribute" => "HEAD",
        "Microsoft.AspNetCore.Mvc.HttpOptionsAttribute" => "OPTIONS",
        _ => null,
    };

    private static string? NamedArgument(AttributeData attribute, string key) =>
        attribute.NamedArguments.FirstOrDefault(pair => pair.Key == key).Value.Value as string;

    private static void Emit(SourceProductionContext context, ImmutableArray<Route> routes)
    {
        if (routes.IsDefaultOrEmpty) return;
        var patterns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var body = new StringBuilder();
        static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);

        foreach (var route in routes)
        {
            var key = $"{route.Verb} {route.Pattern}";
            if (patterns.TryGetValue(key, out var previous))
            {
                context.ReportDiagnostic(Diagnostic.Create(Conflict, Location.None, key, previous, route.Handler));
                continue;
            }
            patterns.Add(key, route.Handler);
            if (route.Name != null)
            {
                if (names.TryGetValue(route.Name, out previous))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Conflict, Location.None, route.Name, previous, route.Handler));
                    continue;
                }
                names.Add(route.Name, route.Handler);
            }
            body.Append($"endpoints.MapMethods({Literal(route.Pattern)}, new[] {{ {Literal(route.Verb)} }}, (global::System.Delegate){route.Handler})");
            if (route.Name != null) body.Append($".WithName({Literal(route.Name)})");
            if (route.Tag != null) body.Append($".WithTags({Literal(route.Tag)})");
            if (route.Policy != null)
                body.Append(route.Policy.Length == 0 ? ".RequireAuthorization()" : $".RequireAuthorization({Literal(route.Policy)})");
            body.AppendLine(";");
        }

        var source = $$"""
            // <auto-generated />
            using global::Microsoft.AspNetCore.Builder;
            using global::Microsoft.AspNetCore.Http;
            using global::Microsoft.AspNetCore.Routing;
            namespace Biwen.AutoClassGen
            {
                internal static class AutoEndpointExtensions
                {
                    public static IEndpointRouteBuilder MapAutoEndpoints(this IEndpointRouteBuilder endpoints)
                    {
                        {{body}}
                        return endpoints;
                    }
                }
            }
            """;
        GeneratedSource.Emit(context, new GeneratedSource("Biwen.AutoClassGen.Endpoint.g.cs", source));
    }
}
