using Lari.AI.Core.Providers.Ports;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Validation of <see cref="HybridSearchConfig.RerankModelId"/> shared by every write path.</summary>
public static class RerankModelValidation
{
    /// <summary>
    /// Returns an error message when a chat-model reranker names a client that is not registered, or <c>null</c> when the
    /// configuration is acceptable. The check applies only to <see cref="RerankerKind.ChatModel"/> with a non-empty name and is
    /// skipped when no <see cref="IChatClientProvider"/> is available.
    /// </summary>
    public static string? Validate(HybridSearchConfig config, IChatClientProvider? chatClients)
    {
        if (chatClients is null
            || config.RerankerKind != RerankerKind.ChatModel
            || string.IsNullOrWhiteSpace(config.RerankModelId))
        {
            return null;
        }

        var name = config.RerankModelId.Trim();
        var registered = chatClients.GetRegisteredClientNames();
        if (registered.Any(candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var known = registered.Count == 0 ? "none" : string.Join(", ", registered);
        return $"RerankModelId '{name}' is not a registered chat client. Registered clients: {known}.";
    }
}
