using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Biwen.AutoClassGen;

[Generator]
public sealed class AutoQuerySourceGenerator : IIncrementalGenerator
{
    private const string Attributes = "Biwen.AutoClassGen.Attributes.";
    private static readonly DiagnosticDescriptor InvalidQuery = new(
        "BWQ001", "无效的查询定义", "{0}", "AutoQuery", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor InvalidCondition = new(
        "BWQ002", "无效的查询条件", "查询条件 {0} 无效，{1}", "AutoQuery", DiagnosticSeverity.Error, true);

    private sealed record Result(GeneratedSource? Source, Diagnostic? Error);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        Register(Attributes + "AutoQueryAttribute");
        Register(Attributes + "AutoQueryAttribute`1");

        void Register(string name)
        {
            var queries = context.SyntaxProvider.ForAttributeWithMetadataName(name,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, ct) => Generate(ctx, ct))
                .WithTrackingName("AutoQuery.Source");
            context.RegisterSourceOutput(queries, static (spc, result) =>
            {
                if (result.Error != null) spc.ReportDiagnostic(result.Error);
                else GeneratedSource.Emit(spc, result.Source!);
            });
        }
    }

    private static Result Generate(GeneratorAttributeSyntaxContext ctx, System.Threading.CancellationToken ct)
    {
        var query = (INamedTypeSymbol)ctx.TargetSymbol;
        var attribute = ctx.Attributes[0];
        var entity = (attribute.AttributeClass?.TypeArguments.FirstOrDefault()
            ?? attribute.ConstructorArguments.FirstOrDefault().Value as ITypeSymbol) as INamedTypeSymbol;
        Result Fail(string message) => new(null, Diagnostic.Create(InvalidQuery, ctx.TargetNode.GetLocation(), message));

        if (query.IsGenericType || query.ContainingType != null || query.IsStatic || query.IsFileLocal ||
            entity == null || entity.TypeKind != TypeKind.Class || entity.IsUnboundGenericType ||
            entity.IsStatic || entity.IsFileLocal || entity.ContainingType != null)
            return Fail("请使用顶层非泛型查询类和可访问的顶层实体类。");

        if (query.GetAttributes().Count(a => a.AttributeClass is { Name: "AutoQueryAttribute" } type &&
            type.ContainingNamespace.ToDisplayString() == "Biwen.AutoClassGen.Attributes") > 1)
            return Fail("每个查询类只能指定一个 AutoQuery 特性。");

        var body = new StringBuilder();
        var targets = Properties(entity).ToDictionary(p => p.Name);
        int count = 0;
        foreach (var property in Properties(query))
        {
            ct.ThrowIfCancellationRequested();
            var conditions = property.GetAttributes().Where(a =>
                a.AttributeClass?.BaseType?.ToDisplayString() == Attributes + "QueryConditionAttribute").ToArray();
            if (conditions.Length == 0) continue;
            Result Invalid(string message) => new(null, Diagnostic.Create(InvalidCondition,
                property.Locations.FirstOrDefault(), property.Name, message));
            if (conditions.Length != 1 || !Readable(property))
                return Invalid("请在公开可读的实例属性上指定一个查询条件。");

            var condition = conditions[0];
            var name = condition.ConstructorArguments.FirstOrDefault().Value as string ?? property.Name;
            if (!targets.TryGetValue(name, out var target) || !Readable(target))
                return Invalid($"实体 {entity.Name} 没有公开可读的实例属性 {name}。");

            var type = Unwrap(property.Type);
            if (!SymbolEqualityComparer.Default.Equals(type, Unwrap(target.Type)))
                return Invalid($"与实体属性 {name} 的类型不一致。");

            var op = condition.AttributeClass!.Name;
            var value = $"value{count++}";
            var member = $"item.@{target.Name}";
            var predicate = Predicate(op, type, member, value);
            if (predicate == null)
                return Invalid($"{op} 不支持类型 {type}。");

            // 对每个条件取一次值，避免延迟执行时再次读取可变的查询对象。
            body.AppendLine($"var {value} = filter.@{property.Name};");
            if (type.SpecialType == SpecialType.System_String)
                body.AppendLine($"if (!global::System.String.IsNullOrWhiteSpace({value}))");
            else if (property.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                body.AppendLine($"if ({value}.HasValue)");
            body.AppendLine($"source = global::System.Linq.Queryable.Where(source, item => {predicate});");
        }

        if (count == 0) return Fail("请至少标注一个查询条件，例如 [QueryEqual]。");
        var ns = query.ContainingNamespace.IsGlobalNamespace ? null : query.ContainingNamespace.ToDisplayString();
        var visibility = query.DeclaredAccessibility == Accessibility.Public && entity.DeclaredAccessibility == Accessibility.Public
            && !entity.IsGenericType ? "public" : "internal";
        var sourceType = $"global::System.Linq.IQueryable<{entity.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>";
        var filterType = query.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var code = $$"""
            // <auto-generated />
            {{(ns == null ? "" : $"namespace {ns} {{")}}
            {{visibility}} static class {{query.Name}}Extensions
            {
                public static {{sourceType}} ApplyQuery(this {{sourceType}} source, {{filterType}} filter)
                {
                    if (source == null) throw new global::System.ArgumentNullException(nameof(source));
                    if (filter is null) throw new global::System.ArgumentNullException(nameof(filter));
                    {{body}}
                    return source;
                }
            }
            {{(ns == null ? "" : "}")}}
            """;
        return new Result(new GeneratedSource($"AutoQuery.{query}.g.cs", code), null);
    }

    private static IEnumerable<IPropertySymbol> Properties(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>();
        for (INamedTypeSymbol? current = type; current != null; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                if (seen.Add(property.Name)) yield return property;
    }

    private static bool Readable(IPropertySymbol property) =>
        !property.IsStatic && !property.IsIndexer && property.GetMethod?.DeclaredAccessibility == Accessibility.Public;

    private static ITypeSymbol Unwrap(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : type;

    private static string? Predicate(string op, ITypeSymbol type, string member, string value)
    {
        var text = type.SpecialType == SpecialType.System_String;
        var ordered = type.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
            or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
            or SpecialType.System_Char or SpecialType.System_DateTime ||
            type.ToDisplayString() is "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan";
        var comparable = ordered || text || type.TypeKind == TypeKind.Enum ||
            type.SpecialType == SpecialType.System_Boolean || type.ToDisplayString() == "System.Guid";
        return op switch
        {
            "QueryEqualAttribute" when comparable => $"{member} == {value}",
            "QueryNotEqualAttribute" when comparable => $"{member} != {value}",
            "QueryGreaterThanAttribute" when ordered => $"{member} > {value}",
            "QueryGreaterThanOrEqualAttribute" when ordered => $"{member} >= {value}",
            "QueryLessThanAttribute" when ordered => $"{member} < {value}",
            "QueryLessThanOrEqualAttribute" when ordered => $"{member} <= {value}",
            "QueryContainsAttribute" when text => $"{member} != null && {member}.Contains({value})",
            "QueryStartsWithAttribute" when text => $"{member} != null && {member}.StartsWith({value})",
            "QueryEndsWithAttribute" when text => $"{member} != null && {member}.EndsWith({value})",
            _ => null,
        };
    }
}
