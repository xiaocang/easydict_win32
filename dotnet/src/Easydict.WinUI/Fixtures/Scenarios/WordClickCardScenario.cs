using Easydict.TranslationService.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI.Xaml;

namespace Easydict.WinUI.Fixtures.Scenarios;

public sealed class WordClickCardScenario : IFixtureScenario
{
    private ServiceResultItem? _card;
    private ServiceQueryResult? _result;
    private AiRefinementDemoState? _refinement;
    private bool _canceledPressCleared;
    private bool _hoverSelectedAfterCancel;
    private readonly FakeTranslationFixtureProvider _provider = new();

    public FixtureScenarioDescriptor Descriptor { get; } = new(
        "card.word-click",
        "译文卡片 · 点词切换",
        "ServiceResultItem",
        ["word-click"],
        ["select-ideas", "select-growth", "clear-selection", "click-blank", "apply-candidate",
            "cancel-then-hover", "transfer-then-drag"]);

    public FrameworkElement BuildContent(FixtureContext context)
    {
        SettingsService.Instance.AiWordRefinementLabEnabled = true;
        SettingsService.Instance.AiContextLabEnabled = true;

        _refinement = new AiRefinementDemoState(
            FakeTranslationFixtureProvider.WordClickSource,
            supportsAiExtensions: true,
            contextFeatureEnabled: true,
            wordRefinementEnabled: true);

        _result = new ServiceQueryResult
        {
            ServiceId = "google",
            ServiceDisplayName = "Google Translate",
            IsGrammarCapable = true,
            Result = new TranslationResult
            {
                OriginalText = _provider.CreateWordClickResult().OriginalText,
                TranslatedText = _provider.CreateWordClickResult().TranslatedText,
                TargetLanguage = _provider.CreateWordClickResult().TargetLanguage,
                ServiceName = _provider.CreateWordClickResult().ServiceName
            },
            AiRefinementDemo = _refinement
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
        if (_refinement is null)
            return;
        if (presetName == "word-click")
            await _refinement.PrefetchCandidatesAsync();
    }

    public async Task InvokeActionAsync(string actionName, CancellationToken ct = default)
    {
        if (_refinement is null)
            return;

        switch (actionName)
        {
            case "select-ideas":
                if (_card is not null)
                    await _card.SelectDemoWordForFixtureAsync("ideas", ct);
                break;
            case "select-growth":
                if (_card is not null)
                    await _card.SelectDemoWordForFixtureAsync("growth", ct);
                break;
            case "clear-selection":
                _card?.ClickBlankForFixture();
                break;
            case "click-blank":
                _card?.ClickBlankForFixture();
                break;
            case "apply-candidate":
                if (_refinement.SelectedWordId is { } wordId &&
                    _refinement.SelectedCandidates.Count > 0)
                {
                    _refinement.ApplyCandidate(wordId, _refinement.SelectedCandidates[0]);
                }
                break;
            case "cancel-then-hover":
                if (_card is not null)
                {
                    // Press one word, cancel like a PointerCanceled with no release, then hover a
                    // different word: hover must still select, which requires the cancel to have
                    // dropped the anchor and drag state.
                    _card.BeginDemoWordPressForFixture(pointerId: 21, wordTextStart: 0);
                    _card.CancelDemoPointerGestureForFixture(pointerId: 21);
                    _canceledPressCleared = !_card.HasPendingDemoPress && _card.PendingDemoPointerId is null;
                    _hoverSelectedAfterCancel = _card.HoverDemoWordForFixture("growth");
                }
                break;
            case "transfer-then-drag":
                if (_card is not null)
                {
                    // A capture transfer is not a cancellation: the press and drag stay live.
                    _card.BeginDemoWordPressForFixture(pointerId: 22, wordTextStart: 0);
                    _card.DragDemoWordForFixture(pointerId: 22, deltaX: 40);
                    _card.TransferDemoPointerCaptureForFixture(pointerId: 22);
                }
                break;
        }
    }

    public IReadOnlyDictionary<string, object?> CaptureState()
    {
        return new Dictionary<string, object?>
        {
            ["selectedWordId"] = _refinement?.SelectedWordId,
            ["selectedWordText"] = _refinement?.SelectedWordText,
            ["hasSelectedWord"] = _refinement?.HasSelectedWord ?? false,
            ["candidateFlyoutIsOpen"] = _card?.CandidateFlyoutIsOpen,
            ["demoWordHighlightVisible"] = _card?.DemoWordHighlightVisible,
            ["isCandidatePrefetching"] = _refinement?.IsCandidatePrefetching ?? false,
            ["isSelectedWordLoading"] = _refinement?.IsSelectedWordLoading ?? false,
            ["hasPendingDemoPress"] = _card?.HasPendingDemoPress,
            ["demoSelectionDragActive"] = _card?.IsDemoSelectionDragActive,
            ["pendingDemoPointerId"] = _card?.PendingDemoPointerId,
            ["canceledPressCleared"] = _canceledPressCleared,
            ["hoverSelectedAfterCancel"] = _hoverSelectedAfterCancel,
            ["selectedCandidates"] = _refinement?.SelectedCandidates,
            ["translatedText"] = _result?.DisplayText,
            ["cardBackground"] = _card is null ? null : FixtureRegistry.BrushToHex(_card.Background)
        };
    }

    public void Dispose()
    {
        _card?.Cleanup();
        _refinement?.Dispose();
        _card = null;
        _result = null;
    }
}
