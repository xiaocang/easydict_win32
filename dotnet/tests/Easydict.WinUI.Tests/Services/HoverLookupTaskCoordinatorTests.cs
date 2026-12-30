using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public class HoverLookupTaskCoordinatorTests
{
    [Fact]
    public async Task UiAnimationCancellation_CancelsAndWaitsForTranslationBeforeReturning()
    {
        using var cancellation = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeRequests = 0;
        var request = RunRequestAsync(cancellation.Token);
        await requestStarted.Task;

        var act = () => HoverLookupTaskCoordinator.AwaitAfterUiReadyAsync(
            request,
            () => Task.FromCanceled(new CancellationToken(canceled: true)),
            cancellation);

        await act.Should().ThrowAsync<OperationCanceledException>();
        requestStarted.Task.IsCompletedSuccessfully.Should().BeTrue();
        requestFinished.Task.IsCompletedSuccessfully.Should().BeTrue();
        activeRequests.Should().Be(0);

        async Task<string> RunRequestAsync(CancellationToken token)
        {
            Interlocked.Increment(ref activeRequests);
            requestStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                return "unexpected";
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
                requestFinished.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task DispatcherRejection_CancelsAndWaitsForTranslationBeforeReturning()
    {
        using var cancellation = new CancellationTokenSource();
        var requestFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = RunRequestAsync(cancellation.Token);

        var act = () => HoverLookupTaskCoordinator.AwaitAfterUiReadyAsync(
            request,
            () => Task.FromException(new InvalidOperationException("Dispatcher rejected enqueue.")),
            cancellation);

        await act.Should().ThrowAsync<InvalidOperationException>();
        requestFinished.Task.IsCompletedSuccessfully.Should().BeTrue();

        async Task<string> RunRequestAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                return "unexpected";
            }
            finally
            {
                requestFinished.TrySetResult();
            }
        }
    }
}
