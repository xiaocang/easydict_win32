using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Easydict.OpenVINO.Inference;

/// <summary>
/// Greedy-decode inference engine for NLLB-200 backed by ONNX Runtime. The
/// encoder is routed through the OpenVINO Execution Provider when available;
/// the decoder currently uses the default CPU EP because the dynamic
/// autoregressive decoder subgraphs can trigger OpenVINO EP output-name
/// mismatches on ORT/OpenVINO 1.21.
///
/// Preference order: <c>decoder_model_merged_quantized.onnx</c> with persistent
/// KV-cache (first step feeds the 2-token seed with use_cache_branch=false;
/// later steps feed only the new token with use_cache_branch=true), then the
/// legacy <c>decoder_model_quantized.onnx</c> full-prefix decoder for already
/// downloaded bundles. Batch size 1, greedy argmax.
/// </summary>
public sealed class NllbInferenceEngine : INllbInferenceEngine, IDisposable
{
    private const int EncoderHiddenDim = 1024; // NLLB-200-distilled-600M
    private const int PadTokenId = 1;
    private const int EosTokenId = 2;
    private static readonly object OpenVinoRuntimeFallbackLock = new();
    private static readonly HashSet<OpenVINODevice> OpenVinoRuntimeDisabledDevices = [];

    private readonly InferenceSession _encoderSession;
    private readonly InferenceSession _decoderSession;
    private readonly Func<InferenceSession>? _encoderCpuFallbackFactory;
    private readonly OpenVINODevice _encoderDevice;
    private readonly string _encoderInputIdsName;
    private readonly string _encoderAttentionMaskName;
    private readonly string _encoderHiddenStateOutputName;
    private readonly string _decoderInputIdsName;
    private readonly string _decoderEncoderAttentionMaskName;
    private readonly string _decoderEncoderHiddenStatesName;
    private readonly string _decoderLogitsOutputName;
    private readonly bool _useMergedDecoder;
    private readonly string[] _mergedPastInputNames;
    private readonly string[] _mergedPresentOutputNames;
    private readonly string? _decoderUseCacheBranchName;
    private readonly int _decoderKvHeads;
    private readonly int _decoderKvHeadDim;
    private readonly object _encoderFallbackLock = new();
    private InferenceSession? _encoderCpuFallbackSession;
    private bool _useEncoderCpuFallback;
    private bool _primaryEncoderSessionDisposed;
    private bool _disposed;

    public static NllbInferenceEngine Load(
        string modelDirectory,
        OpenVINODevice device,
        string? precisionHint = null)
    {
        var encoderPath = Path.Combine(modelDirectory, "encoder_model_quantized.onnx");
        var mergedDecoderPath = Path.Combine(modelDirectory, "decoder_model_merged_quantized.onnx");
        var legacyDecoderPath = Path.Combine(modelDirectory, "decoder_model_quantized.onnx");
        var decoderPath = File.Exists(mergedDecoderPath) ? mergedDecoderPath : legacyDecoderPath;

        if (!File.Exists(encoderPath))
        {
            throw new FileNotFoundException($"NLLB encoder not found at '{encoderPath}'", encoderPath);
        }
        if (!File.Exists(decoderPath))
        {
            throw new FileNotFoundException(
                $"NLLB decoder not found at '{mergedDecoderPath}' or legacy '{legacyDecoderPath}'",
                mergedDecoderPath);
        }

        // Encoder and decoder session creation are independent; load in parallel
        // (model validation, quantization unpacking and EP init are the cold cost).
        var encoderTask = Task.Run(() => CreateEncoderSession(encoderPath, device, precisionHint));
        var decoderTask = Task.Run(() =>
        {
            using var options = BuildDecoderSessionOptions();
            return new InferenceSession(decoderPath, options);
        });
        try
        {
            Task.WhenAll(encoderTask, decoderTask).GetAwaiter().GetResult();
            return new NllbInferenceEngine(
                encoderTask.Result,
                decoderTask.Result,
                () => CreateEncoderSession(encoderPath, OpenVINODevice.CPU, null),
                device);
        }
        catch
        {
            // WhenAll waits for both loads. Until metadata validation succeeds,
            // this factory owns every session that was created successfully.
            if (encoderTask.IsCompletedSuccessfully) encoderTask.Result.Dispose();
            if (decoderTask.IsCompletedSuccessfully) decoderTask.Result.Dispose();
            throw;
        }
    }

    internal NllbInferenceEngine(
        InferenceSession encoderSession,
        InferenceSession decoderSession,
        Func<InferenceSession>? encoderCpuFallbackFactory = null,
        OpenVINODevice encoderDevice = OpenVINODevice.CPU)
    {
        _encoderSession = encoderSession;
        _decoderSession = decoderSession;
        _encoderCpuFallbackFactory = encoderCpuFallbackFactory;
        _encoderDevice = encoderDevice;

        // Resolve ONNX I/O names defensively — different Optimum versions have
        // slightly different naming for NLLB exports.
        _encoderInputIdsName            = ResolveInputName(_encoderSession, "input_ids");
        _encoderAttentionMaskName       = ResolveInputName(_encoderSession, "attention_mask");
        _encoderHiddenStateOutputName   = ResolveOutputName(_encoderSession, "last_hidden_state");
        _decoderInputIdsName            = ResolveInputName(_decoderSession, "input_ids");
        _decoderEncoderAttentionMaskName = ResolveInputName(_decoderSession, "encoder_attention_mask");
        _decoderEncoderHiddenStatesName  = ResolveInputName(_decoderSession, "encoder_hidden_states");
        _decoderLogitsOutputName        = ResolveOutputName(_decoderSession, "logits");

        _mergedPastInputNames = _decoderSession.InputMetadata.Keys
            .Where(k => k.StartsWith("past_key_values.", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        _useMergedDecoder = _mergedPastInputNames.Length > 0;
        if (_useMergedDecoder)
        {
            _mergedPresentOutputNames = _mergedPastInputNames
                .Select(n => "present." + n["past_key_values.".Length..])
                .ToArray();
            for (var i = 0; i < _mergedPresentOutputNames.Length; i++)
            {
                if (!_decoderSession.OutputMetadata.ContainsKey(_mergedPresentOutputNames[i]))
                {
                    throw new InvalidOperationException(
                        $"Merged decoder is missing output '{_mergedPresentOutputNames[i]}'.");
                }
            }

            _decoderUseCacheBranchName = ResolveInputName(_decoderSession, "use_cache_branch");
            var dims = _decoderSession.InputMetadata[_mergedPastInputNames[0]].Dimensions;
            _decoderKvHeads = dims.Length > 1 && dims[1] > 0 ? dims[1] : 16;
            _decoderKvHeadDim = dims.Length > 3 && dims[3] > 0 ? dims[3] : 64;
        }
        else
        {
            _mergedPresentOutputNames = [];
        }
    }

    public async IAsyncEnumerable<int> GenerateAsync(
        IReadOnlyList<int> encoderInputIds,
        int forcedBosTokenId,
        int maxNewTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (encoderInputIds.Count == 0)
        {
            yield break;
        }

        // Single background worker that runs the encoder once and the decoder
        // loop to completion, writing tokens into a channel. The previous
        // implementation queued a fresh Task.Run for every decoder step (one
        // dispatch per token, ~256/translation), which spent measurable time
        // in thread-pool scheduling. With the channel pattern the producer is
        // one task and the consumer's `await` only resumes when a token is
        // actually available — no per-step round trips through the scheduler.
        var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

        using var decodeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var decodeTask = Task.Run(
            () => RunDecode(
                encoderInputIds,
                forcedBosTokenId,
                maxNewTokens,
                channel.Writer,
                decodeCancellation.Token));

        try
        {
            await foreach (var token in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return token;
            }
        }
        finally
        {
            // The provider can retire the native sessions when this iterator
            // ends. Wait for the current native call even if the reader stops.
            decodeCancellation.Cancel();
            await decodeTask.ConfigureAwait(false);
        }
    }

    private void RunDecode(
        IReadOnlyList<int> encoderInputIds,
        int forcedBosTokenId,
        int maxNewTokens,
        ChannelWriter<int> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Encoder forward (once per translation).
            using var encoder = RunEncoder(encoderInputIds);

            if (_useMergedDecoder)
            {
                RunDecodeMerged(encoder, forcedBosTokenId, maxNewTokens, writer, cancellationToken);
                writer.TryComplete();
                return;
            }

            // Decoder greedy loop. NLLB's decoding convention: prime with
            // [</s>, <tgt_lang>]; the model generates the actual translation
            // after this two-token seed (we don't yield the seed to the caller).
            var decoderInput = new long[maxNewTokens + 2];
            decoderInput[0] = EosTokenId;
            decoderInput[1] = forcedBosTokenId;
            var decoderLength = 2;

            for (var step = 0; step < maxNewTokens; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var nextToken = RunDecoderStep(
                    encoder.Hidden,
                    encoder.AttentionMask,
                    encoder.SrcLen,
                    decoderInput.AsMemory(0, decoderLength));

                if (nextToken == EosTokenId || nextToken == PadTokenId)
                {
                    break;
                }

                writer.TryWrite(nextToken);
                decoderInput[decoderLength++] = nextToken;
            }

            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private void RunDecodeMerged(
        EncoderRunResult encoder,
        int forcedBosTokenId,
        int maxNewTokens,
        ChannelWriter<int> writer,
        CancellationToken cancellationToken)
    {
        var cache = new Dictionary<string, MergedKv>(_mergedPastInputNames.Length, StringComparer.Ordinal);
        var nextToken = 0;
        for (var step = 0; step < maxNewTokens; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var firstStep = step == 0;
            long[] ids = firstStep
                ? [EosTokenId, forcedBosTokenId]
                : [nextToken];
            nextToken = RunMergedDecoderStep(
                encoder.Hidden,
                encoder.AttentionMask,
                ids,
                firstStep,
                cache);
            if (nextToken == EosTokenId || nextToken == PadTokenId)
            {
                break;
            }

            writer.TryWrite(nextToken);
        }
    }

    private int RunMergedDecoderStep(
        DenseTensor<float> encoderHidden,
        DenseTensor<long> encoderAttentionMask,
        long[] decoderInputIds,
        bool firstStep,
        Dictionary<string, MergedKv> cache)
    {
        var tgtLen = decoderInputIds.Length;
        var idTensor = new DenseTensor<long>(decoderInputIds, new[] { 1, tgtLen });
        var inputs = new List<NamedOnnxValue>(_mergedPastInputNames.Length + 4)
        {
            NamedOnnxValue.CreateFromTensor(_decoderEncoderAttentionMaskName, encoderAttentionMask),
            NamedOnnxValue.CreateFromTensor(_decoderInputIdsName, idTensor),
            NamedOnnxValue.CreateFromTensor(_decoderEncoderHiddenStatesName, encoderHidden),
            NamedOnnxValue.CreateFromTensor(
                _decoderUseCacheBranchName!,
                new DenseTensor<bool>(new[] { !firstStep }, new[] { 1 })),
        };

        for (var i = 0; i < _mergedPastInputNames.Length; i++)
        {
            var name = _mergedPastInputNames[i];
            if (firstStep)
            {
                inputs.Add(NamedOnnxValue.CreateFromTensor(
                    name,
                    new DenseTensor<float>(
                        Array.Empty<float>(),
                        new[] { 1, _decoderKvHeads, 0, _decoderKvHeadDim })));
            }
            else
            {
                var kv = cache[name];
                inputs.Add(NamedOnnxValue.CreateFromTensor(
                    name,
                    new DenseTensor<float>(kv.Data, kv.Dimensions)));
            }
        }

        using var outputs = _decoderSession.Run(inputs);
        var logits = outputs.First(o => o.Name == _decoderLogitsOutputName).AsTensor<float>();
        var dense = logits as DenseTensor<float> ?? logits.ToDenseTensor();
        var buffer = dense.Buffer.Span;
        var vocabSize = (int)dense.Dimensions[2];
        var lastPosBase = (tgtLen - 1) * vocabSize;
        var bestId = ArgMax(buffer.Slice(lastPosBase, vocabSize));

        // Copy the present KV tensors out before disposing the output owner.
        // decoder.* grows by one position per step; encoder.* is fixed after
        // the first step. On cache-branch runs the merged graph emits empty
        // placeholder tensors for encoder KV, so keep the first-step entry
        // instead of overwriting it with an empty tensor.
        for (var i = 0; i < _mergedPresentOutputNames.Length; i++)
        {
            var present = outputs
                .First(o => o.Name == _mergedPresentOutputNames[i])
                .AsTensor<float>();
            var presentDense = present as DenseTensor<float> ?? present.ToDenseTensor();
            if (presentDense.Length > 0)
            {
                cache[_mergedPastInputNames[i]] = new MergedKv(
                    presentDense.ToArray(),
                    presentDense.Dimensions.ToArray());
            }
        }

        return bestId;
    }

    private static int ArgMax(ReadOnlySpan<float> values)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        var bestId = 0;
        var bestValue = values[0];
        for (var i = 1; i < values.Length; i++)
        {
            var value = values[i];
            if (value > bestValue)
            {
                bestValue = value;
                bestId = i;
            }
        }

        return bestId;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_encoderFallbackLock)
        {
            DisposePrimaryEncoderSession();
            _encoderCpuFallbackSession?.Dispose();
            _encoderCpuFallbackSession = null;
        }
        _decoderSession.Dispose();
    }

    // ── Encoder ─────────────────────────────────────────────────────────

    private EncoderRunResult RunEncoder(
        IReadOnlyList<int> encoderInputIds)
    {
        var srcLen = encoderInputIds.Count;
        var inputIdsData = new long[srcLen];
        var attentionData = new long[srcLen];
        for (var i = 0; i < srcLen; i++)
        {
            inputIdsData[i] = encoderInputIds[i];
            attentionData[i] = 1L;
        }

        var inputIdsShape = new[] { 1, srcLen };
        var inputIdsTensor = new DenseTensor<long>(inputIdsData, inputIdsShape);
        var attentionTensor = new DenseTensor<long>(attentionData, inputIdsShape);

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(_encoderInputIdsName, inputIdsTensor),
            NamedOnnxValue.CreateFromTensor(_encoderAttentionMaskName, attentionTensor),
        };

        try
        {
            lock (_encoderFallbackLock)
            {
                if (_useEncoderCpuFallback)
                {
                    return RunEncoderWithSession(GetEncoderCpuFallbackSession(), inputs, attentionTensor, srcLen);
                }

                return RunEncoderWithSession(_encoderSession, inputs, attentionTensor, srcLen);
            }
        }
        catch (OnnxRuntimeException ex) when (!_useEncoderCpuFallback && IsOpenVinoRuntimeFailure(ex) && _encoderCpuFallbackFactory is not null)
        {
            lock (_encoderFallbackLock)
            {
                Debug.WriteLine($"[NllbInferenceEngine] OpenVINO encoder run failed ({ex.Message}); switching encoder to CPU EP.");
                RecordOpenVinoEncoderRuntimeFailure(_encoderDevice, ex);
                _useEncoderCpuFallback = true;
                DisposePrimaryEncoderSession();
                return RunEncoderWithSession(GetEncoderCpuFallbackSession(), inputs, attentionTensor, srcLen);
            }
        }
    }

    private InferenceSession GetEncoderCpuFallbackSession()
    {
        if (_encoderCpuFallbackSession is not null)
        {
            return _encoderCpuFallbackSession;
        }

        if (_encoderCpuFallbackFactory is null)
        {
            return _encoderSession;
        }

        lock (_encoderFallbackLock)
        {
            _encoderCpuFallbackSession ??= _encoderCpuFallbackFactory();
            return _encoderCpuFallbackSession;
        }
    }

    private void DisposePrimaryEncoderSession()
    {
        if (_primaryEncoderSessionDisposed)
        {
            return;
        }

        _primaryEncoderSessionDisposed = true;
        try
        {
            _encoderSession.Dispose();
            Debug.WriteLine("[NllbInferenceEngine] Primary encoder session disposed.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NllbInferenceEngine] Failed to dispose primary encoder session: {ex.Message}");
        }
    }

    private EncoderRunResult RunEncoderWithSession(
        InferenceSession session,
        IReadOnlyCollection<NamedOnnxValue> inputs,
        DenseTensor<long> attentionTensor,
        int srcLen)
    {
        using var outputs = session.Run(inputs);
        var hidden = outputs
            .First(o => o.Name == _encoderHiddenStateOutputName)
            .AsTensor<float>();

        // Copy out so we can reuse across decoder steps without re-running encoder.
        var hiddenOwner = PooledDenseTensor<float>.CopyFrom(hidden);
        return new EncoderRunResult(hiddenOwner, attentionTensor, srcLen);
    }

    // ── Decoder (single greedy step) ────────────────────────────────────

    private int RunDecoderStep(
        DenseTensor<float> encoderHidden,
        DenseTensor<long> encoderAttentionMask,
        int srcLen,
        Memory<long> decoderInputSoFar)
    {
        var tgtLen = decoderInputSoFar.Length;
        var decoderInputTensor = new DenseTensor<long>(decoderInputSoFar, new[] { 1, tgtLen });

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(_decoderEncoderAttentionMaskName, encoderAttentionMask),
            NamedOnnxValue.CreateFromTensor(_decoderInputIdsName, decoderInputTensor),
            NamedOnnxValue.CreateFromTensor(_decoderEncoderHiddenStatesName, encoderHidden),
        };

        using var outputs = _decoderSession.Run(inputs);
        var logits = outputs
            .First(o => o.Name == _decoderLogitsOutputName)
            .AsTensor<float>();

        // logits shape: [1, tgtLen, vocab_size]. Prefer direct dense-buffer access;
        // fall back to materialization only if ORT returns a non-dense tensor.
        var dense = logits as DenseTensor<float> ?? logits.ToDenseTensor();
        var buffer = dense.Buffer.Span;
        var vocabSize = (int)dense.Dimensions[2];
        var lastPosBase = (tgtLen - 1) * vocabSize;

        int bestId = 0;
        float bestLogit = float.NegativeInfinity;
        for (var v = 0; v < vocabSize; v++)
        {
            var logit = buffer[lastPosBase + v];
            if (logit > bestLogit)
            {
                bestLogit = logit;
                bestId = v;
            }
        }

        return bestId;
    }

    private sealed class EncoderRunResult : IDisposable
    {
        private readonly PooledDenseTensor<float> _hiddenOwner;

        public EncoderRunResult(
            PooledDenseTensor<float> hiddenOwner,
            DenseTensor<long> attentionMask,
            int srcLen)
        {
            _hiddenOwner = hiddenOwner;
            AttentionMask = attentionMask;
            SrcLen = srcLen;
        }

        public DenseTensor<float> Hidden => _hiddenOwner.Tensor;
        public DenseTensor<long> AttentionMask { get; }
        public int SrcLen { get; }

        public void Dispose() => _hiddenOwner.Dispose();
    }

    private sealed record MergedKv(float[] Data, int[] Dimensions);

    // ── Helpers ─────────────────────────────────────────────────────────

    private static InferenceSession CreateEncoderSession(
        string encoderPath,
        OpenVINODevice device,
        string? precisionHint)
    {
        if (device == OpenVINODevice.CPU || IsOpenVinoEncoderRuntimeDisabled(device))
        {
            if (device != OpenVINODevice.CPU)
            {
                Debug.WriteLine($"[NllbInferenceEngine] OpenVINO encoder runtime disabled for {device}; using CPU EP.");
            }

            using var options = new SessionOptions();
            return new InferenceSession(encoderPath, options);
        }

        try
        {
            using var options = BuildOpenVinoSessionOptions(device, precisionHint);
            return new InferenceSession(encoderPath, options);
        }
        catch (Exception ex)
        {
            // Device not present, EP unavailable, or model unsupported by the
            // requested OpenVINO target. Fall back to CPU so the provider still
            // produces a translation instead of failing at load time.
            Debug.WriteLine($"[NllbInferenceEngine] OpenVINO encoder session unavailable ({ex.Message}); falling back to CPU EP.");
            using var options = new SessionOptions();
            return new InferenceSession(encoderPath, options);
        }
    }

    private static SessionOptions BuildOpenVinoSessionOptions(OpenVINODevice device, string? precisionHint)
    {
        var options = new SessionOptions
        {
            // Known OpenVINO EP runtime incompatibilities are caught and handled
            // below. Keep ORT from printing scary error logs for the expected
            // first-chance failure before we switch to CPU.
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL,
        };

        // OpenVINO EP options: device_type controls hardware target.
        // precision hint: FP16 is the sweet spot for NPU; INT8 is set by the model itself.
        var ovOptions = new Dictionary<string, string>
        {
            ["device_type"] = device.ToOpenVINOString(),
        };
        if (!string.IsNullOrWhiteSpace(precisionHint))
        {
            ovOptions["precision"] = precisionHint;
        }

        // OpenVINO EP 1.21 supports cache_dir (compiled model cache); its
        // provider DLL does not recognise a performance_mode option.
        try
        {
            var cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Easydict",
                "openvino-cache");
            Directory.CreateDirectory(cacheDir);
            ovOptions["cache_dir"] = cacheDir;
        }
        catch
        {
        }

        try
        {
            options.AppendExecutionProvider("OpenVINO", ovOptions);
            Debug.WriteLine($"[NllbInferenceEngine] OpenVINO EP appended for encoder (device={device}).");
        }
        catch (Exception ex)
        {
            // OpenVINO EP unavailable on this build/host — fall back to CPU EP so we
            // still produce a translation, just slower. The settings page will reflect
            // the device drop via OpenVINOTranslationService telemetry.
            Debug.WriteLine($"[NllbInferenceEngine] OpenVINO EP unavailable ({ex.Message}); falling back to default EPs.");
        }

        return options;
    }

    private static SessionOptions BuildDecoderSessionOptions()
    {
        return new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            InterOpNumThreads = 1,
        };
    }

    internal static bool IsOpenVinoRuntimeFailure(Exception ex)
    {
        return ex.Message.Contains("OpenVINO-EP", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("OpenVINOExecutionProvider", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("openvino_ep", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsOpenVinoEncoderRuntimeDisabled(OpenVINODevice device)
    {
        lock (OpenVinoRuntimeFallbackLock)
        {
            return OpenVinoRuntimeDisabledDevices.Contains(device);
        }
    }

    internal static void RecordOpenVinoEncoderRuntimeFailure(OpenVINODevice device, Exception ex)
    {
        if (!IsOpenVinoRuntimeFailure(ex) || device == OpenVINODevice.CPU)
        {
            return;
        }

        lock (OpenVinoRuntimeFallbackLock)
        {
            OpenVinoRuntimeDisabledDevices.Add(device);
        }
    }

    internal static void ResetOpenVinoEncoderRuntimeFailuresForTests()
    {
        lock (OpenVinoRuntimeFallbackLock)
        {
            OpenVinoRuntimeDisabledDevices.Clear();
        }
    }

    private static string ResolveInputName(InferenceSession session, string expected)
    {
        if (session.InputMetadata.ContainsKey(expected))
        {
            return expected;
        }

        // Some Optimum exports prefix names. Fall back to the first input that
        // matches by suffix.
        var match = session.InputMetadata.Keys.FirstOrDefault(
            k => k.EndsWith(expected, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        throw new InvalidOperationException(
            $"Expected ONNX input '{expected}' not found. Session inputs: {string.Join(", ", session.InputMetadata.Keys)}.");
    }

    private static string ResolveOutputName(InferenceSession session, string expected)
    {
        if (session.OutputMetadata.ContainsKey(expected))
        {
            return expected;
        }

        var match = session.OutputMetadata.Keys.FirstOrDefault(
            k => k.EndsWith(expected, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        throw new InvalidOperationException(
            $"Expected ONNX output '{expected}' not found. Session outputs: {string.Join(", ", session.OutputMetadata.Keys)}.");
    }
}
