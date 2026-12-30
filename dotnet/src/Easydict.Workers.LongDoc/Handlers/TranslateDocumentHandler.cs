using System.Diagnostics;
using System.Text.Json;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService;
using Easydict.TranslationService.LongDocument;
using Easydict.Workers.LongDoc.Infrastructure;

namespace Easydict.Workers.LongDoc.Handlers;

/// <summary>
/// Handles the "translate_document" request. Streams status and progress events,
/// and returns the final TranslateDocumentResult on completion.
/// </summary>
internal sealed class TranslateDocumentHandler
{
    private readonly WorkerState _state;
    private readonly IpcEventWriter _writer;

    public TranslateDocumentHandler(WorkerState state, IpcEventWriter writer)
    {
        _state = state;
        _writer = writer;
    }

    public async Task<object?> HandleAsync(string requestId, JsonElement? parameters, CancellationToken cancellationToken)
    {
        if (!_state.IsConfigured)
        {
            throw new WorkerHandlerException(WorkerErrorCodes.InvalidParams,
                "Worker has not received a configure request yet");
        }

        if (parameters is null)
        {
            throw new WorkerHandlerException(WorkerErrorCodes.InvalidParams,
                "translate_document requires params");
        }

        TranslateDocumentParams? p;
        try
        {
            p = parameters.Value.Deserialize<TranslateDocumentParams>(
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                });
        }
        catch (JsonException ex)
        {
            throw new WorkerHandlerException(WorkerErrorCodes.InvalidParams,
                $"translate_document deserialization failed: {ex.Message}");
        }

        if (p is null) throw new WorkerHandlerException(WorkerErrorCodes.InvalidParams, "translate_document params was null");

        try
        {
            await _writer.WriteEventAsync(LongDocEvents.Status,
                new StatusEventData { Message = "Initializing translation engine..." },
                requestId);

            var settings = _state.Settings!;
            await using var localAi = new WorkerLocalAiTranslationService(settings);
            using var manager = WorkerTranslationManagerFactory.Build(settings, localAi);

            var progress = new DocumentProgress(_writer, requestId);

            var pipeline = new WorkerLongDocumentPipeline(
                (request, serviceId, ct) => manager.TranslateAsync(request, ct, serviceId),
                manager);
            TranslateDocumentResult result;
            try
            {
                result = await pipeline.TranslateAsync(p, settings, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                await progress.FlushAsync().ConfigureAwait(false);
            }
            await _writer.WriteEventAsync(LongDocEvents.Status,
                new StatusEventData { Message = "Translation worker completed." },
                requestId);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (WorkerHandlerException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Map known translation errors to a structured "service_error".
            if (ex is TranslationException tex)
            {
                throw new WorkerHandlerException(WorkerErrorCodes.ServiceError,
                    tex.Message,
                    new { errorCode = tex.ErrorCode.ToString(), serviceId = tex.ServiceId });
            }
            throw;
        }
    }

    private sealed class DocumentProgress(IpcEventWriter writer, string requestId)
        : IProgress<LongDocumentTranslationProgress>
    {
        private readonly object _gate = new();
        private Task _tail = Task.CompletedTask;
        private LongDocumentTranslationProgress? _last;
        private long _lastTimestamp;

        public void Report(LongDocumentTranslationProgress progress)
        {
            lock (_gate)
            {
                if (_last?.Stage == progress.Stage &&
                    progress.Percentage < 100 &&
                    Stopwatch.GetElapsedTime(_lastTimestamp).TotalMilliseconds < 150)
                {
                    return;
                }

                _last = progress;
                _lastTimestamp = Stopwatch.GetTimestamp();
                _tail = WriteAsync(_tail, progress);
            }
        }

        public Task FlushAsync()
        {
            lock (_gate)
            {
                return _tail;
            }
        }

        private async Task WriteAsync(Task previous, LongDocumentTranslationProgress progress)
        {
            await previous.ConfigureAwait(false);
            await writer.WriteEventAsync(LongDocEvents.Progress, new ProgressEventData
            {
                Stage = progress.Stage.ToString(),
                CurrentBlock = progress.CurrentBlock,
                TotalBlocks = progress.TotalBlocks,
                CurrentPage = progress.CurrentPage,
                TotalPages = progress.TotalPages,
                Percentage = progress.Percentage,
                CurrentBlockPreview = progress.CurrentBlockPreview,
            }, requestId).ConfigureAwait(false);
        }
    }
}
