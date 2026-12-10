using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests;

/// <summary>
/// Covers what happens when two rendering attempts overlap in time. The initialise call is
/// awaited, so a newer request can start and an older one can fail while it is suspended;
/// the fake surface makes that ordering deterministic.
/// </summary>
[Trait("Category", "WinUI")]
public sealed class MarkdownRenderPipelineTests
{
    private static MarkdownRenderPalette Palette() =>
        new("#FFFFFF", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#0000001F", "#FFFFFF", 13, false);

    [Fact]
    public async Task InitFailureOfASupersededRequestDoesNotHideOrCancelTheNewerOne()
    {
        var pipeline = new MarkdownRenderPipeline();
        var surface = new FakeSurface();

        var first = pipeline.ShowAsync(1, "A", Palette(), surface);
        var second = pipeline.ShowAsync(2, "B", Palette(), surface);
        surface.Calls.Should().Equal("prepare", "prepare");

        surface.Prepares[0].SetException(new InvalidOperationException("A failed"));
        (await first).Result.Should().Be(MarkdownShowResult.Superseded);

        // B is untouched: still the current request, never abandoned.
        pipeline.Tracker.IsCurrent(2).Should().BeTrue();
        surface.Calls.Should().NotContain("abandon");

        surface.Prepares[1].SetResult(true);
        (await second).Result.Should().Be(MarkdownShowResult.Shown);
        surface.Calls.Should().Equal("prepare", "prepare", "background:#FFFFFF", "begin-load", "navigate");
    }

    [Fact]
    public async Task RequestThatFinishesInitialisingAfterBeingReplacedChangesNothing()
    {
        var pipeline = new MarkdownRenderPipeline();
        var surface = new FakeSurface();

        var first = pipeline.ShowAsync(1, "A", Palette(), surface);
        var second = pipeline.ShowAsync(2, "B", Palette(), surface);

        surface.Prepares[0].SetResult(true);
        (await first).Result.Should().Be(MarkdownShowResult.Superseded);

        surface.Calls.Should().NotContain(call => call.StartsWith("background", StringComparison.Ordinal)
                                                  || call == "begin-load"
                                                  || call.StartsWith("navigate", StringComparison.Ordinal));

        surface.Prepares[1].SetResult(true);
        (await second).Result.Should().Be(MarkdownShowResult.Shown);
        surface.Calls.Should().Equal("prepare", "prepare", "background:#FFFFFF", "begin-load", "navigate");
    }

    [Fact]
    public async Task InitFailureOfTheCurrentRequestAbandonsItAndReportsTheError()
    {
        var pipeline = new MarkdownRenderPipeline();
        var surface = new FakeSurface();

        var only = pipeline.ShowAsync(9, "A", Palette(), surface);
        surface.Prepares[0].SetException(new InvalidOperationException("boom"));

        var outcome = await only;
        outcome.Result.Should().Be(MarkdownShowResult.Failed);
        outcome.Error.Should().Be("boom");
        surface.Calls.Should().Equal("prepare", "abandon");
        pipeline.Tracker.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task RequestThatFinishesInitialisingAfterTheHostWasDisposedChangesNothing()
    {
        var pipeline = new MarkdownRenderPipeline();
        var surface = new FakeSurface();

        var only = pipeline.ShowAsync(3, "A", Palette(), surface);
        pipeline.Dispose();

        surface.Prepares[0].SetResult(true);
        (await only).Result.Should().Be(MarkdownShowResult.Superseded);
        surface.Calls.Should().Equal("prepare");
    }

    [Fact]
    public async Task PreparedCallbackRunsAfterInitialisationAndOnlyForTheCurrentRequest()
    {
        var pipeline = new MarkdownRenderPipeline();
        var surface = new FakeSurface();
        var firstPrepared = 0;
        var secondPrepared = 0;

        var first = pipeline.ShowAsync(1, "A", Palette(), surface, () => firstPrepared++);
        var second = pipeline.ShowAsync(2, "B", Palette(), surface, () => secondPrepared++);

        // While the WebView is still initialising the card must not arm its height timeout.
        firstPrepared.Should().Be(0);
        secondPrepared.Should().Be(0);

        surface.Prepares[0].SetResult(true);
        (await first).Result.Should().Be(MarkdownShowResult.Superseded);
        firstPrepared.Should().Be(0, "a replaced request must not start a timer for a new document");

        surface.Prepares[1].SetResult(true);
        (await second).Result.Should().Be(MarkdownShowResult.Shown);
        secondPrepared.Should().Be(1);
    }

    private sealed class FakeSurface : IMarkdownRenderSurface
    {
        public List<string> Calls { get; } = new();

        public List<TaskCompletionSource<bool>> Prepares { get; } = new();

        public Task<bool> PrepareAsync()
        {
            Calls.Add("prepare");
            var prepare = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Prepares.Add(prepare);
            return prepare.Task;
        }

        public void ApplyBackground(string? colour) => Calls.Add($"background:{colour}");

        public void BeginLoad() => Calls.Add("begin-load");

        public void Navigate(string html) => Calls.Add("navigate");

        public void Abandon() => Calls.Add("abandon");
    }
}

