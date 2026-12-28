using Easydict.WinUI.Services;
using Easydict.WinUI.Services.ScreenCapture;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "WinUI")]
[Collection("ScreenCapture")]
public class ScreenCaptureServiceTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TrackCaptureLifecycleAsync_TracksCompletionAndExceptions()
    {
        using var gate = new ManualResetEventSlim(false);
        var captureTask = ScreenCaptureService.TrackCaptureLifecycleAsync(async () =>
        {
            await Task.Run(() => gate.Wait(TestTimeout));
            return 42;
        });

        try
        {
            ScreenCaptureService.IsCaptureInProgress.Should().BeTrue();
            gate.Set();
            (await captureTask.WaitAsync(TestTimeout)).Should().Be(42);
            ScreenCaptureService.IsCaptureInProgress.Should().BeFalse();

            var failure = new InvalidOperationException("Injected native snipping failure");
            var exception = await Record.ExceptionAsync(
                () => ScreenCaptureService.TrackCaptureLifecycleAsync<int>(
                    () => Task.FromException<int>(failure)));

            exception.Should().BeSameAs(failure);
            ScreenCaptureService.IsCaptureInProgress.Should().BeFalse();
        }
        finally
        {
            gate.Set();
            await captureTask.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public void NativeSnippingSession_ReturnToOriginalAppRejectsItsLaterUnrelatedBitmap()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveForegroundProcess(processId: 42, isSnippingProcess: false);

        tracker.IsClosed.Should().BeTrue("returning to the original foreground app means the snipping UI was dismissed");
        tracker.ShouldCancelForClipboardChange(sequenceChangedSinceLastObservation: true, ownerProcessId: 42)
            .Should().BeTrue("the original app is not the screenshot clipboard owner");
    }

    [Fact]
    public void NativeSnippingSession_ReturnToAnotherAppRejectsItsLaterUnrelatedBitmap()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveForegroundProcess(processId: 202, isSnippingProcess: false);

        tracker.IsClosed.Should().BeTrue("leaving the snipping process ends the native capture session");
        tracker.ShouldCancelForClipboardChange(sequenceChangedSinceLastObservation: true, ownerProcessId: 202)
            .Should().BeTrue("another foreground app must not be registered as a screenshot writer");
    }

    [Fact]
    public void NativeSnippingSession_AcceptsSlightlyDelayedBitmapFromSnippingOwner()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveForegroundProcess(processId: 202, isSnippingProcess: false);

        tracker.ShouldCancelForClipboardChange(sequenceChangedSinceLastObservation: true, ownerProcessId: 101)
            .Should().BeFalse("the snipping process can publish its screenshot just after the UI closes");
        tracker.IsSnippingClipboardOwner(processId: 101).Should().BeTrue();
    }

    [Fact]
    public void NativeSnippingSession_ContinuesAfterForeignClipboardWriteBeforeCloseUntilSnippingBitmapArrives()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveClipboardSequence(10).Should().BeFalse("the initial sequence establishes the baseline");
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveClipboardOwner(processId: 202, isSnippingProcess: false);

        var sequenceChanged = tracker.ObserveClipboardSequence(11);
        tracker.ShouldCancelForClipboardChange(sequenceChanged, ownerProcessId: 202)
            .Should().BeFalse("an external sequence observed while the snipping UI is open is not a post-close write");

        tracker.ObserveForegroundProcess(processId: 202, isSnippingProcess: false);
        sequenceChanged = tracker.ObserveClipboardSequence(11);
        tracker.ShouldCancelForClipboardChange(sequenceChanged, ownerProcessId: 202)
            .Should().BeFalse("the same external sequence at closure must not end the delayed screenshot wait");

        tracker.ObserveClipboardOwner(processId: 101, isSnippingProcess: true);
        sequenceChanged = tracker.ObserveClipboardSequence(12);
        tracker.ShouldCancelForClipboardChange(sequenceChanged, ownerProcessId: 101)
            .Should().BeFalse("the native snipping process can publish a later clipboard sequence");
        tracker.CanAcceptBitmap(ownerProcessId: 101, sequenceBeforeRead: 12, sequenceAfterRead: 12)
            .Should().BeTrue();

        sequenceChanged = tracker.ObserveClipboardSequence(13);
        tracker.ShouldCancelForClipboardChange(sequenceChanged, ownerProcessId: 202)
            .Should().BeTrue("a new unrelated write after closure still cancels the wait");
    }

    [Fact]
    public void NativeSnippingSession_AcceptsSystemProxyOnlyForSequenceObservedDuringSnippingForeground()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveClipboardSequence(10).Should().BeFalse();
        tracker.CanAcceptBitmap(ownerProcessId: 202, sequenceBeforeRead: 10, sequenceAfterRead: 10, isSystemClipboardProxy: true)
            .Should().BeFalse("a system host must not be trusted without a capture session");

        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveClipboardSequence(11, isSnippingForeground: true).Should().BeTrue();
        tracker.CanAcceptBitmap(ownerProcessId: 202, sequenceBeforeRead: 11, sequenceAfterRead: 11, isSystemClipboardProxy: true)
            .Should().BeTrue("the brokered clipboard update was observed while this session's snipping UI was foreground");
        tracker.CanAcceptBitmap(ownerProcessId: 202, sequenceBeforeRead: 11, sequenceAfterRead: 12, isSystemClipboardProxy: true)
            .Should().BeFalse("the clipboard must remain stable during decoding");

        tracker.ObserveForegroundProcess(processId: 303, isSnippingProcess: false);
        tracker.ObserveClipboardSequence(11, isSnippingForeground: false)
            .Should().BeFalse("a no-change poll consumes the immediate-close allowance");
        var unrelatedSequenceChanged = tracker.ObserveClipboardSequence(12, isSnippingForeground: false);
        tracker.ShouldCancelForClipboardChange(unrelatedSequenceChanged, ownerProcessId: 202, isSystemClipboardProxy: true)
            .Should().BeTrue("a later system-host write after the snipping UI closes is unrelated");
        tracker.CanAcceptBitmap(ownerProcessId: 202, sequenceBeforeRead: 12, sequenceAfterRead: 12, isSystemClipboardProxy: true)
            .Should().BeFalse();
    }

    [Fact]
    public void NativeSnippingSession_AcceptsProxyWriteObservedInSamePollAsSnippingClose()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveClipboardSequence(10).Should().BeFalse();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);

        tracker.ObserveForegroundProcess(processId: 202, isSnippingProcess: false);
        var sequenceChanged = tracker.ObserveClipboardSequence(11, isSnippingForeground: false);

        tracker.ShouldCancelForClipboardChange(
                sequenceChanged,
                ownerProcessId: 202,
                isSystemClipboardProxy: true)
            .Should().BeFalse("a proxy write observed in the close poll can still be the screenshot");
        tracker.CanAcceptBitmap(
                ownerProcessId: 202,
                sequenceBeforeRead: 11,
                sequenceAfterRead: 11,
                isSystemClipboardProxy: true)
            .Should().BeTrue();

        tracker.ObserveClipboardSequence(12, isSnippingForeground: false).Should().BeTrue();
        tracker.CanAcceptBitmap(
                ownerProcessId: 202,
                sequenceBeforeRead: 12,
                sequenceAfterRead: 12,
                isSystemClipboardProxy: true)
            .Should().BeFalse("only the sequence from the immediate close observation is eligible");
    }

    [Fact]
    public void NativeSnippingSession_RejectsProxyBitmapReplacedAfterSessionSequenceSample()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveClipboardSequence(10).Should().BeFalse();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveClipboardSequence(11, isSnippingForeground: true).Should().BeTrue();

        tracker.CanAcceptBitmap(
                ownerProcessId: 202,
                sequenceBeforeRead: 11,
                sequenceAfterRead: 11,
                isSystemClipboardProxy: true)
            .Should().BeTrue("the sequence sampled during the snipping session is eligible");
        tracker.CanAcceptBitmap(
                ownerProcessId: 202,
                sequenceBeforeRead: 12,
                sequenceAfterRead: 12,
                isSystemClipboardProxy: true)
            .Should().BeFalse("a proxy cannot replace the eligible image between the session sample and owner read");
    }

    [Fact]
    public void NativeSnippingSession_RejectsOtherAppBitmapWhileSessionIsOpen()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveClipboardOwner(processId: 202, isSnippingProcess: false);

        tracker.IsClosed.Should().BeFalse("the snipping overlay is still active");
        tracker.CanAcceptBitmap(ownerProcessId: 202, sequenceBeforeRead: 10, sequenceAfterRead: 10)
            .Should().BeFalse("only a recognized native snipping process may provide the screenshot");
    }

    [Fact]
    public void NativeSnippingSession_RejectsBitmapWhenClipboardChangesDuringRead()
    {
        var tracker = new NativeSnippingSessionTracker();
        tracker.ObserveForegroundProcess(processId: 101, isSnippingProcess: true);
        tracker.ObserveClipboardOwner(processId: 101, isSnippingProcess: true);

        tracker.CanAcceptBitmap(ownerProcessId: 101, sequenceBeforeRead: 10, sequenceAfterRead: 11)
            .Should().BeFalse("an external clipboard write replaced the screenshot during decoding");
        tracker.CanAcceptBitmap(ownerProcessId: 101, sequenceBeforeRead: 11, sequenceAfterRead: 11)
            .Should().BeTrue("an unchanged sequence binds the bitmap to its observed snipping owner");
    }

    [Fact]
    public void CancelCurrentCapture_DoesNotThrow_WhenIdle()
    {
        var service = new ScreenCaptureService();

        var single = Record.Exception(() => service.CancelCurrentCapture());
        var consequent = Record.Exception(() => service.CancelCurrentCapture());

        single.Should().BeNull();
        consequent.Should().BeNull();
    }

    [Fact]
    public async Task CaptureRegionAsync_ThrowsOnPreCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var service = new ScreenCaptureService();
        var exception = await Record.ExceptionAsync(
            async () => await service.CaptureRegionAsync(cts.Token));

        exception.Should()
            .BeAssignableTo<OperationCanceledException>(
                "WaitAsync must propagate cancellation before semaphore entry");
        ScreenCaptureService.IsCaptureInProgress.Should().BeFalse();
    }

    [Fact]
    public async Task CaptureRegionAsync_PreWindowCancellation_ClosesBeforeReturning()
    {
        using var gate = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var probe = new ScreenCaptureLifecycleProbe { BeforeCaptureGate = gate };
        var service = new ScreenCaptureService(() => new ScreenCaptureWindow(probe));
        var captureTask = service.CaptureRegionAsync(cts.Token);

        try
        {
            await probe.ThreadStarted.Task.WaitAsync(TestTimeout);
            ScreenCaptureService.IsCaptureInProgress.Should().BeTrue();

            cts.Cancel();
            gate.Set();

            var result = await captureTask.WaitAsync(TestTimeout);
            result.Should().BeNull();
            probe.Closed.Task.IsCompleted.Should().BeTrue(
                "capture completion must follow STA cleanup");
            ScreenCaptureService.IsCaptureInProgress.Should().BeFalse();
        }
        finally
        {
            cts.Cancel();
            gate.Set();
            await captureTask.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task CancelCurrentCapture_TerminatesReadyWindow()
    {
        var probe = new ScreenCaptureLifecycleProbe();
        var service = new ScreenCaptureService(() => new ScreenCaptureWindow(probe));
        var captureTask = service.CaptureRegionAsync();

        try
        {
            await probe.Ready.Task.WaitAsync(TestTimeout);
            ScreenCaptureService.IsCaptureInProgress.Should().BeTrue();

            service.CancelCurrentCapture();

            var result = await captureTask.WaitAsync(TestTimeout);
            result.Should().BeNull(
                "CancelCurrentCapture posts WM_USER_CANCEL to the ready capture window");
            await probe.Closed.Task.WaitAsync(TestTimeout);
            ScreenCaptureService.IsCaptureInProgress.Should().BeFalse();
        }
        finally
        {
            service.CancelCurrentCapture();
            await captureTask.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task CaptureRegionAsync_TokenCancellationReleasesSemaphore()
    {
        var probes = new Queue<ScreenCaptureLifecycleProbe>([
            new ScreenCaptureLifecycleProbe(),
            new ScreenCaptureLifecycleProbe()
        ]);
        var service = new ScreenCaptureService(
            () => new ScreenCaptureWindow(probes.Dequeue()));

        foreach (var probe in probes.ToArray())
        {
            using var cts = new CancellationTokenSource();
            var captureTask = service.CaptureRegionAsync(cts.Token);

            try
            {
                await probe.Ready.Task.WaitAsync(TestTimeout);
                ScreenCaptureService.IsCaptureInProgress.Should().BeTrue();

                cts.Cancel();

                var result = await captureTask.WaitAsync(TestTimeout);
                result.Should().BeNull();
                await probe.Closed.Task.WaitAsync(TestTimeout);
                ScreenCaptureService.IsCaptureInProgress.Should().BeFalse();
            }
            finally
            {
                cts.Cancel();
                service.CancelCurrentCapture();
                await captureTask.WaitAsync(TestTimeout);
            }
        }
    }
    [Fact]
    public async Task CaptureAsync_WndProcFailure_CompletesOnlyAfterCleanup()
    {
        using var cleanupGate = new ManualResetEventSlim(false);
        var failure = new InvalidOperationException("Injected WndProc failure");
        var probe = new ScreenCaptureLifecycleProbe { BeforeCleanupGate = cleanupGate };
        using var window = new ScreenCaptureWindow(probe);
        var captureTask = window.CaptureAsync();

        try
        {
            await probe.Ready.Task.WaitAsync(TestTimeout);
            probe.FailNextWndProc(failure);
            window.Cancel();

            await probe.CleanupStarted.Task.WaitAsync(TestTimeout);
            captureTask.IsCompleted.Should().BeFalse(
                "WndProc failures must not escape before capture resources are released");

            cleanupGate.Set();

            var exception = await Record.ExceptionAsync(
                async () => await captureTask.WaitAsync(TestTimeout));
            exception.Should().BeSameAs(failure);
            probe.Closed.Task.IsCompleted.Should().BeTrue();
        }
        finally
        {
            cleanupGate.Set();
            window.Cancel();
            _ = await Record.ExceptionAsync(
                async () => await captureTask.WaitAsync(TestTimeout));
        }
    }

}

[CollectionDefinition("ScreenCapture", DisableParallelization = true)]
public sealed class ScreenCaptureTestCollection
{
}
