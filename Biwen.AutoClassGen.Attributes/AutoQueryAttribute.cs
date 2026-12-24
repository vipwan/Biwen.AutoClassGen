#nullable enable
namespace Biwen.AutoClassGen.Attributes;

/// <summary>
/// 为查询条件类生成针对指定实体的 ApplyQuery 扩展方法。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public class AutoQueryAttribute(Type entityType) : Attribute
{
    public Type EntityType { get; } = entityType;
}

#if NET7_0_OR_GREATER
/// <summary>
/// 为查询条件类生成针对实体 TEntity 的 ApplyQuery 扩展方法。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AutoQueryAttribute<TEntity>() : AutoQueryAttribute(typeof(TEntity)) where TEntity : class { }
#endif

/// <summary>
/// 指定查询条件对应的实体属性名，省略时使用条件属性名。
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public abstract class QueryConditionAttribute(string? propertyName) : Attribute
{
    public string? PropertyName { get; } = propertyName;
}

/// <summary>
/// 筛选实体属性值等于条件值的记录。
/// </summary>
public sealed class QueryEqualAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性值不等于条件值的记录。
/// </summary>
public sealed class QueryNotEqualAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性包含指定文本的记录。
/// </summary>
public sealed class QueryContainsAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性以指定文本开头的记录。
/// </summary>
public sealed class QueryStartsWithAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性以指定文本结尾的记录。
/// </summary>
public sealed class QueryEndsWithAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性值大于条件值的记录。
/// </summary>
public sealed class QueryGreaterThanAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性值大于或等于条件值的记录。
/// </summary>
public sealed class QueryGreaterThanOrEqualAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性值小于条件值的记录。
/// </summary>
public sealed class QueryLessThanAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }

/// <summary>
/// 筛选实体属性值小于或等于条件值的记录。
/// </summary>
public sealed class QueryLessThanOrEqualAttribute(string? propertyName = null) : QueryConditionAttribute(propertyName) { }
