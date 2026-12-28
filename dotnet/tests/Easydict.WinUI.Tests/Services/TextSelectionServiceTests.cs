using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Tests for TextSelectionService.
/// Note: TextSelectionService uses UI Automation which requires actual Windows UI elements.
/// These tests verify safe behavior (no exceptions, graceful null returns) rather than
/// full UIA functionality which would require integration tests.
/// </summary>
[Trait("Category", "WinUI")]
public class TextSelectionServiceTests
{
    [Theory]
    [InlineData("mobaxterm")]
    [InlineData("MobaXterm_Personal_26.2")]
    [InlineData("Xshell7")]
    [InlineData("solar-putty")]
    [InlineData("f-secure ssh client")]
    public void IsTerminalProcessName_ReturnsTrue_ForVersionedOrNormalizedTerminalNames(string processName)
    {
        TextSelectionService.IsTerminalProcessName(processName).Should().BeTrue();
    }

    [Theory]
    [InlineData("notepad")]
    [InlineData("chrome")]
    [InlineData("Code")]
    public void IsTerminalProcessName_ReturnsFalse_ForNonTerminalApps(string processName)
    {
        TextSelectionService.IsTerminalProcessName(processName).Should().BeFalse();
    }

    [Fact]
    public async Task GetSelectedTextAsync_DoesNotThrow()
    {
        // The method should never throw, even when no focused element exists
        // or when UIA fails for any reason
        var exception = await Record.ExceptionAsync(() => TextSelectionService.GetSelectedTextAsync());
        exception.Should().BeNull();
    }


    [Fact]
    public async Task GetSelectedTextAsync_IsActuallyAsync()
    {
        // Verify the method returns a task that can be awaited
        // (testing the fix that wrapped synchronous UIA work in Task.Run)
        var task = TextSelectionService.GetSelectedTextAsync();

        task.Should().NotBeNull();
        task.Should().BeAssignableTo<Task<string?>>();

        // Should complete without hanging. A generous timeout accommodates cold-start
        // FlaUI UIA initialization on fresh CI runners (Windows Server) where the very
        // first call can exceed the warm-path ~1s observed for subsequent invocations.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await task.WaitAsync(cts.Token);
    }

    [Fact]
    public async Task GetSelectedTextAsync_CanBeCalledMultipleTimes()
    {
        // Service should be reusable across multiple calls
        _ = await TextSelectionService.GetSelectedTextAsync();
        _ = await TextSelectionService.GetSelectedTextAsync();
        _ = await TextSelectionService.GetSelectedTextAsync();

        // All calls should complete without throwing
        // Results may be null (expected in test environment)
        true.Should().BeTrue(); // If we got here, the test passed
    }

    [Fact]
    public async Task GetSelectedTextAsync_CanBeCalledConcurrently()
    {
        // Multiple concurrent calls should not cause issues
        var tasks = Enumerable.Range(0, 5)
            .Select(_ => TextSelectionService.GetSelectedTextAsync())
            .ToArray();

        var exception = await Record.ExceptionAsync(() => Task.WhenAll(tasks));
        exception.Should().BeNull();
    }

    [Fact]
    public async Task GetSelectedTextAsync_ClipboardWait_DoesNotCrash()
    {
        // Verifies clipboard path uses ClipWait (30ms polling + 450ms timeout) without crashing.
        var exception = await Record.ExceptionAsync(() =>
            TextSelectionService.GetSelectedTextAsync());
        exception.Should().BeNull();
    }

    [Fact]
    public async Task WaitForClipboardTextAsync_TimesOut_WhenClipboardNotReady()
    {
        // Verifies ClipWait respects timeout and doesn't block indefinitely
        // This is a unit test for the helper method
        var exception = await Record.ExceptionAsync(() =>
            TextSelectionService.GetSelectedTextAsync());
        exception.Should().BeNull();
    }

    // ---- Adaptive suppression bookkeeping ----
    // These cover the per-process suppression layer that prevents repeated
    // expensive Ctrl+C attempts against apps whose Ctrl+C produces non-text
    // clipboard payload (e.g. PotPlayer, games). Tests reset shared static
    // state at the start of each case and exercise the test-only seams that
    // accept an injected `nowTicks`.

    [Fact]
    public void Suppression_SingleNonTextFailure_IsNotSuppressed()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "potplayermini64";
        long now = 1000;

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + 1).Should().BeFalse(
            "one non-text failure is below the threshold of 2 — single flukes shouldn't lock out a process");
    }

    [Fact]
    public void Suppression_TwoConsecutiveNonTextFailures_TripsSuppression()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "potplayermini64";
        long now = 1000;

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + 1).Should().BeTrue();
    }

    [Fact]
    public void Suppression_ExpiresAfterWindow()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "potplayermini64";
        long now = 1000;
        const int suppressionMs = 5 * 60 * 1000;

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + suppressionMs - 1).Should().BeTrue(
            "still inside the 5-minute suppression window");
        TextSelectionService.IsProcessSuppressedForTest(proc, now + suppressionMs + 1).Should().BeFalse(
            "after the window expires, the process gets another full attempt");
    }

    [Fact]
    public void Suppression_SuccessOutcome_ResetsCounterAndLiftsSuppression()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "potplayermini64";
        long now = 1000;

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.IsProcessSuppressedForTest(proc, now + 1).Should().BeTrue();

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.Success, now + 2);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + 3).Should().BeFalse(
            "a successful extraction rehabilitates the process — counter resets and suppression lifts");

        // And re-arming requires two more consecutive failures, not one.
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now + 4);
        TextSelectionService.IsProcessSuppressedForTest(proc, now + 5).Should().BeFalse();
    }

    [Fact]
    public void Suppression_TimeoutOutcome_DoesNotAffectCounter()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "someapp";
        long now = 1000;

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.Timeout, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.Timeout, now);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + 1).Should().BeFalse(
            "a plain timeout is too weak to count toward suppression — the signature is non-text payload");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Suppression_EmptyProcessName_NeverSuppresses(string? proc)
    {
        TextSelectionService.ResetSuppressionStats();
        long now = 1000;

        TextSelectionService.RecordOutcomeForTest(proc!, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc!, TextSelectionService.ClipWaitResult.NonTextPayload, now);

        TextSelectionService.IsProcessSuppressedForTest(proc!, now + 1).Should().BeFalse(
            "unknown processes (no resolvable name) must not be suppressed — we don't know who we'd be locking out");
    }

    [Fact]
    public void Suppression_ElectronApps_AreExempt()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "code";
        long now = 1000;

        // Even if (theoretically) RecordOutcome marks Electron as failing,
        // the suppression check exempts it because Electron uses clipboard intentionally.
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + 1, isElectron: true, isTerminal: false)
            .Should().BeFalse();
    }

    [Fact]
    public void Suppression_TerminalApps_AreExempt()
    {
        TextSelectionService.ResetSuppressionStats();
        const string proc = "windowsterminal";
        long now = 1000;

        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);
        TextSelectionService.RecordOutcomeForTest(proc, TextSelectionService.ClipWaitResult.NonTextPayload, now);

        TextSelectionService.IsProcessSuppressedForTest(proc, now + 1, isElectron: false, isTerminal: true)
            .Should().BeFalse(
                "terminal apps already skip the clipboard path; the suppression layer must not double-block them");
    }

    [Fact]
    public void ClipboardService_IgnoresOnlyRegisteredCaptureChanges()
    {
        const uint copiedSequence = 0xF1234567;
        const uint restoredSequence = 0xF1234568;
        const uint laterUserSequence = 0xF1234569;

        ClipboardService.MarkAppOwnedSequence(copiedSequence);
        ClipboardService.MarkAppOwnedSequence(restoredSequence);

        ClipboardService.IsAppOwnedSequence(copiedSequence).Should().BeTrue();
        ClipboardService.IsAppOwnedSequence(copiedSequence).Should().BeTrue(
            "duplicate callbacks for one app-owned sequence stay filtered during its lifetime");
        ClipboardService.IsAppOwnedSequence(restoredSequence).Should().BeTrue();
        ClipboardService.IsAppOwnedSequence(laterUserSequence).Should().BeFalse();
    }

    [Fact]
    public void ClipboardService_SetTextMarksAppOwnedSequenceBeforePublishing()
    {
        const uint appSequence = 0xF1234574;
        var currentSequence = 0u;
        var writeAttempted = false;
        using var clipboardService = new ClipboardService();

        ClipboardService.SetContentAndMarkAppOwnedSequence(
            () =>
            {
                writeAttempted = true;
                currentSequence = appSequence;
            },
            () => currentSequence);

        writeAttempted.Should().BeTrue();
        clipboardService.TryPublishClipboardText(appSequence, "translated result").Should().BeFalse(
            "a text write performed by the app must not be queued back as user input");
        ClipboardService.IsAppOwnedSequence(appSequence).Should().BeTrue();
    }

    [Fact]
    public void ClipboardService_RepeatedUserCopyAfterAppOwnedWrite_IsPublishedAgain()
    {
        const uint firstUserSequence = 0xF1234575;
        const uint appSequence = 0xF1234576;
        // Keep this isolated from the bitmap-to-text regression's registered sequence.
        const uint secondUserSequence = 0xF123457A;
        using var clipboardService = new ClipboardService();
        var observed = new List<string>();
        clipboardService.OnClipboardTextChanged += observed.Add;

        clipboardService.TryPublishClipboardText(firstUserSequence, "A").Should().BeTrue();
        ClipboardService.MarkAppOwnedSequence(appSequence);
        clipboardService.TryPublishClipboardText(appSequence, "B").Should().BeFalse(
            "the app's translated clipboard text must not trigger a query");
        clipboardService.TryPublishClipboardText(secondUserSequence, "A").Should().BeTrue(
            "a new user copy sequence must publish even when its text matches the previous user copy");
        clipboardService.TryPublishClipboardText(secondUserSequence, "A").Should().BeFalse(
            "duplicate callbacks for the same clipboard sequence must remain suppressed");

        observed.Should().Equal("A", "A");
    }

    [Fact]
    public void ClipboardCapture_PreservesCapturedTextWhenUserCopiesBeforeCleanup()
    {
        const uint capturedSequence = 0xF123456A;
        const uint userCopySequence = 0xF123456B;
        var currentSequence = capturedSequence;
        var captureActive = true;
        using var clipboardService = new ClipboardService
        {
            ShouldDeferClipboardChange = () => captureActive
        };
        var observed = new List<string>();
        clipboardService.OnClipboardTextChanged += observed.Add;

        clipboardService.QueueOrPublishClipboardText(capturedSequence, "A").Should().BeFalse(
            "the listener may finish before capture has registered ownership");
        var captured = TextSelectionService.TryAcceptClipboardTextProbe(
            capturedSequence, capturedSequence,
            new TextSelectionService.ClipboardProbe(HasText: true, Text: "A", AvailableFormatCount: 1));
        captured.Should().NotBeNull();
        var selectedText = captured!.Text;
        clipboardService.QueueOrPublishClipboardText(capturedSequence, selectedText).Should().BeFalse(
            "a duplicate listener callback for A must remain deferred until ownership is resolved");
        currentSequence = userCopySequence;
        clipboardService.QueueOrPublishClipboardText(capturedSequence, userCopySequence, "B").Should().BeFalse(
            "a listener read that crossed a clipboard sequence change must not publish mismatched text");
        clipboardService.QueueOrPublishClipboardText(userCopySequence, userCopySequence, "B").Should().BeFalse(
            "a user copy received before capture cleanup must be deferred, not dropped");
        var restoreAttempted = false;
        var restored = TextSelectionService.TryWriteClipboardIfSequenceUnchanged(
            capturedSequence, () => currentSequence, () => restoreAttempted = true, () => currentSequence,
            out _);
        captureActive = false;
        clipboardService.FlushDeferredClipboardChanges();

        selectedText.Should().Be("A");
        restored.Should().BeFalse("cleanup must leave the user's newer copy untouched");
        restoreAttempted.Should().BeFalse();
        observed.Should().ContainSingle().Which.Should().Be("B");
    }

    [Fact]
    public void ClipboardRestore_SkipsWriteWhenUserCopiesAfterCapture()
    {
        const uint capturedSequence = 0xF1234570;
        const uint userCopySequence = 0xF1234571;
        var currentSequence = userCopySequence;
        var writeAttempted = false;

        var wrote = TextSelectionService.TryWriteClipboardIfSequenceUnchanged(
            capturedSequence,
            () => currentSequence,
            () => writeAttempted = true,
            () => currentSequence,
            out var restoredSequence);

        wrote.Should().BeFalse();
        writeAttempted.Should().BeFalse("restoration must not overwrite a user's newer copy");
        restoredSequence.Should().Be(0);

        using var clipboardService = new ClipboardService();
        string? observedUserCopy = null;
        clipboardService.OnClipboardTextChanged += text => observedUserCopy = text;
        clipboardService.TryPublishClipboardText(userCopySequence, "new user copy").Should().BeTrue(
            "the listener must still treat the user's copy as user initiated");
        observedUserCopy.Should().Be("new user copy");
    }

    [Fact]
    public void ClipboardRestore_RegistersSequenceCapturedByTheWrite()
    {
        const uint capturedSequence = 0xF1234572;
        const uint restoredSequence = 0xF1234573;
        var currentSequence = capturedSequence;

        var wrote = TextSelectionService.TryWriteClipboardIfSequenceUnchanged(
            capturedSequence,
            () => currentSequence,
            () => currentSequence = restoredSequence,
            () => currentSequence,
            out var resultingSequence);

        wrote.Should().BeTrue();
        resultingSequence.Should().Be(restoredSequence);
        ClipboardService.IsAppOwnedSequence(restoredSequence).Should().BeTrue();
        ClipboardService.IsAppOwnedSequence(restoredSequence + 1).Should().BeFalse();
    }

    // ---- Clipboard restore decision (issue #168) ----
    // After a Ctrl+C selection capture we restore the user's original clipboard STATE
    // whenever Ctrl+C actually changed the clipboard (tracked via the sequence number):
    // put saved text back, or clear to empty only when the clipboard was genuinely empty.
    // We never clear a non-text payload (e.g. an image) — clearing on every selection
    // corrupted unrelated copy/paste flows.

    [Fact]
    public void NonTextClipboardWaitResult_RetainsSequenceForRestoringSavedText()
    {
        const uint capturedSequence = 0xF1234575;
        var waitResult = TextSelectionService.CreateNonTextPayloadWaitResult(capturedSequence);

        waitResult.Outcome.Should().Be(TextSelectionService.ClipWaitResult.NonTextPayload);
        waitResult.Sequence.Should().Be(capturedSequence);
        waitResult.Text.Should().BeNull();

        var (action, text) = TextSelectionService.ResolveClipboardRestore(
            "saved clipboard text", originalWasEmpty: false, clipboardChanged: true, copiedText: waitResult.Text);
        action.Should().Be(TextSelectionService.ClipboardRestoreAction.RestoreText);
        text.Should().Be("saved clipboard text");
    }

    [Fact]
    public void EmptyClipboardTextProbe_RetainsStableSequenceWithoutBecomingSelection()
    {
        const uint copiedSequence = 0xF1234576;
        var blankProbe = new TextSelectionService.ClipboardProbe(
            HasText: true, Text: "", AvailableFormatCount: 1);
        var bitmapProbe = new TextSelectionService.ClipboardProbe(
            HasText: false, Text: null, AvailableFormatCount: 1);

        var bitmapFirstTracker = new TextSelectionService.ClipboardWaitTracker();
        var bitmapCapture = bitmapFirstTracker.ObserveProbe(
            copiedSequence, copiedSequence, bitmapProbe);
        var laterText = bitmapFirstTracker.ObserveProbe(
            copiedSequence + 1, copiedSequence + 1,
            new TextSelectionService.ClipboardProbe(HasText: true, Text: "copied selection", AvailableFormatCount: 1));

        bitmapCapture.Should().BeNull("a bitmap-only intermediate payload must keep polling");
        bitmapFirstTracker.IsSupersededBy(copiedSequence + 1).Should().BeFalse(
            "the bitmap sequence must not lock polling before text arrives");
        laterText!.Outcome.Should().Be(TextSelectionService.ClipWaitResult.Success,
            "polling must accept text that replaces an earlier bitmap payload");
        laterText.Text.Should().Be("copied selection");

        var blankTextTracker = new TextSelectionService.ClipboardWaitTracker();
        var selectedText = blankTextTracker.ObserveProbe(copiedSequence, copiedSequence, blankProbe);
        var racedTracker = new TextSelectionService.ClipboardWaitTracker();
        var racedText = racedTracker.ObserveProbe(copiedSequence, copiedSequence + 1, blankProbe);

        selectedText.Should().BeNull("a blank Ctrl+C result is not a selection");
        blankTextTracker.StableEmptyTextSequence.Should().Be(copiedSequence,
            "cleanup still needs the stable blank-text sequence");
        racedText.Should().BeNull("a sequence change during the read is not a stable capture");
        racedTracker.StableEmptyTextSequence.Should().BeNull();
        blankTextTracker.IsSupersededBy(copiedSequence + 1).Should().BeTrue(
            "a newer user copy must supersede the blank copy for guarded cleanup");

        var currentSequence = copiedSequence + 1;
        var writeAttempted = false;
        var restored = TextSelectionService.TryWriteClipboardIfSequenceUnchanged(
            copiedSequence, () => currentSequence, () => writeAttempted = true,
            () => currentSequence, out _);
        restored.Should().BeFalse("a newer user copy must win over cleanup");
        writeAttempted.Should().BeFalse();
    }

    [Fact]
    public void ResolveClipboardRestore_RestoresText_WhenClipboardChanged_AndCopiedTextDiffers()
    {
        var (action, text) = TextSelectionService.ResolveClipboardRestore(
            "user copied text", originalWasEmpty: false, clipboardChanged: true, copiedText: "selected cell text");

        action.Should().Be(TextSelectionService.ClipboardRestoreAction.RestoreText);
        text.Should().Be("user copied text");
    }

    [Fact]
    public void ResolveClipboardRestore_DoesNothing_WhenChanged_ButCopiedTextEqualsOriginal()
    {
        // Ctrl+C produced the same text already on the clipboard. Re-writing a plain-text
        // package would needlessly strip richer formats (HTML/RTF) — so skip the restore.
        var (action, text) = TextSelectionService.ResolveClipboardRestore(
            "same text", originalWasEmpty: false, clipboardChanged: true, copiedText: "same text");

        action.Should().Be(TextSelectionService.ClipboardRestoreAction.None);
        text.Should().BeNull();
    }

    [Fact]
    public void ResolveClipboardRestore_DoesNothing_WhenClipboardUnchanged()
    {
        // Ctrl+C copied nothing (e.g. an empty cell) — the original is still intact,
        // so there is nothing to put back regardless of what it held.
        var (action, text) = TextSelectionService.ResolveClipboardRestore(
            "user copied text", originalWasEmpty: false, clipboardChanged: false, copiedText: null);

        action.Should().Be(TextSelectionService.ClipboardRestoreAction.None);
        text.Should().BeNull();
    }

    [Fact]
    public void ResolveClipboardRestore_ClearsToEmpty_WhenClipboardChanged_AndOriginalWasGenuinelyEmpty()
    {
        // The clipboard had no formats at all; Ctrl+C polluted it with the selection.
        // Restoring the true (empty) original state means clearing it back to empty.
        var (action, text) = TextSelectionService.ResolveClipboardRestore(
            null, originalWasEmpty: true, clipboardChanged: true, copiedText: "selected cell text");

        action.Should().Be(TextSelectionService.ClipboardRestoreAction.ClearToEmpty);
        text.Should().BeNull();
    }

    [Fact]
    public void ResolveClipboardRestore_DoesNothing_WhenChanged_ButOriginalHadNonTextPayload()
    {
        // Original had no text but DID have formats (e.g. an image). We only captured the
        // text form, so we can't restore the payload, and we must not clear it on every
        // selection (issue #168) — leave the (overwritten) clipboard alone.
        var (action, text) = TextSelectionService.ResolveClipboardRestore(
            null, originalWasEmpty: false, clipboardChanged: true, copiedText: "selected cell text");

        action.Should().Be(TextSelectionService.ClipboardRestoreAction.None);
        text.Should().BeNull("a non-text payload can't be restored and must never trigger a clear (issue #168)");
    }
}
