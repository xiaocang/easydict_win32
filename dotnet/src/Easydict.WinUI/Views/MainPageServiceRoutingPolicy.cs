namespace Easydict.WinUI.Views;

/// <summary>Resolves the service rows and auto-query settings for a MainPage request.</summary>
internal static class MainPageServiceRoutingPolicy
{
    internal sealed record Selection(
        IReadOnlyList<string> EnabledServices,
        IReadOnlyDictionary<string, bool> EnabledQuerySettings);

    internal static Selection Select(
        MainPage.ServiceProfile profile,
        IReadOnlyList<string> mainServices,
        IReadOnlyDictionary<string, bool> mainEnabledQuery,
        IReadOnlyList<string> miniServices,
        IReadOnlyDictionary<string, bool> miniEnabledQuery,
        IReadOnlyList<string> fixedServices,
        IReadOnlyDictionary<string, bool> fixedEnabledQuery,
        string? focusedServiceId = null)
    {
        var (services, enabledQuery) = profile switch
        {
            MainPage.ServiceProfile.Mini => (miniServices, miniEnabledQuery),
            MainPage.ServiceProfile.Fixed => (fixedServices, fixedEnabledQuery),
            _ => (mainServices, mainEnabledQuery),
        };

        if (!string.IsNullOrWhiteSpace(focusedServiceId) &&
            !services.Contains(focusedServiceId, StringComparer.OrdinalIgnoreCase))
        {
            services = services.Append(focusedServiceId).ToArray();
        }

        return new Selection(services, enabledQuery);
    }

    internal static bool HasAvailableGrammarCorrectionService(
        Selection selection,
        string? focusedServiceId,
        Func<string, bool> isAvailable)
    {
        if (!string.IsNullOrWhiteSpace(focusedServiceId))
        {
            return isAvailable(focusedServiceId);
        }

        return selection.EnabledServices.Any(isAvailable);
    }
}
