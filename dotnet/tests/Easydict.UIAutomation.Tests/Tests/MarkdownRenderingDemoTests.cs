using System.Runtime.InteropServices;
using System.Drawing;
using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FluentAssertions;
using Xunit;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// Drives the real window with a fixed, credential-free sample: one Markdown + LaTeX result on a
/// normal service card, then the corner badge back to raw text and to the formatted view again.
/// The fixture is injected by the app's test-only diagnostics (EASYDICT_MARKDOWN_DIAGNOSTICS), so
/// no provider account or network call is involved. With the demo handshake set it is the clip
/// the ui-demo workflow records; without it the test only asserts.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class MarkdownRenderingDemoTests
{
    private const string ShowFormatted = "Show formatted";
    private const string ShowRaw = "Show raw text";
    private const string ResultCard = "ServiceResultItem_bing";

    [Fact]
    public void MarkdownAndLatex_RenderThenToggleBackToRaw()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var previousDiagnostics = Environment.GetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.MarkdownDemo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            // The other recorded demos use the Chinese UI; the two badge strings happen to be
            // untranslated, so the assertions below stay valid for this language too.
            UILanguage = "zh-CN",
            AppTheme = "Light",
            MarkdownResultRenderingEnabled = true,
            MainWindowEnabledServices = new[] { "bing" },
            EnableInternationalServices = true,
            QuickStartAutoShowPending = false,
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false,
            MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        Environment.SetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS", "1");
        var diagnosticsPath = Path.Combine(Path.GetTempPath(), "easydict-markdown-diag.log");
        try
        {
            File.Delete(diagnosticsPath);
        }
        catch
        {
        }

        using var launcher = new AppLauncher();
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            var window = launcher.GetMainWindow();
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
            window.SetForeground();

            var input = Wait(window, "InputTextBox");
            input.Focus();
            Retry.WhileFalse(() => input.Properties.HasKeyboardFocus.ValueOrDefault,
                TimeSpan.FromSeconds(5)).Result.Should().BeTrue();

            Retry.WhileFalse(() =>
            {
                var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                return card is not null && !card.IsOffscreen;
            }, TimeSpan.FromSeconds(15)).Success.Should().BeTrue(
                "the fixed-sample injection requires the Bing result card to exist");

            SignalRecordingReadyAndWait(launcher, window);

            UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.F9);
            var toggle = Retry.WhileNull(
                () => Attempt(() => window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownViewToggle"))),
                TimeSpan.FromSeconds(40),
                TimeSpan.FromMilliseconds(100)).Result;
            toggle.Should().NotBeNull(
                "the Markdown view toggle must be found after the fixed sample is injected. " +
                "Timeline:" + Environment.NewLine + ReadDiagnostics(diagnosticsPath));

            // Enabling the feature renders a Markdown result on its own; the badge is the way back.
            // Generous on purpose: a cold WebView2 environment on a CI runner can take a while
            // to initialise, and the product's own five-second budget now starts only after that.
            if (!WaitForBadge(window, ShowRaw, TimeSpan.FromSeconds(40)))
            {
                // The steps up to the failure are the whole point of the diagnostics: did the
                // WebView initialise, did the page report a height, and did something fall back?
                throw new InvalidOperationException(
                    "the formatted document did not take over. Timeline:" + Environment.NewLine +
                    ReadDiagnostics(diagnosticsPath));
            }
            ScreenshotHelper.CaptureWindow(window, "markdown-formatted");
            PauseForRecording(1400);

            // Every step re-locates the badge and the card: swapping the two views rebuilds parts
            // of the card, and a cached UIA element starts answering 0x80040201 once that happens.
            ToggleBadge(window, ShowFormatted, TimeSpan.FromSeconds(20));
            WaitForBadge(window, ShowFormatted, TimeSpan.FromSeconds(20))
                .Should().BeTrue("the badge must return the card to raw text");

            var rawText = Retry.WhileNull(
                () => ReadRawText(window),
                TimeSpan.FromSeconds(10)).Result;
            rawText.Should().Contain("870 GiB",
                "the raw view must show the fixed Markdown sample instead of another result");
            ScreenshotHelper.CaptureWindow(window, "markdown-raw");
            PauseForRecording(1400);

            var wordFixtureTrigger = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownWordFixtureTrigger")),
                TimeSpan.FromSeconds(5)).Result;
            wordFixtureTrigger.Should().NotBeNull("the fixed sample must expose a separate word fixture");
            if (wordFixtureTrigger is not null)
            {
                wordFixtureTrigger.Patterns.Invoke.Pattern.Invoke();
            }
            Retry.WhileFalse(() => Attempt(() =>
            {
                var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                var text = card?.FindFirstDescendant(cf => cf.ByAutomationId("AiRefinementDemoInteractiveTranslation"));
                var trigger = window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownWordFixtureTrigger"));
                return text is not null
                    && text.Properties.Name.ValueOrDefault?.Contains("安静的空间", StringComparison.Ordinal)
                    == true
                    && trigger is not null
                    && trigger.Properties.Name.ValueOrDefault?.Contains("received for bing", StringComparison.OrdinalIgnoreCase) == true;
            }) == true, TimeSpan.FromSeconds(10)).Success.Should().BeTrue(
                "the Markdown sample must remain until the raw assertion, then inject a separate word-sample state");

            var rawView = Retry.WhileNull(
                () => Attempt(() =>
                {
                    var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                    var interactive = card?.FindFirstDescendant(cf => cf.ByAutomationId("AiRefinementDemoInteractiveTranslation"));
                    return interactive is not null && !interactive.IsOffscreen ? interactive : null;
                }),
                TimeSpan.FromSeconds(10)).Result;
            rawView.Should().NotBeNull("raw text must expose the interactive rich-text layer");

            // Fixed-sample word selection and grammar handoff on the same Bing card.
            var interactiveText = Retry.WhileNull(
                () => Attempt(() => Wait(window, "AiRefinementDemoInteractiveTranslation")),
                TimeSpan.FromSeconds(10)).Result;
            interactiveText.Should().NotBeNull("raw Markdown text must expose its selectable demo word layer");
            if (interactiveText is not null)
            {
                var interactiveBounds = interactiveText.BoundingRectangle;
                Mouse.Click(new Point(
                    interactiveBounds.Left + 8,
                    interactiveBounds.Top + Math.Min(10, interactiveBounds.Height / 2)));
                var alternatives = Retry.WhileNull(() => FindAlternatives(launcher),
                    TimeSpan.FromSeconds(8)).Result;
                alternatives.Should().NotBeNull("selecting a word in raw text must open alternatives");
                var highlightActive = Retry.WhileFalse(
                    () =>
                    {
                        var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                        return ReadDemoWordHighlightRangeCount(card) == 1;
                    },
                    TimeSpan.FromSeconds(8)).Result;
                highlightActive.Should().BeTrue("selecting a raw demo word must expose an active highlight");
            }

            ToggleBadge(window, ShowRaw, TimeSpan.FromSeconds(30));
            WaitForBadge(window, ShowRaw, TimeSpan.FromSeconds(30))
                .Should().BeTrue("the formatted view must take over after the word handoff");
            var candidateClosure = Retry.WhileFalse(
                () =>
                {
                    var state = FindAlternativesState(launcher);
                    if (!state.LookupSucceeded)
                    {
                        return false;
                    }
                    Console.WriteLine($"Candidate flyout lookup status: lookup succeeded, visible={state.Visible}");
                    return !state.Visible;
                },
                TimeSpan.FromSeconds(8)).Success;
            candidateClosure.Should().BeTrue(
                "a successful UIA lookup must confirm that the candidate flyout is closed");

            var highlightCleared = Retry.WhileFalse(
                () =>
                {
                    var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                    return ReadDemoWordHighlightRangeCount(card) == 0;
                },
                TimeSpan.FromSeconds(8)).Result;
            highlightCleared.Should().BeTrue(
                "switching to formatted text must clear the raw-word highlight");

            ToggleBadge(window, ShowFormatted, TimeSpan.FromSeconds(20));
            WaitForBadge(window, ShowFormatted, TimeSpan.FromSeconds(20))
                .Should().BeTrue("the badge must return to raw text for a second word selection");
            var secondInteractiveText = Retry.WhileNull(
                () => Attempt(() => Wait(window, "AiRefinementDemoInteractiveTranslation")),
                TimeSpan.FromSeconds(10)).Result;
            secondInteractiveText.Should().NotBeNull("raw text must restore the selectable demo word layer");
            if (secondInteractiveText is not null)
            {
                var bounds = secondInteractiveText.BoundingRectangle;
                Mouse.Click(new Point(
                    bounds.Left + 8,
                    bounds.Top + Math.Min(10, bounds.Height / 2)));
                Retry.WhileNull(() => FindAlternatives(launcher),
                    TimeSpan.FromSeconds(8)).Result.Should().NotBeNull(
                    "the same word must open alternatives again after switching back to raw text");
            }

            ToggleBadge(window, ShowRaw, TimeSpan.FromSeconds(30));
            WaitForBadge(window, ShowRaw, TimeSpan.FromSeconds(30))
                .Should().BeTrue("formatted text must take over before the grammar handoff");

            window.SetForeground();
            input.Focus();
            Thread.Sleep(250);
            var grammarTrigger = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownGrammarDemoTrigger")),
                TimeSpan.FromSeconds(10)).Result;
            grammarTrigger.Should().NotBeNull("the fixed sample must expose a grammar-mode trigger");
            if (grammarTrigger is not null)
            {
                grammarTrigger.Patterns.Invoke.Pattern.Invoke();
            }
            Retry.WhileFalse(() =>
            {
                var trigger = Attempt(() => window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownGrammarDemoTrigger")));
                return trigger is not null
                    && trigger.Properties.Name.ValueOrDefault?.Contains("received for bing", StringComparison.OrdinalIgnoreCase) == true;
            }, TimeSpan.FromSeconds(5)).Success.Should().BeTrue(
                "the grammar fixture trigger must receive the same Bing service card");

            Retry.WhileFalse(() =>
            {
                var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                var corrected = card?.FindFirstDescendant(cf => cf.ByAutomationId("GrammarCorrectedText"));
                return corrected is not null
                    && corrected.Properties.Name.ValueOrDefault?.Contains("Disk cleanup report", StringComparison.OrdinalIgnoreCase) == true;
            }, TimeSpan.FromSeconds(10)).Success.Should().BeTrue(
                "the fixed corrected grammar text must appear before the stale-height probe");

            var lateSizeTrigger = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownGrammarLateSizeTrigger")),
                TimeSpan.FromSeconds(5)).Result;
            lateSizeTrigger.Should().NotBeNull("the fixed sample must expose the stale-size probe");
            if (lateSizeTrigger is not null)
            {
                lateSizeTrigger.Patterns.Invoke.Pattern.Invoke();
            }
            Retry.WhileFalse(() =>
            {
                var trigger = Attempt(() => window.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownGrammarLateSizeTrigger")));
                return trigger is not null
                    && trigger.Properties.Name.ValueOrDefault?.Contains("delivered and rejected", StringComparison.OrdinalIgnoreCase) == true;
            }, TimeSpan.FromSeconds(5)).Success.Should().BeTrue(
                "the captured pre-hide token must be delivered to the shared size handler and rejected");

            Retry.WhileFalse(() =>
            {
                var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
                var host = card?.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownWebViewHost"));
                var badge = card?.FindFirstDescendant(cf => cf.ByAutomationId("MarkdownViewToggle"));
                var grammar = card?.FindFirstDescendant(cf => cf.ByAutomationId("GrammarResultPanel"));
                var corrected = card?.FindFirstDescendant(cf => cf.ByAutomationId("GrammarCorrectedText"));
                var candidates = card is null
                    ? Array.Empty<AutomationElement>()
                    : Attempt(() => card.FindAllDescendants(
                        cf => cf.ByAutomationId("AiRefinementAlternatives")))
                      ?? Array.Empty<AutomationElement>();
                var hostHidden = host is null
                    || host.BoundingRectangle.Width <= 0
                    || host.BoundingRectangle.Height <= 0
                    || host.IsOffscreen;
                var badgeHidden = badge is null
                    || badge.BoundingRectangle.Width <= 0
                    || badge.BoundingRectangle.Height <= 0
                    || badge.IsOffscreen;
                var grammarVisible = grammar is not null
                    && grammar.BoundingRectangle.Width > 0
                    && grammar.BoundingRectangle.Height > 0
                    && !grammar.IsOffscreen;
                var correctedVisible = corrected is not null
                    && !corrected.IsOffscreen
                    && corrected.Properties.Name.ValueOrDefault?.Contains("Disk cleanup report", StringComparison.OrdinalIgnoreCase) == true;
                var alternativesHidden = !candidates.Any(element => !element.IsOffscreen);
                Console.WriteLine($"Grammar UIA card={card is not null} hostHidden={hostHidden} badgeHidden={badgeHidden} grammarVisible={grammarVisible} correctedVisible={correctedVisible} alternativesHidden={alternativesHidden}");
                // The corrected TextBlock is the observable result text. FlaUI may leave a
                // transient/cached StackPanel wrapper offscreen even after its child is live,
                // so use the live text plus hidden host and alternatives as the state gate.
                return hostHidden && badgeHidden && correctedVisible && alternativesHidden;
            }, TimeSpan.FromSeconds(10)).Success.Should().BeTrue(
                "grammar mode must hide Markdown and any word alternatives");

            Console.WriteLine("Markdown render timeline:" + Environment.NewLine + ReadDiagnostics(diagnosticsPath));
            FinishRecordingBeforeClosingApp();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings);
            Environment.SetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS", previousDiagnostics);
        }
    }

    private static string HelpText(AutomationElement element) =>
        element.Properties.HelpText.ValueOrDefault ?? string.Empty;

    private static int? ReadDemoWordHighlightRangeCount(AutomationElement? card)
    {
        if (card is null) return null;
        var text = HelpText(card);
        const string prefix = "Demo word highlight ranges=";
        if (!text.StartsWith(prefix, StringComparison.Ordinal)) return null;
        return int.TryParse(text[prefix.Length..], out var count) ? count : null;
    }

    /// <summary>
    /// The raw text of this fixture lives in the result card only. Locating it there (instead of
    /// walking every descendant of the window) keeps a rebuild of an unrelated element from
    /// aborting the read, and re-finding it each attempt survives the swap itself.
    /// </summary>
    private static string? ReadRawText(Window window) => Attempt(() =>
    {
        var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
        var matches = new List<string>();
        foreach (var automationId in new[] { "AiRefinementDemoInteractiveTranslation", "ResultText" })
        {
            var text = card?.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
            if (text is null) continue;
            var visible = text.BoundingRectangle.Width > 0
                && text.BoundingRectangle.Height > 0
                && !text.IsOffscreen;
            var value = text.Properties.Name.ValueOrDefault;
            matches.Add($"{automationId}:visible={visible}:text={value ?? "<null>"}");
            if (visible && value?.Contains("870 GiB", StringComparison.Ordinal) == true)
            {
                Console.WriteLine("Raw-text UIA match: " + matches[^1]);
                return value;
            }
        }
        Console.WriteLine("Raw-text UIA candidates: " + string.Join(" | ", matches));
        return null;
    });

    private static bool WaitForBadge(Window window, string expectedHelpText, TimeSpan timeout) =>
        Retry.WhileFalse(
            () => Attempt(() => HelpText(Wait(window, "MarkdownViewToggle")) == expectedHelpText) == true,
            timeout, TimeSpan.FromMilliseconds(100)).Success;

    private static void ToggleBadge(Window window, string expectedHelpText, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var invokeAttempted = false;
        while (DateTime.UtcNow < deadline)
        {
            var badge = Attempt(() => Wait(window, "MarkdownViewToggle"));
            if (badge is null)
            {
                Thread.Sleep(100);
                continue;
            }

            if (Attempt(() => HelpText(badge) == expectedHelpText) == true)
            {
                return;
            }

            if (invokeAttempted)
            {
                Thread.Sleep(100);
                continue;
            }

            var invokeProvider = Attempt(() => badge.Patterns.Invoke.Pattern);
            if (invokeProvider is null)
            {
                Thread.Sleep(100);
                continue;
            }

            try
            {
                invokeProvider.Invoke();
                invokeAttempted = true;
            }
            catch (COMException)
            {
                // The invoke may have crossed the view swap before it reported the exception.
                invokeAttempted = true;
            }
            catch (ElementNotAvailableException)
            {
                // The element may disappear exactly when the invoke reaches the view swap.
                invokeAttempted = true;
            }
            catch (InvalidOperationException)
            {
                // It may be a transient stale interface after the click was delivered.
                invokeAttempted = true;
            }

            if (invokeAttempted)
            {
                // A successful Invoke can leave the badge at the old help text while the formatted
                // view is still initializing. Do not invoke again in that window: wait for the
                // target state, at most for this call's existing timeout.
                Thread.Sleep(500);
                continue;
            }

            // An exception is ambiguous. Let the UIA element settle before deciding whether to
            // retry, so a delivered click is not followed immediately by a second click.
            Thread.Sleep(100);
        }

        throw new InvalidOperationException(
            $"the Markdown view toggle did not reach help text '{expectedHelpText}' within {timeout.TotalSeconds:0} seconds.");
    }

    /// <summary>
    /// A control that is being replaced under UIA answers with a transient HRESULT rather than
    /// simply disappearing; treat that as "not there yet" and let the caller retry.
    /// </summary>
    private static T? Attempt<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (COMException)
        {
            return default;
        }
        catch (ElementNotAvailableException)
        {
            return default;
        }
        catch (InvalidOperationException)
        {
            return default;
        }
        catch (TimeoutException)
        {
            return default;
        }
    }

    private static string ReadDiagnostics(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : "<no diagnostics file>";
        }
        catch (Exception ex)
        {
            return $"<diagnostics unreadable: {ex.Message}>";
        }
    }

    private static AutomationElement Wait(Window window, string id) => Retry.WhileNull(
        () => Attempt(() => window.FindFirstDescendant(cf => cf.ByAutomationId(id))),
        TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100)).Result
        ?? throw new InvalidOperationException($"Element '{id}' was not found.");

    private static (bool LookupSucceeded, bool Visible) FindAlternativesState(AppLauncher launcher)
    {
        try
        {
            var elements = launcher.Automation.GetDesktop()
                .FindAllDescendants(cf => cf.ByAutomationId("AiRefinementAlternatives")
                    .And(cf.ByProcessId(launcher.Application.ProcessId)));
            return (true, elements.Any(element => !element.IsOffscreen));
        }
        catch (COMException)
        {
            return (false, false);
        }
        catch (ElementNotAvailableException)
        {
            return (false, false);
        }
    }

    private static AutomationElement? FindAlternatives(AppLauncher launcher)
    {
        var state = FindAlternativesState(launcher);
        if (!state.LookupSucceeded) return null;
        return launcher.Automation.GetDesktop()
            .FindAllDescendants(cf => cf.ByAutomationId("AiRefinementAlternatives")
                .And(cf.ByProcessId(launcher.Application.ProcessId)))
            .FirstOrDefault(element => !element.IsOffscreen);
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
        Retry.WhileFalse(() => File.Exists(Path.Combine(handshakeDirectory, "continue")),
            TimeSpan.FromSeconds(90), TimeSpan.FromMilliseconds(100), throwOnTimeout: true)
            .Success.Should().BeTrue();
    }

    private static void FinishRecordingBeforeClosingApp()
    {
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        File.WriteAllText(Path.Combine(handshakeDirectory, "finished"), DateTime.UtcNow.ToString("O"));
        Retry.WhileFalse(() => File.Exists(Path.Combine(handshakeDirectory, "capture-stopped")),
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true)
            .Success.Should().BeTrue();
    }
}
