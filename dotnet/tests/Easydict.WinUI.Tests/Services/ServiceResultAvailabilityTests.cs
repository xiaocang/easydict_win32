using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "WinUI")]
public sealed class ServiceResultAvailabilityTests
{
    // Release packages build with EXCLUDE_COPILOT, so the provider is missing from the catalog's
    // availability check while the id stays in the user's saved enabled-service lists.
    private static bool CopilotOmitted(string providerId) =>
        !string.Equals(providerId, "copilot", StringComparison.Ordinal);

    [Fact]
    public void ServiceIdsOfOmittedProvidersAreFilteredOut()
    {
        Assert.False(ServiceResultAvailability.IsAvailableInBuild("copilot", [], CopilotOmitted));
    }

    [Theory]
    [InlineData("google")]
    [InlineData("bing")]
    [InlineData("deepl")]
    [InlineData("ai-profile:not-saved")]
    [InlineData("some-plugin-service")]
    public void OtherServiceIdsAreKept(string serviceId)
    {
        Assert.True(ServiceResultAvailability.IsAvailableInBuild(serviceId, [], CopilotOmitted));
    }

    [Fact]
    public void RetiredProviderIdsAreFilteredOut()
    {
        Assert.False(ServiceResultAvailability.IsAvailableInBuild("github", [], _ => true));
    }

    [Fact]
    public void EmptyServiceIdIsFilteredOut()
    {
        Assert.False(ServiceResultAvailability.IsAvailableInBuild(string.Empty, [], _ => true));
    }

    [Fact]
    public void SavedProfileOfOmittedProviderIsFilteredOut()
    {
        var profile = new AiServiceProfile
        {
            ProfileId = "legacy-copilot",
            ServiceId = "ai-profile:legacy-copilot",
            ProviderType = "copilot",
            Name = "GitHub Copilot"
        };

        Assert.False(ServiceResultAvailability.IsAvailableInBuild(profile.ServiceId, [profile], CopilotOmitted));
    }

    [Fact]
    public void SavedProfileOfAvailableProviderIsKept()
    {
        var profile = new AiServiceProfile
        {
            ProfileId = "local-ollama",
            ServiceId = "ai-profile:local-ollama",
            ProviderType = "ollama",
            Name = "Ollama"
        };

        Assert.True(ServiceResultAvailability.IsAvailableInBuild(profile.ServiceId, [profile], CopilotOmitted));
    }
}
