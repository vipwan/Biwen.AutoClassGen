# AutoQuery 自动生成查询条件

给查询类添加 `[AutoQuery<TEntity>]`，再标注参与筛选的属性。生成器在查询类所在的命名空间中生成 `ApplyQuery` 扩展方法。它接收 `IQueryable<TEntity>` 并返回相同类型，调用方可以继续排序、分页或投影。

## 快速使用

引用包含 AutoQuery 的 Biwen.AutoClassGen 生成器及配套特性包。下面的示例使用控制台项目已有的 `User` 实体。

```csharp
using Biwen.AutoClassGen.Attributes;
using Biwen.AutoClassGen.TestConsole.Entitys;

namespace Biwen.AutoClassGen.TestConsole.Queries;

[AutoQuery<User>]
public class UserQuery
{
    [QueryContains(nameof(User.FirstName))]
    public string? Name { get; set; }

    [QueryGreaterThanOrEqual(nameof(User.Age))]
    public int? MinAge { get; set; }

    [QueryLessThanOrEqual(nameof(User.Age))]
    public int? MaxAge { get; set; }

    [QueryEqual]
    public string? Email { get; set; }
}
```

使用扩展方法时，引入查询类的命名空间和 `System.Linq`。查询类无需声明为 `partial`。使用不支持泛型特性的框架或语言版本时，可改用 `[AutoQuery(typeof(User))]`。两种形式只选一种。

```csharp
var filter = new UserQuery { Name = "biwen", MinAge = 19, MaxAge = 25 };
var matches = users.AsQueryable()
    .ApplyQuery(filter)
    .OrderBy(user => user.Age)
    .Select(user => user.FirstName)
    .ToList();
```

[控制台示例](Biwen.AutoClassGen.TestConsole/Program.cs)中，biwen 年龄为 18，biwen2 年龄为 20。两人都满足姓名条件，只有 biwen2 落在年龄区间内，控制台输出 `AutoQuery: biwen2`。需要返回 DTO 时，可以把 `Select(...)` 换成 AutoDto 的 `ProjectToUserDto()`。

## 条件特性

每个参与筛选的属性标注一个条件特性。省略参数时匹配同名实体属性。名称不同时建议使用 `nameof`，例如 `[QueryEqual(nameof(User.Email))]`。可以用多个条件属性筛选同一个实体属性。

| 特性 | 条件 | 适用类型 |
| --- | --- | --- |
| `QueryEqual` | 等于 | 有序类型、字符串、布尔、枚举、Guid |
| `QueryNotEqual` | 不等于 | 同上 |
| `QueryContains` | 包含文本 | 字符串 |
| `QueryStartsWith` | 前缀匹配 | 字符串 |
| `QueryEndsWith` | 后缀匹配 | 字符串 |
| `QueryGreaterThan` | 大于 | 有序类型 |
| `QueryGreaterThanOrEqual` | 大于或等于 | 有序类型 |
| `QueryLessThan` | 小于 | 有序类型 |
| `QueryLessThanOrEqual` | 小于或等于 | 有序类型 |

有序类型包括常用整数类型（byte 至 ulong）、float、double、decimal、char、DateTime、DateTimeOffset、DateOnly、TimeOnly 和 TimeSpan。条件和实体属性去除可空包装后的类型必须一致。

## 组合与执行规则

- 所有生效的条件通过多个 `Where` 取交集。未标注属性不参与查询，可用于保存分页参数。
- 条件值为 `null`、空字符串或纯空白时跳过。所有条件均跳过时返回原查询。不能使用 `null` 表示筛选空值。
- `0`、`false` 和非可空值类型的默认值都参与筛选。可选条件请使用 `int?`、`bool?` 等类型。
- 文本匹配会排除对应实体属性为 `null` 的记录。大小写规则和 SQL 翻译取决于 LINQ 提供程序及数据库配置。
- 调用 `ApplyQuery` 时读取条件值，枚举时才执行查询。之后修改条件对象不会改变已构造的查询。查询源和条件对象本身均不能为空。
- EF Core 的 `DbSet<T>` 可以直接调用 `ApplyQuery`。生成代码使用 `Queryable.Where`，不依赖 EF Core，也不会自动加载数据。

## 编译诊断

| 编号 | 检查项 |
| --- | --- |
| `BWQ001` | 使用顶层非泛型查询类和顶层实体类，选择一种 AutoQuery 特性，并至少声明一个条件。 |
| `BWQ002` | 检查属性是否公开可读、是否为实例属性、目标属性名和类型是否正确，以及运算符是否重复或不适用。 |

支持继承的公开属性。目标名称仅支持直接属性，不支持 `Address.City` 之类的嵌套路径。配置无效时生成器报告错误并停止生成该查询类的扩展方法。
