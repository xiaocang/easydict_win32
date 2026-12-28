using Easydict.WinUI.Models;

namespace Easydict.WinUI.Services;

/// <summary>
/// Merges OCR-recognized text lines into coherent text,
/// handling CJK vs Latin spacing and line grouping.
/// This class is pure logic with no Win32/WinRT dependencies, so it is fully unit-testable.
/// </summary>
public static class OcrTextMerger
{
    /// <summary>
    /// Characters in CJK Unified Ideographs and related blocks that should NOT
    /// be separated by spaces when adjacent.
    /// </summary>
    private static bool IsCjkChar(char c)
    {
        // CJK Unified Ideographs
        if (c >= '\u4E00' && c <= '\u9FFF') return true;
        // CJK Unified Ideographs Extension A
        if (c >= '\u3400' && c <= '\u4DBF') return true;
        // CJK Compatibility Ideographs
        if (c >= '\uF900' && c <= '\uFAFF') return true;
        // Hiragana
        if (c >= '\u3040' && c <= '\u309F') return true;
        // Katakana
        if (c >= '\u30A0' && c <= '\u30FF') return true;
        // Hangul Syllables
        if (c >= '\uAC00' && c <= '\uD7AF') return true;
        // CJK Symbols and Punctuation
        if (c >= '\u3000' && c <= '\u303F') return true;
        // Fullwidth Forms
        if (c >= '\uFF00' && c <= '\uFFEF') return true;
        return false;
    }

    /// <summary>
    /// Merge a list of OCR words into a single line string,
    /// inserting spaces between Latin words but not between CJK characters.
    /// </summary>
    public static string MergeWords(IReadOnlyList<string> words)
    {
        if (words.Count == 0) return string.Empty;
        if (words.Count == 1) return words[0];

        var sb = new System.Text.StringBuilder(words.Sum(w => w.Length) + words.Count);
        sb.Append(words[0]);

        for (int i = 1; i < words.Count; i++)
        {
            var prev = words[i - 1];
            var curr = words[i];

            if (prev.Length > 0 && curr.Length > 0)
            {
                var lastChar = prev[^1];
                var firstChar = curr[0];

                // If both characters are CJK, no space needed. Dash and slash
                // tokens need context so a leading option/list marker keeps its space.
                if ((IsCjkChar(lastChar) && IsCjkChar(firstChar))
                    || AttachesToAdjacentWord(prev, curr, i > 1 && IsStandaloneJoiner(words[i - 1])))
                {
                    sb.Append(curr);
                }
                else
                {
                    sb.Append(' ');
                    sb.Append(curr);
                }
            }
            else
            {
                sb.Append(curr);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Merge words with their OCR geometry. Windows OCR occasionally splits one
    /// tightly-spaced word into two words (for example "ta b"). A gap much narrower
    /// than a character cell is not a real word space, so rejoin those fragments.
    /// </summary>
    public static string MergeWordsWithGeometry(IReadOnlyList<OcrWord> words)
    {
        if (words.Count == 0) return string.Empty;
        if (words.Count == 1) return words[0].Text;

        var sb = new System.Text.StringBuilder(words.Sum(w => w.Text.Length) + words.Count);
        sb.Append(words[0].Text);
        for (var i = 1; i < words.Count; i++)
        {
            var previous = words[i - 1];
            var current = words[i];
            var prevText = previous.Text;
            var currText = current.Text;
            if (prevText.Length == 0 || currText.Length == 0)
            {
                sb.Append(currText);
                continue;
            }

            if (IsCjkChar(prevText[^1]) && IsCjkChar(currText[0]))
            {
                sb.Append(currText);
                continue;
            }

            var gap = current.BoundingRect.X - (previous.BoundingRect.X + previous.BoundingRect.Width);
            var averageCharWidth =
                (previous.BoundingRect.Width + current.BoundingRect.Width) /
                Math.Max(1, prevText.Length + currText.Length);
            var isTightGap = averageCharWidth > 0 && gap <= averageCharWidth * 0.3;
            var letterBoundary = IsAsciiLetter(prevText[^1]) && IsAsciiLetter(currText[0]);
            if ((letterBoundary && isTightGap) || AttachesToAdjacentWord(
                    prevText,
                    currText,
                    attachAfterStandaloneJoiner: isTightGap,
                    requireTightGap: true))
            {
                sb.Append(currText);
            }
            else
            {
                sb.Append(' ');
                sb.Append(currText);
            }
        }

        return sb.ToString();
    }

    private static bool IsAsciiLetter(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    /// <summary>
    /// OCR tokenizes hyphenated compounds ("Open-vocabulary") and punctuation
    /// separately. Reattach them without inventing spaces around the punctuation.
    /// </summary>
    private static bool AttachesToAdjacentWord(
        string previous,
        string current,
        bool attachAfterStandaloneJoiner = false,
        bool requireTightGap = false)
    {
        var last = previous[^1];
        var first = current[0];
        if (last is '(' or '[' or '{' or '“' or '‘') return true;
        if (first == '.' && current.Length > 1)
        {
            return IsPunctuationOnly(current)
                ? !requireTightGap || attachAfterStandaloneJoiner
                : attachAfterStandaloneJoiner;
        }
        if (first is ')' or ']' or '}' or ',' or '.' or ';' or ':' or '!' or '?' or '%' or '”' or '’')
        {
            return IsPunctuationOnly(current)
                ? !requireTightGap || current.Length == 1 || first != '.' || attachAfterStandaloneJoiner
                : requireTightGap && attachAfterStandaloneJoiner;
        }
        if (last is '-' or '‐' or '‑' or '‒' or '–' or '—' or '/' or '\\')
        {
            var mayAttach = previous.Length != 1 || last != '-' || attachAfterStandaloneJoiner;
            return mayAttach && (!requireTightGap || attachAfterStandaloneJoiner);
        }
        if (first is '-' or '‐' or '‑' or '‒' or '–' or '—' or '/' or '\\')
        {
            return requireTightGap
                ? attachAfterStandaloneJoiner
                : current.Length == 1;
        }
        return false;
    }

    private static bool IsPunctuationOnly(string text) =>
        text.All(character => character is ')' or ']' or '}' or ',' or '.' or ';' or ':' or '!' or '?' or '%'
            or '”' or '’');

    private static bool IsStandaloneJoiner(string word) =>
        word.Length == 1 && word[0] is '-' or '/' or '\\';

    /// <summary>
    /// Merge recognized OCR lines into final text.
    /// Lines are joined by newlines. Empty lines are preserved.
    /// </summary>
    public static string MergeLines(IReadOnlyList<OcrLine> lines)
    {
        if (lines.Count == 0) return string.Empty;

        return string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    /// <summary>
    /// Group raw OCR line data that are on the same visual row
    /// (based on Y-coordinate proximity) and sort left-to-right within each row.
    /// </summary>
    /// <param name="lines">Raw OCR lines with bounding rects.</param>
    /// <param name="yToleranceFactor">
    /// Fraction of average line height used as Y-grouping tolerance (default 0.5).
    /// </param>
    /// <returns>Lines re-ordered by visual layout (top-to-bottom, left-to-right).</returns>
    public static IReadOnlyList<OcrLine> GroupAndSortLines(
        IReadOnlyList<OcrLine> lines,
        double yToleranceFactor = 0.5)
    {
        if (lines.Count <= 1) return lines;

        // Calculate average line height for tolerance
        var avgHeight = lines.Where(l => l.BoundingRect.Height > 0)
                             .Select(l => l.BoundingRect.Height)
                             .DefaultIfEmpty(20)
                             .Average();
        var yTolerance = avgHeight * yToleranceFactor;

        // Sort by Y first, then group lines with similar Y into rows.
        // Use a running average Y for the current row so that slight drift
        // across a wide page doesn't cause incorrect row splits.
        var sorted = lines.OrderBy(l => l.BoundingRect.Y).ToList();
        var rows = new List<List<OcrLine>>();
        var currentRow = new List<OcrLine> { sorted[0] };
        var currentRowYSum = sorted[0].BoundingRect.Y;

        for (int i = 1; i < sorted.Count; i++)
        {
            var line = sorted[i];
            var currentRowYAvg = currentRowYSum / currentRow.Count;
            if (Math.Abs(line.BoundingRect.Y - currentRowYAvg) <= yTolerance)
            {
                currentRow.Add(line);
                currentRowYSum += line.BoundingRect.Y;
            }
            else
            {
                rows.Add(currentRow);
                currentRow = [line];
                currentRowYSum = line.BoundingRect.Y;
            }
        }
        rows.Add(currentRow);

        // Sort each row left-to-right, then flatten
        var result = new List<OcrLine>();
        foreach (var row in rows)
        {
            result.AddRange(row.OrderBy(l => l.BoundingRect.X));
        }

        return result;
    }
}
