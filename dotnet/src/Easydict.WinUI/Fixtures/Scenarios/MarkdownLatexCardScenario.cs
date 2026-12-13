using Easydict.TranslationService.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI.Xaml;

namespace Easydict.WinUI.Fixtures.Scenarios;

public sealed class MarkdownLatexCardScenario : IFixtureScenario
{
    private ServiceResultItem? _card;
    private ServiceQueryResult? _result;
    private readonly FakeTranslationFixtureProvider _provider = new();

    public FixtureScenarioDescriptor Descriptor { get; } = new(
        "card.markdown-latex",
        "译文卡片 · Markdown 与 LaTeX",
        "ServiceResultItem",
        ["default-math", "long-codeblock", "timeout-fallback"],
        ["toggle-raw", "switch-to-grammar", "font-scale-1.4"]);

    public FrameworkElement BuildContent(FixtureContext context)
    {
        SettingsService.Instance.MarkdownResultRenderingEnabled = true;

        _result = new ServiceQueryResult
        {
            ServiceId = "bing",
            ServiceDisplayName = "Bing",
            IsGrammarCapable = true,
            Result = new TranslationResult
            {
                OriginalText = "Markdown + LaTeX fixture",
                TranslatedText = _provider.CreateMarkdownResult().TranslatedText,
                TargetLanguage = _provider.CreateMarkdownResult().TargetLanguage,
                ServiceName = _provider.CreateMarkdownResult().ServiceName
            }
        };
        _result.MarkQueried();

        _card = new ServiceResultItem
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ServiceResult = _result
        };
        _card.ApplyAppearance(AppearanceService.CurrentSnapshot());
        return _card;
    }

    public async Task ApplyPresetAsync(string presetName, CancellationToken ct = default)
    {
        if (_result is null)
            return;

        if (presetName == "timeout-fallback")
        {
            _card?.BeginMarkdownFixtureTimeoutFallback();
        }
        else
        {
            _card?.EndMarkdownFixtureTimeoutFallback();
        }

        _result.Result = _provider.CreateMarkdownResult(presetName);
        if (presetName == "timeout-fallback")
        {
            await _card!.ApplyMarkdownFixtureTimeoutFallbackAsync(ct);
        }
        else
        {
            await _card!.WaitForMarkdownReadyAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    public Task InvokeActionAsync(string actionName, CancellationToken ct = default)
    {
        if (_result is null)
            return Task.CompletedTask;

        switch (actionName)
        {
            case "toggle-raw":
                _card?.EndMarkdownFixtureTimeoutFallback();
                SettingsService.Instance.MarkdownResultRenderingEnabled =
                    !SettingsService.Instance.MarkdownResultRenderingEnabled;
                if (!SettingsService.Instance.MarkdownResultRenderingEnabled)
                    _card?.ToggleMarkdownRawForFixture();
                else
                    _card?.RefreshThemeChrome();
                break;
            case "switch-to-grammar":
                _card?.EndMarkdownFixtureTimeoutFallback();
                _result.CurrentMode = QueryMode.GrammarCorrection;
                _result.GrammarResult = new GrammarCorrectionResult
                {
                    OriginalText = "This have a small mistake.",
                    CorrectedText = "This has a small mistake.",
                    ServiceName = "Fixture grammar",
                    TimingMs = 5
                };
                break;
            case "font-scale-1.4":
                var settings = SettingsService.Instance;
                settings.ResultFontScale = 1.4;
                _card?.ApplyAppearance(AppearanceService.CurrentSnapshot());
                break;
        }
        return Task.CompletedTask;
    }

    public async Task WaitForTerminalStateAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_card is not null)
            await _card.WaitForMarkdownFallbackAsync(timeout, ct);
    }

    /// <summary>
    /// True while the timeout preset's sizing suppression still governs the current document, which
    /// is the only case where the export has to wait for that document's own fallback. An action that
    /// ends the suppression (toggle-raw) invalidates the request, so its outcome is the terminal state.
    /// </summary>
    public bool RequiresFallbackWait => _card?.MarkdownFixtureSizingSuppressed == true;

    public async Task WaitForReadyStateAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_card is not null)
            await _card.WaitForMarkdownReadyAsync(timeout, ct);
    }

    public async Task WaitForActionTerminalStateAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_card is null)
                throw new TimeoutException("The Markdown fixture card is unavailable.");

            if (_card.RawTextVisible && !_card.MarkdownViewVisible)
            {
                // Raw text can be visible for two different reasons: the document genuinely fell
                // back, or an action simply hid it while the raw text had never been replaced.
                // While sizing suppression is still in force the request is still pending, so only
                // the fallback token proves the wait is over.
                if (!_card.MarkdownFixtureSizingSuppressed || _card.MarkdownFixtureFallbackReached)
                    return;
            }
            if (_card.MarkdownViewVisible && _card.MarkdownHasUsableHeight)
                return;

            await Task.Delay(50, ct);
        }

        throw new TimeoutException("The Markdown fixture action did not reach its target state.");
    }

    public IReadOnlyDictionary<string, object?> CaptureState()
    {
        return new Dictionary<string, object?>
        {
            ["actualTheme"] = _card?.ActualTheme.ToString(),
            ["markdownEnabled"] = SettingsService.Instance.MarkdownResultRenderingEnabled,
            ["currentMode"] = _result?.CurrentMode.ToString(),
            ["displayText"] = _result?.DisplayText,
            ["markdownViewVisible"] = _card?.MarkdownViewVisible,
            ["rawTextVisible"] = _card?.RawTextVisible,
            ["badgeVisible"] = _card?.MarkdownToggleBadgeVisible,
            ["sizingSuppressed"] = _card?.MarkdownFixtureSizingSuppressed,
            ["fallbackReached"] = _card?.MarkdownFixtureFallbackReached,
            ["cardBackground"] = _card is null ? null : FixtureRegistry.BrushToHex(_card.Background)
        };
    }

    public void Dispose()
    {
        _card?.EndMarkdownFixtureTimeoutFallback();
        _card?.Cleanup();
        _card = null;
        _result = null;
    }
}
