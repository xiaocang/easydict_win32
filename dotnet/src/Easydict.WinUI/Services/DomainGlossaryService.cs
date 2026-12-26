using System.Text;
using System.Text.RegularExpressions;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;

namespace Easydict.WinUI.Services;

/// <summary>
/// Built-in computer vision / AI terminology plus user-defined overrides.
/// Dictionary services such as Youdao do not accept prompts, so terms that come
/// back untranslated are rewritten in the target text as a final pass.
/// </summary>
public static class DomainGlossaryService
{
    private static readonly Regex ProtectedTextRegex = new(
        @"https?://[^\s<>()]+|www\.[^\s<>()]+|\]\((?:\\.|[^()\\]|\([^()]*\))*\)|(?m)^\s{0,3}\[[^\]\r\n]+\]:\s*(?:<[^>\r\n]*>|[^\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly (string Source, string Chinese)[] BuiltInTerms =
    [
        ("retrieval-augmented generation", "检索增强生成"),
        ("open-vocabulary detection", "开放词汇检测"),
        ("instance segmentation", "实例分割"),
        ("semantic segmentation", "语义分割"),
        ("object detection", "目标检测"),
        ("large language model", "大语言模型"),
        ("natural language processing", "自然语言处理"),
        ("reinforcement learning", "强化学习"),
        ("zero-shot learning", "零样本学习"),
        ("few-shot learning", "小样本学习"),
        ("prompt engineering", "提示词工程"),
        ("attention mechanism", "注意力机制"),
        ("knowledge graph", "知识图谱"),
        ("computer vision", "计算机视觉"),
        ("machine learning", "机器学习"),
        ("deep learning", "深度学习"),
        ("neural network", "神经网络"),
        ("ground truth", "真实标注"),
        ("false positive", "误报"),
        ("open-vocabulary", "开放词汇"),
        ("fine-tuning", "微调"),
        ("tokenization", "分词"),
        ("hallucination", "幻觉"),
        ("embedding", "嵌入"),
        ("throughput", "吞吐量"),
        ("inference", "推理"),
        ("latency", "延迟"),
        ("accuracy", "准确率"),
        ("precision", "精确率"),
        ("recall", "召回率"),
        ("benchmark", "基准测试")
    ];

    public static void Install()
    {
        TranslationManager.ResultPostProcessor = Apply;
    }

    internal static TranslationResult Apply(TranslationRequest request, TranslationResult result)
    {
        var settings = SettingsService.Instance;
        if (!settings.DomainGlossaryEnabled ||
            result.TargetLanguage != Language.SimplifiedChinese)
        {
            return result;
        }

        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, chinese) in BuiltInTerms)
        {
            terms[source] = chinese;
        }
        var customTerms = settings.CustomGlossaryTerms ?? "";
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Easydict", "glossary.txt");
            if (File.Exists(file)) customTerms += "\n" + File.ReadAllText(file);
        }
        catch { /* A locked/missing optional glossary file must never break translation. */ }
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

        return ApplyTerms(result, terms);
    }

    internal static TranslationResult ApplyTerms(
        TranslationResult result,
        IReadOnlyDictionary<string, string> terms)
    {
        var text = ReplaceTerms(result.TranslatedText, terms);
        var definitions = result.WordResult?.Definitions;
        var rewrittenDefinitions = definitions?.Select(definition =>
        {
            var meanings = definition.Meanings;
            if (meanings is null) return definition;
            var rewrittenMeanings = meanings.Select(meaning => ReplaceTerms(meaning, terms)).ToArray();
            return rewrittenMeanings.SequenceEqual(meanings)
                ? definition
                : new Definition { PartOfSpeech = definition.PartOfSpeech, Meanings = rewrittenMeanings };
        }).ToArray();

        var textChanged = !string.Equals(text, result.TranslatedText, StringComparison.Ordinal);
        var definitionsChanged = definitions is not null && rewrittenDefinitions is not null &&
            definitions.Where((definition, index) => !ReferenceEquals(definition, rewrittenDefinitions[index])).Any();
        if (!textChanged && !definitionsChanged) return result;

        var wordResult = definitionsChanged && result.WordResult is { } wordResultSource
            ? new WordResult
            {
                Phonetics = wordResultSource.Phonetics,
                Definitions = rewrittenDefinitions,
                Examples = wordResultSource.Examples,
                WordForms = wordResultSource.WordForms,
                Synonyms = wordResultSource.Synonyms
            }
            : result.WordResult;
        return result with { TranslatedText = text, WordResult = wordResult };
    }

    internal static string ReplaceTerms(string text, IReadOnlyDictionary<string, string> terms)
    {
        var protectedMatches = ProtectedTextRegex.Matches(text);
        if (protectedMatches.Count == 0)
        {
            return ReplaceUnprotectedTerms(text, terms);
        }

        var rewritten = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (Match match in protectedMatches)
        {
            rewritten.Append(ReplaceUnprotectedTerms(text[cursor..match.Index], terms));
            rewritten.Append(match.Value);
            cursor = match.Index + match.Length;
        }
        rewritten.Append(ReplaceUnprotectedTerms(text[cursor..], terms));
        return rewritten.ToString();
    }

    private static string ReplaceUnprotectedTerms(string text, IReadOnlyDictionary<string, string> terms)
    {
        foreach (var pair in terms.OrderByDescending(pair => pair.Key.Length))
        {
            if (pair.Key.All(c => c < 128))
            {
                var words = pair.Key.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
                var pattern = @"(?<![A-Za-z0-9])" + string.Join(@"\s+", words) + @"(?![A-Za-z0-9])";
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
