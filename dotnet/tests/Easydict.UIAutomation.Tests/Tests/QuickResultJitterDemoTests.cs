using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Easydict.Testing;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;
using static Easydict.UIAutomation.Tests.Tests.SavedItemsVisualTests;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// Demonstrates the user-visible contract of keeping the results favorite button in the layout:
/// with both AI refinement switches on, a slow streaming translation must not change the results
/// title row height or move the results scroll top while the result is loading. Before the fix the
/// favorite button was Collapsed during loading, which shrank the Auto title row and shifted the
/// whole result card by ~8px. The recording handshake is the same one the ui-demo workflow uses.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class QuickResultJitterDemoTests
{
    // Long enough to stream for several seconds so the loading phase is actually observable.
    private const string SourceText =
        "The quick brown fox jumps over the lazy dog while the card grows line by line during loading.";

    private readonly ITestOutputHelper _output;

    public QuickResultJitterDemoTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void QuickResult_BothAiSwitchesOn_LoadingKeepsTitleRowAndScrollTopStable()
    {
        var previousSettingsDir = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.JitterDemo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        using var server = new SlowStreamingOllamaServer();
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "zh-CN",
            AppTheme = "Light",
            HasUserConfiguredServices = true,
            MainWindowEnabledServices = new[] { "ollama" },
            OllamaEndpoint = server.Endpoint,
            OllamaModel = "fake",
            OllamaPromptStyle = "Standard",
            OllamaCustomPrompt = string.Empty,
            EnableInternationalServices = false,
            AiContextLabEnabled = true,
            AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);

        try
        {
            using var dpi = new PerMonitorDpiScope();
            using var launcher = new AppLauncher();
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            var window = launcher.GetMainWindow();
            Resize(window, 1100);

            var input = Wait(window, "InputTextBox");
            input.Focus();
            Retry.WhileFalse(() => input.Properties.HasKeyboardFocus.ValueOrDefault, TimeSpan.FromSeconds(5)).Result
                .Should().BeTrue();

            // Recording starts here: the page is ready and settled.
            SignalRecordingReadyAndWait(launcher, window);
            PauseForRecording(600);

            input.Patterns.Value.Pattern.SetValue(SourceText);
            PauseForRecording(300);
            Invoke(Wait(window, "MainTranslateButton"));

            var titleHeights = new List<int>();
            var itemHeights = new List<int>();
            // Each mid-stream poll: how much text had streamed, where the scroll top was, and
            // whether the favorite button still occupied the title row. The item height only
            // steps up at line wraps, so text length is the continuous loading-phase signal.
            var samples = new List<(int TextLength, int ScrollTop, bool FavoritePresent)>();

            for (var step = 0; step < 400; step++)
            {
                var title = Find(window, "ResultsTitleText");
                var scroll = Find(window, "QuickResultsScrollViewer");
                var item = Find(window, "ServiceResultItem_ollama");
                var favorite = Find(window, "CurrentQueryFavoriteButton");
                var resultText = Find(window, "ResultText");

                if (title is not null)
                {
                    titleHeights.Add(title.BoundingRectangle.Height);
                }

                if (item is not null)
                {
                    itemHeights.Add(item.BoundingRectangle.Height);

                    var streamedTextLength = (resultText?.Name ?? string.Empty).Length;
                    if (streamedTextLength > 0 && scroll is not null)
                    {
                        samples.Add((streamedTextLength, scroll.BoundingRectangle.Top, favorite is not null));
                    }
                }

                Thread.Sleep(50);
            }

            itemHeights.Should().NotBeEmpty("the ollama result item must appear while recording");
            itemHeights.Max().Should().BeGreaterThan(itemHeights.Min() + 10,
                "the streaming text must visibly grow");

            // A poll is mid-stream when it saw some text but not the final text yet. Requiring
            // several such polls stops the stability checks below from becoming single-point.
            var finalTextLength = samples.Count > 0 ? samples.Max(sample => sample.TextLength) : 0;
            var loadingSamples = samples.Where(sample => sample.TextLength < finalTextLength).ToList();
            var loadingScrollTops = loadingSamples.Select(sample => sample.ScrollTop).ToList();
            var favoritePresentWhileLoading = loadingSamples.Count(sample => sample.FavoritePresent);
            var favoriteMissingWhileLoading = loadingSamples.Count(sample => !sample.FavoritePresent);

            titleHeights.Should().NotBeEmpty();
            (titleHeights.Max() - titleHeights.Min()).Should().BeLessThanOrEqualTo(2,
                "the results title row must keep a constant height for the whole session; " +
                "a Collapsed favorite button used to shrink it by about 8px while loading");

            favoriteMissingWhileLoading.Should().Be(0,
                "the favorite button must stay in the layout while the result is loading");

            loadingSamples.Count.Should().BeGreaterThanOrEqualTo(5,
                "the loading phase must be sampled at least five times; a single sample would make " +
                "the stability checks below a one-point observation");
            (loadingScrollTops.Max() - loadingScrollTops.Min()).Should().BeLessThanOrEqualTo(2,
                "the results scroll top must not jitter while the result loads");

            TractEvidenceObservation.WriteMeasurements(_output, "quick_result.jitter.summary",
                new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["title_height_min"] = titleHeights.Min(),
                    ["title_height_max"] = titleHeights.Max(),
                    ["scroll_top_min"] = loadingScrollTops.Min(),
                    ["scroll_top_max"] = loadingScrollTops.Max(),
                    ["item_height_min"] = itemHeights.Min(),
                    ["item_height_max"] = itemHeights.Max(),
                    ["loading_samples"] = loadingSamples.Count,
                    ["favorite_present_while_loading_samples"] = favoritePresentWhileLoading,
                    ["favorite_missing_while_loading_samples"] = favoriteMissingWhileLoading,
                });

            PauseForRecording(400);
            FinishRecordingBeforeClosingApp();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettingsDir);
        }
    }

    private static void PauseForRecording(int milliseconds)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR")))
        {
            Thread.Sleep(milliseconds);
        }
    }

    private static void SignalRecordingReadyAndWait(AppLauncher app, Window window)
    {
        window.SetForeground();
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        using var process = System.Diagnostics.Process.GetProcessById(app.Application.ProcessId);
        Directory.CreateDirectory(handshakeDirectory);
        File.WriteAllText(Path.Combine(handshakeDirectory, "ready.json"), JsonSerializer.Serialize(new
        {
            pid = app.Application.ProcessId,
            hwnd = window.Properties.NativeWindowHandle.Value.ToInt64(),
            exePath = process.MainModule!.FileName,
            windowTitle = window.Title
        }));

        var continueFile = Path.Combine(handshakeDirectory, "continue");
        Retry.WhileFalse(() => File.Exists(continueFile), TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(100))
            .Result.Should().BeTrue("the recorder must start capturing before the scenario drives the app");
    }

    private static void FinishRecordingBeforeClosingApp()
    {
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        File.WriteAllText(Path.Combine(handshakeDirectory, "finished"), "done");
        var stopped = Path.Combine(handshakeDirectory, "capture-stopped");
        Retry.WhileFalse(() => File.Exists(stopped), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100))
            .Result.Should().BeTrue("the recorder must stop the capture before the app closes");
    }

    /// <summary>
    /// A tiny OpenAI-compatible streaming endpoint so the demo is deterministic and offline.
    /// Mirrors the /api/tags probe and text/event-stream chunking the app's Ollama provider expects.
    /// </summary>
    private sealed class SlowStreamingOllamaServer : IDisposable
    {
        private const string Reply =
            "这是用于观察布局抖动的长翻译结果。加载动画运行期间，卡片会逐字增长，随后切换到可点词的富文本显示。" +
            "这一段故意拉长，让流式加载持续数秒，好让 CI 在加载阶段稳定采到多帧而不是只采到一帧。" +
            "只有当采样次数足够多，标题行高度和滚动区上沿的稳定性断言才不是单点检查。";

        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Thread _thread;

        public SlowStreamingOllamaServer()
        {
            var port = ReserveLoopbackPort();
            Endpoint = $"http://127.0.0.1:{port}/v1/chat/completions";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _thread = new Thread(() => AcceptLoop(_cts.Token)) { IsBackground = true };
            _thread.Start();
        }

        public string Endpoint { get; }

        private static int ReserveLoopbackPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private void AcceptLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (HttpListenerException)
                {
                    return;
                }

                _ = Task.Run(() => Handle(context, token), token);
            }
        }

        private static void Handle(HttpListenerContext context, CancellationToken token)
        {
            try
            {
                var request = context.Request;
                var response = context.Response;
                if (request.HttpMethod == "GET")
                {
                    var body = Encoding.UTF8.GetBytes("{\"models\":[{\"name\":\"fake\",\"model\":\"fake\"}]}");
                    response.ContentType = "application/json; charset=utf-8";
                    response.ContentLength64 = body.Length;
                    response.OutputStream.Write(body);
                    response.Close();
                    return;
                }

                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var payload = reader.ReadToEnd();
                var streaming = payload.Contains("\"stream\":true", StringComparison.Ordinal)
                                || payload.Contains("\"stream\": true", StringComparison.Ordinal);

                if (!streaming)
                {
                    var json = JsonSerializer.Serialize(new
                    {
                        choices = new[]
                        {
                            new { message = new { role = "assistant", content = Reply }, finish_reason = "stop" }
                        },
                        usage = new { prompt_tokens = 1, completion_tokens = 1 }
                    });
                    var body = Encoding.UTF8.GetBytes(json);
                    response.ContentType = "application/json; charset=utf-8";
                    response.ContentLength64 = body.Length;
                    response.OutputStream.Write(body);
                    response.Close();
                    return;
                }

                response.StatusCode = 200;
                response.ContentType = "text/event-stream; charset=utf-8";
                response.SendChunked = true;
                var stream = response.OutputStream;
                for (var i = 0; i < Reply.Length; i += 3)
                {
                    if (token.IsCancellationRequested) break;
                    var chunk = Reply.Substring(i, Math.Min(3, Reply.Length - i));
                    var frame = JsonSerializer.Serialize(new
                    {
                        choices = new[]
                        {
                            new { index = 0, delta = new { content = chunk }, finish_reason = (string?)null }
                        }
                    });
                    var data = Encoding.UTF8.GetBytes($"data: {frame}\n\n");
                    stream.Write(data);
                    stream.Flush();
                    Thread.Sleep(120);
                }

                var done = Encoding.UTF8.GetBytes("data: [DONE]\n\n");
                stream.Write(done);
                stream.Flush();
                response.Close();
            }
            catch
            {
                try { context.Response.Abort(); } catch { /* client already gone */ }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
            _cts.Dispose();
        }
    }
}
