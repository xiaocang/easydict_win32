using Easydict.TranslationService;
using Easydict.TranslationService.LocalModels;
using Easydict.WinUI.Models;

namespace Easydict.WinUI.Services;

internal static class LongDocumentServiceSupport
{
    public static bool IsSupported(
        ITranslationService service,
        IReadOnlyCollection<AiServiceProfile>? profiles = null)
    {
        // Copilot translation runs in its own sidecar, which the long-document worker cannot
        // start. Offering it would fail with "Unknown service" only after the job began.
        if (IsCopilotService(service.ServiceId, profiles))
        {
            return false;
        }

        if (string.Equals(service.ServiceId, LocalAITranslationService.ServiceIdValue, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return service is IStreamTranslationService;
    }

    private static bool IsCopilotService(string serviceId, IReadOnlyCollection<AiServiceProfile>? profiles)
    {
        if (string.Equals(serviceId, "copilot", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return profiles is not null
            && profiles.Any(profile => profile.ProviderType == "copilot"
                && string.Equals(profile.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsReadyForSelection(
        ITranslationService service,
        IReadOnlyDictionary<string, bool> serviceTestStatus)
    {
        if (!service.IsConfigured)
        {
            return false;
        }

        if (service is ILocalModelProvider localModelProvider)
        {
            return localModelProvider.GetStatus().State == LocalModelState.Ready;
        }

        return serviceTestStatus.TryGetValue(service.ServiceId, out var passed) && passed;
    }
}
