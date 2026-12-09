using Easydict.WinUI.Models;

namespace Easydict.WinUI.Services;

/// <summary>
/// Decides whether a service kept in the user's enabled-service lists may get a result card in this
/// build. Release packages can omit a provider (currently Copilot), and the saved lists are not
/// rewritten for it: without this filter such an entry only repeats the raw service id in the
/// header and fails on query, because the build never registered the service.
/// </summary>
internal static class ServiceResultAvailability
{
    private const string AiProfileServiceIdPrefix = "ai-profile:";

    public static bool IsAvailableInBuild(string serviceId, IReadOnlyList<AiServiceProfile> aiProfiles)
        => IsAvailableInBuild(serviceId, aiProfiles, AiProviderCatalog.IsAvailable);

    internal static bool IsAvailableInBuild(
        string serviceId,
        IReadOnlyList<AiServiceProfile> aiProfiles,
        Func<string, bool> isProviderAvailable)
    {
        if (string.IsNullOrEmpty(serviceId))
        {
            return false;
        }

        if (AiProviderCatalog.TryGet(serviceId, out var provider))
        {
            return isProviderAvailable(provider.Id);
        }

        // Retired providers are unregistered at startup, so a card kept from an older install
        // would fail the same way an omitted provider does.
        if (AiProviderCatalog.IsRetired(serviceId))
        {
            return false;
        }

        if (serviceId.StartsWith(AiProfileServiceIdPrefix, StringComparison.Ordinal))
        {
            var profileId = serviceId[AiProfileServiceIdPrefix.Length..];
            var profile = aiProfiles.FirstOrDefault(candidate =>
                string.Equals(candidate.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase));
            return profile is null || isProviderAvailable(profile.ProviderType);
        }

        return true;
    }
}
