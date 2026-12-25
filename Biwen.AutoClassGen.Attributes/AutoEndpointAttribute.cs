#nullable enable
namespace Biwen.AutoClassGen.Attributes;

/// <summary>
/// 将静态类中显式标注 HTTP 方法的处理程序注册为 ASP.NET Core Minimal API 端点。
/// </summary>
/// <param name="prefix">公共路由前缀，例如 /api/users。</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AutoEndpointAttribute(string prefix = "") : Attribute
{
    /// <summary>公共路由前缀。</summary>
    public string Prefix { get; } = prefix;

    /// <summary>为该组端点指定 OpenAPI 标签。</summary>
    public string? Tag { get; set; }

    /// <summary>要求使用指定的授权策略。空字符串表示默认策略，未设置表示不额外添加策略。</summary>
    public string? Policy { get; set; }
}
