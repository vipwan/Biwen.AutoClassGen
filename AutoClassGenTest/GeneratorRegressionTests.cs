using System.Reflection;
using Biwen.AutoClassGen;
using Biwen.AutoClassGen.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace AutoClassGenTest;

/// <summary>
/// 验证源生成器生成的代码能正确编译和运行，并检查增量生成时的缓存复用情况。
/// </summary>
public partial class GeneratorRegressionTests
{
    /// <summary>
    /// 验证泛型和非泛型 AutoDto 特性引用同一个嵌套类型时，只生成一份嵌套 DTO。
    /// </summary>
    [Fact]
    public void SharedNestedDtoIsEmittedOnceAcrossAttributeForms()
    {
        var assembly = Generate(new AutoDtoSourceGenerator(), """
            namespace Sample {
                public class Address { public int Number { get; set; } }
                public class Buyer { public Address Home { get; set; } }
                public class Seller { public Address Office { get; set; } }
                [AutoDto(typeof(Buyer)), AutoDtoComplex] public partial class BuyerDto {}
                [AutoDto<Seller>, AutoDtoComplex] public partial class SellerDto {}
            }
            """);
        var address = assembly.GetType("Sample.AddressDto", true);
        Assert.Equal(address, assembly.GetType("Sample.BuyerDto")!.GetProperty("Home")!.PropertyType);
        Assert.Equal(address, assembly.GetType("Sample.SellerDto")!.GetProperty("Office")!.PropertyType);
    }

    /// <summary>
    /// 验证修改一个枚举、DTO 对应的实体或接口后，生成器只更新受影响的输出，并复用另一个目标的缓存。
    /// </summary>
    [Theory]
    [InlineData("AutoQuery.Source", "public class A { public int Old {get;} } [AutoQuery<A>] public class First { [QueryEqual] public int Old {get;} }",
        "public class B { public int Keep {get;} } [AutoQuery<B>] public class Second { [QueryEqual] public int Keep {get;} }")]
    [InlineData("AutoDescription.Source", "[AutoDescription] public enum First { Old }",
        "[AutoDescription] public enum Second { Keep }")]
    [InlineData("AutoDto.Source", "public class First { public int Old {get;set;} } [AutoDto<First>] public partial class FirstDto {}",
        "public class Second { public int Keep {get;set;} } [AutoDto<Second>] public partial class SecondDto {}")]
    [InlineData("AutoGen.Source", "public interface IA { int Old {get;} } [AutoGen(\"First\", \"Sample\")] public interface IFirst : IA {}",
        "public interface IB { int Keep {get;} } [AutoGen(\"Second\", \"Sample\")] public interface ISecond : IB {}")]
    public void EditingOneTargetReusesOtherOutput(string step, string first, string second)
    {
        IIncrementalGenerator generator = step switch
        {
            "AutoDescription.Source" => new AutoDescriptionSourceGenerator(),
            "AutoQuery.Source" => new AutoQuerySourceGenerator(),
            "AutoDto.Source" => new AutoDtoSourceGenerator(),
            _ => new AutoGenSourceGenerator()
        };
        static SyntaxTree Parse(string text) => CSharpSyntaxTree.ParseText(
            "using Biwen.AutoClassGen.Attributes; namespace Sample; " + text);
        var original = Parse(first);
        var compilation = CSharpCompilation.Create("Edit", [original, Parse(second)], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        var edited = compilation.ReplaceSyntaxTree(original, Parse(first.Replace("Old", "Changed")));
        driver = driver.RunGeneratorsAndUpdateCompilation(edited, out var output, out var diagnostics, TestContext.Current.CancellationToken);
        Assert.Empty(diagnostics);
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var result = Assert.Single(driver.GetRunResult().Results);
        Assert.Equal(2, result.GeneratedSources.Length);
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("Changed"));
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("Keep"));
        var reasons = result.TrackedSteps[step].SelectMany(s => s.Outputs).Select(o => o.Reason);
        Assert.Contains(IncrementalStepRunReason.Modified, reasons);
        var outputs = result.TrackedOutputSteps.Values.SelectMany(s => s).SelectMany(s => s.Outputs);
        Assert.Single(outputs, o => o.Reason == IncrementalStepRunReason.Cached);
        Assert.Single(outputs, o => o.Reason == IncrementalStepRunReason.Modified);
    }

    /// <summary>
    /// 验证修改一个实体的服务命名空间后，AutoCurd 只重新生成该实体的服务代码。
    /// </summary>
    [Fact]
    public void CurdOnlyRegeneratesChangedService()
    {
        // AutoCurd 是内部生成器，通过程序集加载，避免为测试改变可见性。
        var generator = (IIncrementalGenerator)typeof(AutoDtoSourceGenerator).Assembly
            .CreateInstance("Biwen.AutoClassGen.AutoCurdSourceGenerator")!;
        static SyntaxTree Parse(string ns) => CSharpSyntaxTree.ParseText($$"""
            using Biwen.AutoClassGen.Attributes;
            namespace Models;
            public class Context {}
            [AutoCurd<Context>("{{ns}}")] public class Buyer {}
            [AutoCurd(typeof(Context), "Fixed")] public class Seller {}
            """);
        var original = Parse("Before");
        var compilation = CSharpCompilation.Create("Services", [original], References);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(original, Parse("After")), TestContext.Current.CancellationToken);
        var result = Assert.Single(driver.GetRunResult().Results);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(2, result.GeneratedSources.Length);
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("namespace After"));
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("namespace Fixed"));
        var outputs = result.TrackedOutputSteps.Values.SelectMany(s => s).SelectMany(s => s.Outputs);
        Assert.Single(outputs, o => o.Reason == IncrementalStepRunReason.Cached);
        Assert.Single(outputs, o => o.Reason == IncrementalStepRunReason.Modified);
    }

    /// <summary>
    /// 验证修改无关代码后，服务注册和装饰器注册均复用缓存，并保留最后指定的装饰器。
    /// </summary>
    [Fact]
    public void UnrelatedEditsReuseServiceRegistrations()
    {
        var services = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Linq;
            global using Microsoft.Extensions.DependencyInjection;
            using Biwen.AutoClassGen.Attributes;
            namespace Sample;
            [AutoDecor(typeof(Initial))] public interface IService {}
            [AutoInject<IService>] public class Service : IService {}
            public class Initial : IService {}
            [AutoDecorFor<IService>] public class Final : IService {}
            """, cancellationToken: TestContext.Current.CancellationToken);
        var unrelated = CSharpSyntaxTree.ParseText("class Unrelated {}", cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("Services", [services, unrelated], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AutoInjectSourceGenerator().AsSourceGenerator(), new AutoDecorSourceGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        var edited = compilation.ReplaceSyntaxTree(unrelated, CSharpSyntaxTree.ParseText("class Other {}", cancellationToken: TestContext.Current.CancellationToken));
        driver = driver.RunGeneratorsAndUpdateCompilation(edited, out var output, out var diagnostics, TestContext.Current.CancellationToken);
        Assert.Empty(diagnostics);
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        foreach (var result in driver.GetRunResult().Results)
        {
            Assert.Single(result.GeneratedSources);
            var outputs = result.TrackedOutputSteps.Values.SelectMany(s => s).SelectMany(s => s.Outputs);
            Assert.Equal(IncrementalStepRunReason.Cached, Assert.Single(outputs).Reason);
        }
        var decor = driver.GetRunResult().Results[1].GeneratedSources[0].SourceText.ToString();
        Assert.Contains("global::Sample.Final", decor);
        Assert.DoesNotContain("global::Sample.Initial", decor);
    }

    /// <summary>
    /// 验证只修改程序集名时，自动注册扩展类会迁移到新命名空间，不会复用旧输出。
    /// </summary>
    [Fact]
    public void InjectUpdatesNamespaceWhenAssemblyIsRenamed()
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText("using Biwen.AutoClassGen.Attributes; [AutoInject] public class Service {}", cancellationToken: ct);
        var compilation = CSharpCompilation.Create("Before", [tree], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AutoInjectSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var before, out _, ct);
        Assert.NotNull(before.GetTypeByMetadataName("Before.AutoInjectExtension"));
        driver.RunGeneratorsAndUpdateCompilation(compilation.WithAssemblyName("After"), out var after, out var diagnostics, ct);
        Assert.Empty(diagnostics);
        Assert.Empty(after.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Null(after.GetTypeByMetadataName("Before.AutoInjectExtension"));
        Assert.NotNull(after.GetTypeByMetadataName("After.AutoInjectExtension"));
    }

    /// <summary>
    /// 验证切换语言版本时，自动注册代码按 C# 10 的版本边界选择文件范围或块级命名空间。
    /// </summary>
    [Fact]
    public void InjectTracksNamespaceSyntaxAcrossLanguageVersions()
    {
        var ct = TestContext.Current.CancellationToken;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AutoInjectSourceGenerator());
        foreach (var version in new[] { LanguageVersion.CSharp9, LanguageVersion.CSharp10, LanguageVersion.CSharp9 })
        {
            var options = new CSharpParseOptions(version);
            var tree = CSharpSyntaxTree.ParseText("using Biwen.AutoClassGen.Attributes; [AutoInject] public class Service {}", options, cancellationToken: ct);
            var compilation = CSharpCompilation.Create("Services", [tree], References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            driver = driver.WithUpdatedParseOptions(options)
                .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, ct);
            Assert.Empty(diagnostics);
            Assert.Empty(output.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error));
            var generated = Assert.Single(driver.GetRunResult().GeneratedTrees);
            var declaration = Assert.Single(generated.GetCompilationUnitRoot(ct).Members);
            Assert.Equal(version == LanguageVersion.CSharp10 ? SyntaxKind.FileScopedNamespaceDeclaration
                : SyntaxKind.NamespaceDeclaration, declaration.Kind());
        }
    }

    /// <summary>
    /// 验证可空范围、继承属性和字符串条件按交集筛选，并保留零值、布尔假值和构造查询时的参数。
    /// </summary>
    [Fact]
    public void AutoQueryCombinesOptionalConditions()
    {
        var assembly = Generate(new AutoQuerySourceGenerator(), """
            using System.Linq;
            namespace Sample;
            public class Base { public string Name { get; set; } }
            public class User : Base { public int? Age { get; set; } public bool Active { get; set; } }
            [AutoQuery<User>] public class Filter {
                [QueryContains(nameof(User.Name))] public string Term { get; set; }
                [QueryGreaterThanOrEqual(nameof(User.Age))] public int? Min { get; set; }
                [QueryLessThanOrEqual(nameof(User.Age))] public int? Max { get; set; }
                [QueryEqual] public bool? Active { get; set; }
                public int Page { get; set; }
            }
            public static class Probe {
                public static string Run() {
                    var users = new[] {
                        new User { Name = "Tom", Age = 0 }, new User { Name = "Tommy", Age = 2 },
                        new User { Name = "Tom", Age = 1, Active = true }, new User { Name = "Tom", Age = -1 },
                        new User { Name = "Tom", Age = 3 }, new User { Name = "Tom" },
                        new User { Age = 1 }, new User { Name = "Sue", Age = 1 }
                    }.AsQueryable();
                    var filter = new Filter { Term = "  " };
                    if (users.ApplyQuery(filter) != users) return "unexpected filter";
                    filter.Term = "om"; filter.Min = 0; filter.Max = 2; filter.Active = false;
                    var query = users.ApplyQuery(filter);
                    filter.Term = "Sue";
                    return string.Join(",", query.Select(u => u.Name));
                }
            }
            """);
        Assert.Equal("Tom,Tommy", assembly.GetType("Sample.Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    /// <summary>
    /// 验证非泛型特性生成的前缀、后缀、不等于及开区间条件。
    /// </summary>
    [Fact]
    public void AutoQuerySupportsNonGenericAttribute()
    {
        var assembly = Generate(new AutoQuerySourceGenerator(), """
            using System.Linq;
            public class Row { public string Code { get; set; } public int Id { get; set; } }
            [AutoQuery(typeof(Row))] public class Filter {
                [QueryStartsWith("Code")] public string Prefix => "a";
                [QueryEndsWith("Code")] public string Suffix => "z";
                [QueryNotEqual] public int Id => 2;
                [QueryGreaterThan("Id")] public int Lower => 0;
                [QueryLessThan("Id")] public int Upper => 3;
                public static int Run() => new[] {
                    new Row { Code = "az", Id = 0 }, new Row { Code = "az", Id = 1 },
                    new Row { Code = "az", Id = 2 }, new Row { Code = "az", Id = 3 },
                    new Row { Code = "ab", Id = 1 }, new Row { Code = "bz", Id = 1 }
                }.AsQueryable().ApplyQuery(new Filter()).Single().Id;
            }
            """, LanguageVersion.CSharp7_3);
        Assert.Equal(1, assembly.GetType("Filter")!.GetMethod("Run")!.Invoke(null, null));
    }

    /// <summary>
    /// 验证缺少条件、属性不存在、类型不匹配或运算符不适用时报告编译错误，防止静默漏筛。
    /// </summary>
    [Theory]
    [InlineData("", "BWQ001")]
    [InlineData("[QueryEqual] public int Missing { get; set; }", "BWQ002")]
    [InlineData("[QueryEqual] public string Id { get; set; }", "BWQ002")]
    [InlineData("[QueryContains] public int Id { get; set; }", "BWQ002")]
    [InlineData("[QueryEqual, QueryNotEqual] public int Id { get; set; }", "BWQ002")]
    public void AutoQueryRejectsInvalidConditions(string property, string id)
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Biwen.AutoClassGen.Attributes;
            public class Row { public int Id { get; set; } }
            [AutoQuery<Row>] public class Filter { {{property}} }
            """, cancellationToken: ct);
        var compilation = CSharpCompilation.Create("Invalid", [tree], References);
        var result = CSharpGeneratorDriver.Create(new AutoQuerySourceGenerator()).RunGenerators(compilation, ct).GetRunResult();
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Empty(result.GeneratedTrees);
    }

    private static readonly MetadataReference[] References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Append(typeof(AutoDtoAttribute).Assembly.Location)
        .Append(typeof(IServiceCollection).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path))];

    private static Assembly Generate(IIncrementalGenerator generator, string source,
        LanguageVersion version = LanguageVersion.Default)
    {
        var options = new CSharpParseOptions(version);
        var tree = CSharpSyntaxTree.ParseText("using Biwen.AutoClassGen.Attributes;\n" + source, options);
        var compilation = CSharpCompilation.Create("Regression", [tree], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: options);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
        Assert.Empty(diagnostics);
        using var stream = new MemoryStream();
        var result = output.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }

    /// <summary>
    /// 验证 AutoDto 能在全局命名空间和嵌套命名空间中为 DTO 生成对应的属性。
    /// </summary>
    [Fact]
    public void DtoSupportsGlobalAndNestedNamespaces()
    {
        var assembly = Generate(new AutoDtoSourceGenerator(), """
            public class User { public int Id { get; set; } }
            [AutoDto(typeof(User))] public partial class UserDto {}
            namespace Outer { namespace Inner {
                public class Item { public int Count { get; set; } }
                [AutoDto(typeof(Item))] public partial class ItemDto {}
            } }
            """);
        Assert.NotNull(assembly.GetType("UserDto")!.GetProperty("Id"));
        Assert.NotNull(assembly.GetType("Outer.Inner.ItemDto")!.GetProperty("Count"));
    }

    /// <summary>
    /// 验证实体与 DTO 分别位于全局命名空间和具名命名空间时，两种布局下的映射方法都能正确传递属性值。
    /// </summary>
    [Fact]
    public void MappersWorkAcrossGlobalAndNamedNamespaces()
    {
        var assembly = Generate(new AutoDtoSourceGenerator(), """
            public class User { public int Id { get; set; } }
            [AutoDto(typeof(Models.Item))] public partial class ItemDto {}
            namespace Models {
                public class Item { public int Count { get; set; } }
                [AutoDto(typeof(User))] public partial class UserDto {}
                public static class Probe {
                    public static int Map() =>
                        new User { Id = 4 }.MapperToUserDto().Id +
                        new Item { Count = 5 }.MapperToItemDto().Count;
                }
            }
            """);
        Assert.Equal(9, assembly.GetType("Models.Probe")!.GetMethod("Map")!.Invoke(null, null));
    }

    /// <summary>
    /// 验证不同 C# 版本生成的枚举描述方法都能原样返回引号、反斜杠和换行符。
    /// </summary>
    [Theory]
    [InlineData(LanguageVersion.CSharp7_3)]
    [InlineData(LanguageVersion.CSharp12)]
    public void DescriptionPreservesSpecialCharacters(LanguageVersion version)
    {
        var assembly = Generate(new AutoDescriptionSourceGenerator(), """
            [AutoDescription] public enum State {
                [System.ComponentModel.Description("a\"b\\c\nnext")] Ready
            }
            """, version);
        Assert.Equal("a\"b\\c\nnext", Describe(assembly, "Ready"));
    }

    /// <summary>
    /// 验证多个枚举成员的值相同时，生成的代码能够编译，并返回第一个声明的成员的描述。
    /// </summary>
    [Theory]
    [InlineData(LanguageVersion.CSharp7_3)]
    [InlineData(LanguageVersion.CSharp12)]
    public void DescriptionUsesFirstDeclaredAlias(LanguageVersion version)
    {
        var assembly = Generate(new AutoDescriptionSourceGenerator(), """
            [AutoDescription] public enum State {
                [System.ComponentModel.Description("first")] Success = 1, OK = 1
            }
            """, version);
        Assert.Equal("first", Describe(assembly, "OK"));
    }

    private static string Describe(Assembly assembly, string member)
    {
        var value = Enum.Parse(assembly.GetType("State")!, member);
        return (string)assembly.GetType("System.EnumDescriptionExtensions")!
            .GetMethod("Description")!.Invoke(null, [value])!;
    }

    /// <summary>
    /// 验证同一个实现类上的多个注入特性均能生效，并保留各自的服务类型、生命周期和服务键。
    /// </summary>
    [Fact]
    public void InjectRegistersEveryAttribute()
    {
        var assembly = Generate(new AutoInjectSourceGenerator(), """
            public interface IA {}
            public interface IB {}
            [AutoInject(typeof(IA))]
            [AutoInject(typeof(IB)), AutoInject<IA>(ServiceLifetime.Singleton)]
            [AutoInjectKeyed<IB>("one"), AutoInjectKeyed("two", typeof(IB))]
            public class Service : IA, IB {}
            """);
        var services = new ServiceCollection();
        assembly.GetType("Regression.AutoInjectExtension")!.GetMethod("AddAutoInject")!
            .Invoke(null, [services]);
        Assert.Equal(5, services.Count);
        Assert.Contains(services, s => s.ServiceType.Name == "IA" && s.Lifetime == Microsoft.Extensions.DependencyInjection.ServiceLifetime.Scoped);
        Assert.Contains(services, s => s.ServiceType.Name == "IA" && s.Lifetime == Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton);
        Assert.Contains(services, s => s.ServiceType.Name == "IB" && !s.IsKeyedService);
        Assert.Contains(services, s => s.ServiceType.Name == "IB" && Equals(s.ServiceKey, "one"));
        Assert.Contains(services, s => s.ServiceType.Name == "IB" && Equals(s.ServiceKey, "two"));
    }
}
