namespace Easydict.TranslationService;

public static class TranslationTextCleanup
{
    public static string Normalize(string? text)
    {
        var result = text?.Trim() ?? string.Empty;
        if (result.Length >= 2 && result[0] == '"' && result[^1] == '"')
        {
            result = result[1..^1].Trim();
        }

        return result;
    }
}
