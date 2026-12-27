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
}
