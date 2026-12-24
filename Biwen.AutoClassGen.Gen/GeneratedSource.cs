using System.Text;

namespace Biwen.AutoClassGen;

// 在格式化之前按值比较，避免无关编辑触发语法树解析和输出。
internal sealed record GeneratedSource(string HintName, string Code)
{
    public static void Emit(SourceProductionContext context, GeneratedSource source)
    {
        context.AddSource(source.HintName, SourceText.From(source.Code.FormatContent(), Encoding.UTF8));
    }
}
