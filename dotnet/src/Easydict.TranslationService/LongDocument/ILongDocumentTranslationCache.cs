namespace Easydict.TranslationService.LongDocument;

public readonly record struct LongDocumentCacheInput(string SourceText, string Context);
public readonly record struct LongDocumentCacheEntry(LongDocumentCacheInput Input, string TranslatedText);

public interface ILongDocumentTranslationCache
{
    Task<string?> ReadAsync(LongDocumentCacheInput input, CancellationToken cancellationToken);
    Task WriteAsync(IReadOnlyCollection<LongDocumentCacheEntry> entries, CancellationToken cancellationToken);
}
