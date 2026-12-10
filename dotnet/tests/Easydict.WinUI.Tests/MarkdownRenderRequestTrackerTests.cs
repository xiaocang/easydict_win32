using FluentAssertions;
using Xunit;
using Easydict.WinUI.Services;

namespace Easydict.WinUI.Tests;

/// <summary>
/// Covers the ordering rules that decide whether an asynchronously reported height may
/// still affect the card. These are deterministic: no WebView, no dispatcher.
/// </summary>
[Trait("Category", "WinUI")]
public sealed class MarkdownRenderRequestTrackerTests
{
    private const double Max = 1_000_000;

    [Fact]
    public void AcceptsSizeForTheCurrentRequest()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);

        tracker.TryAcceptSize(7, 120, Max).Should().BeTrue();
    }

    [Fact]
    public void RejectsReplyAfterHidingSoALateMessageCannotReshowTheWebView()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);
        tracker.Invalidate();

        tracker.TryAcceptSize(7, 120, Max).Should().BeFalse();
        tracker.IsCurrent(7).Should().BeFalse();
    }

    [Fact]
    public void GrammarModeInvalidatesARequestWhoseFormattedViewWasAlreadyShown()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);
        tracker.TryAcceptSize(7, 120, Max).Should().BeTrue();

        tracker.Invalidate();

        tracker.TryAcceptSize(7, 121, Max).Should().BeFalse();
        tracker.IsCurrent(7).Should().BeFalse();
    }

    [Fact]
    public void GrammarModeInvalidatesARequestStillWaitingForItsFirstHeight()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);

        tracker.Invalidate();

        tracker.TryAcceptSize(7, 120, Max).Should().BeFalse();
        tracker.IsCurrent(7).Should().BeFalse();
    }

    [Fact]
    public void RejectsReplyFromASupersededDocument()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);
        tracker.Begin(8);

        tracker.TryAcceptSize(7, 120, Max).Should().BeFalse();
        tracker.TryAcceptSize(8, 120, Max).Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1_000_001)]
    public void RejectsUnusableHeights(double height)
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);

        tracker.TryAcceptSize(7, height, Max).Should().BeFalse();
    }

    [Fact]
    public void RevealReactivatesTheSameDocument()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Begin(7);
        tracker.Invalidate();

        tracker.Reactivate();

        tracker.TryAcceptSize(7, 120, Max).Should().BeTrue();
    }

    [Fact]
    public void ReactivateWithoutAPriorRequestStaysInactive()
    {
        var tracker = new MarkdownRenderRequestTracker();
        tracker.Reactivate();

        tracker.TryAcceptSize(0, 120, Max).Should().BeFalse();
    }
}
