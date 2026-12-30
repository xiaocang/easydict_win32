using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Easydict.TranslationService.Models;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Easydict.TranslationService;

/// <summary>Shared glossary parsing and protected-text replacement for host and worker results.</summary>
public static class DomainGlossaryProcessor
{
    private static readonly MarkdownPipeline CodeRangePipeline = new MarkdownPipelineBuilder { TrackTrivia = true }
        .UsePreciseSourceLocation()
        .DisableHtml()
        .Build();

    private static readonly Regex ProtectedTextRegex = new(
        @"(?m)^\s{0,3}(?:```|~~~)[^\r\n]*(?:\r?\n|$)[\s\S]*?^\s{0,3}(?:```|~~~)[ \t]*$|``[^`\r\n]*``|`[^`\r\n]*`|\{v\d+\}|\[\[EQ_SOFT\]\][\s\S]*?\[\[/EQ_SOFT\]\]|^\s{0,3}\[[^\]\r\n]+\]:\s*(?:<[^>\r\n]*>|[^\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex UrlStartRegex = new(
        @"https?://|www\.", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    private static readonly Regex DollarDelimitedTextRegex = new(
        @"\$\$(?:\\.|[^$\\])+\$\$|\$(?:\\.|[^$\\])+\$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    private static readonly IdnMapping EmailDomainIdnMapping = new();
    private static readonly Regex ReferenceDefinitionRegex = new(
        @"(?m)^\s{0,3}\[(?<id>(?:\\.|[^\]\r\n])+)\]:", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    private static readonly Regex ReferenceLinkRegex = new(
        @"\[(?<label>(?:\\.|[^\]\r\n])*)\](?:\[(?<id>(?:\\.|[^\]\r\n])*)\])?",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    private sealed record CompiledTerm(string Source, string Target, Regex? Matcher);

    private readonly record struct GlossarySnapshotIdentity(
        string CustomTerms,
        string FilePath,
        string FileContents);

    private static readonly object GlossarySnapshotLock = new();
    private static GlossarySnapshotIdentity? _lastGlossarySnapshotIdentity;
    private static IReadOnlyDictionary<string, string>? _lastGlossarySnapshotTerms;
    private static readonly object CompiledTermsLock = new();
    private static string? _lastCompiledTermsSignature;
    private static CompiledTerm[] _lastCompiledTerms = [];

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

    public static IReadOnlyDictionary<string, string> CreateTerms(string? customTerms)
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, chinese) in BuiltInTerms) terms[source] = chinese;
        foreach (var line in (customTerms ?? string.Empty)
                     .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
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
        return terms.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns a cached parsed term snapshot keyed by settings text and glossary-file contents.
    /// File read failures preserve the current behavior by falling back to settings-only terms.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GetTermsSnapshot(string? customTerms, string filePath)
    {
        customTerms ??= string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);

        lock (GlossarySnapshotLock)
        {
            var fileContents = string.Empty;
            try
            {
                if (File.Exists(fullPath))
                {
                    fileContents = File.ReadAllText(fullPath);
                }
            }
            catch
            {
                // The optional file remains best-effort, as it was before snapshot caching.
                return CreateTerms(customTerms);
            }

            var identity = new GlossarySnapshotIdentity(customTerms, fullPath, fileContents);
            if (_lastGlossarySnapshotIdentity == identity && _lastGlossarySnapshotTerms is not null)
            {
                return _lastGlossarySnapshotTerms;
            }

            var terms = CreateTerms(fileContents.Length == 0 ? customTerms : customTerms + "\n" + fileContents);
            _lastGlossarySnapshotIdentity = identity;
            _lastGlossarySnapshotTerms = terms;
            return terms;
        }
    }

    public static TranslationResult ApplyTerms(TranslationResult result, IReadOnlyDictionary<string, string> terms) =>
        ApplyTerms(result, terms, Array.Empty<string>());

    public static TranslationResult ApplyTerms(
        TranslationResult result,
        IReadOnlyDictionary<string, string> terms,
        IReadOnlyCollection<string> exactProtectedSegments)
    {
        if (!string.IsNullOrEmpty(result.RawHtml)) return result;
        var text = ReplaceTerms(result.TranslatedText, terms, exactProtectedSegments);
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
        var wordResult = definitionsChanged && result.WordResult is { } sourceWordResult
            ? new WordResult
            {
                Phonetics = sourceWordResult.Phonetics,
                Definitions = rewrittenDefinitions,
                Examples = sourceWordResult.Examples,
                WordForms = sourceWordResult.WordForms,
                Synonyms = sourceWordResult.Synonyms
            }
            : result.WordResult;
        return result with { TranslatedText = text, WordResult = wordResult };
    }

    public static string ReplaceTerms(string text, IReadOnlyDictionary<string, string> terms) =>
        ReplaceTerms(text, terms, Array.Empty<string>());

    public static string ReplaceTerms(
        string text,
        IReadOnlyDictionary<string, string> terms,
        IReadOnlyCollection<string> exactProtectedSegments)
    {
        var protectedRanges = new List<(int Start, int End)>();
        protectedRanges.AddRange(ProtectedTextRegex.Matches(text).Select(match => (match.Index, match.Index + match.Length)));
        protectedRanges.AddRange(FindExactProtectedRanges(text, exactProtectedSegments));
        protectedRanges.AddRange(FindMarkdownProtectedRanges(text));
        protectedRanges.AddRange(FindUrlRanges(text));
        protectedRanges.AddRange(FindDollarDelimitedTextMatches(text)
            .Where(match => IsFormulaLikeDollarSpan(text.Substring(match.Index, match.Length)))
            .Select(match => (match.Index, match.Index + match.Length)));
        protectedRanges.AddRange(FindBackslashDelimitedFormulaRanges(text));
        protectedRanges.AddRange(FindEmailAddressRanges(text));
        var referenceIds = ReferenceDefinitionRegex.Matches(text)
            .Select(match => NormalizeReferenceId(match.Groups["id"].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ReferenceLinkRegex.Matches(text))
        {
            var label = match.Groups["label"].Value;
            var idGroup = match.Groups["id"];
            var referenceId = NormalizeReferenceId(idGroup.Success && idGroup.Length > 0 ? idGroup.Value : label);
            if (!referenceIds.Contains(referenceId)) continue;
            protectedRanges.Add(idGroup.Success && idGroup.Length > 0
                ? (idGroup.Index - 1, idGroup.Index + idGroup.Length + 1)
                : (match.Index, match.Index + match.Length));
        }
        if (protectedRanges.Count == 0) return ReplaceUnprotectedTerms(text, terms);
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

    private static IEnumerable<(int Start, int End)> FindExactProtectedRanges(
        string text,
        IEnumerable<string> exactProtectedSegments)
    {
        foreach (var segment in exactProtectedSegments.Where(segment => !string.IsNullOrEmpty(segment)).Distinct(StringComparer.Ordinal))
        {
            var searchStart = 0;
            while (searchStart < text.Length)
            {
                var start = text.IndexOf(segment, searchStart, StringComparison.Ordinal);
                if (start < 0) break;
                var end = start + segment.Length;
                yield return (start, end);
                searchStart = end;
            }
        }
    }

    private static List<(int Start, int End)> FindMarkdownProtectedRanges(string text)
    {
        if (!ContainsMarkdownProtectionCandidate(text)) return [];

        try
        {
            var document = Markdown.Parse(text, CodeRangePipeline);
            var ranges = new List<(int Start, int End)>();
            var codeRanges = new List<(int Start, int End)>();
            CollectCodeRanges(document, codeRanges);
            ranges.AddRange(codeRanges.Select(range =>
                (range.Start, Math.Min(text.Length, range.End + 1))));
            CollectMarkdownLinkDestinationRanges(document, text, ranges);
            return ranges;
        }
        catch
        {
            return [];
        }
    }

    private static bool ContainsMarkdownProtectionCandidate(string text)
    {
        if (text.Contains('`') || text.Contains('~') || text.Contains('[')) return true;

        for (var lineStart = 0; lineStart < text.Length;)
        {
            var lineEnd = text.IndexOfAny(['\r', '\n'], lineStart);
            if (lineEnd < 0) lineEnd = text.Length;
            var line = text.AsSpan(lineStart, lineEnd - lineStart);
            if (HasIndentedCodeBlockPrefix(line)) return true;

            var markerStart = 0;
            while (markerStart < line.Length && markerStart < 3 && line[markerStart] == ' ')
            {
                markerStart++;
            }

            if (markerStart < line.Length && line[markerStart] == '>') return true;
            if (ContainsMarkdownListMarker(line[markerStart..])) return true;
            lineStart = lineEnd + 1;
        }

        return false;
    }

    private static bool HasIndentedCodeBlockPrefix(ReadOnlySpan<char> line)
    {
        var indentationColumns = 0;
        foreach (var character in line)
        {
            if (character == ' ')
            {
                indentationColumns++;
            }
            else if (character == '\t')
            {
                indentationColumns += 4 - indentationColumns % 4;
            }
            else
            {
                return false;
            }

            if (indentationColumns >= 4) return true;
        }

        return false;
    }

    private static bool ContainsMarkdownListMarker(ReadOnlySpan<char> line)
    {
        if (line.Length >= 2 && line[1] is ' ' or '\t' && line[0] is '-' or '+' or '*')
        {
            return true;
        }

        var index = 0;
        while (index < line.Length && char.IsAsciiDigit(line[index])) index++;
        return index > 0 && index + 1 < line.Length && line[index] is '.' or ')' && line[index + 1] is ' ' or '\t';
    }

    public static IReadOnlyList<(int Start, int End)> FindCodeRanges(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var ranges = new List<(int Start, int End)>();

        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(text, CodeRangePipeline);
        }
        catch
        {
            return ranges;
        }

        CollectCodeRanges(document, ranges);
        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        return ranges;
    }

    private static void CollectCodeRanges(MarkdownObject node, List<(int Start, int End)> ranges)
    {
        switch (node)
        {
            case FencedCodeBlock or CodeBlock:
                ranges.Add((node.Span.Start, node.Span.End));
                if (node is LeafBlock leafBlock && leafBlock.Lines.Count > 0)
                {
                    ranges.Add((leafBlock.Lines.Lines[0].Slice.Start,
                        leafBlock.Lines.Lines[leafBlock.Lines.Count - 1].Slice.End));
                }
                return;
            case LeafBlock leaf:
                if (leaf.Inline is { } inline) CollectInlineCodeRanges(inline, ranges);
                return;
            case ContainerBlock container:
                foreach (var child in container) CollectCodeRanges(child, ranges);
                return;
        }
    }

    private static void CollectInlineCodeRanges(ContainerInline container, List<(int Start, int End)> ranges)
    {
        foreach (var inline in container)
        {
            if (inline is CodeInline code)
            {
                if (!code.Span.IsEmpty) ranges.Add((code.Span.Start, code.Span.End));
            }
            else if (inline is ContainerInline nested)
            {
                CollectInlineCodeRanges(nested, ranges);
            }
        }
    }

    private static IEnumerable<Match> FindDollarDelimitedTextMatches(string text)
    {
        char[]? scanCharacters = null;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '$') continue;

            var precedingBackslashes = 0;
            for (var preceding = index - 1; preceding >= 0 && text[preceding] == '\\'; preceding--)
            {
                precedingBackslashes++;
            }

            if (precedingBackslashes % 2 == 0) continue;
            scanCharacters ??= text.ToCharArray();
            scanCharacters[index] = '\u0001';
        }

        var scanText = scanCharacters is null ? text : new string(scanCharacters);
        return DollarDelimitedTextRegex.Matches(scanText).Cast<Match>();
    }

    private static void CollectMarkdownLinkDestinationRanges(
        MarkdownObject node,
        string text,
        List<(int Start, int End)> ranges)
    {
        switch (node)
        {
            case LeafBlock leaf when leaf.Inline is { } inline:
                CollectInlineLinkDestinationRanges(inline, text, ranges);
                return;
            case ContainerBlock container:
                foreach (var child in container)
                {
                    CollectMarkdownLinkDestinationRanges(child, text, ranges);
                }
                return;
        }
    }

    private static void CollectInlineLinkDestinationRanges(
        ContainerInline container,
        string text,
        List<(int Start, int End)> ranges)
    {
        foreach (var inline in container)
        {
            if (inline is LinkInline link && TryGetMarkdownDestinationRange(text, link, out var range))
            {
                ranges.Add(range);
            }

            if (inline is ContainerInline nested)
            {
                CollectInlineLinkDestinationRanges(nested, text, ranges);
            }
        }
    }

    private static bool TryGetMarkdownDestinationRange(
        string text,
        LinkInline link,
        out (int Start, int End) range)
    {
        var urlSpan = link.UrlSpan;
        if (urlSpan.IsEmpty || urlSpan.Start < 0 || urlSpan.End < urlSpan.Start || urlSpan.End >= text.Length)
        {
            range = default;
            return false;
        }

        range = (urlSpan.Start, urlSpan.End + 1);
        return true;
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
                if (char.IsWhiteSpace(character) || character is '<' or '>') break;
                if (character == '(') parenthesisDepth++;
                else if (character == ')')
                {
                    if (parenthesisDepth == 0) break;
                    parenthesisDepth--;
                }
                end++;
            }
            if (end > match.Index) yield return (match.Index, end);
        }
    }

    private static IEnumerable<(int Start, int End)> FindEmailAddressRanges(string text)
    {
        for (var atIndex = 1; atIndex < text.Length; atIndex++)
        {
            if (text[atIndex] != '@') continue;

            var localStart = atIndex - 1;
            while (localStart >= 0 && IsEmailLocalCharacter(text[localStart])) localStart--;
            localStart++;
            if (localStart == atIndex) continue;

            var domainStart = atIndex + 1;
            var domainEnd = domainStart;
            if (!TryReadIdnLabel(text, ref domainEnd)) continue;

            while (domainEnd < text.Length && IsIdnDomainSeparator(text[domainEnd]))
            {
                var nextLabelStart = domainEnd + 1;
                var nextLabelEnd = nextLabelStart;
                if (!TryReadIdnLabel(text, ref nextLabelEnd)) break;
                domainEnd = nextLabelEnd;
            }

            var hasTrailingSeparator = domainEnd < text.Length && IsIdnDomainSeparator(text[domainEnd]) &&
                !IsIdnLabelStartAt(text, domainEnd + 1);
            if (domainEnd == domainStart ||
                (domainEnd < text.Length && IsIdnDomainCharacterAt(text, domainEnd) && !hasTrailingSeparator))
            {
                continue;
            }

            var domain = text[domainStart..domainEnd];
            string asciiDomain;
            try
            {
                asciiDomain = EmailDomainIdnMapping.GetAscii(domain);
            }
            catch (ArgumentException)
            {
                continue;
            }

            var labels = asciiDomain.Split('.');
            if (labels.Any(label => label.Length is 0 or > 63) || asciiDomain.Length > 253) continue;

            yield return (localStart, domainEnd);
            atIndex = domainEnd - 1;
        }
    }

    private static bool TryReadIdnLabel(string text, ref int index)
    {
        if (index < 0 || index >= text.Length ||
            !Rune.TryGetRuneAt(text, index, out var rune) || !IsIdnLabelStartRune(rune))
        {
            return false;
        }

        var endsWithHyphen = false;
        index += rune.Utf16SequenceLength;
        while (index < text.Length)
        {
            if (text[index] == '-')
            {
                endsWithHyphen = true;
                index++;
                continue;
            }

            if (!Rune.TryGetRuneAt(text, index, out rune) || !IsIdnLabelRune(rune)) break;
            endsWithHyphen = false;
            index += rune.Utf16SequenceLength;
        }

        return !endsWithHyphen;
    }

    private static bool IsEmailLocalCharacter(char character) =>
        character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or
            '.' or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '/' or '=' or '?' or
            '^' or '_' or '`' or '{' or '|' or '}' or '~' or '-';

    private static bool IsIdnDomainSeparator(char character) => character is '.' or '\u3002' or '\uFF0E' or '\uFF61';

    private static bool IsIdnLabelStartAt(string text, int index) =>
        index >= 0 && index < text.Length && Rune.TryGetRuneAt(text, index, out var rune) && IsIdnLabelStartRune(rune);

    private static bool IsIdnDomainCharacterAt(string text, int index)
    {
        if (IsIdnDomainSeparator(text[index]) || text[index] == '-') return true;
        return Rune.TryGetRuneAt(text, index, out var rune) && IsIdnLabelRune(rune);
    }

    private static bool IsIdnLabelStartRune(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        return Rune.IsLetter(rune) || category is UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
    }

    private static bool IsIdnLabelRune(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        return IsIdnLabelStartRune(rune) || category is UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    private static IEnumerable<(int Start, int End)> FindBackslashDelimitedFormulaRanges(string text)
    {
        for (var index = 0; index < text.Length;)
        {
            if (text[index] != '\\')
            {
                index++;
                continue;
            }

            var runEnd = index + 1;
            while (runEnd < text.Length && text[runEnd] == '\\') runEnd++;
            var slashCount = runEnd - index;
            if (runEnd < text.Length && slashCount % 2 == 1 && text[runEnd] is '(' or '[')
            {
                var closing = text[runEnd] == '(' ? ')' : ']';
                var formulaStart = runEnd - 1;
                var formulaEnd = -1;
                for (var search = runEnd + 1; search < text.Length;)
                {
                    if (text[search] != '\\')
                    {
                        search++;
                        continue;
                    }

                    var closingStart = search;
                    while (search < text.Length && text[search] == '\\') search++;
                    if (search < text.Length && text[search] == closing && (search - closingStart) % 2 == 1)
                    {
                        formulaEnd = search + 1;
                        yield return (formulaStart, formulaEnd);
                        break;
                    }
                }

                index = formulaEnd >= 0 ? formulaEnd : runEnd;
                continue;
            }

            index = runEnd;
        }
    }

    private static bool IsFormulaLikeDollarSpan(string span)
    {
        var delimiterLength = span.StartsWith("$$", StringComparison.Ordinal) ? 2 : 1;
        var content = span[delimiterLength..^delimiterLength].Trim();
        if (content.Length == 0) return false;
        return Regex.IsMatch(content, @"^(?:\\[A-Za-z]+|[\p{L}\p{N}]+)$", RegexOptions.None, TimeSpan.FromMilliseconds(200))
            || Regex.IsMatch(content, @"^\(\s*[A-Za-z]\d+\s*,\s*(?:\.{2,3}|…)\s*,\s*[A-Za-z]\w*\s*\)$", RegexOptions.None, TimeSpan.FromMilliseconds(200))
            || content.Any(character => character is '\\' or '_' or '^' or '=' or '+' or '-' or '*' or '/' or '×' or '÷' or '±' or '≤' or '≥' or '≠' or '∑' or '∫' or '−');
    }

    private static string NormalizeReferenceId(string id)
    {
        var unescaped = Regex.Replace(id, @"\\(.)", "$1", RegexOptions.None, TimeSpan.FromMilliseconds(200));
        return Regex.Replace(unescaped.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(200));
    }

    private static string ReplaceUnprotectedTerms(string text, IReadOnlyDictionary<string, string> terms)
    {
        foreach (var term in GetCompiledTerms(terms))
        {
            text = term.Matcher is { } matcher
                ? matcher.Replace(text, _ => term.Target)
                : text.Replace(term.Source, term.Target, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private static CompiledTerm[] GetCompiledTerms(IReadOnlyDictionary<string, string> terms)
    {
        var orderedTerms = terms.OrderByDescending(pair => pair.Key.Length).ToArray();
        var signatureBuilder = new StringBuilder();
        foreach (var pair in orderedTerms)
        {
            signatureBuilder.Append(pair.Key.Length).Append(':').Append(pair.Key)
                .Append(pair.Value.Length).Append(':').Append(pair.Value);
        }
        var signature = signatureBuilder.ToString();

        lock (CompiledTermsLock)
        {
            if (string.Equals(signature, _lastCompiledTermsSignature, StringComparison.Ordinal))
            {
                return _lastCompiledTerms;
            }

            _lastCompiledTerms = orderedTerms.Select(pair =>
            {
                Regex? matcher = null;
                if (pair.Key.All(character => character < 128))
                {
                    var words = pair.Key.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
                    var pattern = @"(?<![A-Za-z0-9_])" + string.Join(@"\s+", words) + @"(?![A-Za-z0-9_])";
                    matcher = new Regex(
                        pattern,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                        TimeSpan.FromMilliseconds(200));
                }

                return new CompiledTerm(pair.Key, pair.Value, matcher);
            }).ToArray();
            _lastCompiledTermsSignature = signature;
            return _lastCompiledTerms;
        }
    }
}
