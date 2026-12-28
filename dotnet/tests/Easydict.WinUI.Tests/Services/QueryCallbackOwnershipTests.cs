using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public sealed class QueryCallbackOwnershipTests
{
    [Fact]
    public void CompletedQueryKeepsQueuedResultAndTerminalCallbacksCurrent()
    {
        var ownership = new QueryCallbackOwnership();
        using var query = new CancellationTokenSource();
        ownership.Begin(query);

        var queuedCallbacks = new Queue<Action>();
        var result = string.Empty;
        var terminalStatus = string.Empty;
        queuedCallbacks.Enqueue(() =>
        {
            if (ownership.IsCurrent(query)) result = "translated result";
        });
        queuedCallbacks.Enqueue(() =>
        {
            if (ownership.IsCurrent(query)) terminalStatus = "ready";
        });

        ownership.TryComplete(query).Should().BeTrue();
        ownership.CurrentForCancellation.Should().BeNull();
        while (queuedCallbacks.TryDequeue(out var callback)) callback();

        result.Should().Be("translated result");
        terminalStatus.Should().Be("ready");
    }

    [Fact]
    public void DelayedCallbacksFromSupersededQueryCannotReplaceCurrentResultsOrStatus()
    {
        var ownership = new QueryCallbackOwnership();
        using var queryA = new CancellationTokenSource();
        using var queryB = new CancellationTokenSource();
        ownership.Begin(queryA);

        var result = string.Empty;
        var terminalStatus = string.Empty;
        Action delayedAResult = () =>
        {
            if (ownership.IsCurrent(queryA)) result = "result A";
        };
        Action delayedATerminalStatus = () =>
        {
            if (ownership.IsCurrent(queryA)) terminalStatus = "A ready";
        };

        ownership.Begin(queryB).Should().BeSameAs(queryA);
        result = "result B";
        terminalStatus = "B ready";

        delayedAResult();
        delayedATerminalStatus();

        result.Should().Be("result B");
        terminalStatus.Should().Be("B ready");
        ownership.IsCurrent(queryB).Should().BeTrue();
    }
}
