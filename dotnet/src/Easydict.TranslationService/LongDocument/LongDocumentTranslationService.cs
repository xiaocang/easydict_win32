using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Globalization;
using Easydict.TranslationService.ContentPreservation;
using Easydict.TranslationService.FormulaProtection;
using Easydict.TranslationService.Models;

namespace Easydict.TranslationService.LongDocument;

public sealed class LongDocumentTranslationService
{
    private static readonly HashSet<string> PreserveOriginalFormulaReasons = new(StringComparer.Ordinal)
    {
        "MathFontDensity>30%",
        "MathCharDensity>20%",
        "SubscriptDensity>25%",
        "CharLevel:FormulaOnlyText",
        "FormulaOnlyText",
        "NumericData",
        "LlmHint",
    };

    private static readonly Regex DoiIdentifierRegex = new(
        @"doi\.or(?:g)?/10\.\d{4,9}/\d{3,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Func<TranslationRequest, string, CancellationToken, Task<TranslationResult>> _translateWithService;
    private readonly Func<SourceDocumentPage, CancellationToken, Task<string?>> _ocrExtractor;
    private readonly IContentPreservationService _preservation = new FormulaPreservationService();

    public LongDocumentTranslationService(
        TranslationManager? manager = null,
        Func<TranslationRequest, string, CancellationToken, Task<TranslationResult>>? translateWithService = null,
        Func<SourceDocumentPage, CancellationToken, Task<string?>>? ocrExtractor = null)
    {
        if (translateWithService is not null)
        {
            _translateWithService = translateWithService;
        }
        else
        {
            var activeManager = manager ?? new TranslationManager();
            _translateWithService = (request, serviceId, ct) => activeManager.TranslateAsync(request, ct, serviceId);
        }

        _ocrExtractor = ocrExtractor ?? ((_, _) => Task.FromResult<string?>(null));
    }

    public async Task<LongDocumentTranslationResult> TranslateAsync(
        SourceDocument source,
        LongDocumentTranslationOptions options,
        CancellationToken cancellationToken = default)
    {
        if (options.MaxRetriesPerBlock < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxRetriesPerBlock), options.MaxRetriesPerBlock, "MaxRetriesPerBlock must be greater than or equal to 0.");
        }

        if (options.MaxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrency), options.MaxConcurrency, "MaxConcurrency must be greater than or equal to 1.");
        }

        if (options.RequestTimeoutMs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.RequestTimeoutMs), options.RequestTimeoutMs, "RequestTimeoutMs must be greater than or equal to 1.");
        }

        var timings = new Dictionary<string, long>();
        var progress = options.Progress;
        var totalPages = source.Pages.Count;

        // Parsing stage
        progress?.Report(new LongDocumentTranslationProgress
        {
            Stage = LongDocumentTranslationStage.Parsing,
            CurrentBlock = 0,
            TotalBlocks = source.Pages.Sum(p => p.Blocks.Count),
            CurrentPage = 0,
            TotalPages = totalPages,
            Percentage = 0
        });

        var ingestSw = Stopwatch.StartNew();
        var ingested = await IngestAsync(source, options, cancellationToken).ConfigureAwait(false);
        ingestSw.Stop();
        timings["ingest"] = ingestSw.ElapsedMilliseconds;

        // Yield control to allow UI thread to process messages
        await Task.Yield();

        // Building IR stage
        progress?.Report(new LongDocumentTranslationProgress
        {
            Stage = LongDocumentTranslationStage.BuildingIr,
            CurrentBlock = 0,
            TotalBlocks = ingested.Pages.Sum(p => p.Blocks.Count),
            CurrentPage = 0,
            TotalPages = totalPages,
            Percentage = 5
        });

        var buildIrSw = Stopwatch.StartNew();
        var ir = await BuildIrAsync(ingested, options, cancellationToken).ConfigureAwait(false);
        buildIrSw.Stop();
        timings["build-ir"] = buildIrSw.ElapsedMilliseconds;

        // Yield control to allow UI thread to process messages
        await Task.Yield();

        // Formula protection stage
        if (options.EnableFormulaProtection)
        {
            progress?.Report(new LongDocumentTranslationProgress
            {
                Stage = LongDocumentTranslationStage.FormulaProtection,
                CurrentBlock = 0,
                TotalBlocks = ir.Blocks.Count,
                CurrentPage = 0,
                TotalPages = totalPages,
                Percentage = 10
            });
        }

        var formulaSw = Stopwatch.StartNew();
        ir = options.EnableFormulaProtection ? await ApplyFormulaProtectionAsync(ir, cancellationToken).ConfigureAwait(false) : ir;
        formulaSw.Stop();
        timings["formula-protection"] = formulaSw.ElapsedMilliseconds;

        // Yield control to allow UI thread to process messages
        await Task.Yield();

        // Pass 1: Document context extraction (optional). Reads the whole doc page-by-page,
        // produces glossary + summary + preservation hints. Hints are applied to the IR
        // so matched blocks bypass the LLM in pass 2; summary + glossary are prepended to
        // every per-block prompt for terminology consistency.
        DocumentContext? documentContext = null;
        if (options.EnableDocumentContextPass)
        {
            progress?.Report(new LongDocumentTranslationProgress
            {
                Stage = LongDocumentTranslationStage.DocumentContext,
                CurrentBlock = 0,
                TotalBlocks = ir.Blocks.Count,
                CurrentPage = 0,
                TotalPages = totalPages,
                Percentage = 12
            });

            var ctxSw = Stopwatch.StartNew();
            try
            {
                var extractor = new DocumentContextExtractor(_translateWithService);
                var ctxProgress = new Progress<DocumentContextProgress>(sub =>
                {
                    progress?.Report(new LongDocumentTranslationProgress
                    {
                        Stage = LongDocumentTranslationStage.DocumentContext,
                        CurrentBlock = sub.MappedPages,
                        TotalBlocks = sub.TotalPages,
                        CurrentPage = sub.MappedPages,
                        TotalPages = sub.TotalPages,
                        Percentage = 12 + (sub.IsReducing ? 6 : (double)sub.MappedPages / Math.Max(1, sub.TotalPages) * 6)
                    });
                });

                documentContext = await extractor
                    .ExtractAsync(ir.Blocks, options, ctxProgress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Pass 1 must never block pass 2. On any failure, fall back to empty context.
                documentContext = DocumentContext.Empty;
                Debug.WriteLine($"[LongDocumentTranslationService] DocumentContextExtractor failed: {ex.Message}");
            }
            ctxSw.Stop();
            timings["document-context"] = ctxSw.ElapsedMilliseconds;

            // Apply preservation hints to the IR (mark matched blocks as skipped+preserved).
            if (documentContext is { PreservationHints.Count: > 0 })
            {
                var hintSw = Stopwatch.StartNew();
                ir = ApplyPreservationHints(ir, documentContext.PreservationHints, documentContext.PreservationHintsByPage);
                hintSw.Stop();
                timings["preservation-hints"] = hintSw.ElapsedMilliseconds;
            }

            // Yield control to allow UI thread to process messages
            await Task.Yield();
        }

        var translateSw = Stopwatch.StartNew();
        var translatedBlocks = await TranslateBlocksAsync(ir, options, documentContext, cancellationToken).ConfigureAwait(false);
        translateSw.Stop();
        timings["translate"] = translateSw.ElapsedMilliseconds;

        // Yield control to allow UI thread to process messages
        await Task.Yield();

        // Exporting stage
        progress?.Report(new LongDocumentTranslationProgress
        {
            Stage = LongDocumentTranslationStage.Exporting,
            CurrentBlock = ir.Blocks.Count,
            TotalBlocks = ir.Blocks.Count,
            CurrentPage = totalPages,
            TotalPages = totalPages,
            Percentage = 95
        });

        var layoutSw = Stopwatch.StartNew();
        var pages = BuildStructuredOutput(ir, translatedBlocks);
        layoutSw.Stop();
        timings["structured-layout-output"] = layoutSw.ElapsedMilliseconds;

        // Complete
        progress?.Report(new LongDocumentTranslationProgress
        {
            Stage = LongDocumentTranslationStage.Exporting,
            CurrentBlock = ir.Blocks.Count,
            TotalBlocks = ir.Blocks.Count,
            CurrentPage = totalPages,
            TotalPages = totalPages,
            Percentage = 100
        });

        var failedBlocks = translatedBlocks.Values
            .Where(block => !string.IsNullOrWhiteSpace(block.LastError))
            .Select(block => new FailedBlockInfo
            {
                IrBlockId = block.IrBlockId,
                SourceBlockId = block.SourceBlockId,
                PageNumber = ir.Blocks.First(b => b.IrBlockId == block.IrBlockId).PageNumber,
                RetryCount = block.RetryCount,
                Error = block.LastError!
            })
            .ToList();

        var translatedCount = translatedBlocks.Values.Count(b => !b.TranslationSkipped && string.IsNullOrWhiteSpace(b.LastError));
        var skippedCount = translatedBlocks.Values.Count(b => b.TranslationSkipped);

        return new LongDocumentTranslationResult
        {
            Ir = ir,
            Pages = pages,
            QualityReport = new LongDocumentQualityReport
            {
                StageTimingsMs = timings,
                TotalBlocks = ir.Blocks.Count,
                TranslatedBlocks = translatedCount,
                SkippedBlocks = skippedCount,
                FailedBlocks = failedBlocks
            }
        };
    }

    private async Task<SourceDocument> IngestAsync(
        SourceDocument source,
        LongDocumentTranslationOptions options,
        CancellationToken cancellationToken)
    {
        if (!options.EnableOcrFallback)
        {
            return source;
        }

        var pages = new List<SourceDocumentPage>(source.Pages.Count);
        foreach (var page in source.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!page.IsScanned || page.Blocks.Count > 0)
            {
                pages.Add(page);
                continue;
            }

            var ocrText = await _ocrExtractor(page, cancellationToken);
            if (string.IsNullOrWhiteSpace(ocrText))
            {
                pages.Add(page);
                continue;
            }

            pages.Add(page with
            {
                IsScanned = false,
                Blocks =
                [
                    new SourceDocumentBlock
                    {
                        BlockId = $"ocr-p{page.PageNumber}",
                        BlockType = SourceBlockType.Paragraph,
                        Text = ocrText,
                        IsFormulaLike = false
                    }
                ]
            });
        }

        return source with { Pages = pages };
    }

    private Task<DocumentIr> BuildIrAsync(SourceDocument source, LongDocumentTranslationOptions? options = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var irBlocks = new List<DocumentBlockIr>();

            foreach (var page in source.Pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var doiMetadataBlockIds = FindDoiMetadataBlockIds(page);

                foreach (var block in page.Blocks)
                {
                    var blockText = block.Text ?? string.Empty;
                    var irBlockId = $"ir-{page.PageNumber}-{block.BlockId}";
                    var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blockText)));

                    var blockContext = new BlockContext
                    {
                        Text = blockText,
                        BlockType = block.BlockType,
                        IsFormulaLike = block.IsFormulaLike,
                        DetectedFontNames = block.DetectedFontNames,
                        FormulaCharacters = block.FormulaCharacters,
                        FormulaFontPattern = options?.FormulaFontPattern,
                        FormulaCharPattern = options?.FormulaCharPattern,
                        CharacterLevelProtectedText = block.CharacterLevelProtectedText,
                        CharacterLevelTokens = block.CharacterLevelTokens,
                        DebugBlockId = block.BlockId,
                        DebugPageNumber = page.PageNumber
                    };
                    var plan = _preservation.Analyze(blockContext);
                    var preserveDoiMetadata = doiMetadataBlockIds.Contains(block.BlockId);
                    var translationSkipped = plan.SkipTranslation || preserveDoiMetadata;
                    var preserveOriginalTextInPdfExport = preserveDoiMetadata ||
                        ShouldPreserveOriginalTextInPdfExport(block.BlockType, plan.Reason);

                    irBlocks.Add(new DocumentBlockIr
                    {
                        IrBlockId = irBlockId,
                        PageNumber = page.PageNumber,
                        SourceBlockId = block.BlockId,
                        BlockType = MapBlockType(block.BlockType),
                        OriginalText = blockText,
                        ProtectedText = blockText,
                        SourceHash = sourceHash,
                        BoundingBox = block.BoundingBox,
                        ParentIrBlockId = block.ParentBlockId is null ? null : $"ir-{page.PageNumber}-{block.ParentBlockId}",
                        TranslationSkipped = translationSkipped,
                        TextStyle = block.TextStyle,
                        FormulaCharacters = block.FormulaCharacters,
                        CharacterLevelProtectedText = block.CharacterLevelProtectedText,
                        CharacterLevelTokens = block.CharacterLevelTokens,
                        FallbackText = block.FallbackText,
                        PreserveOriginalTextInPdfExport = preserveOriginalTextInPdfExport
                    });
                }
            }

            return new DocumentIr
            {
                DocumentId = source.DocumentId,
                Blocks = irBlocks
            };
        }, cancellationToken);
    }

    private Task<DocumentIr> ApplyFormulaProtectionAsync(DocumentIr ir, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var blocks = ir.Blocks.Select(block =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (block.TranslationSkipped)
                {
                    return block;
                }

                var blockContext = new BlockContext
                {
                    Text = block.OriginalText,
                    BlockType = MapToSourceBlockType(block.BlockType),
                    IsFormulaLike = false,
                    FormulaCharacters = block.FormulaCharacters,
                    CharacterLevelProtectedText = block.CharacterLevelProtectedText,
                    CharacterLevelTokens = block.CharacterLevelTokens,
                    DebugBlockId = block.SourceBlockId,
                    DebugPageNumber = block.PageNumber
                };
                var plan = new ProtectionPlan
                {
                    Mode = PreservationMode.None,
                    SkipTranslation = false
                };
                var protectedBlock = _preservation.Protect(blockContext, plan);

                return block with
                {
                    ProtectedText = protectedBlock.ProtectedText,
                    FormulaTokenMap = protectedBlock.Tokens,
                    SoftProtectedSpans = protectedBlock.SoftSpans,
                    TranslationSkipped = protectedBlock.Plan.SkipTranslation,
                    PreservationContext = blockContext,
                    PreserveOriginalTextInPdfExport = block.PreserveOriginalTextInPdfExport ||
                        ShouldPreserveOriginalTextInPdfExport(
                            MapToSourceBlockType(block.BlockType),
                            protectedBlock.Plan.Reason)
                };
            }).ToList();

            return ir with { Blocks = blocks };
        }, cancellationToken);
    }

    /// <summary>Preserves exact hints and individual blocks contained in a longer hint on the same page.</summary>
    internal static DocumentIr ApplyPreservationHints(
        DocumentIr ir, IReadOnlyList<string> hints,
        IReadOnlyDictionary<int, IReadOnlyList<string>>? hintsByPage = null)
    {
        if (hints.Count == 0) return ir;

        static HashSet<string> Index(IReadOnlyList<string> values) =>
            values.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim())
                .Where(h => h.Length >= 3).ToHashSet(StringComparer.Ordinal);

        var globalHints = hintsByPage is null ? Index(hints) : null;
        var pageIndex = hintsByPage?.ToDictionary(pair => pair.Key, pair => Index(pair.Value));

        var rewritten = new List<DocumentBlockIr>(ir.Blocks.Count);
        var anyChanged = false;
        foreach (var block in ir.Blocks)
        {
            if (block.TranslationSkipped || block.PreserveOriginalTextInPdfExport)
            {
                rewritten.Add(block);
                continue;
            }

            var blockText = block.OriginalText?.Trim() ?? string.Empty;
            if (blockText.Length == 0)
            {
                rewritten.Add(block);
                continue;
            }

            // Defensive length cap: legitimate preservation targets (table cells, code
            // lines, captions, citations, identifiers) are short. If the LLM accidentally
            // dumps a whole paragraph as a hint, do not let rule 1/2 catch it — long blocks
            // must always go through translation. This is the consumer-side guard against
            // a regression where the LLM flags entire prose paragraphs as hints.
            const int MaxPreservedBlockLength = 300;
            if (blockText.Length > MaxPreservedBlockLength)
            {
                rewritten.Add(block);
                continue;
            }

            var pageHints = globalHints ?? pageIndex?.GetValueOrDefault(block.PageNumber);
            var matched = pageHints is not null && (pageHints.Contains(blockText) ||
                pageHints.Any(hint => hint.Length > blockText.Length && hint.Contains(blockText, StringComparison.Ordinal)));

            if (matched)
            {
                rewritten.Add(block with
                {
                    TranslationSkipped = true,
                    PreserveOriginalTextInPdfExport = true,
                });
                anyChanged = true;
            }
            else
            {
                rewritten.Add(block);
            }
        }

        return anyChanged ? ir with { Blocks = rewritten } : ir;
    }

    private async Task<Dictionary<string, TranslatedDocumentBlock>> TranslateBlocksAsync(
        DocumentIr ir,
        LongDocumentTranslationOptions options,
        DocumentContext? documentContext,
        CancellationToken cancellationToken)
    {
        var result = new ConcurrentDictionary<string, TranslatedDocumentBlock>(StringComparer.Ordinal);

        // Separate skipped blocks (no translation needed) from blocks to translate
        var blocksToTranslate = new List<DocumentBlockIr>();
        foreach (var block in ir.Blocks)
        {
            if (block.TranslationSkipped)
            {
                result[block.IrBlockId] = new TranslatedDocumentBlock
                {
                    IrBlockId = block.IrBlockId,
                    SourceBlockId = block.SourceBlockId,
                    BlockType = block.BlockType,
                    OriginalText = block.OriginalText,
                    ProtectedText = block.ProtectedText,
                    TranslatedText = block.OriginalText,
                    SourceHash = block.SourceHash,
                    BoundingBox = block.BoundingBox,
                    TranslationSkipped = true,
                    RetryCount = 0,
                    TextStyle = block.TextStyle,
                    FormulaCharacters = block.FormulaCharacters,
                    PreserveOriginalTextInPdfExport = block.PreserveOriginalTextInPdfExport
                };
            }
            else
            {
                blocksToTranslate.Add(block);
            }
        }

        var totalPages = ir.Blocks.Max(b => b.PageNumber);
        var totalBlocks = blocksToTranslate.Count;
        var completedBlocks = 0;
        var progress = options.Progress;

        var summary = documentContext?.Summary;
        var terms = documentContext?.Glossary.Where(kv => !string.IsNullOrEmpty(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal).ToArray() ?? [];
        var sharedPrompt = BuildDocumentPrompt(options.CustomPrompt, summary, []);
        var promptByPage = new Dictionary<int, string?>();
        if (options.EnableStructuredRequests && terms.Sum(kv => (long)kv.Key.Length + kv.Value.Length + 5) <= 6000)
        {
            sharedPrompt = BuildDocumentPrompt(options.CustomPrompt, summary, terms);
        }
        else if (terms.Length > 0)
        {
            foreach (var page in blocksToTranslate.GroupBy(b => b.PageNumber))
            {
                var pageText = string.Join("\n", page.Select(b => b.OriginalText));
                var matched = terms.Where(kv => pageText.Contains(kv.Key, StringComparison.Ordinal));
                promptByPage[page.Key] = BuildDocumentPrompt(options.CustomPrompt, summary, matched);
            }
        }

        string? PromptFor(DocumentBlockIr block) => promptByPage.GetValueOrDefault(block.PageNumber, sharedPrompt);

        // Report initial progress
        progress?.Report(new LongDocumentTranslationProgress
        {
            Stage = LongDocumentTranslationStage.Translating,
            CurrentBlock = 0,
            TotalBlocks = totalBlocks,
            CurrentPage = 0,
            TotalPages = totalPages,
            Percentage = 0,
            CurrentBlockPreview = null
        });

        // One group owns each distinct input. Its result is still restored and validated
        // against each block's own formula map and geometry.
        var groups = options.EnableStructuredRequests
            ? blocksToTranslate.GroupBy(b => (b.OriginalText, b.ProtectedText, PromptFor(b))).Select(g => g.ToArray())
            : blocksToTranslate.Select(b => new[] { b });
        var batches = new List<List<DocumentBlockIr[]>>();
        List<DocumentBlockIr[]>? batch = null;
        var characters = 0;
        foreach (var group in groups)
        {
            var block = group[0];
            if (batch is null || !options.EnableStructuredRequests || batch.Count == 10 ||
                characters + block.ProtectedText.Length > 2400 || batch[0][0].PageNumber != block.PageNumber)
            {
                batch = [];
                batches.Add(batch);
                characters = 0;
            }
            batch.Add(group);
            characters += block.ProtectedText.Length;
        }

        var cache = options.TranslationCache;
        var cacheEntries = cache is null ? null : new ConcurrentDictionary<LongDocumentCacheInput, LongDocumentCacheEntry>();
        var glossaryKey = cache is null ? null : JsonSerializer.Serialize(
            options.Glossary?.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        var domainGlossaryKey = cache is null ? null : JsonSerializer.Serialize(options.DomainGlossary);
        var progressLock = new object();
        var maxConcurrency = Math.Max(1, options.MaxConcurrency);
        var rateLimit = options.EnableAdaptiveConcurrency ? new AdaptiveRequestGate(maxConcurrency) : null;
        await Parallel.ForEachAsync(batches, new ParallelOptions
        {
            MaxDegreeOfParallelism = maxConcurrency,
            CancellationToken = cancellationToken,
        }, async (batch, ct) =>
        {
            var prompt = PromptFor(batch[0][0]);
            var cached = new Dictionary<string, TranslatedDocumentBlock>(StringComparer.Ordinal);
            var keys = new Dictionary<string, LongDocumentCacheInput>(StringComparer.Ordinal);
            var misses = new List<DocumentBlockIr[]>();
            foreach (var group in batch)
            {
                var pending = new List<DocumentBlockIr>();
                foreach (var block in group)
                {
                    if (cache is not null)
                    {
                        var key = new LongDocumentCacheInput(block.OriginalText, JsonSerializer.Serialize(new
                        {
                            Version = 2, Prompt = prompt, Glossary = glossaryKey, DomainGlossary = domainGlossaryKey,
                            block.BlockType, block.ProtectedText, block.FormulaTokenMap, block.SoftProtectedSpans, block.FallbackText,
                            options.EnableFormulaProtection, options.EnableStructuredRequests,
                        }));
                        keys.Add(block.IrBlockId, key);
                        var hit = await cache.ReadAsync(key, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(hit))
                        {
                            cached[block.IrBlockId] = CreateTranslatedBlock(block, hit, 0, null);
                            continue;
                        }
                    }
                    pending.Add(block);
                }
                if (pending.Count > 0)
                    misses.Add(pending.ToArray());
            }

            var proposals = options.EnableStructuredRequests && misses.Count > 0 &&
                            (misses.Count > 1 || misses[0].Length > 1)
                ? await TryTranslateBatchAsync(misses, prompt, options, rateLimit, ct).ConfigureAwait(false)
                : null;
            for (var i = 0; i < misses.Count; i++)
            {
                foreach (var block in misses[i])
                {
                    ct.ThrowIfCancellationRequested();
                    var translated = await TranslateSingleBlockAsync(
                        block, options, prompt, rateLimit, ct, proposals?[i]).ConfigureAwait(false);
                    cached[block.IrBlockId] = translated;
                    if (keys.TryGetValue(block.IrBlockId, out var key) &&
                        translated.LastError is null && translated.RetryCount == 0 &&
                        !string.IsNullOrWhiteSpace(translated.TranslatedText))
                    {
                        cacheEntries!.TryAdd(key, new LongDocumentCacheEntry(key, translated.TranslatedText));
                    }
                }
            }

            for (var i = 0; i < batch.Count; i++)
            {
                foreach (var block in batch[i])
                {
                    ct.ThrowIfCancellationRequested();
                    result[block.IrBlockId] = cached[block.IrBlockId];
                    lock (progressLock)
                    {
                        completedBlocks++;
                        progress?.Report(new LongDocumentTranslationProgress
                        {
                            Stage = LongDocumentTranslationStage.Translating,
                            CurrentBlock = completedBlocks,
                            TotalBlocks = totalBlocks,
                            CurrentPage = block.PageNumber,
                            TotalPages = totalPages,
                            Percentage = (double)completedBlocks / totalBlocks * 100,
                            CurrentBlockPreview = block.OriginalText.Length > 50
                                ? block.OriginalText[..50] + "..."
                                : block.OriginalText
                        });
                    }
                }
            }
        });

        if (cacheEntries is { IsEmpty: false })
            await cache!.WriteAsync(cacheEntries.Values.ToArray(), cancellationToken).ConfigureAwait(false);

        return new Dictionary<string, TranslatedDocumentBlock>(result, StringComparer.Ordinal);
    }

    private static string? BuildDocumentPrompt(
        string? customPrompt, string? summary, IEnumerable<KeyValuePair<string, string>> glossary)
    {
        var prompt = new List<string>();
        if (!string.IsNullOrWhiteSpace(summary))
            prompt.Add($"Document summary: {summary}");
        var glossaryLines = string.Join("\n", glossary.Select(kv => $"  {kv.Key} → {kv.Value}"));
        if (glossaryLines.Length > 0)
            prompt.Add($"Use these term translations consistently across the document:\n{glossaryLines}");
        if (!string.IsNullOrWhiteSpace(customPrompt))
            prompt.Add(customPrompt);
        return prompt.Count == 0 ? null : string.Join("\n\n", prompt);
    }

    private static readonly Regex BatchFormulaTokens = new(@"\{v\d+\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private async Task<string[]?> TryTranslateBatchAsync(
        IReadOnlyList<DocumentBlockIr[]> batch, string? prompt,
        LongDocumentTranslationOptions options, AdaptiveRequestGate? rateLimit, CancellationToken cancellationToken)
    {
        const string format = """
Translate the text of each input block independently. The input is a JSON object keyed by block ID.
Return only a JSON object with exactly the same keys, each mapped to its translated text as a string.
Keep every {vN} placeholder exactly once per source occurrence within its own block.
Keep technical spans inside synthetic $...$ and [[EQ_SOFT]] wrappers verbatim and remove only their wrappers.
""";
        var input = batch.Select((group, index) => KeyValuePair.Create(
            index.ToString(CultureInfo.InvariantCulture), group[0].ProtectedText)).ToDictionary();
        try
        {
            var response = await TranslateWithRateLimitAsync(new TranslationRequest
            {
                Text = JsonSerializer.Serialize(input),
                FromLanguage = options.FromLanguage,
                ToLanguage = options.ToLanguage,
                TimeoutMs = options.RequestTimeoutMs,
                SkipHostRetry = true,
                CustomPrompt = string.IsNullOrWhiteSpace(prompt) ? format : $"{prompt}\n\n{format}",
                BypassCache = true,
                SkipPhoneticEnrichment = true,
                PreferNonStreamingResponse = true,
                SkipResultPostProcessing = true,
            }, options.ServiceId, rateLimit, cancellationToken).ConfigureAwait(false);

            using var json = JsonDocument.Parse(DocumentContextExtractor.StripCodeFence(response.TranslatedText.Trim()));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != batch.Count)
                return null;

            var output = new string[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                if (!root.TryGetProperty(i.ToString(CultureInfo.InvariantCulture), out var value)
                    || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    return null;
                var text = value.GetString()!;
                var expected = BatchFormulaTokens.Matches(batch[i][0].ProtectedText).Select(m => m.Value).Order(StringComparer.Ordinal);
                var actual = BatchFormulaTokens.Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal);
                if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                    return null;
                output[i] = text;
            }
            return output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"[LongDoc] Batch translation fell back to single blocks: {ex.Message}");
            return null;
        }
    }

    private async Task<TranslationResult> TranslateWithRateLimitAsync(
        TranslationRequest request, string serviceId, AdaptiveRequestGate? gate, CancellationToken ct)
    {
        if (gate is null)
            return await _translateWithService(request, serviceId, ct).ConfigureAwait(false);

        await gate.EnterAsync(ct).ConfigureAwait(false);
        var succeeded = false;
        var rateLimited = false;
        try
        {
            var result = await _translateWithService(request, serviceId, ct).ConfigureAwait(false);
            succeeded = true;
            return result;
        }
        catch (TranslationException ex) when (ex.ErrorCode == TranslationErrorCode.RateLimited)
        {
            rateLimited = true;
            throw;
        }
        finally
        {
            gate.Leave(succeeded, rateLimited);
        }
    }

    private sealed class AdaptiveRequestGate(int maximum)
    {
        private readonly object _gate = new();
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _maximum = maximum;
        private int _limit = maximum;
        private int _active;
        private int _successes;
        private long _lastRateLimit;

        public async Task EnterAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Task wait;
                lock (_gate)
                {
                    var cooldown = _lastRateLimit == 0
                        ? TimeSpan.Zero
                        : TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(_lastRateLimit);
                    if (cooldown > TimeSpan.Zero)
                        wait = Task.Delay(cooldown, ct);
                    else if (_active >= _limit)
                        wait = _changed.Task;
                    else
                    {
                        _active++;
                        return;
                    }
                }
                await wait.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public void Leave(bool succeeded, bool rateLimited)
        {
            lock (_gate)
            {
                _active--;
                if (rateLimited)
                {
                    if (_lastRateLimit == 0 || Stopwatch.GetElapsedTime(_lastRateLimit) >= TimeSpan.FromSeconds(1))
                        _limit = Math.Max(1, _limit / 2);
                    _lastRateLimit = Stopwatch.GetTimestamp();
                    _successes = 0;
                }
                else if (succeeded && _limit < _maximum && ++_successes >= _limit)
                {
                    _limit++;
                    _successes = 0;
                }
                _changed.TrySetResult();
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private static string BuildQualityFeedbackError(RestoreOutcome outcome)
    {
        var parts = new List<string>
        {
            $"quality-feedback:{outcome.Status}",
            $"missing={outcome.MissingTokenCount}"
        };

        if (outcome.SoftValidationStatus != SoftValidationStatus.None)
        {
            parts.Add($"soft={outcome.SoftValidationStatus}");
        }

        if (outcome.SoftFailureCount > 0)
        {
            parts.Add($"softFailures={outcome.SoftFailureCount}");
        }

        if (outcome.SyntheticDelimiterStripCount > 0)
        {
            parts.Add($"softStrips={outcome.SyntheticDelimiterStripCount}");
        }

        return string.Join(' ', parts);
    }

    private async Task<TranslatedDocumentBlock> TranslateSingleBlockAsync(
        DocumentBlockIr block,
        LongDocumentTranslationOptions options,
        string? documentPrompt,
        AdaptiveRequestGate? rateLimit,
        CancellationToken cancellationToken,
        string? proposedTranslation = null)
    {
        var retryCount = 0;
        string? lastError = null;
        string translatedText = block.ProtectedText;
        var translationSucceeded = false;
        var usedFallbackText = false;

        // Mutated across retries when quality feedback triggers re-protection at a higher demoteLevel.
        var currentProtectedText = block.ProtectedText;
        var currentTokens = block.FormulaTokenMap;
        var currentSoftSpans = block.SoftProtectedSpans;
        var currentRetryAttempt = 0;
        var lastSoftValidationFailed = false;

        for (; retryCount <= options.MaxRetriesPerBlock; retryCount++)
        {
            try
            {
                // Formula prompt: {vN} = hard, $...$ = soft math, [[EQ_SOFT]] = equation-like exact span.
                var customPrompt = documentPrompt;

                if (options.EnableFormulaProtection)
                {
                    var hasHardTokens = currentTokens is { Count: > 0 };
                    var hasDollarSoftMath = false;
                    var hasEquationSoftTags = false;
                    var hasExactSoftSpans = false;
                    if (currentSoftSpans is not null)
                    {
                        foreach (var span in currentSoftSpans)
                        {
                            if (span.WrapperKind == SoftProtectionWrapperKind.DollarMath)
                            {
                                hasDollarSoftMath = true;
                            }
                            else if (span.WrapperKind == SoftProtectionWrapperKind.EquationSoftTag)
                            {
                                hasEquationSoftTags = true;
                            }

                            if (span.RequiresExactPreservation)
                            {
                                hasExactSoftSpans = true;
                            }
                        }
                    }

                    string? formulaPrompt = null;
                    if (hasHardTokens || hasDollarSoftMath || hasEquationSoftTags)
                    {
                        var promptParts = new List<string>();
                        if (hasHardTokens)
                        {
                            promptParts.Add(
                                "This text has formula placeholders ({v0}, {v1}, ...). " +
                                "Keep all {vN} placeholders exactly as-is. Do not translate, remove, or modify them.");
                        }

                        if (hasDollarSoftMath)
                        {
                            promptParts.Add(
                                "Content in $...$ is likely a mathematical formula or technical identifier. " +
                                "If it is math, keep it unchanged. If it is ordinary text, translate it and remove the $ delimiters.");
                        }

                        if (hasEquationSoftTags)
                        {
                            promptParts.Add(
                                "Content inside [[EQ_SOFT]]...[[/EQ_SOFT]] is an equation-like technical span. " +
                                "Copy the inner content verbatim and remove only the wrapper markers in the final output.");
                        }

                        formulaPrompt = string.Join(' ', promptParts);
                    }

                    if (currentRetryAttempt >= 1 && formulaPrompt is not null)
                    {
                        var retryInstruction = lastSoftValidationFailed && hasExactSoftSpans
                            ? "The previous translation attempt changed a protected technical span. " +
                              "Copy every technical symbol sequence inside synthetic $...$ verbatim, do not keep the synthetic $ delimiters in the final output, " +
                              "Copy everything inside [[EQ_SOFT]]...[[/EQ_SOFT]] verbatim and remove only the wrapper markers in the final output.\n"
                            : "The previous translation attempt lost some protected content. " +
                              "Translate carefully and preserve EVERY {vN} placeholder, every $...$ span, and every [[EQ_SOFT]]...[[/EQ_SOFT]] span exactly as written.\n";
                        formulaPrompt = retryInstruction + formulaPrompt;
                    }

                    if (formulaPrompt is not null)
                    {
                        customPrompt = string.IsNullOrWhiteSpace(customPrompt)
                            ? formulaPrompt
                            : $"{customPrompt}\n{formulaPrompt}";
                    }
                }

                var request = new TranslationRequest
                {
                    Text = currentProtectedText,
                    BypassCache = options.TranslationCache is not null,
                    FromLanguage = options.FromLanguage,
                    ToLanguage = options.ToLanguage,
                    TimeoutMs = options.RequestTimeoutMs,
                    SkipHostRetry = true,
                    CustomPrompt = customPrompt,
                    SkipPhoneticEnrichment = true,
                    SkipResultPostProcessing = options.DomainGlossary is not null,
                };

                var usedBatchProposal = proposedTranslation is not null;
                var rawTranslation = proposedTranslation
                    ?? (await TranslateWithRateLimitAsync(request, options.ServiceId, rateLimit, cancellationToken)).TranslatedText;
                proposedTranslation = null;
                if (options.DomainGlossary is { } domainGlossary)
                {
                    var protectedSegments = currentSoftSpans?
                        .Where(span => span.RequiresExactPreservation)
                        .Select(span => span.RawText)
                        .ToArray() ?? [];
                    rawTranslation = DomainGlossaryProcessor.ReplaceTerms(rawTranslation, domainGlossary, protectedSegments);
                }
                translatedText = ApplyGlossary(rawTranslation, options.Glossary);
                translatedText = RemoveControlCharacters(translatedText);
                translatedText = TrimLeadingSpacesPerLine(translatedText);
                if (options.EnableFormulaProtection &&
                    (currentTokens is { Count: > 0 } || currentSoftSpans is { Count: > 0 }))
                {
                    var protectedBlock = new ProtectedBlock
                    {
                        OriginalText = block.OriginalText,
                        ProtectedText = currentProtectedText,
                        Tokens = currentTokens ?? Array.Empty<FormulaToken>(),
                        SoftSpans = currentSoftSpans ?? Array.Empty<SoftProtectedSpan>(),
                        Plan = new ProtectionPlan { Mode = PreservationMode.InlineProtected, SkipTranslation = false }
                    };
                    var outcome = _preservation.Restore(translatedText, protectedBlock);
                    translatedText = _preservation.ResolveFallback(outcome, protectedBlock);

                    var hasQualityIssue = outcome.Status != RestoreStatus.FullRestore
                        || outcome.SoftValidationStatus == SoftValidationStatus.Failed;
                    if (usedBatchProposal && hasQualityIssue)
                    {
                        retryCount--;
                        continue;
                    }

                    var shouldRetryForQuality = options.EnableQualityFeedbackRetry
                        && retryCount < options.MaxRetriesPerBlock
                        && hasQualityIssue;
                    if (shouldRetryForQuality)
                    {
                        currentRetryAttempt++;
                        var preserveEquationSoftProtection = outcome.SoftValidationStatus == SoftValidationStatus.Failed &&
                            currentSoftSpans?.Any(span => span.WrapperKind == SoftProtectionWrapperKind.EquationSoftTag) == true;

                        if (!preserveEquationSoftProtection)
                        {
                            var retryContext = (block.PreservationContext ?? new BlockContext
                            {
                                Text = block.OriginalText,
                                BlockType = MapToSourceBlockType(block.BlockType)
                            }) with { RetryAttempt = currentRetryAttempt };
                            var reprotected = _preservation.Protect(retryContext, new ProtectionPlan
                            {
                                Mode = PreservationMode.None,
                                SkipTranslation = false
                            });
                            currentProtectedText = reprotected.ProtectedText;
                            currentTokens = reprotected.Tokens;
                            currentSoftSpans = reprotected.SoftSpans;
                        }

                        lastSoftValidationFailed = outcome.SoftValidationStatus == SoftValidationStatus.Failed;
                        lastError = BuildQualityFeedbackError(outcome);
                        Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId}: quality feedback retry #{currentRetryAttempt} " +
                            $"(status={outcome.Status}, missing={outcome.MissingTokenCount}, " +
                            $"softStatus={outcome.SoftValidationStatus}, softFailures={outcome.SoftFailureCount})");
                        continue;
                    }

                    if (hasQualityIssue)
                    {
                        if (!usedFallbackText && TryPrepareFallbackText(block, options,
                                out var fbText, out var fbTokens, out var fbSoftSpans))
                        {
                            usedFallbackText = true;
                            currentProtectedText = fbText;
                            currentTokens = fbTokens;
                            currentSoftSpans = fbSoftSpans;
                            Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId}: retrying with FallbackText after quality issue");
                            continue;
                        }

                        lastError = BuildQualityFeedbackError(outcome);
                        lastSoftValidationFailed = outcome.SoftValidationStatus == SoftValidationStatus.Failed;
                        Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId}: unresolved quality issue " +
                            $"(status={outcome.Status}, missing={outcome.MissingTokenCount}, " +
                            $"softStatus={outcome.SoftValidationStatus}, softFailures={outcome.SoftFailureCount})");
                        break;
                    }
                }
                lastError = null;
                lastSoftValidationFailed = false;
                translationSucceeded = true;
                break;
            }
            catch (OperationCanceledException)
            {
                Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId}: cancelled at attempt {retryCount + 1}");
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                var errorType = ex is TranslationException te ? te.ErrorCode.ToString() : ex.GetType().Name;
                Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId}: attempt {retryCount + 1}/{options.MaxRetriesPerBlock + 1} failed ({errorType}): {ex.Message}");
                if (retryCount >= options.MaxRetriesPerBlock)
                {
                    if (!usedFallbackText && TryPrepareFallbackText(block, options,
                            out var fbText, out var fbTokens, out var fbSoftSpans))
                    {
                        usedFallbackText = true;
                        currentProtectedText = fbText;
                        currentTokens = fbTokens;
                        currentSoftSpans = fbSoftSpans;
                        retryCount--;
                        Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId}: retrying with FallbackText after exception");
                        continue;
                    }

                    Debug.WriteLine($"[LongDoc] Block {block.SourceBlockId} permanently failed after {retryCount + 1} attempt(s)");
                    translatedText = block.OriginalText;
                }
            }
        }

        var effectiveRetryCount = translationSucceeded
            ? retryCount
            : Math.Min(retryCount, options.MaxRetriesPerBlock);

        return CreateTranslatedBlock(block, translatedText, effectiveRetryCount, lastError);
    }

    private static TranslatedDocumentBlock CreateTranslatedBlock(
        DocumentBlockIr block, string translatedText, int retryCount, string? lastError)
    {
        return new TranslatedDocumentBlock
        {
            IrBlockId = block.IrBlockId,
            SourceBlockId = block.SourceBlockId,
            BlockType = block.BlockType,
            OriginalText = block.OriginalText,
            ProtectedText = block.ProtectedText,
            TranslatedText = translatedText,
            SourceHash = block.SourceHash,
            BoundingBox = block.BoundingBox,
            TranslationSkipped = false,
            RetryCount = retryCount,
            LastError = lastError,
            TextStyle = block.TextStyle,
            FormulaCharacters = block.FormulaCharacters,
            PreserveOriginalTextInPdfExport = false
        };
    }

    private bool TryPrepareFallbackText(
        DocumentBlockIr block,
        LongDocumentTranslationOptions options,
        out string protectedText,
        out IReadOnlyList<FormulaProtection.FormulaToken>? tokens,
        out IReadOnlyList<ContentPreservation.SoftProtectedSpan>? softSpans)
    {
        protectedText = string.Empty;
        tokens = null;
        softSpans = null;

        if (block.FallbackText is null)
            return false;

        var fbContext = (block.PreservationContext ?? new ContentPreservation.BlockContext
        {
            Text = block.FallbackText,
            BlockType = MapToSourceBlockType(block.BlockType),
            FormulaCharacters = block.FormulaCharacters,
            DebugBlockId = block.SourceBlockId,
            DebugPageNumber = block.PageNumber
        }) with { Text = block.FallbackText };

        var plan = _preservation.Analyze(fbContext);
        if (plan.SkipTranslation)
            return false;

        var result = _preservation.Protect(fbContext, plan);
        protectedText = result.ProtectedText;
        tokens = result.Tokens;
        softSpans = result.SoftSpans;
        return true;
    }

    private static bool ShouldPreserveOriginalTextInPdfExport(
        SourceBlockType blockType,
        string? preservationReason) =>
        blockType == SourceBlockType.Formula ||
        (!string.IsNullOrWhiteSpace(preservationReason) &&
         PreserveOriginalFormulaReasons.Contains(preservationReason));

    private static HashSet<string> FindDoiMetadataBlockIds(SourceDocumentPage page)
    {
        var doiBlocks = page.Blocks
            .Where(block => ContainsDoiIdentifier(block.Text))
            .ToArray();
        if (doiBlocks.Length == 0) return new HashSet<string>(StringComparer.Ordinal);

        const double adjacentLineTolerance = 16;
        const double sameColumnPadding = 18;
        var preservedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doiBlock in doiBlocks)
        {
            if (doiBlock.BoundingBox is not { } doiBounds) continue;
            var doiBaselines = GetBlockBaselines(doiBlock);
            foreach (var candidate in page.Blocks)
            {
                if (candidate.BoundingBox is not { } candidateBounds) continue;
                if (candidateBounds.X > doiBounds.X + doiBounds.Width + sameColumnPadding ||
                    candidateBounds.X + candidateBounds.Width < doiBounds.X - sameColumnPadding)
                {
                    continue;
                }

                var candidateBaselines = GetBlockBaselines(candidate);
                if (doiBaselines.Any(doiY => candidateBaselines.Any(candidateY =>
                        Math.Abs(doiY - candidateY) <= adjacentLineTolerance)))
                {
                    preservedIds.Add(candidate.BlockId);
                }
            }
        }

        return preservedIds;
    }

    private static IReadOnlyList<double> GetBlockBaselines(SourceDocumentBlock block)
    {
        var linePositions = block.TextStyle?.LinePositions;
        if (linePositions is { Count: > 0 })
            return linePositions.Select(line => line.BaselineY).ToArray();

        if (block.BoundingBox is not { } bounds) return Array.Empty<double>();
        return [bounds.Y, bounds.Y + bounds.Height];
    }

    private static bool ContainsDoiIdentifier(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var compactText = Regex.Replace(text, @"\s+", string.Empty);
        return DoiIdentifierRegex.IsMatch(compactText);
    }

    private static IReadOnlyList<TranslatedDocumentPage> BuildStructuredOutput(
        DocumentIr ir,
        Dictionary<string, TranslatedDocumentBlock> translatedBlocks)
    {
        return ir.Blocks
            .GroupBy(b => b.PageNumber)
            .OrderBy(g => g.Key)
            .Select(group => new TranslatedDocumentPage
            {
                PageNumber = group.Key,
                Blocks = group
                    .Select(b => translatedBlocks[b.IrBlockId])
                    .ToList()
            })
            .ToList();
    }

    private static BlockType MapBlockType(SourceBlockType sourceType) => sourceType switch
    {
        SourceBlockType.Paragraph => BlockType.Paragraph,
        SourceBlockType.Heading => BlockType.Heading,
        SourceBlockType.Caption => BlockType.Caption,
        SourceBlockType.TableCell => BlockType.Table,
        SourceBlockType.Formula => BlockType.Formula,
        _ => BlockType.Unknown
    };

    private static SourceBlockType MapToSourceBlockType(BlockType blockType) => blockType switch
    {
        BlockType.Paragraph => SourceBlockType.Paragraph,
        BlockType.Heading => SourceBlockType.Heading,
        BlockType.Caption => SourceBlockType.Caption,
        BlockType.Table => SourceBlockType.TableCell,
        BlockType.Formula => SourceBlockType.Formula,
        _ => SourceBlockType.Unknown
    };


    // --- Delegating wrappers for backward compatibility with existing tests ---
    // The real implementations live in FormulaPreservationService (ContentPreservation layer).

    internal static bool IsFontBasedFormula(IReadOnlyList<string>? fontNames, string? customPattern)
        => FormulaPreservationService.IsFontBasedFormula(fontNames, customPattern);

    internal static bool IsCharacterBasedFormula(string text, string? customPattern)
        => FormulaPreservationService.IsCharacterBasedFormula(text, customPattern);

    internal static bool IsSubscriptDenseFormula(BlockFormulaCharacters? formulaChars)
        => FormulaPreservationService.IsSubscriptDenseFormula(formulaChars);

    private static string ApplyGlossary(string text, IReadOnlyDictionary<string, string>? glossary)
    {
        if (glossary is null || glossary.Count == 0)
        {
            return text;
        }

        var output = text;
        foreach (var pair in glossary)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                continue;
            }
            output = output.Replace(pair.Key, pair.Value, StringComparison.OrdinalIgnoreCase);
        }

        return output;
    }

    /// <summary>
    /// Removes Unicode control characters (category C) from translated text,
    /// preserving newline, carriage return, and tab.
    /// Aligned with pdf2zh translator.py:36 remove_control_characters().
    /// </summary>
    internal static string RemoveControlCharacters(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return new string(text.Where(c =>
            !char.IsControl(c) || c == '\n' || c == '\r' || c == '\t').ToArray());
    }

    /// <summary>
    /// Trims leading whitespace on each line of the translated text.
    /// Aligned with pdf2zh converter.py:488 which skips leading spaces after line breaks.
    /// </summary>
    internal static string TrimLeadingSpacesPerLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            lines[i] = lines[i].TrimStart();
        return string.Join('\n', lines);
    }
}
