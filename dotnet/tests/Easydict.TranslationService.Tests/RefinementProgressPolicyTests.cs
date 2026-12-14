using Easydict.TranslationService.Models;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests;

public sealed class RefinementProgressPolicyTests
{
    [Fact]
    public void BackgroundPrefetch_DoesNotLightTheHeaderRing()
    {
        // Candidate prefetch runs on its own after a translation; the user did not ask for it.
        RefinementProgressPolicy.ShowsHeaderProgress(isRefining: false).Should().BeFalse();
    }

    [Fact]
    public void UserTriggeredRefinement_LightsTheHeaderRing()
    {
        RefinementProgressPolicy.ShowsHeaderProgress(isRefining: true).Should().BeTrue();
    }

    [Fact]
    public void CandidateFlyoutStatus_RequiresASelectedWordThatIsStillLoading()
    {
        RefinementProgressPolicy.ShowsCandidateStatus(hasSelectedWord: true, isSelectedWordLoading: true).Should().BeTrue();
        RefinementProgressPolicy.ShowsCandidateStatus(hasSelectedWord: true, isSelectedWordLoading: false).Should().BeFalse();
        RefinementProgressPolicy.ShowsCandidateStatus(hasSelectedWord: false, isSelectedWordLoading: true).Should().BeFalse();
        RefinementProgressPolicy.ShowsCandidateStatus(hasSelectedWord: false, isSelectedWordLoading: false).Should().BeFalse();
    }

    [Fact]
    public async Task PrefetchingCandidates_MarksPrefetchingButNeverRefining()
    {
        using var state = new AiRefinementDemoState(
            "A quiet workspace helps ideas grow.",
            supportsAiExtensions: true,
            contextFeatureEnabled: true,
            wordRefinementEnabled: true);

        state.IsCandidatePrefetching.Should().BeFalse();
        state.IsRefining.Should().BeFalse();

        await state.PrefetchCandidatesAsync();

        state.IsCandidatePrefetching.Should().BeFalse("prefetch must clear its own flag when it finishes");
        state.IsRefining.Should().BeFalse("prefetch is background work and must not report as a user-triggered refinement");
        RefinementProgressPolicy.ShowsHeaderProgress(state.IsRefining).Should().BeFalse();
    }

    [Fact]
    public async Task SelectingAWord_AwaitsTheUserAndShowsTheFlyoutStatusInsteadOfTheHeaderRing()
    {
        using var state = new AiRefinementDemoState(
            "A quiet workspace helps ideas grow.",
            supportsAiExtensions: true,
            contextFeatureEnabled: true,
            wordRefinementEnabled: true);

        await state.PrefetchCandidatesAsync();
        // "growth" is deliberately absent from the prefetched cache, so selecting it must load on demand.
        await state.SelectWordAsync("growth");

        state.IsRefining.Should().BeFalse("choosing a word is not a refinement in progress");
        RefinementProgressPolicy.ShowsHeaderProgress(state.IsRefining).Should().BeFalse();
        state.HasSelectedWord.Should().BeTrue();

        state.DismissSelectedWord();
        RefinementProgressPolicy.ShowsCandidateStatus(state.HasSelectedWord, state.IsSelectedWordLoading).Should().BeFalse();
    }
}
