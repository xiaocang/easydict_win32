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
        var completed = await Task.WhenAny(query, Task.Delay(TimeSpan.FromSeconds(1)));

        completed.Should().BeSameAs(query, "an unloaded page must not retry a failed mode switch");
        (await query).Should().BeFalse();
        prepareCount.Should().Be(1);
        submitted.Should().BeFalse();
    }
}
