using Lari.AI.Core.Billing.Catalog;

namespace Lari.AI.Core.Providers.Domain;

/// <summary>
/// One model a provider offers. <c>Kind</c> is one of <see cref="PricingKinds.All"/> (the vocabulary of the price catalog:
/// <c>chat</c>, <c>embedding</c>, <c>image</c>, <c>speech</c>, <c>transcription</c>, <c>video</c>, ...) and defaults to
/// <c>chat</c>, so a list a chat client returns needs no change.
/// </summary>
public sealed record LariModelInfo(
    string Id,
    string Name,
    string? Description = null,
    long? ContextLength = null,
    decimal? PricingPrompt = null,
    decimal? PricingCompletion = null,
    IReadOnlyList<string>? SupportedParameters = null,
    string? Lifecycle = null,
    DateTimeOffset? DeprecatedAt = null,
    DateTimeOffset? RetiresAt = null,
    IReadOnlyDictionary<string, bool>? Capabilities = null,
    string Kind = PricingKinds.Chat);
