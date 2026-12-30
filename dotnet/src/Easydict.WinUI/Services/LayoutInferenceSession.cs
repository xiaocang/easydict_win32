using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace Easydict.WinUI.Services;

internal static class LayoutInferenceSession
{
    public static InferenceSession Open(string modelPath)
    {
        var environment = OrtEnv.Instance();
        var providers = environment.GetAvailableProviders();
        foreach (var provider in new[] { "DmlExecutionProvider", "OpenVINOExecutionProvider" })
        {
            if (!providers.Contains(provider)) continue;
            try
            {
                using var options = CreateOptions();
                if (provider == "DmlExecutionProvider")
                {
                    options.EnableMemoryPattern = false;
                    options.AppendExecutionProvider_DML(0);
                }
                else
                {
                    options.AppendExecutionProvider("OpenVINO", new Dictionary<string, string> { ["device_type"] = "AUTO" });
                }

                return new InferenceSession(modelPath, options);
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
            {
                Debug.WriteLine($"[Layout] {provider} could not load {Path.GetFileName(modelPath)}: {ex.Message}");
            }
        }

        using var cpu = CreateOptions();
        var model = new FileInfo(modelPath);
        var optimized = $"{modelPath}.{environment.GetVersionString()}.{model.Length}.{model.LastWriteTimeUtc.Ticks}.optimized";
        var temporary = $"{optimized}.{Guid.NewGuid():N}.onnx";
        try
        {
            if (File.Exists(optimized))
            {
                try { return new InferenceSession(optimized, cpu); }
                catch (OnnxRuntimeException ex) { Debug.WriteLine($"[Layout] Ignoring stale graph: {ex.Message}"); }
            }

            // Basic graph rewrites are hardware independent. Publish only after ORT finishes writing.
            cpu.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC;
            cpu.OptimizedModelFilePath = temporary;
            var session = new InferenceSession(modelPath, cpu);
            try { File.Move(temporary, optimized, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[Layout] Could not retain optimized graph: {ex.Message}");
            }
            return session;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[Layout] Loading original model without writing the graph: {ex.Message}");
            using var fallback = CreateOptions();
            return new InferenceSession(modelPath, fallback);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[Layout] Could not remove temporary graph: {ex.Message}");
            }
        }
    }

    private static SessionOptions CreateOptions() => new()
    {
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        InterOpNumThreads = 1,
        IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
    };
}
