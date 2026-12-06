namespace Easydict.WinUI.Models;

/// <summary>
/// The Copilot sign-in state both settings entry points render. Keeping the derived
/// button states here makes the confirm/cancel/failure paths testable without a window,
/// and keeps the new profile editor and the legacy expander from drifting apart.
/// </summary>
public readonly record struct CopilotAuthState(
    bool IsAuthenticated,
    bool IsBusy,
    bool HasModels,
    bool HasDeviceCode = false)
{
    public static CopilotAuthState SignedOut => new(false, false, false);

    public static CopilotAuthState Checking => new(false, true, false);

    /// <summary>Sign-in is offered only while signed out and no operation is running.</summary>
    public bool CanSignIn => !IsAuthenticated && !IsBusy;

    /// <summary>Sign out is offered only while signed in; it is disabled while an operation runs.</summary>
    public bool ShowSignOut => IsAuthenticated && !IsBusy;

    public bool CanSignOut => ShowSignOut;

    public bool CanSelectModel => IsAuthenticated && HasModels && !IsBusy;

    /// <summary>
    /// The device code stays visible only while the flow is waiting for the user. Once the
    /// worker reports an authenticated account (even with an empty model list) it collapses.
    /// </summary>
    public bool ShowDeviceCode => HasDeviceCode && !IsAuthenticated;

    public CopilotAuthState BeginSignIn() => this with { IsBusy = true };

    public CopilotAuthState CompleteSignIn(bool authenticated, bool hasModels)
        => new(authenticated, false, authenticated && hasModels, HasDeviceCode: false);

    public CopilotAuthState BeginSignOut() => this with { IsBusy = true };

    /// <summary>
    /// Applies the worker's post-sign-out state. A failed sign-out keeps the account signed in,
    /// so the sign-out button stays available and the model list remains selectable.
    /// </summary>
    public CopilotAuthState CompleteSignOut(bool stillAuthenticated, bool hasModels)
        => new(stillAuthenticated, false, stillAuthenticated && hasModels);
}
