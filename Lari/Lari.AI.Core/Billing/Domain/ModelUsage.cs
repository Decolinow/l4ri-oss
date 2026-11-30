namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Accumulated token usage and estimated cost for one model inside a
/// conversation. <see cref="Lari.AI.Core.Conversations.Domain.ChatSession.ModelUsage"/> keys these by
/// <c>providerName|modelId</c>.
/// </summary>
public sealed record ModelUsage(
    string Provider,
    string ModelId,
    TokenUsage Tokens,
    decimal Cost,
    // Calls to this model that had no price: Cost is then a lower bound for the session.
    int UnpricedCalls = 0)
{
    /// <summary>Identifies the provider and model together: the provider name, a vertical bar and the model id.</summary>
    public string Key => $"{Provider}|{ModelId}";

    /// <summary>Adds the usage of two entries.</summary>
    public static ModelUsage operator +(ModelUsage a, ModelUsage b)
        => new(a.Provider, a.ModelId, a.Tokens + b.Tokens, a.Cost + b.Cost, a.UnpricedCalls + b.UnpricedCalls);
}
