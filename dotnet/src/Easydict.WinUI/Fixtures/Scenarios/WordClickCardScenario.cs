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
    private bool _otherCancelKeptClick;
    private bool _transferKeptDrag;
    private bool _transferDragFinished;
    private bool _transferKeptPress;
    private int _transferSelectionLength;
    private bool _transferKeptSelection;
    private bool _capturedReleaseHandled;
    private bool _capturedReleaseSelected;
    private bool _buttonPressIgnored;
    private readonly FakeTranslationFixtureProvider _provider = new();

    public FixtureScenarioDescriptor Descriptor { get; } = new(
        "card.word-click",
        "译文卡片 · 点词切换",
        "ServiceResultItem",
        ["word-click"],
        ["select-ideas", "select-growth", "clear-selection", "click-blank", "apply-candidate",
            "cancel-then-hover", "other-cancel", "transfer-then-drag", "captured-release", "button-press"]);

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

        // Pointer actions resolve a word from its character rect. Without --preset nothing has
        // otherwise forced the layout, so wait for real rects before driving the gesture.
        if (_card is not null && IsPointerAction(actionName))
        {
            if (!await _card.WaitForDemoWordLayoutAsync(TimeSpan.FromSeconds(5), ct))
                throw new TimeoutException("The word card did not lay out its text before the pointer action.");
        }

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
                    _card.BeginDemoWordPressForFixture(pointerId: 21, wordTextStart: WordStart("space"));
                    _card.CancelDemoPointerGestureForFixture(pointerId: 21);
                    _canceledPressCleared = !_card.HasPendingDemoPress && _card.PendingDemoPointerId is null;
                    _hoverSelectedAfterCancel = _card.HoverDemoWordForFixture("growth");
                }
                break;
            case "other-cancel":
                if (_card is not null)
                {
                    // Press a word with pointer A, then cancel pointer B. B may not consume A's
                    // pending click, so releasing A must still select the pressed word.
                    _card.BeginDemoWordPressForFixture(pointerId: 21, wordTextStart: WordStart("ideas"));
                    _card.CancelDemoPointerGestureForFixture(pointerId: 99);
                    _card.ReleaseDemoPointerForFixture(pointerId: 21, wordId: "ideas");
                    _otherCancelKeptClick = _refinement.SelectedWordId is "ideas";
                }
                break;
            case "transfer-then-drag":
                if (_card is not null)
                {
                    // Press a word, transfer capture through the real capture-lost handler, then
                    // cross the drag threshold and release: a capture transfer is not a
                    // cancellation, so the press survives it and the drag still arms afterwards.
                    _card.BeginDemoWordPressForFixture(pointerId: 22, wordTextStart: WordStart("ideas"));
                    _card.TransferDemoPointerCaptureForFixture(pointerId: 22);
                    _transferKeptPress = _card.HasPendingDemoPress;
                    _card.DragDemoWordForFixture(pointerId: 22, deltaX: 40);
                    _transferKeptDrag = _card.IsDemoSelectionDragActive;
                    // Release over a different word so the committed range spans real text; a release
                    // back on the press character would collapse the selection to zero.
                    _transferSelectionLength = _card.ReleaseDemoDragAtWordEndForFixture(pointerId: 22, wordId: "growth");
                    _transferDragFinished = !_card.IsDemoSelectionDragActive && !_card.HasPendingDemoPress;
                    _transferKeptSelection = _transferSelectionLength > 0
                        && _card.CandidateFlyoutIsOpen == false
                        && _refinement.SelectedWordId is null;
                }
                break;
            case "captured-release":
                if (_card is not null)
                {
                    // Capture fell back to the scroll viewer, so the release is routed there and the
                    // text handler never runs. The outer handler must still finish the press and
                    // select the pressed word, or the gesture would hang with its anchor set.
                    _card.BeginDemoWordPressForFixture(pointerId: 23, wordTextStart: WordStart("ideas"));
                    _capturedReleaseHandled = _card.ReleaseCapturedPointerOverWordForFixture(pointerId: 23, wordId: "ideas");
                    _capturedReleaseSelected = _refinement.SelectedWordId is "ideas";
                }
                break;
            case "button-press":
                if (_card is not null)
                {
                    // A press on a card button must not start a blank-area gesture: the button keeps
                    // its own pointer, so the card stays free of a pending press and capture.
                    _buttonPressIgnored = _card.PressHeaderCopyButtonForFixture()
                        && !_card.HasPendingDemoPress
                        && _card.PendingDemoPointerId is null
                        && !_card.IsDemoSelectionDragActive;
                }
                break;
        }
    }

    public IReadOnlyDictionary<string, object?> CaptureState()
    {
        return new Dictionary<string, object?>
        {
            ["actualTheme"] = _card?.ActualTheme.ToString(),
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
            ["otherCancelKeptClick"] = _otherCancelKeptClick,
            ["transferKeptDrag"] = _transferKeptDrag,
            ["transferDragFinished"] = _transferDragFinished,
            ["transferKeptPress"] = _transferKeptPress,
            ["transferSelectionLength"] = _transferSelectionLength,
            ["transferKeptSelection"] = _transferKeptSelection,
            ["capturedReleaseHandled"] = _capturedReleaseHandled,
            ["capturedReleaseSelected"] = _capturedReleaseSelected,
            ["buttonPressIgnored"] = _buttonPressIgnored,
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

    /// <summary>
    /// Lets the host wait for the same condition the pointer actions require before it starts a
    /// preset, so a run that launches a pointer action without --preset still presses a laid-out word.
    /// </summary>
    public Task<bool> WaitForActionReadyAsync(CancellationToken ct = default) =>
        _card is null
            ? Task.FromResult(true)
            : _card.WaitForDemoWordLayoutAsync(TimeSpan.FromSeconds(5), ct);

    /// <summary>
    /// The actions that press, move or release a pointer and therefore need the word text laid out.
    /// </summary>
    private static bool IsPointerAction(string actionName) => actionName is
        "cancel-then-hover" or "other-cancel" or "transfer-then-drag" or "captured-release";

    /// <summary>
    /// Text offset at which the given word starts inside the rendered paragraph. The pointer seam
    /// resolves a word from a character rect, so it needs the word's own start rather than a
    /// hand-counted constant that drifts when the fixture text changes.
    /// </summary>
    private int WordStart(string wordId)
    {
        var start = 0;
        foreach (var word in _refinement?.Words ?? [])
        {
            if (string.Equals(word.Id, wordId, StringComparison.Ordinal)) return start;
            start += word.Text.Length;
        }
        throw new InvalidOperationException($"The fixture text has no word '{wordId}'.");
    }
}

