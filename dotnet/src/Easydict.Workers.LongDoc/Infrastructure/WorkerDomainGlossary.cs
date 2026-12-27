using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;

namespace Easydict.Workers.LongDoc.Infrastructure;

internal static class WorkerDomainGlossary
{
    public static TranslationResult Apply(SettingsSnapshot snapshot, TranslationResult result)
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

        return DomainGlossaryProcessor.ApplyTerms(
            result,
            DomainGlossaryProcessor.CreateTerms(customTerms));
    }
}
