namespace Easydict.TranslationService.Models;

/// <summary>
/// Decides which refinement indicator the result card is allowed to show.
/// Background candidate prefetch is silent: it must never light the header progress ring, because the
/// user did not ask for it and nothing is blocking them. Only a user-triggered refinement (applying a
/// context revision, applying a word choice) shows the ring. The flyout's own "preparing" line is a
/// separate signal: it appears only after the user picked a word whose alternatives are not cached yet.
/// </summary>
public static class RefinementProgressPolicy
{
    /// <summary>Header progress ring. Background prefetch is deliberately excluded.</summary>
    public static bool ShowsHeaderProgress(bool isRefining) => isRefining;

    /// <summary>"Preparing word alternatives..." line inside the candidate flyout.</summary>
    public static bool ShowsCandidateStatus(bool hasSelectedWord, bool isSelectedWordLoading) =>
        hasSelectedWord && isSelectedWordLoading;
}
