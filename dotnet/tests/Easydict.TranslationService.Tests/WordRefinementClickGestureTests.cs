using Easydict.TranslationService.Models;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests;

public sealed class WordRefinementClickGestureTests
{
    [Fact]
    public void Release_ActivatesPressedWordOnce()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "word", 10, 10);
        gesture.Release(1, "word", 11, 10).Should().Be("word");
        gesture.Release(1, "word", 11, 10).Should().BeNull();
    }

    [Fact]
    public void DraggingBackToStart_DoesNotActivateAWord()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "word", 10, 10);
        gesture.Move(1, 20, 10);
        gesture.Release(1, "word", 10, 10).Should().BeNull();
    }

    [Fact]
    public void CancelledPointer_DoesNotActivateAWord()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "word", 10, 10);
        gesture.Cancel();
        gesture.Release(1, "word", 10, 10).Should().BeNull();
    }

    [Fact]
    public void ReleasingOverAnotherWord_DoesNotActivateAWord()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "first", 10, 10);
        gesture.Release(1, "second", 10, 10).Should().BeNull();
    }

    [Fact]
    public void AnotherPointer_CannotConsumeThePendingClick()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "word", 10, 10);
        gesture.Release(2, "word", 10, 10).Should().BeNull();
        gesture.Release(1, "word", 10, 10).Should().Be("word");
    }

    /// <summary>
    /// The threshold is 4 DIP because that is the Windows drag threshold (SM_CXDRAG/SM_CYDRAG). The
    /// comparison is squared distance with <c>&gt;= 16</c>, so exactly 4 DIP already counts as a drag and
    /// only movement below it still activates a word. This pins the current behaviour; the Owner decided
    /// the threshold stays as it is, so treat this test as the record of that decision, not as a bug.
    /// Asserted in DIP, never in physical pixels: on a 125% display 4 DIP is 5 physical pixels, so a
    /// pixel-based assertion would give different answers on different machines.
    /// </summary>
    [Fact]
    public void JustBelowTheDragThreshold_StillActivatesAWord()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "word", 10, 10);
        gesture.Release(1, "word", 13.9, 10).Should().Be("word", "below 4 DIP of movement is a click");
    }

    [Fact]
    public void ExactlyTheDragThreshold_DoesNotActivateAWord()
    {
        var gesture = new WordRefinementClickGesture();
        gesture.Press(1, "word", 10, 10);
        gesture.Release(1, "word", 14, 10).Should().BeNull(
            "exactly 4 DIP already counts as a drag, which matches the Windows drag threshold");
    }
}
