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
    public static void Install()
    {
        TranslationManager.ResultPostProcessor = Apply;
    }

    internal static TranslationResult Apply(TranslationRequest request, TranslationResult result)
    {
        var terms = GetDocumentTerms(result.TargetLanguage);
        return terms is null ? result : ApplyTerms(result, terms);
    }

    internal static TranslationResult ApplyTerms(
        TranslationResult result,
        IReadOnlyDictionary<string, string> terms)
        => DomainGlossaryProcessor.ApplyTerms(result, terms);

    internal static string ReplaceTerms(string text, IReadOnlyDictionary<string, string> terms)
        => DomainGlossaryProcessor.ReplaceTerms(text, terms);

    internal static IReadOnlyDictionary<string, string>? GetDocumentTerms(Language targetLanguage)
    {
        var settings = SettingsService.Instance;
        if (!settings.DomainGlossaryEnabled || targetLanguage != Language.SimplifiedChinese)
            return null;

        var glossaryFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Easydict",
            "glossary.txt");
        return DomainGlossaryProcessor.GetTermsSnapshot(settings.CustomGlossaryTerms, glossaryFile);
    }
}
