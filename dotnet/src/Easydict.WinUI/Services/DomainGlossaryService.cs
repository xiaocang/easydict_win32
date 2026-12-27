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
        @"(?m)^\s{0,3}(?:```|~~~)[^\r\n]*(?:\r?\n|$)[\s\S]*?^\s{0,3}(?:```|~~~)[ \t]*$|``[^`\r\n]*``|`[^`\r\n]*`|\{v\d+\}|\[\[EQ_SOFT\]\][\s\S]*?\[\[/EQ_SOFT\]\]|\]\((?:\\.|[^()\\]|\([^()]*\))*\)|^\s{0,3}\[[^\]\r\n]+\]:\s*(?:<[^>\r\n]*>|[^\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex UrlStartRegex = new(
        @"https?://|www\.",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex DollarDelimitedTextRegex = new(
        @"\$\$(?:\\.|[^$\\])+\$\$|\$(?:\\.|[^$\\])+\$",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex EmailAddressRegex = new(
        @"(?<![A-Za-z0-9.!#$%&'*+/=?^_`{|}~-])[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*(?![A-Za-z0-9-])",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex ReferenceDefinitionRegex = new(
        @"(?m)^\s{0,3}\[(?<id>(?:\\.|[^\]\r\n])+)\]:",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex ReferenceLinkRegex = new(
        @"\[(?<label>(?:\\.|[^\]\r\n])*)\](?:\[(?<id>(?:\\.|[^\]\r\n])*)\])?",
        RegexOptions.Compiled,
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
            result.TargetLanguage != Language.SimplifiedChinese ||
            !string.IsNullOrEmpty(result.RawHtml))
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
        if (!string.IsNullOrEmpty(result.RawHtml)) return result;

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
        var protectedRanges = new List<(int Start, int End)>();
        protectedRanges.AddRange(ProtectedTextRegex.Matches(text)
            .Select(match => (match.Index, match.Index + match.Length)));
        protectedRanges.AddRange(FindUrlRanges(text));
        protectedRanges.AddRange(DollarDelimitedTextRegex.Matches(text)
            .Where(match => IsFormulaLikeDollarSpan(match.Value))
            .Select(match => (match.Index, match.Index + match.Length)));
        protectedRanges.AddRange(EmailAddressRegex.Matches(text)
            .Select(match => (match.Index, match.Index + match.Length)));
        protectedRanges.AddRange(MarkdownResultRenderer.FindCodeRanges(text)
            .Select(range => (range.Start, Math.Min(text.Length, range.End + 1))));

        var referenceIds = ReferenceDefinitionRegex.Matches(text)
            .Select(match => NormalizeReferenceId(match.Groups["id"].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ReferenceLinkRegex.Matches(text))
        {
            var label = match.Groups["label"].Value;
            var idGroup = match.Groups["id"];
            var referenceId = NormalizeReferenceId(idGroup.Success && idGroup.Length > 0 ? idGroup.Value : label);
            if (!referenceIds.Contains(referenceId))
            {
                continue;
            }

            protectedRanges.Add(idGroup.Success && idGroup.Length > 0
                ? (idGroup.Index - 1, idGroup.Index + idGroup.Length + 1)
                : (match.Index, match.Index + match.Length));
        }

        if (protectedRanges.Count == 0)
        {
            return ReplaceUnprotectedTerms(text, terms);
        }

        protectedRanges.Sort((left, right) => left.Start.CompareTo(right.Start));
        var rewritten = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (var (start, end) in protectedRanges)
        {
            if (start >= cursor)
            {
                rewritten.Append(ReplaceUnprotectedTerms(text[cursor..start], terms));
                rewritten.Append(text[start..end]);
                cursor = end;
            }
            else if (end > cursor)
            {
                rewritten.Append(text[cursor..end]);
                cursor = end;
            }
        }
        rewritten.Append(ReplaceUnprotectedTerms(text[cursor..], terms));
        return rewritten.ToString();
    }

    private static IEnumerable<(int Start, int End)> FindUrlRanges(string text)
    {
        foreach (Match match in UrlStartRegex.Matches(text))
        {
            var end = match.Index + match.Length;
            var parenthesisDepth = 0;
            while (end < text.Length)
            {
                var character = text[end];
                if (char.IsWhiteSpace(character) || character is '<' or '>')
                {
                    break;
                }

                if (character == '(')
                {
                    parenthesisDepth++;
                }
                else if (character == ')')
                {
                    if (parenthesisDepth == 0)
                    {
                        break;
                    }
                    parenthesisDepth--;
                }

                end++;
            }

            if (end > match.Index)
            {
                yield return (match.Index, end);
            }
        }
    }

    private static bool IsFormulaLikeDollarSpan(string span)
    {
        var delimiterLength = span.StartsWith("$$", StringComparison.Ordinal) ? 2 : 1;
        var content = span[delimiterLength..^delimiterLength].Trim();
        if (content.Length == 0)
        {
            return false;
        }

        return Regex.IsMatch(content, @"^(?:\\[A-Za-z]+|[\p{L}\p{N}]+)$", RegexOptions.None,
                   TimeSpan.FromMilliseconds(200))
            || Regex.IsMatch(content, @"^\(\s*[A-Za-z]\d+\s*,\s*(?:\.{2,3}|…)\s*,\s*[A-Za-z]\w*\s*\)$",
                RegexOptions.None, TimeSpan.FromMilliseconds(200))
            || content.Any(character => character is '\\' or '_' or '^' or '=' or '+' or '-' or '*' or '/'
                or '×' or '÷' or '±' or '≤' or '≥' or '≠' or '∑' or '∫' or '−');
    }

    private static string NormalizeReferenceId(string id)
    {
        var unescaped = Regex.Replace(id, @"\\(.)", "$1", RegexOptions.None, TimeSpan.FromMilliseconds(200));
        return Regex.Replace(unescaped.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(200));
    }

    private static string ReplaceUnprotectedTerms(string text, IReadOnlyDictionary<string, string> terms)
    {
        foreach (var pair in terms.OrderByDescending(pair => pair.Key.Length))
        {
            if (pair.Key.All(c => c < 128))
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
