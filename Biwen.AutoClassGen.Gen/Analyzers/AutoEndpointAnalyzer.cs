using System.Collections.Immutable;
using System.Linq;

namespace Biwen.AutoClassGen.Analyzers;

/// <summary>
/// 检查 AutoEndpoint 处理方法的 HTTP 动词与参数绑定方式是否冲突。
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AutoEndpointAnalyzer : DiagnosticAnalyzer
{
    public const string GetWithBodyDiagnosticId = "BWE003";

    private static readonly DiagnosticDescriptor GetWithBody = new(
        GetWithBodyDiagnosticId,
        "GET 端点不能使用 [FromBody]",
        "参数“{0}”使用了 [FromBody]，不能标注 [HttpGet]。请改用 [HttpPost] 或将参数改为 [FromQuery]",
        "AutoEndpoint",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor MultipleBodies = new(
        "BWE004", "多个参数绑定到请求体",
        "参数“{0}”和“{1}”都使用了 [FromBody]，请合并为一个请求对象",
        "AutoEndpoint", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BodyAndForm = new(
        "BWE005", "请求体与表单绑定冲突",
        "参数“{0}”使用了 [FromBody]，不能同时从表单或上传文件绑定参数“{1}”",
        "AutoEndpoint", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor MultipleSources = new(
        "BWE006", "参数指定了多个绑定来源",
        "参数“{0}”同时使用了 {1} 和 {2}，请只保留一个绑定来源",
        "AutoEndpoint", DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [GetWithBody, MultipleBodies, BodyAndForm, MultipleSources];

    public override void Initialize(AnalysisContext context)
    {
        if (context == null) throw new ArgumentNullException(nameof(context));
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            var endpoint = start.Compilation.GetTypeByMetadataName("Biwen.AutoClassGen.Attributes.AutoEndpointAttribute");
            if (endpoint == null) return;

            start.RegisterSymbolAction(ctx =>
            {
                var type = (INamedTypeSymbol)ctx.Symbol;
                var comparer = SymbolEqualityComparer.Default;
                if (!type.GetAttributes().Any(a => comparer.Equals(a.AttributeClass, endpoint))) return;

                foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
                {
                    if (method.Parameters.Length != 0 &&
                        method.GetAttributes().Any(a => AutoEndpointSourceGenerator.GetHttpVerb(a) != null))
                        AnalyzeBindings(ctx, method);
                }
            }, SymbolKind.NamedType);
        });
    }

    private static void AnalyzeBindings(SymbolAnalysisContext context, IMethodSymbol method)
    {
        IParameterSymbol? body = null;
        IParameterSymbol? form = null;
        foreach (var parameter in method.Parameters)
        {
            var sources = parameter.GetAttributes().Where(IsBindingSource).ToArray();
            if (sources.Length > 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(MultipleSources, LocationOf(sources[1], parameter),
                    parameter.Name, sources[0].AttributeClass!.Name, sources[1].AttributeClass!.Name));
            }

            var fromBody = sources.FirstOrDefault(a => a.AttributeClass!.Name == "FromBodyAttribute");
            if (fromBody != null)
            {
                if (body != null)
                    context.ReportDiagnostic(Diagnostic.Create(MultipleBodies, LocationOf(fromBody, parameter),
                        body.Name, parameter.Name));
                body ??= parameter;
            }
            else if (sources.Length == 1 && sources[0].AttributeClass!.Name == "FromFormAttribute")
            {
                form ??= parameter;
            }
            else if (sources.Length == 0 && parameter.Type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString()
                is "Microsoft.AspNetCore.Http.IFormFile" or "Microsoft.AspNetCore.Http.IFormFileCollection"
                or "Microsoft.AspNetCore.Http.IFormCollection")
            {
                // 显式从服务注入的同类型参数不参与表单绑定。
                form ??= parameter;
            }
        }

        if (body == null) return;
        if (form != null)
            context.ReportDiagnostic(Diagnostic.Create(BodyAndForm, form.Locations.FirstOrDefault(), body.Name, form.Name));
        foreach (var attribute in method.GetAttributes())
        {
            if (AutoEndpointSourceGenerator.GetHttpVerb(attribute) == "GET")
                context.ReportDiagnostic(Diagnostic.Create(GetWithBody, LocationOf(attribute, method), body.Name));
        }

        Location? LocationOf(AttributeData attribute, ISymbol fallback) =>
            attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
            ?? fallback.Locations.FirstOrDefault();
    }

    private static bool IsBindingSource(AttributeData attribute) => attribute.AttributeClass?.ToDisplayString() is
        "Microsoft.AspNetCore.Mvc.FromBodyAttribute" or "Microsoft.AspNetCore.Mvc.FromFormAttribute" or
        "Microsoft.AspNetCore.Mvc.FromQueryAttribute" or "Microsoft.AspNetCore.Mvc.FromRouteAttribute" or
        "Microsoft.AspNetCore.Mvc.FromHeaderAttribute" or "Microsoft.AspNetCore.Mvc.FromServicesAttribute" or
        "Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute" or
        "Microsoft.AspNetCore.Http.AsParametersAttribute";
}
