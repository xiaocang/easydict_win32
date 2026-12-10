using Easydict.TranslationService.Models;

namespace Easydict.WinUI.Fixtures;

public sealed class FakeTranslationFixtureProvider
{
    public const string WordClickSource = "How is the weather today?";
    public const string MarkdownLatexText =
        "## 磁盘清理报告\n\n"
        + "本次回收了 **870 GiB**，逻辑大小 301 GB，实际占用 294 GB。\n\n"
        + "- `wsl --shutdown` 之后才能压缩\n"
        + "- 压缩期间不要打开 VS Code\n\n"
        + "行内公式 \\(x^2 + y^2\\)，块级公式：\n\n"
        + "\\[\n"
        + "a^2 + b^2 = c^2\n"
        + "\\]\n\n"
        + "| 项目 | 数值 |\n"
        + "| --- | --- |\n"
        + "| 逻辑 | 301 GB |\n"
        + "| 实际 | 294 GB |\n\n"
        + "> 引用里的公式 \\(a + b\\) 也要保留。\n";

    public TranslationResult CreateWordClickResult() => new()
    {
        OriginalText = WordClickSource,
        TranslatedText = "今天的天气怎么样？",
        TargetLanguage = Language.SimplifiedChinese,
        ServiceName = "Google Translate"
    };

    public TranslationResult CreateMarkdownResult(string? preset = null) => new()
    {
        OriginalText = "Markdown + LaTeX fixture",
        TranslatedText = preset switch
        {
            "long-codeblock" => MarkdownLatexText + "\n\n```csharp\nfor (var i = 0; i < 100; i++) Console.WriteLine(i);\n```\n",
            "timeout-fallback" => "## Fixture timeout fallback\n\n"
                + "This formatted Markdown is replaced by plain text after the sizing timeout.",
            _ => MarkdownLatexText
        },
        TargetLanguage = Language.SimplifiedChinese,
        ServiceName = "Bing"
    };
}
