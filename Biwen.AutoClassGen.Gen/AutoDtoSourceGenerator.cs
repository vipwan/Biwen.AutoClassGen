// <copyright file="AutoDtoSourceGenerator.cs" company="vipwan">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Biwen.AutoClassGen;

[Generator]
public class AutoDtoSourceGenerator : IIncrementalGenerator
{
    /// <summary>
    /// 标记为AutoDto的DTO类
    /// </summary>
    private const string AttributeMetadataNameDto = "Biwen.AutoClassGen.Attributes.AutoDtoAttribute";
    /// <summary>
    /// 需要忽略的属性标记
    /// </summary>
    private const string AutoDtoIgronedAttributeName = "AutoDtoIgroned";

    private const string AttributeValueMetadataNameDto = "AutoDto";

    /// <summary>
    /// 泛型AutoDtoAttribute
    /// </summary>
    private const string GenericAutoDtoAttributeName = "Biwen.AutoClassGen.Attributes.AutoDtoAttribute`1";

    /// <summary>
    /// 带静态Mapper的泛型AutoDtoWithMapperAttribute
    /// </summary>
    private const string GenericAutoDtoWithMapperAttributeName = "Biwen.AutoClassGen.Attributes.AutoDtoWithMapperAttribute`1";

    /// <summary>
    /// 复杂对象DTO特性
    /// </summary>
    private const string AutoDtoComplexAttributeName = "Biwen.AutoClassGen.Attributes.AutoDtoComplexAttribute";


    private sealed record DtoOutput(GeneratedSource? Source, bool Nested, string? Error = null);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var regular = Register(AttributeMetadataNameDto, false, false);
        var generic = Register(GenericAutoDtoAttributeName, true, false);
        var mapped = Register(GenericAutoDtoWithMapperAttributeName, true, true);

        // 只有自动生成的嵌套 DTO 可能由多个根共享。去重后恢复为逐文件输出。
        var shared = regular.Combine(generic).Combine(mapped)
            .SelectMany(static (groups, _) => groups.Left.Left.Concat(groups.Left.Right).Concat(groups.Right)
                .GroupBy(source => source.HintName, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()))
            .WithTrackingName("AutoDto.NestedSource");
        context.RegisterSourceOutput(shared, GeneratedSource.Emit);

        IncrementalValueProvider<ImmutableArray<GeneratedSource>> Register(string name, bool generic, bool mapped)
        {
            var outputs = context.SyntaxProvider.ForAttributeWithMetadataName(name,
                static (node, _) => node is TypeDeclarationSyntax type &&
                    type.Modifiers.Any(SyntaxKind.PartialKeyword) && !type.Modifiers.Any(SyntaxKind.AbstractKeyword),
                    (ctx, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        var metadata = GetMeta(ctx, generic, mapped);
                        return Generate(ctx.SemanticModel.Compilation, metadata).ToImmutableArray();
                    })
                .SelectMany(static (items, _) => items);
            var primary = outputs.Where(static item => !item.Nested)
                .WithTrackingName("AutoDto.Source");
            context.RegisterSourceOutput(primary, static (spc, item) =>
            {
                if (item.Source != null) GeneratedSource.Emit(spc, item.Source);
                else spc.ReportDiagnostic(Diagnostic.Create(GenerationError, Location.None, item.Error));
            });
            return outputs.Where(static item => item.Nested)
                .Select(static (item, _) => item.Source!).Collect();
        }
    }

    private static readonly DiagnosticDescriptor GenerationError = new(
        "GEN099", "AutoDto生成器发生异常", "{0}", "AutoDto", DiagnosticSeverity.Error, true);

    private static AutoDtoMetadata? GetMeta(GeneratorAttributeSyntaxContext syntaxContext, bool isGeneric, bool isGenericWithMapper)
    {
        var node = (TypeDeclarationSyntax)syntaxContext.TargetNode;
        var semanticModel = syntaxContext.SemanticModel;
        var isRecord = syntaxContext.TargetNode is RecordDeclarationSyntax;

        AttributeSyntax? attributeSyntax = null;
        foreach (var attr in node.AttributeLists.AsEnumerable())
        {
            foreach (var a in attr.Attributes)
            {
                var attrName = a.Name.ToString();
                if (isGenericWithMapper)
                {
                    if (attrName.IndexOf("AutoDtoWithMapper", StringComparison.Ordinal) == 0)
                    {
                        attributeSyntax = a; break;
                    }
                }
                else if (isGeneric)
                {
                    if (attrName.IndexOf(AttributeValueMetadataNameDto, StringComparison.Ordinal) == 0 && !attrName.StartsWith("AutoDtoWithMapper", StringComparison.Ordinal))
                    { attributeSyntax = a; break; }
                }
                else
                {
                    if (attrName == AttributeValueMetadataNameDto)
                    { attributeSyntax = a; break; }
                }
            }
            if (attributeSyntax != null) break;
        }

        if (attributeSyntax == null) return null;

        var entityInfo = ExtractEntityInfo(attributeSyntax, semanticModel, isGeneric || isGenericWithMapper);
        if (entityInfo == null || string.IsNullOrEmpty(entityInfo.EntityName)) return null;

        var rootNamespace = GetNamespace(syntaxContext.TargetSymbol);

        // 忽略属性与静态Mapper解析
        HashSet<string> escapes;
        INamedTypeSymbol? mapperTypeSymbol = null;
        if (isGenericWithMapper)
        {
            escapes = [];
            if (attributeSyntax.ArgumentList != null)
            {
                foreach (var arg in attributeSyntax.ArgumentList.Arguments)
                {
                    // 识别命名参数 mapper: typeof(Xxx)
                    var isMapperNamed = arg.NameEquals?.Name.Identifier.Text == "mapper" || arg.NameColon?.Name.Identifier.Text == "mapper";

                    if (arg.Expression is TypeOfExpressionSyntax typeOfExpr)
                    {
                        var typeInfo = semanticModel.GetTypeInfo(typeOfExpr.Type);
                        var typeSymbol = typeInfo.Type as INamedTypeSymbol;
                        if (mapperTypeSymbol == null && (isMapperNamed || !escapes.Any()))
                        {
                            // 这里默认第一个 typeof 当作 mapper (若未显式命名)
                            mapperTypeSymbol = typeSymbol;
                            continue;
                        }
                    }
                    // 其余按忽略属性处理
                    if (arg.Expression.IsKind(SyntaxKind.InvocationExpression))
                    {
                        var name = (arg.Expression as InvocationExpressionSyntax)!.ArgumentList.DescendantNodes().First().ToString();
                        escapes.Add(name.Split(['.'], StringSplitOptions.RemoveEmptyEntries).Last());
                    }
                    else if (arg.Expression.IsKind(SyntaxKind.StringLiteralExpression))
                    {
                        var name = (arg.Expression as LiteralExpressionSyntax)!.Token.ValueText;
                        escapes.Add(name);
                    }
                    else if (arg.Expression.IsKind(SyntaxKind.IdentifierName))
                    {
                        var name = (arg.Expression as IdentifierNameSyntax)!.Identifier.ValueText;
                        escapes.Add(name);
                    }
                }
            }
        }
        else
        {
            escapes = GetEscapeProperties(attributeSyntax, isGeneric);
        }

        var metadata = new AutoDtoMetadata(entityInfo.EntityName, node.Identifier.ValueText, escapes)
        {
            IsRecord = isRecord,
            RootNamespace = rootNamespace,
            IsComplex = false,
            EntityTypeSymbol = entityInfo.EntityTypeSymbol,
            StaticMapperTypeSymbol = mapperTypeSymbol,
        };

        var complex = syntaxContext.TargetSymbol.GetAttributes().FirstOrDefault(
            attr => attr.AttributeClass?.ToDisplayString() == AutoDtoComplexAttributeName);
        if (complex != null)
        {
            metadata.IsComplex = true;
            metadata.MaxNestingLevel = complex.ConstructorArguments.FirstOrDefault().Value is int level ? level : 2;
        }
        return metadata;
    }

    private record EntityInfo(string EntityName, ITypeSymbol? EntityTypeSymbol);

    /// <summary>
    /// 从属性中提取实体名称和类型信息
    /// </summary>
    private static EntityInfo? ExtractEntityInfo(AttributeSyntax attributeSyntax, SemanticModel semanticModel, bool isGeneric)
    {
        if (isGeneric)
        {
            // 使用 Roslyn 语法 API 来获取泛型类型参数
            if (attributeSyntax.Name is GenericNameSyntax genericName)
            {
                // 直接获取泛型参数列表中的第一个类型
                if (genericName.TypeArgumentList.Arguments.Count > 0)
                {
                    var typeArg = genericName.TypeArgumentList.Arguments[0];
                    var typeInfo = semanticModel.GetTypeInfo(typeArg);
                    var typeSymbol = typeInfo.Type;

                    if (typeSymbol != null && typeSymbol.TypeKind != TypeKind.Error)
                    {
                        return new EntityInfo(typeSymbol.Name, typeSymbol);
                    }
                }
            }
            return null;
        }
        else
        {
            // 处理非泛型情况，即 typeof(Type) 形式的参数
            if (attributeSyntax.ArgumentList?.Arguments.Count > 0)
            {
                var expression = attributeSyntax.ArgumentList.Arguments[0].Expression;
                if (expression is TypeOfExpressionSyntax typeOfExpr)
                {
                    var typeInfo = semanticModel.GetTypeInfo(typeOfExpr.Type);
                    var typeSymbol = typeInfo.Type;

                    if (typeSymbol != null && typeSymbol.TypeKind != TypeKind.Error)
                    {
                        return new EntityInfo(typeSymbol.Name, typeSymbol);
                    }
                }
            }
            return null;
        }
    }

    /// <summary>
    /// 获取根命名空间
    /// </summary>
    private static string GetNamespace(ISymbol symbol) =>
        symbol.ContainingNamespace.IsGlobalNamespace ? string.Empty : symbol.ContainingNamespace.ToDisplayString();

    private static string WrapNamespace(string? ns, string body, IEnumerable<string> imports, HashSet<string> fileImports)
    {
        if (string.IsNullOrEmpty(ns))
        {
            // 全局命名空间的 using 必须位于所有类型声明之前。
            fileImports.UnionWith(imports);
            return body;
        }
        var usings = string.Join("\n", imports.Select(name => $"using {name};"));
        return $"namespace {ns}\n{{\n{usings}\n{body}\n}}";
    }

    /// <summary>
    /// 获取需排除的属性
    /// </summary>
    private static HashSet<string> GetEscapeProperties(AttributeSyntax attributeSyntax, bool isGeneric)
    {
        HashSet<string> escapes = [];

        if (attributeSyntax.ArgumentList == null)
        {
            return escapes;
        }

        int startIndex = isGeneric ? 0 : 1;
        int count = attributeSyntax.ArgumentList.Arguments.Count;

        for (var i = startIndex; i < count; i++)
        {
            var expressionSyntax = attributeSyntax.ArgumentList.Arguments[i].Expression;
            if (expressionSyntax.IsKind(SyntaxKind.InvocationExpression))
            {
                var name = (expressionSyntax as InvocationExpressionSyntax)!.ArgumentList.DescendantNodes().First().ToString();
                escapes.Add(name.Split(['.'], StringSplitOptions.RemoveEmptyEntries).Last());
            }
            else if (expressionSyntax.IsKind(SyntaxKind.StringLiteralExpression))
            {
                var name = (expressionSyntax as LiteralExpressionSyntax)!.Token.ValueText;
                escapes.Add(name);
            }
            else if (expressionSyntax.IsKind(SyntaxKind.IdentifierName))
            {
                // 处理标识符名称
                var name = (expressionSyntax as IdentifierNameSyntax)!.Identifier.ValueText;
                escapes.Add(name);
            }
        }

        return escapes;
    }

    /// <summary>
    /// 判断一个类型是否为复杂类型（非原始类型）
    /// </summary>
    private static bool IsComplexType(ITypeSymbol type)
    {
        // 排除基本类型、字符串、枚举等
        if (type.IsValueType || type.SpecialType == SpecialType.System_String ||
            type.TypeKind == TypeKind.Enum || type.TypeKind == TypeKind.Array)
            return false;

        // 排除一些常见的系统类型
        var typeName = type.ToDisplayString();
        if (typeName.StartsWith("System.", StringComparison.Ordinal) &&
            !typeName.StartsWith("System.Collections.", StringComparison.Ordinal) &&
            !typeName.StartsWith("System.Linq.", StringComparison.Ordinal))
            return false;

        return true;
    }

    /// <summary>
    /// 判断一个类型是否为集合类型，并获取元素类型
    /// </summary>
    private static bool IsCollectionType(ITypeSymbol type, out ITypeSymbol? elementType)
    {
        elementType = null;

        // 检查是否是数组
        if (type is IArrayTypeSymbol arrayType)
        {
            elementType = arrayType.ElementType;
            return true;
        }

        // 检查是否是泛型集合类型
        if (type is INamedTypeSymbol namedType && namedType.IsGenericType)
        {
            var genericTypeName = namedType.ConstructedFrom.ToDisplayString();
            if (genericTypeName == "System.Collections.Generic.List<T>" ||
                genericTypeName == "System.Collections.Generic.IList<T>" ||
                genericTypeName == "System.Collections.Generic.ICollection<T>" ||
                genericTypeName == "System.Collections.Generic.IEnumerable<T>")
            {
                elementType = namedType.TypeArguments[0];
                return true;
            }
        }

        // 检查是否实现了IEnumerable<T>
        foreach (var interfaceType in type.AllInterfaces)
        {
            if (interfaceType.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IEnumerable<T>")
            {
                elementType = ((INamedTypeSymbol)interfaceType).TypeArguments[0];
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 尝试获取类型对应的DTO类型，如果不存在，则将其添加到待生成的集合中
    /// </summary>
    private static bool TryGetDtoType(Compilation compilation,
                                     ITypeSymbol type,
                                     string currentNamespace,
                                     bool isComplex, // 标识是否为复杂DTO
                                     out INamedTypeSymbol? dtoSymbol,
                                     out string dtoTypeName,
                                     Dictionary<string, AutoDtoMetadata> nestedDtoTypesToGenerate)
    {
        dtoSymbol = null;
        dtoTypeName = string.Empty;

        // 获取类型的简单名称
        string typeName = type.Name;

        // 搜索可能的DTO类型名称 (TypeName + "Dto")
        string possibleDtoName = typeName + "Dto";

        var dtoSymbols = compilation.GetSymbolsWithName(possibleDtoName, SymbolFilter.Type)
                                  .OfType<INamedTypeSymbol>()
                                  .Where(s => s.DeclaredAccessibility == Accessibility.Public)
                                  .ToList();

        if (dtoSymbols.Count > 0)
        {
            // 优先选择相同命名空间下的DTO
            var sameNamespaceDto = dtoSymbols.FirstOrDefault(s =>
                GetNamespace(s) == currentNamespace);

            if (sameNamespaceDto != null)
            {
                dtoSymbol = sameNamespaceDto;
                dtoTypeName = possibleDtoName;
                return true;
            }

            // 如果没有同命名空间的，选择第一个
            dtoSymbol = dtoSymbols[0];
            dtoTypeName = dtoSymbol.ToDisplayString();
            return true;
        }

        // 对于跨库场景，不自动生成嵌套DTO，避免生成不必要的类型
        // 只有在isComplex为true且当前类型在同一编译单元中时才生成嵌套DTO
        if (isComplex && !nestedDtoTypesToGenerate.ContainsKey(typeName))
        {
            // 检查类型是否在当前编译单元中
            var typeInCurrentCompilation = compilation.GetSymbolsWithName(typeName, SymbolFilter.Type)
                                                     .OfType<INamedTypeSymbol>()
                                                     .Any(s => s.Equals(type, SymbolEqualityComparer.Default));

            if (typeInCurrentCompilation)
            {
                dtoTypeName = possibleDtoName;

                var nestedMetadata = new AutoDtoMetadata(
                    typeName,
                    possibleDtoName,
                    [])
                {
                    IsRecord = false, // 默认不使用record类型
                    RootNamespace = currentNamespace,
                    IsComplex = true, // 嵌套DTO也启用复杂类型支持
                    MaxNestingLevel = 2, // 嵌套层级较浅，避免无限递归
                    EntityTypeSymbol = type, // 保存类型符号
                };

                nestedDtoTypesToGenerate.Add(typeName, nestedMetadata);
                return true; // 返回true，表示处理成功（会生成DTO）
            }
        }
        else if (nestedDtoTypesToGenerate.ContainsKey(typeName))
        {
            // 已经在待生成列表中，直接返回类型名称
            dtoTypeName = possibleDtoName;
            return true;
        }

        // 如果不是复杂DTO或者类型不在当前编译单元中，返回false
        return false;
    }

    /// <summary>
    /// 递归处理类型的所有属性，收集需要生成的嵌套DTO类型
    /// </summary>
    private static void ProcessTypeProperties(Compilation compilation,
                                            ITypeSymbol type,
                                            string currentNamespace,
                                            int currentNestingLevel,
                                            int maxNestingLevel,
                                            bool isComplex,
                                            Dictionary<string, AutoDtoMetadata> nestedDtoTypesToGenerate)
    {
        if (currentNestingLevel >= maxNestingLevel)
            return;

        // 非复杂DTO不需要递归处理嵌套类型
        if (!isComplex && currentNestingLevel > 0)
            return;

        foreach (var prop in type.GetMembers().OfType<IPropertySymbol>())
        {
            // 检查属性是否被忽略
            if (HasAutoDtoIgronedAttribute(prop))
                continue;

            // 检查是否是复杂类型
            bool isCollection = IsCollectionType(prop.Type, out ITypeSymbol? elementType);
            ITypeSymbol typeToCheck = isCollection ? elementType! : prop.Type;

            if (typeToCheck != null && IsComplexType(typeToCheck))
            {
                // 尝试获取或创建对应的DTO类型
                if (TryGetDtoType(compilation, typeToCheck, currentNamespace, isComplex, out INamedTypeSymbol? dtoSymbol, out string dtoTypeName, nestedDtoTypesToGenerate))
                {
                    // 如果创建了新的元数据，递归处理该类型的属性
                    if (isComplex && nestedDtoTypesToGenerate.ContainsKey(typeToCheck.Name))
                    {
                        // 使用保存的类型符号进行递归处理
                        var nestedMetadata = nestedDtoTypesToGenerate[typeToCheck.Name];
                        if (nestedMetadata.EntityTypeSymbol != null)
                        {
                            ProcessTypeProperties(compilation, nestedMetadata.EntityTypeSymbol, currentNamespace,
                                currentNestingLevel + 1, maxNestingLevel, isComplex, nestedDtoTypesToGenerate);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// 检查属性是否被标记了 AutoDtoIgronedAttribute 特性
    /// </summary>
    private static bool HasAutoDtoIgronedAttribute(IPropertySymbol prop)
    {
        foreach (var attribute in prop.GetAttributes())
        {
            // 检查特性的完全限定名
            if (attribute.AttributeClass?.ToDisplayString() == AutoDtoIgronedAttributeName ||
                attribute.AttributeClass?.Name == "AutoDtoIgronedAttribute" ||
                attribute.AttributeClass?.Name == "AutoDtoIgroned")
            {
                return true;
            }
        }
        return false;
    }

    private static List<DtoOutput> Generate(Compilation compilation, AutoDtoMetadata? root)
    {
        var outputs = new List<DtoOutput>();
        if (root?.EntityTypeSymbol == null) return outputs;
        var supportsNullable = ((CSharpCompilation)compilation).LanguageVersion >= LanguageVersion.CSharp8;
        Dictionary<string, AutoDtoMetadata> nestedDtoTypesToGenerate = new();
        try
        {
            if (root.IsComplex)
                ProcessTypeProperties(compilation, root.EntityTypeSymbol, root.RootNamespace!, 0,
                    root.MaxNestingLevel, true, nestedDtoTypesToGenerate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outputs.Add(new DtoOutput(null, false, $"AutoDto第一阶段处理 {root.FromClass} 时发生异常: {ex.Message}"));
            return outputs;
        }

        List<AutoDtoMetadata> allMetadatas = [root, .. nestedDtoTypesToGenerate.Values];
        foreach (var metadata in allMetadatas)
        {
            StringBuilder envStringBuilder = new();

            envStringBuilder.AppendLine("// <auto-generated />");
            envStringBuilder.AppendLine("// author:vipwan@outlook.com 万雅虎");
            envStringBuilder.AppendLine("// issue:https://github.com/vipwan/Biwen.AutoClassGen/issues");
            envStringBuilder.AppendLine("// 如果你在使用中遇到问题,请第一时间issue,谢谢!");
            envStringBuilder.AppendLine("// This file is generated by Biwen.AutoClassGen.AutoDtoSourceGenerator");
            envStringBuilder.AppendLine();
            envStringBuilder.AppendLine("using System;");
            envStringBuilder.AppendLine("using System.Collections.Generic;");
            envStringBuilder.AppendLine("using System.Text;");
            envStringBuilder.AppendLine("using System.Threading.Tasks;");
            envStringBuilder.AppendLine("using System.Linq;");
            envStringBuilder.AppendLine("using System.ComponentModel;"); // 添加 Description 特性所需命名空间
            envStringBuilder.AppendLine("using System.ComponentModel.DataAnnotations;"); // 添加 Required 和 StringLength 特性所需命名空间
            envStringBuilder.AppendLine("#pragma warning disable");
            var importPosition = envStringBuilder.Length;
            var fileImports = new HashSet<string>();

#pragma warning disable CA1031 // 不捕获常规异常类型
            try
            {
                string classTemp = $"public partial $isRecord $className  {{ $body }}";
                classTemp = classTemp.Replace("$isRecord", metadata.IsRecord ? "record class" : "class");
                {
                    var className = metadata.ToClass;

                    StringBuilder bodyBuilder = new();
                    List<string> namespaces = [];
                    StringBuilder bodyInnerBuilder = new();
                    StringBuilder mapperBodyBuilder = new();
                    StringBuilder mapperBodyBuilder2 = new();

                    bodyInnerBuilder.AppendLine();

                    List<string> haveProps = [];
                    // 收集生成的所有属性名称
                    HashSet<string> generatedProperties = [];
                    // 存储嵌套对象的属性映射代码
                    Dictionary<string, string> nestedObjectMappers = [];
                    Dictionary<string, string> nestedObjectReverseMappers = [];
                    // 存储嵌套对象的属性名和类型信息
                    Dictionary<string, Tuple<string, string>> nestedObjects = [];

                    // 生成属性
                    void GenProperty(ITypeSymbol @type, bool isBaseType = false, int currentNestingLevel = 0, bool shouldGenerateProperty = true)
                    {
                        var fullNameSpace = GetNamespace(@type);
                        if (fullNameSpace.Length > 0 && !namespaces.Contains(fullNameSpace))
                        {
                            namespaces.Add(fullNameSpace);
                        }

                        @type.GetMembers().OfType<IPropertySymbol>().ToList().ForEach(prop =>
                        {
                            // 检查属性是否被标记了 AutoDtoIgronedAttribute 或包含在忽略列表中
                            if (HasAutoDtoIgronedAttribute(prop) || metadata.Escapes.Contains(prop.Name))
                            {
                                return; // 跳过被忽略的属性
                            }

                            // 确保属性确实属于当前类型，不是从嵌套类型获取的
                            if (prop.ContainingType.Name != @type.Name)
                            {
                                return; // 跳过不属于当前类型的属性
                            }

                            if (!metadata.Escapes.Contains(prop.Name))
                            {
                                // 如果存在同名属性,则不生成
                                if (haveProps.Contains(prop.Name))
                                {
                                    return;
                                }

                                if (!shouldGenerateProperty)
                                {
                                    // 如果不应该生成属性，只处理复杂对象，但不生成属性
                                    // 非复杂DTO不需要处理嵌套层级
                                    if (!metadata.IsComplex)
                                        return;

                                    int maxLevel2 = metadata.MaxNestingLevel;
                                    if (currentNestingLevel < maxLevel2)
                                    {
                                        bool isCollection = IsCollectionType(prop.Type, out ITypeSymbol? elementType);
                                        ITypeSymbol typeToCheck = isCollection ? elementType! : prop.Type;

                                        if (typeToCheck != null && IsComplexType(typeToCheck))
                                        {
                                            if (TryGetDtoType(compilation, typeToCheck, metadata.RootNamespace!, metadata.IsComplex, out INamedTypeSymbol? dtoSymbol, out string dtoTypeName, nestedDtoTypesToGenerate))
                                            {
                                                // 处理嵌套类型
                                                if (currentNestingLevel + 1 < maxLevel2)
                                                {
                                                    // 递归处理嵌套类型，但不生成属性
                                                    GenProperty(typeToCheck, false, currentNestingLevel + 1, false);
                                                }
                                            }
                                        }
                                    }
                                    return;
                                }

                                haveProps.Add(prop.Name);
                                generatedProperties.Add(prop.Name);

                                //如果是泛型属性,則不生成
                                if (prop.ContainingType.TypeParameters.Any(x => x.Name == prop.Type.Name))
                                {
                                    return;
                                }

                                // 处理属性类型，检查是否需要使用DTO类型替换
                                string propTypeName = prop.Type.ToDisplayString();
                                if (!supportsNullable)
                                {
                                    propTypeName = RemoveReferenceTypeNullabilityAnnotations(propTypeName);
                                }
                                string mapperCode = $"{prop.Name} = model.{prop.Name},";
                                string reverseMapperCode = $"{prop.Name} = model.{prop.Name},";

                                // 检查是否是嵌套的复杂类型，并根据 IsComplex 和 MaxNestingLevel 来决定是否处理嵌套对象
                                int maxLevel = metadata.IsComplex ? metadata.MaxNestingLevel : 1;

                                if (currentNestingLevel < maxLevel)
                                {
                                    bool isCollection = IsCollectionType(prop.Type, out ITypeSymbol? elementType);
                                    ITypeSymbol typeToCheck = isCollection ? elementType! : prop.Type;

                                    if (typeToCheck != null && IsComplexType(typeToCheck))
                                    {
                                        // 尝试查找对应的DTO类型
                                        if (TryGetDtoType(compilation, typeToCheck, metadata.RootNamespace!, metadata.IsComplex, out INamedTypeSymbol? dtoSymbol, out string dtoTypeName, nestedDtoTypesToGenerate))
                                        {
                                            // 只有当是复杂DTO时才替换属性类型和映射代码
                                            if (metadata.IsComplex)
                                            {
                                                if (isCollection)
                                                {
                                                    // 集合类型，替换元素类型
                                                    string collectionType = propTypeName;
                                                    // 根据集合类型进行不同的处理
                                                    if (prop.Type is IArrayTypeSymbol)
                                                    {
                                                        propTypeName = $"{dtoTypeName}[]";
                                                    }
                                                    else
                                                    {
                                                        // 替换泛型参数
                                                        propTypeName = Regex.Replace(collectionType,
                                                            Regex.Escape(typeToCheck.ToDisplayString()),
                                                            dtoSymbol?.ToDisplayString() ?? dtoTypeName);
                                                    }
                                                    if (!supportsNullable)
                                                    {
                                                        propTypeName = RemoveReferenceTypeNullabilityAnnotations(propTypeName);
                                                    }

                                                    // 生成集合映射代码
                                                    mapperCode = $"{prop.Name} = model.{prop.Name} != null " +
                                                                $"? model.{prop.Name}.Select(x => x?.MapperTo{dtoTypeName}()).ToList() " +
                                                                $": null,";

                                                    reverseMapperCode = $"{prop.Name} = model.{prop.Name} != null " +
                                                                      $"? model.{prop.Name}.Select(x => x?.MapperTo{typeToCheck.Name}()).ToList() " +
                                                                      $": null,";

                                                    // 记录嵌套对象信息
                                                    nestedObjects[prop.Name] = Tuple.Create(propTypeName, prop.Name);
                                                }
                                                else
                                                {
                                                    // 单一对象类型，直接替换
                                                    propTypeName = dtoSymbol?.ToDisplayString() ?? dtoTypeName;
                                                    if (!supportsNullable)
                                                    {
                                                        propTypeName = RemoveReferenceTypeNullabilityAnnotations(propTypeName);
                                                    }

                                                    // 生成对象映射代码
                                                    mapperCode = $"{prop.Name} = model.{prop.Name}?.MapperTo{dtoTypeName}(),";
                                                    reverseMapperCode = $"{prop.Name} = model.{prop.Name}?.MapperTo{typeToCheck.Name}(),";

                                                    // 记录嵌套对象信息
                                                    nestedObjects[prop.Name] = Tuple.Create(propTypeName, prop.Name);
                                                }

                                                // 确保引用了所需的命名空间
                                                if (dtoSymbol != null && !dtoSymbol.ContainingNamespace.IsGlobalNamespace && !namespaces.Contains(GetNamespace(dtoSymbol)))
                                                {
                                                    namespaces.Add(GetNamespace(dtoSymbol));
                                                }
                                            }

                                            // 只在复杂DTO模式下递归处理嵌套类型
                                            if (metadata.IsComplex && currentNestingLevel + 1 < maxLevel)
                                            {
                                                // 递归处理嵌套类型，但不生成属性
                                                GenProperty(typeToCheck, false, currentNestingLevel + 1, false);
                                            }
                                        }
                                    }
                                }

                                // 处理属性特性
                                var attributesBuilder = new StringBuilder();
                                foreach (var attribute in prop.GetAttributes())
                                {
                                    // 查找Description特性
                                    if (attribute.AttributeClass?.Name == "DescriptionAttribute")
                                    {
                                        var description = attribute.ConstructorArguments.FirstOrDefault().Value?.ToString();
                                        if (!string.IsNullOrEmpty(description))
                                        {
                                            attributesBuilder.AppendLine($"[Description(\"{description}\")]");
                                        }
                                    }
                                    // 查找Required特性
                                    else if (attribute.AttributeClass?.Name == "RequiredAttribute")
                                    {
                                        attributesBuilder.AppendLine("[Required]");
                                    }
                                    // 查找StringLength特性
                                    else if (attribute.AttributeClass?.Name == "StringLengthAttribute")
                                    {
                                        var maxLength = attribute.ConstructorArguments.FirstOrDefault().Value?.ToString();
                                        if (!string.IsNullOrEmpty(maxLength))
                                        {
                                            // 检查是否有MinimumLength参数
                                            var minLength = attribute.NamedArguments
                                                .FirstOrDefault(na => na.Key == "MinimumLength")
                                                .Value.Value?.ToString();

                                            if (!string.IsNullOrEmpty(minLength))
                                            {
                                                attributesBuilder.AppendLine($"[StringLength({maxLength}, MinimumLength = {minLength})]");
                                            }
                                            else
                                            {
                                                attributesBuilder.AppendLine($"[StringLength({maxLength})]");
                                            }
                                        }
                                    }
                                    // 查找Range特性
                                    else if (attribute.AttributeClass?.Name == "RangeAttribute")
                                    {
                                        var min = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value?.ToString() : null;
                                        var max = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value?.ToString() : null;
                                        if (!string.IsNullOrEmpty(min) && !string.IsNullOrEmpty(max))
                                        {
                                            attributesBuilder.AppendLine($"[Range({min}, {max})]");
                                        }
                                    }
                                    // 查找Display特性
                                    else if (attribute.AttributeClass?.Name == "DisplayAttribute")
                                    {
                                        var name = attribute.NamedArguments.FirstOrDefault(na => na.Key == "Name").Value.Value?.ToString();
                                        if (!string.IsNullOrEmpty(name))
                                        {
                                            attributesBuilder.AppendLine($"[Display(Name = \"{name}\")]");
                                        }
                                    }
                                    // EmailAddress
                                    else if (attribute.AttributeClass?.Name == "EmailAddressAttribute")
                                    {
                                        attributesBuilder.AppendLine("[EmailAddress]");
                                    }
                                    // Url
                                    else if (attribute.AttributeClass?.Name == "UrlAttribute")
                                    {
                                        attributesBuilder.AppendLine("[Url]");
                                    }
                                    // Phone
                                    else if (attribute.AttributeClass?.Name == "PhoneAttribute")
                                    {
                                        attributesBuilder.AppendLine("[Phone]");
                                    }
                                    // RegularExpression
                                    else if (attribute.AttributeClass?.Name == "RegularExpressionAttribute")
                                    {
                                        //pattern必须包含,ErrorMessage可能不存在
                                        var pattern = attribute.ConstructorArguments.FirstOrDefault().Value?.ToString();
                                        var errorMessage = attribute.NamedArguments.FirstOrDefault(na => na.Key == "ErrorMessage").Value.Value?.ToString();
                                        if (!string.IsNullOrEmpty(pattern))
                                        {
                                            if (!string.IsNullOrEmpty(errorMessage))
                                            {
                                                attributesBuilder.AppendLine($"[RegularExpression(\"{pattern}\", ErrorMessage = \"{errorMessage}\")]");
                                            }
                                            else
                                            {
                                                attributesBuilder.AppendLine($"[RegularExpression(\"{pattern}\")]");
                                            }
                                        }
                                    }
                                    // 其他特性可以根据需要添加
                                }

                                // prop:
                                var raw = $"public {propTypeName} {prop.Name} {{get;set;}}";
                                // body:
                                bodyInnerBuilder.AppendLine($"/// <inheritdoc cref=\"{@type.ToDisplayString()}.{prop.Name}\" />");
                                // 添加特性
                                if (attributesBuilder.Length > 0)
                                {
                                    bodyInnerBuilder.Append(attributesBuilder.ToString());
                                }
                                bodyInnerBuilder.AppendLine($"{raw}");

                                // 只有public的属性才能赋值.且可写
                                if (prop.GetMethod?.DeclaredAccessibility == Accessibility.Public)
                                {
                                    mapperBodyBuilder.AppendLine(mapperCode);
                                }

                                // 如果是嵌套对象，保存映射代码以便处理嵌套属性
                                if (nestedObjects.ContainsKey(prop.Name))
                                {
                                    nestedObjectMappers[prop.Name] = mapperCode;
                                }

                                // mapper2:
                                if (prop.GetMethod?.DeclaredAccessibility == Accessibility.Public &&
                                    prop.SetMethod?.DeclaredAccessibility == Accessibility.Public)
                                {
                                    mapperBodyBuilder2.AppendLine(reverseMapperCode);

                                    // 如果是嵌套对象，保存映射代码以便处理嵌套属性
                                    if (nestedObjects.ContainsKey(prop.Name))
                                    {
                                        nestedObjectReverseMappers[prop.Name] = reverseMapperCode;
                                    }
                                }
                            }
                        });
                    }

                    // 生成属性:
                    var symbol = metadata.EntityTypeSymbol;

                    //引用了其他库但无法解析类型
                    if (symbol is null)
                        continue;

                    GenProperty(symbol, false, 0, true);

                    // 生成父类的属性:
                    INamedTypeSymbol? baseType = symbol.BaseType;
                    while (baseType != null && baseType.Name != "Object" && baseType.ToDisplayString() != "object")
                    {
                        GenProperty(baseType, true, 0, true);
                        baseType = baseType.BaseType;
                    }

                    var rawClass = classTemp.Replace("$className", className);
                    rawClass = rawClass.Replace("$body", bodyInnerBuilder.ToString());
                    // append:
                    bodyBuilder.AppendLine(rawClass);

                    var source = WrapNamespace(metadata.RootNamespace, bodyBuilder.ToString(), namespaces, fileImports);

                    // 为嵌套对象生成特殊的映射代码
                    // 例如，对于 Person.Address.Street，生成 Street = model.Address?.Street
                    var specialMapperBuilder = new StringBuilder();
                    var specialReverseMapperBuilder = new StringBuilder();

                    // 对于复杂类型，生成特殊映射逻辑
                    if (metadata.IsComplex)
                    {
                        // 处理嵌套对象的属性映射
                        foreach (var entry in nestedObjects)
                        {
                            string propName = entry.Key;

                            // 已经处理过的嵌套对象属性
                            if (nestedObjectMappers.ContainsKey(propName))
                            {
                                // 这里保留嵌套对象的映射代码
                                specialMapperBuilder.AppendLine(nestedObjectMappers[propName]);
                            }
                            if (nestedObjectReverseMappers.ContainsKey(propName))
                            {
                                // 这里保留嵌套对象的映射代码
                                specialReverseMapperBuilder.AppendLine(nestedObjectReverseMappers[propName]);
                            }
                        }
                    }

                    // 合并映射代码
                    var finalMapperBodyBuilder = new StringBuilder();
                    var finalReverseMapperBodyBuilder = new StringBuilder();

                    // 添加普通属性映射
                    foreach (var line in mapperBodyBuilder.ToString().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var propertyName = line.Trim().Split('=')[0].Trim();
                        // 确保不是嵌套对象映射，避免重复
                        if (!nestedObjectMappers.ContainsKey(propertyName))
                        {
                            finalMapperBodyBuilder.AppendLine(line);
                        }
                    }

                    // 添加嵌套对象映射
                    finalMapperBodyBuilder.Append(specialMapperBuilder.ToString());

                    // 添加普通属性反向映射
                    foreach (var line in mapperBodyBuilder2.ToString().Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var propertyName = line.Trim().Split('=')[0].Trim();
                        // 确保不是嵌套对象映射，避免重复
                        if (!nestedObjectReverseMappers.ContainsKey(propertyName))
                        {
                            finalReverseMapperBodyBuilder.AppendLine(line);
                        }
                    }

                    // 添加嵌套对象反向映射
                    finalReverseMapperBodyBuilder.Append(specialReverseMapperBuilder.ToString());

                    // 生成静态映射调用 (仅正向)
                    string staticMapperCall = string.Empty;
                    if (metadata.StaticMapperTypeSymbol != null)
                    {
                        // 验证静态Mapper是否与当前DTO兼容
                        if (IsCompatibleStaticMapper(metadata.StaticMapperTypeSymbol, metadata.EntityTypeSymbol, metadata.ToClass))
                        {
                            staticMapperCall = $"{metadata.StaticMapperTypeSymbol.ToDisplayString()}.Map(model, retn);";
                        }
                    }

                    string[] dtoImports = string.IsNullOrEmpty(metadata.RootNamespace) ? [] : [metadata.RootNamespace!];
                    var mapperSource = WrapNamespace(GetNamespace(symbol), MapperTemplate, dtoImports, fileImports);

                    mapperSource = mapperSource.Replace("$baseclass", metadata.FromClass);
                    mapperSource = mapperSource.Replace("$dtoclass", className);
                    mapperSource = mapperSource.Replace("$body", finalMapperBodyBuilder.ToString());
                    mapperSource = mapperSource.Replace("$2body", finalReverseMapperBodyBuilder.ToString());
                    mapperSource = mapperSource.Replace("$staticmap$", staticMapperCall);
                    mapperSource = mapperSource.Replace("$staticmap2$", string.Empty);
                    source = $"{source}\r\n{mapperSource}";
                    envStringBuilder.AppendLine(source);
                }
                foreach (var ns in fileImports.OrderBy(name => name, StringComparer.Ordinal))
                    envStringBuilder.Insert(importPosition, $"using {ns};\n");
                envStringBuilder.AppendLine("#pragma warning restore");
                var name = string.IsNullOrEmpty(metadata.RootNamespace) ? metadata.ToClass : $"{metadata.RootNamespace}.{metadata.ToClass}";
                var hint = $"Biwen.AutoClassGenDto.{name}.g.cs";
                outputs.Add(new DtoOutput(new GeneratedSource(hint, envStringBuilder.ToString()), metadata != root));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outputs.Add(new DtoOutput(null, false, $"AutoDto生成器处理 {metadata.FromClass} 时发生异常: {ex.Message}"));
            }
#pragma warning restore CA1031
        }
        return outputs;
    }

    private static bool IsCompatibleStaticMapper(INamedTypeSymbol mapperType, ITypeSymbol? fromSymbol, string targetDtoName)
    {
        if (fromSymbol == null) return false;
        foreach (var iface in mapperType.AllInterfaces)
        {
            if (iface.Name == "IStaticAutoDtoMapper" && iface.TypeArguments.Length == 2)
            {
                var fromArg = iface.TypeArguments[0];
                var toArg = iface.TypeArguments[1];
                if (SymbolEqualityComparer.Default.Equals(fromArg, fromSymbol))
                {
                    // 允许名称或完整限定名匹配
                    if (toArg.Name == targetDtoName || toArg.ToDisplayString().EndsWith('.' + targetDtoName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }
        // 兼容用户未实现接口但直接提供静态 Map(User, TargetDto) 方法的情况
        // 查找静态 Map 方法匹配参数
        var mapMethods = mapperType.GetMembers("Map").OfType<IMethodSymbol>().Where(m => m.IsStatic && m.Parameters.Length == 2);
        foreach (var m in mapMethods)
        {
            if (SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, fromSymbol) &&
                (m.Parameters[1].Type.Name == targetDtoName || m.Parameters[1].Type.ToDisplayString().EndsWith('.' + targetDtoName, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private record AutoDtoMetadata(string FromClass, string ToClass, HashSet<string> Escapes)
    {
        public string? RootNamespace { get; set; }
        /// <summary>
        /// 是否为 record class
        /// </summary>
        public bool IsRecord { get; set; }
        /// <summary>
        /// 是否为复杂DTO,复杂DTO会递归处理属性的复杂类型,默认:false
        /// </summary>
        public bool IsComplex { get; set; }
        /// <summary>
        /// 如果为复杂DTO,则递归处理的最大嵌套层级,默认:2
        /// </summary>
        public int MaxNestingLevel { get; set; } = 2;
        /// <summary>
        /// 原始类型的符号引用,用于避免重复查找
        /// </summary>
        public ITypeSymbol? EntityTypeSymbol { get; set; }

        /// <summary>
        /// 新增: 提供静态映射方法的类型符号引用
        /// </summary>
        public INamedTypeSymbol? StaticMapperTypeSymbol { get; set; }
    }

    /// <summary>
    /// 新增: 低于C#8时移除引用类型的可空注解(保留值类型可空)
    /// </summary>
    /// <param name="typeDisplay"></param>
    /// <returns></returns>
    private static string RemoveReferenceTypeNullabilityAnnotations(string typeDisplay)
    {
        if (string.IsNullOrEmpty(typeDisplay)) return typeDisplay;
        var sb = new StringBuilder(typeDisplay.Length);
        for (int i = 0; i < typeDisplay.Length; i++)
        {
            char c = typeDisplay[i];
            if (c == '?')
            {
                int j = i - 1;
                while (j >= 0 && (char.IsLetterOrDigit(typeDisplay[j]) || typeDisplay[j] == '.'))
                {
                    j--;
                }
                var token = typeDisplay.Substring(j + 1, i - j - 1);
                var shortName = token.Split('.').Last();
                if (IsNullableValueTypeName(shortName))
                {
                    sb.Append('?'); // 保留值类型的可空
                }
                // 引用类型直接丢弃 '?'
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 兼容小于C#8的低版本可空值类型名称判断
    /// </summary>
    /// <param name="shortName"></param>
    /// <returns></returns>
    private static bool IsNullableValueTypeName(string shortName) => shortName switch
    {
        "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or
        "float" or "double" or "decimal" or "char" or "DateTime" or "DateTimeOffset" or "Guid" => true,
        _ => false,
    };

    #region Template
    private const string MapperTemplate = @"

    public static partial class $baseclassTo$dtoclassExtentions
    {
        /// <summary>
        /// custom mapper
        /// </summary>
        static partial void MapperToPartial($baseclass from, $dtoclass to);
        /// <summary>
        /// mapper to $dtoclass
        /// </summary>
        /// <returns></returns>
        public static $dtoclass MapperTo$dtoclass(this $baseclass model)
        {
            if (model == null) return null;
            
            var retn = new $dtoclass()
            {
                $body
            };
            $staticmap$
            MapperToPartial(model, retn);
            return retn;
        }

        /// <summary>
        /// ProjectTo $dtoclass
        /// </summary>
        public static IQueryable<$dtoclass> ProjectTo$dtoclass(this IQueryable<$baseclass> query)
        {
            return query.Select(model => model.MapperTo$dtoclass());
        }
    }

    public static partial class $dtoclassTo$baseclassExtentions
    {
        /// <summary>
        /// custom mapper
        /// </summary>
        static partial void MapperToPartial($dtoclass from, $baseclass to);
        /// <summary>
        /// mapper to $baseclass
        /// </summary>
        /// <returns></returns>
        public static $baseclass MapperTo$baseclass(this $dtoclass model)
        {
            if (model == null) return null;
            
            var retn = new $baseclass()
            {
                $2body
            };
            $staticmap2$
            MapperToPartial(model, retn);
            return retn;
        }
    }

";
    #endregion
}
