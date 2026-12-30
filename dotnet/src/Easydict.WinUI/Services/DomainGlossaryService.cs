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
        var settings = SettingsService.Instance;
        if (!settings.DomainGlossaryEnabled || result.TargetLanguage != Language.SimplifiedChinese)
        {
            return result;
        }

        return ApplyTerms(result, DomainGlossaryProcessor.CreateTerms(ReadCustomTerms(settings.CustomGlossaryTerms)));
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
        return settings.DomainGlossaryEnabled && targetLanguage == Language.SimplifiedChinese
            ? DomainGlossaryProcessor.CreateTerms(ReadCustomTerms(settings.CustomGlossaryTerms))
            : null;
    }

    private static string ReadCustomTerms(string? customTerms)
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Easydict", "glossary.txt");
            if (File.Exists(file)) return (customTerms ?? string.Empty) + "\n" + File.ReadAllText(file);
        }
        catch { /* A locked/missing optional glossary file must never break translation. */ }
        return customTerms ?? string.Empty;
    }
}
