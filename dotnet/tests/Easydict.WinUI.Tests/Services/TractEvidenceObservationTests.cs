using Easydict.Testing;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Pins the call-site normalisation used by Tract evidence: the path must be repository
/// relative and POSIX, and an async test must be recorded under its own name rather than a
/// compiler-generated state machine, because a contract anchor is only a fallback for
/// evidence that carries no location.
/// </summary>
public class TractEvidenceObservationTests
{
    [Fact]
    public void Assembly_EmbedsTheSharedFieldList()
    {
        // The helper falls back to contracts/tract-evidence-fields.json on disk, which makes a
        // broken <EmbeddedResource> entry pass locally. Assert the resource itself is embedded so
        // a missing LogicalName fails here instead of only in a differently-laid-out CI checkout.
        typeof(TractEvidenceObservation).Assembly.GetManifestResourceNames()
            .Should().Contain("Easydict.Testing.tract-evidence-fields.json");
    }

    [Theory]
    [InlineData(@"C:\Users\someone\src\easydict\dotnet\tests\Easydict.WinUI.Tests\Services\SettingsServiceTests.cs",
        "dotnet/tests/Easydict.WinUI.Tests/Services/SettingsServiceTests.cs")]
    [InlineData("/home/runner/work/easydict/easydict/dotnet/tests/Easydict.WinUI.Tests/Services/SettingsServiceTests.cs",
        "dotnet/tests/Easydict.WinUI.Tests/Services/SettingsServiceTests.cs")]
    [InlineData(@"dotnet\tests\Easydict.WinUI.Tests\Services\SettingsServiceTests.cs",
        "dotnet/tests/Easydict.WinUI.Tests/Services/SettingsServiceTests.cs")]
    public void NormalizeSourcePath_ProducesRepositoryRelativePosixPath(string raw, string expected)
    {
        TractEvidenceObservation.NormalizeSourcePath(raw).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"C:\agents\dd034ca7\easydict\dotnet\tests\Easydict.WinUI.Tests\Services\SettingsServiceTests.cs",
        "dotnet/tests/Easydict.WinUI.Tests/Services/SettingsServiceTests.cs")]
    public void NormalizeSourcePath_IgnoresTheMachineSpecificPrefix(string raw, string expected)
    {
        // The same test compiled on a different agent must not change the recorded path,
        // otherwise the evidence stops being comparable between runs.
        TractEvidenceObservation.NormalizeSourcePath(raw).Should().Be(expected);
    }

    [Theory]
    [InlineData("Save_WithNoChanges_ShouldNotRewriteSettingsFile", "Save_WithNoChanges_ShouldNotRewriteSettingsFile")]
    [InlineData("SettingsServiceTests+<Save_WithNoChanges_ShouldNotRewriteSettingsFile>d__12.MoveNext",
        "Save_WithNoChanges_ShouldNotRewriteSettingsFile")]
    [InlineData("<TranslateAsync_PublishesTranslationBeforePhoneticLookupCompletes>d__7.MoveNext",
        "TranslateAsync_PublishesTranslationBeforePhoneticLookupCompletes")]
    public void NormalizeFunctionName_DropsTheAsyncStateMachineSuffix(string raw, string expected)
    {
        TractEvidenceObservation.NormalizeFunctionName(raw).Should().Be(expected);
    }
}
