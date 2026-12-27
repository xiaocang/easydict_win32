using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "Regression")]
public class LatestExternalRequestCoordinatorTests
{
    [Fact]
    public async Task ExternalQueriesDuringLongDocumentSwitch_SubmitOnlyLatestAfterSwitchCompletes()
    {
        var coordinator = new LatestExternalRequestCoordinator();
        var longDocumentSwitch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new List<string>();
        Task<bool> PrepareQuickTranslation() => longDocumentSwitch.Task;

        var requestA = coordinator.Begin();
        var taskA = coordinator.RunLatestAsync(requestA, PrepareQuickTranslation, () => submitted.Add("A"));
        var requestB = coordinator.Begin();
        var taskB = coordinator.RunLatestAsync(requestB, PrepareQuickTranslation, () => submitted.Add("B"));

        submitted.Should().BeEmpty("both inputs must wait for the Long Document transition");
        longDocumentSwitch.SetResult(true);
        await Task.WhenAll(taskA, taskB);

        submitted.Should().ContainSingle().Which.Should().Be("B",
            "a newer OCR or selection input replaces the older request while mode switching is in progress");
    }

    [Fact]
    public async Task ClipboardQuery_ReplacesExternalQueryWaitingForLongDocumentSwitch()
    {
        var coordinator = new LatestExternalRequestCoordinator();
        var longDocumentSwitch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new List<string>();
        Task<bool> PrepareQuickTranslation() => longDocumentSwitch.Task;

        var externalRequest = coordinator.Begin();
        var externalTask = coordinator.RunLatestAsync(
            externalRequest, PrepareQuickTranslation, () => submitted.Add("external"));
        var clipboardRequest = coordinator.Begin();
        var clipboardTask = coordinator.RunLatestAsync(
            clipboardRequest, PrepareQuickTranslation, () => submitted.Add("clipboard"));

        submitted.Should().BeEmpty("both requests must wait for the Long Document transition");
        longDocumentSwitch.SetResult(true);
        await Task.WhenAll(externalTask, clipboardTask);

        submitted.Should().ContainSingle().Which.Should().Be("clipboard");
    }

    [Fact]
    public async Task ExternalQuery_UnloadedDuringModeSwitch_EndsWithoutSubmitting()
    {
        var coordinator = new LatestExternalRequestCoordinator();
        var modeSwitch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var isLoaded = true;
        var submitted = false;
        var prepareCount = 0;
        var request = coordinator.Begin();

        var query = coordinator.RunLatestAsync(
            request,
            async () =>
            {
                prepareCount++;
                await modeSwitch.Task;
                return isLoaded;
            },
            () => submitted = true);

        isLoaded = false;
        modeSwitch.SetResult(false);
        var result = await query;

        result.Should().BeFalse("an unloaded page must not retry a failed mode switch");
        prepareCount.Should().Be(1);
        submitted.Should().BeFalse();
    }
}
