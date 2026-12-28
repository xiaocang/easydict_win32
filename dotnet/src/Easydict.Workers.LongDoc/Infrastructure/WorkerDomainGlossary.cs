using System.Text.RegularExpressions;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;

namespace Easydict.Workers.LongDoc.Infrastructure;

internal static class WorkerDomainGlossary
{
    private static readonly Regex ExactEquationSoftSpanRegex = new(
        @"\[\[EQ_SOFT\]\](?<content>[\s\S]*?)\[\[/EQ_SOFT\]\]",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));
    // Synthetic single-dollar wrappers produced by formula preservation. Respect
    // escaped currency dollars and $$ display delimiters while collecting the
    // exact inner text, because a provider may restore the tuple without dollars.
    private static readonly Regex ExactDollarWrappedSpanRegex = new(
        @"(?<!\\)(?<!\$)\$(?!\$)(?<content>(?:\\.|[^$\\])+?)\$(?!\$)",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    public static TranslationResult Apply(SettingsSnapshot snapshot, TranslationRequest request, TranslationResult result)
    {
        if (snapshot.DomainGlossaryEnabled != true || result.TargetLanguage != Language.SimplifiedChinese)
            return result;

        var customTerms = snapshot.CustomGlossaryTerms ?? string.Empty;
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Easydict", "glossary.txt");
            if (File.Exists(file)) customTerms += "\n" + File.ReadAllText(file);
        }
        catch { /* The optional glossary file must not fail document translation. */ }

        var exactProtectedSegments = ExactEquationSoftSpanRegex.Matches(request.Text)
            .Concat(ExactDollarWrappedSpanRegex.Matches(request.Text))
            .Select(match => match.Groups["content"].Value)
            .Where(content => !string.IsNullOrWhiteSpace(content))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return DomainGlossaryProcessor.ApplyTerms(
            result,
            DomainGlossaryProcessor.CreateTerms(customTerms),
            exactProtectedSegments);
    }
}
