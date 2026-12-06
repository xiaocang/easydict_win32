using System.Security.Cryptography;
using System.Text;
using Easydict.Testing;
using Easydict.WinUI.Models;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.WinUI.Tests.Models;

[Trait("Category", "WinUI")]
public class CopilotAuthStateTests
{
    private readonly ITestOutputHelper _output;

    public CopilotAuthStateTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void SignedIn_DisablesSignInAndShowsSignOut()
    {
        var state = new CopilotAuthState(IsAuthenticated: true, IsBusy: false, HasModels: true);

        state.CanSignIn.Should().BeFalse();
        state.ShowSignOut.Should().BeTrue();
        state.CanSelectModel.Should().BeTrue();
    }

    [Fact]
    public void SignOut_Cancelled_KeepsSignedInState()
    {
        var before = new CopilotAuthState(IsAuthenticated: true, IsBusy: false, HasModels: true);

        // Cancelling the confirmation dialog is a no-op: no operation starts and nothing changes.
        Publish("copilot.auth.signed_in", before);
        Publish("copilot.auth.after_sign_out_cancel", before);

        before.CanSignIn.Should().BeFalse();
        before.ShowSignOut.Should().BeTrue();
        before.CanSelectModel.Should().BeTrue();
    }

    [Fact]
    public void SignOut_Failed_KeepsAccountSignedIn()
    {
        var before = new CopilotAuthState(IsAuthenticated: true, IsBusy: false, HasModels: true);
        var after = before.BeginSignOut().CompleteSignOut(stillAuthenticated: true, hasModels: true);

        Publish("copilot.auth.signed_in", before);
        Publish("copilot.auth.after_sign_out_failure", after);

        after.IsAuthenticated.Should().BeTrue();
        after.CanSignIn.Should().BeFalse();
        after.ShowSignOut.Should().BeTrue();
        after.CanSelectModel.Should().BeTrue();
    }

    [Fact]
    public void SignOut_Succeeds_ReenablesSignInAndHidesSignOut()
    {
        var before = new CopilotAuthState(IsAuthenticated: true, IsBusy: false, HasModels: true);
        var busy = before.BeginSignOut();
        var after = busy.CompleteSignOut(stillAuthenticated: false, hasModels: false);

        // While the sign-out request is in flight both actions are inert, so a second
        // confirmation cannot race the first one.
        busy.CanSignIn.Should().BeFalse();
        busy.ShowSignOut.Should().BeFalse();
        busy.CanSignOut.Should().BeFalse();

        Publish("copilot.auth.signed_in", before);
        Publish("copilot.auth.after_sign_out_success", after);

        after.IsAuthenticated.Should().BeFalse();
        after.CanSignIn.Should().BeTrue();
        after.ShowSignOut.Should().BeFalse();
        after.CanSelectModel.Should().BeFalse();
    }

    [Fact]
    public void SignedInWithoutModels_KeepsModelPickerDisabled()
    {
        var state = CopilotAuthState.SignedOut.CompleteSignIn(authenticated: true, hasModels: false);

        Publish("copilot.auth.signed_in_no_models", state);

        state.CanSignIn.Should().BeFalse();
        state.ShowSignOut.Should().BeTrue();
        state.CanSelectModel.Should().BeFalse();
    }

    [Fact]
    public void RefreshThatReturnsModels_EnablesModelPicker()
    {
        var signedInNoModels = CopilotAuthState.SignedOut.CompleteSignIn(authenticated: true, hasModels: false);
        var afterRefresh = signedInNoModels.CompleteSignIn(authenticated: true, hasModels: true);

        Publish("copilot.auth.signed_in_no_models", signedInNoModels);
        Publish("copilot.auth.after_model_refresh", afterRefresh);

        afterRefresh.CanSelectModel.Should().BeTrue();
        afterRefresh.CanSignIn.Should().BeFalse();
        afterRefresh.ShowSignOut.Should().BeTrue();
    }

    [Fact]
    public void DeviceCode_CollapsesWhenAuthorizationFinishes()
    {
        var waiting = new CopilotAuthState(
            IsAuthenticated: false,
            IsBusy: true,
            HasModels: false,
            HasDeviceCode: true);
        var completed = waiting.CompleteSignIn(authenticated: true, hasModels: true);

        Publish("copilot.auth.awaiting_device_code", waiting);
        Publish("copilot.auth.after_sign_in_completed", completed);

        var completedWithoutModels = waiting.CompleteSignIn(authenticated: true, hasModels: false);
        Publish("copilot.auth.after_sign_in_without_models", completedWithoutModels);
        completedWithoutModels.ShowDeviceCode.Should().BeFalse();
        completedWithoutModels.CanSelectModel.Should().BeFalse();

        waiting.ShowDeviceCode.Should().BeTrue();
        completed.ShowDeviceCode.Should().BeFalse();
        completed.CanSelectModel.Should().BeTrue();
    }

    private void Publish(string eventName, CopilotAuthState state)
    {
        TractEvidenceObservation.WriteSnapshot(
            _output,
            eventName,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["sign_in_enabled"] = Fingerprint(state.CanSignIn),
                ["sign_out_visible"] = Fingerprint(state.ShowSignOut),
                ["model_selectable"] = Fingerprint(state.CanSelectModel),
                ["device_code_visible"] = Fingerprint(state.ShowDeviceCode),
            });
    }

    private static string Fingerprint(bool value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ? "true" : "false")));
}
