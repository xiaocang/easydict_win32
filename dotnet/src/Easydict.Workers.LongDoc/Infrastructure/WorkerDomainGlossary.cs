using System.Text.RegularExpressions;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService.Models;

namespace Easydict.Workers.LongDoc.Infrastructure;

internal static class WorkerDomainGlossary
{
    private static readonly (string Source, string Chinese)[] BuiltInTerms =
    [
        ("retrieval-augmented generation", "检索增强生成"), ("open-vocabulary detection", "开放词汇检测"),
        ("instance segmentation", "实例分割"), ("semantic segmentation", "语义分割"),
        ("object detection", "目标检测"), ("large language model", "大语言模型"),
        ("natural language processing", "自然语言处理"), ("reinforcement learning", "强化学习"),
        ("zero-shot learning", "零样本学习"), ("few-shot learning", "小样本学习"),
        ("prompt engineering", "提示词工程"), ("attention mechanism", "注意力机制"),
        ("knowledge graph", "知识图谱"), ("computer vision", "计算机视觉"),
        ("machine learning", "机器学习"), ("deep learning", "深度学习"),
        ("neural network", "神经网络"), ("ground truth", "真实标注"),
        ("false positive", "误报"), ("open-vocabulary", "开放词汇"),
        ("fine-tuning", "微调"), ("tokenization", "分词"), ("hallucination", "幻觉"),
        ("embedding", "嵌入"), ("throughput", "吞吐量"), ("inference", "推理"),
        ("latency", "延迟"), ("accuracy", "准确率"), ("precision", "精确率"),
        ("recall", "召回率"), ("benchmark", "基准测试")
    ];

    private static readonly Regex Protected = new(
        @"\{v\d+\}|\[\[EQ_SOFT\]\][\s\S]*?\[\[/EQ_SOFT\]\]|`[^`\r\n]*`|```[\s\S]*?```|\$\$(?:\\.|[^$\\])+\$\$|\$(?:\\.|[^$\\])+\$",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    public static TranslationResult Apply(SettingsSnapshot snapshot, TranslationRequest request, TranslationResult result)
    {
        if (snapshot.DomainGlossaryEnabled != true || result.TargetLanguage != Language.SimplifiedChinese)
            return result;

        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, chinese) in BuiltInTerms) terms[source] = chinese;
        var customTerms = snapshot.CustomGlossaryTerms ?? string.Empty;
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Easydict", "glossary.txt");
            if (File.Exists(file)) customTerms += "\n" + File.ReadAllText(file);
        }
        catch { /* The optional glossary file must not fail document translation. */ }
        foreach (var line in customTerms.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            var separator = line.IndexOf("=>", StringComparison.Ordinal);
            if (separator < 0) separator = line.IndexOf('=');
            if (separator <= 0) separator = line.IndexOf('→');
            if (separator <= 0) continue;
            var source = line[..separator].Trim();
            var target = line[(separator + (line[separator] == '=' && separator + 1 < line.Length && line[separator + 1] == '>' ? 2 : 1))..].Trim();
            if (source.Length > 0 && target.Length > 0) terms[source] = target;
        }

        var text = Replace(result.TranslatedText, terms);
        return string.Equals(text, result.TranslatedText, StringComparison.Ordinal)
            ? result
            : result with { TranslatedText = text };
    }

    private static string Replace(string text, IReadOnlyDictionary<string, string> terms)
    {
        var ranges = Protected.Matches(text).Select(match => (match.Index, End: match.Index + match.Length)).ToArray();
        var output = new System.Text.StringBuilder(text.Length);
        var cursor = 0;
        foreach (var (start, end) in ranges)
        {
            output.Append(ReplaceTerms(text[cursor..start], terms));
            output.Append(text[start..end]);
            cursor = end;
        }
        output.Append(ReplaceTerms(text[cursor..], terms));
        return output.ToString();
    }

    private static string ReplaceTerms(string text, IReadOnlyDictionary<string, string> terms)
    {
        foreach (var pair in terms.OrderByDescending(pair => pair.Key.Length))
        {
            if (pair.Key.All(character => character < 128))
            {
                var words = pair.Key.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
                var pattern = @"(?<![A-Za-z0-9_])" + string.Join(@"\s+", words) + @"(?![A-Za-z0-9_])";
                text = Regex.Replace(text, pattern, _ => pair.Value, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            }
            else
            {
                text = text.Replace(pair.Key, pair.Value, StringComparison.OrdinalIgnoreCase);
            }
        }
        return text;
    }
}
