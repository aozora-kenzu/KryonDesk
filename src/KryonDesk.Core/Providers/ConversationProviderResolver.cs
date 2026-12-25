using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

public sealed record ResolvedProviderModel(
    ProviderConfig? Provider,
    ModelDescriptor? Model,
    bool FellBackFromDisabledOrMissing);

// Resolver murni untuk menjaga pasangan Provider/Model selalu aktif dan konsisten saat membuka percakapan lama atau mengirim pesan
public static class ConversationProviderResolver
{
    public static ResolvedProviderModel ResolveForConversation(
        string? recordProviderId,
        string? recordModelId,
        IReadOnlyList<ProviderConfig> providers,
        IReadOnlyList<ModelDescriptor> availableModels,
        string? defaultProviderId = null,
        string? defaultModelId = null,
        Func<ProviderConfig, bool>? isConfigured = null)
    {
        var enabledProviders = providers.Where(p => p.Enabled).ToList();
        if (enabledProviders.Count == 0)
        {
            var hadPrevious = !string.IsNullOrWhiteSpace(recordProviderId) || !string.IsNullOrWhiteSpace(recordModelId);
            return new ResolvedProviderModel(null, null, hadPrevious);
        }

        var enabledById = enabledProviders
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var enabledModels = availableModels
            .Where(m => !string.IsNullOrWhiteSpace(m.ProviderId) && enabledById.ContainsKey(m.ProviderId))
            .ToList();

        // 1. Jika percakapan punya ProviderId yang masih aktif, jangan pernah pasangkan dengan model milik provider lain
        if (!string.IsNullOrWhiteSpace(recordProviderId) &&
            enabledById.TryGetValue(recordProviderId, out var matchedProvider))
        {
            var exactModel = !string.IsNullOrWhiteSpace(recordModelId)
                ? enabledModels.FirstOrDefault(m =>
                    m.ProviderId.Equals(matchedProvider.Id, StringComparison.OrdinalIgnoreCase) &&
                    m.Id.Equals(recordModelId, StringComparison.OrdinalIgnoreCase))
                : null;

            if (exactModel is not null)
            {
                return new ResolvedProviderModel(matchedProvider, exactModel, false);
            }

            var fallbackModel = PickPreferredModelForProvider(matchedProvider.Id, defaultModelId, enabledModels);
            return new ResolvedProviderModel(matchedProvider, fallbackModel, !string.IsNullOrWhiteSpace(recordModelId));
        }

        // 2. Jika percakapan tidak menyimpan ProviderId tetapi menyimpan ModelId aktif, sinkronkan provider ke pemilik model tersebut
        if (string.IsNullOrWhiteSpace(recordProviderId) && !string.IsNullOrWhiteSpace(recordModelId))
        {
            var modelMatch = enabledModels.FirstOrDefault(m =>
                m.Id.Equals(recordModelId, StringComparison.OrdinalIgnoreCase));
            if (modelMatch is not null && enabledById.TryGetValue(modelMatch.ProviderId, out var ownerProvider))
            {
                return new ResolvedProviderModel(ownerProvider, modelMatch, false);
            }
        }

        // 3. Provider lama sudah dinonaktifkan/dihapus: fallback ke provider aktif default/terkonfigurasi
        var fellBack = !string.IsNullOrWhiteSpace(recordProviderId);
        var chosenProvider =
            (!string.IsNullOrWhiteSpace(defaultProviderId) && enabledById.TryGetValue(defaultProviderId, out var defProv)
                ? defProv
                : null)
            ?? (isConfigured is not null ? enabledProviders.FirstOrDefault(isConfigured) : null)
            ?? enabledProviders[0];

        var chosenModel = PickPreferredModelForProvider(chosenProvider.Id, defaultModelId, enabledModels);
        if (chosenModel is null && enabledModels.Count > 0)
        {
            chosenModel = enabledModels[0];
            if (enabledById.TryGetValue(chosenModel.ProviderId, out var modelOwner))
            {
                chosenProvider = modelOwner;
            }
        }

        return new ResolvedProviderModel(chosenProvider, chosenModel, fellBack);
    }

    public static bool IsValidActivePair(
        ProviderConfig? provider,
        ModelDescriptor? model,
        IReadOnlyList<ProviderConfig> providers)
    {
        if (provider is null || !provider.Enabled || model is null)
        {
            return false;
        }

        if (!string.Equals(model.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return providers.Any(p => p.Id.Equals(provider.Id, StringComparison.OrdinalIgnoreCase) && p.Enabled);
    }

    private static ModelDescriptor? PickPreferredModelForProvider(
        string providerId,
        string? defaultModelId,
        IReadOnlyList<ModelDescriptor> enabledModels)
    {
        if (!string.IsNullOrWhiteSpace(defaultModelId))
        {
            var preferred = enabledModels.FirstOrDefault(m =>
                m.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase) &&
                m.Id.Equals(defaultModelId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return enabledModels.FirstOrDefault(m =>
            m.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase));
    }
}
