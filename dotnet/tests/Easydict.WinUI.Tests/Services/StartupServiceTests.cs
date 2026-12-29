using Easydict.WinUI.Services;
using FluentAssertions;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Win32;
using Windows.ApplicationModel.Activation;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Covers the unpackaged HKCU\...\Run branch of StartupService. The test host has no
/// package identity (IsPackaged=false), so only the registry branch is reachable —
/// the MSIX StartupTask branch needs a packaged runtime and is verified by the MSIX
/// install checklist instead. Every test runs under a dedicated value name so the
/// machine's real "Easydict" Run entry (created by the app or the Inno installer)
/// is never touched.
/// The Run subkey may not exist on fresh CI runner profiles (the same test code
/// passed 6/6 on one run and failed on another when the subkey was absent), so
/// every writable open uses the idempotent CreateSubKey instead of OpenSubKey.
/// </summary>
[Trait("Category", "WinUI")]
public sealed class StartupServiceTests : IDisposable
{
    private const string TestValueName = "EasydictStartupTests";
    private readonly string _originalValueName = StartupService.ValueName;

    public StartupServiceTests()
    {
        StartupService.ValueName = TestValueName;
        DisposeValue(); // start from a clean slate even if a previous run left residue
    }

    public void Dispose()
    {
        StartupService.ValueName = _originalValueName;
        DisposeValue();
    }

    [Fact]
    public async Task Enable_WritesQuotedPathOfTestHostExe()
    {
        var expected = $"\"{Environment.ProcessPath}\" {StartupService.StartupArgument}";

        var result = await StartupService.SetEnabledAsync(true);

        result.Effective.Should().BeTrue();
        result.Refusal.Should().Be(StartupRefusal.None);
        ReadValue().Should().Be(expected);
    }

    [Fact]
    public async Task Enable_Twice_KeepsValueUnchanged()
    {
        (await StartupService.SetEnabledAsync(true)).Effective.Should().BeTrue();
        var valueAfterFirst = ReadValue();

        (await StartupService.SetEnabledAsync(true)).Effective.Should().BeTrue();

        ReadValue().Should().Be(valueAfterFirst);
    }

    [Fact]
    public async Task Disable_AfterEnabled_ReportsNotRunning_AndRemovesValue()
    {
        (await StartupService.SetEnabledAsync(true)).Effective.Should().BeTrue();
        ReadValue().Should().NotBeNull();

        (await StartupService.SetEnabledAsync(false)).Effective.Should().BeFalse();

        ReadValue().Should().BeNull();
    }

    [Fact]
    public async Task Disable_WithNoEntry_DoesNotThrowAndReportsOff()
    {
        ReadValue().Should().BeNull();

        var result = await StartupService.SetEnabledAsync(false);

        result.Effective.Should().BeFalse();
        result.Refusal.Should().Be(StartupRefusal.None);
    }

    [Fact]
    public async Task ReadEffectiveEnabled_MatchesRunValue()
    {
        (await StartupService.SetEnabledAsync(false)).Effective.Should().BeFalse();
        (await StartupService.ReadEffectiveEnabledAsync()).Should().BeFalse();

        (await StartupService.SetEnabledAsync(true)).Effective.Should().BeTrue();
        (await StartupService.ReadEffectiveEnabledAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task ReadEffectiveEnabled_WithRunEntryForAnotherInstall_PreservesPathAndArguments()
    {
        const string value = "\"C:\\Program Files\\Easydict\\Easydict.WinUI.exe\" --profile installed --startup";
        WriteValue(value);

        (await StartupService.ReadEffectiveEnabledAsync()).Should().BeTrue();

        ReadValue().Should().Be(value);
    }

    [Fact]
    public async Task ReadEffectiveEnabled_WithCurrentPathLegacyEntry_AppendsStartupAndPreservesArguments()
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The test host process path is unavailable.");
        var value = $"\"{executablePath}\" --profile portable";
        WriteValue(value);

        (await StartupService.ReadEffectiveEnabledAsync()).Should().BeTrue();

        ReadValue().Should().Be($"{value} {StartupService.StartupArgument}");
    }

    [Fact]
    public async Task Enable_WithStalePathValue_RewritesToCurrentExe()
    {
        // Migration case: the Run value points at an old portable install.
        using (var key = Registry.CurrentUser.CreateSubKey(StartupService.RegistryPath, writable: true))
        {
            key.Should().NotBeNull();
            key?.SetValue(TestValueName, "\"C:\\old\\Easydict.exe\"");
        }

        await StartupService.SetEnabledAsync(true);

        ReadValue().Should().Be($"\"{Environment.ProcessPath}\" {StartupService.StartupArgument}");
    }

    [Fact]
    public void ReadPendingRunValue_ReportsPresence()
    {
        StartupService.ReadPendingRunValue().Should().BeFalse();

        using (var key = Registry.CurrentUser.CreateSubKey(StartupService.RegistryPath, writable: true))
        {
            key.Should().NotBeNull();
            key?.SetValue(StartupService.ValueName, "\"C:\\anything.exe\"");
        }

        StartupService.ReadPendingRunValue().Should().BeTrue();
    }

    [Fact]
    public void StartupLaunch_IsDetectedFromProcessArgumentWhenXamlArgumentsAreEmpty()
    {
        Program.IsStartupLaunch(new[] { "--startup" }, null).Should().BeTrue();
    }

    [Fact]
    public void StartupLaunch_IsDetectedFromMsixStartupTask()
    {
        Program.IsStartupLaunch(Array.Empty<string>(), ExtendedActivationKind.StartupTask).Should().BeTrue();
    }

    [Fact]
    public void StartupLaunch_IsNotDetectedForNormalLaunch()
    {
        Program.IsStartupLaunch(Array.Empty<string>(), ExtendedActivationKind.Launch).Should().BeFalse();
    }

    [Fact]
    public void StartupLaunch_RequiresCompleteProcessArgument()
    {
        Program.IsStartupLaunch(new[] { "--startupish" }, ExtendedActivationKind.Launch).Should().BeFalse();
    }

    private static string? ReadValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupService.RegistryPath, writable: false);
        return key?.GetValue(TestValueName) as string;
    }

    private static void WriteValue(string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(StartupService.RegistryPath, writable: true);
        key.Should().NotBeNull();
        key?.SetValue(TestValueName, value);
    }

    private static void DisposeValue()
    {
        using var key = Registry.CurrentUser.CreateSubKey(StartupService.RegistryPath, writable: true);
        key?.DeleteValue(TestValueName, throwOnMissingValue: false);
    }
}
