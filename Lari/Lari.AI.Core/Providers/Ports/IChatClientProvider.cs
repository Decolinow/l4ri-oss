using Lari.AI.Core.Agents.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>Resolves the registered chat clients by name.</summary>
public interface IChatClientProvider
{
    /// <summary>
    /// Returns the client with the given name, or the default client when <paramref name="name"/> is <c>null</c>; <c>null</c> when there is none.
    /// </summary>
    IChatClient? GetClient(string? name = null);

    /// <summary>Returns the names of the registered clients.</summary>
    IReadOnlyList<string> GetRegisteredClientNames();

    /// <summary>
    /// Returns the client for the tenant. The default implementation ignores the tenant and calls <see cref="GetClient"/>.
    /// </summary>
    ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
    {
        return new ValueTask<IChatClient?>(GetClient(name));
    }

    /// <summary>
    /// Resolves the client for one agent run with the agent's provider settings applied over the tenant's module
    /// configuration (<see cref="Lari.AI.Core.Agents.Domain.AgentDefinition.ProviderOptions"/>). Two agents with different
    /// settings never share a client. The default implementation ignores <paramref name="agentOptions"/>: a provider that is
    /// not tenant-aware has no module configuration to layer them over.
    /// </summary>
    ValueTask<IChatClient?> GetClientAsync(
        string? name,
        string? tenantId,
        IReadOnlyDictionary<string, string>? agentOptions,
        CancellationToken cancellationToken = default)
    {
        return GetClientAsync(name, tenantId, cancellationToken);
    }

    /// <summary>
    /// Like <see cref="GetClientAsync(string?, string?, IReadOnlyDictionary{string, string}?, CancellationToken)"/>, and also
    /// reports which of the agent's options were applied and which were ignored, so the runtime can show a run what it used.
    /// The default implementation reports nothing applied.
    /// </summary>
    async ValueTask<ChatClientResolution> ResolveClientAsync(
        string? name,
        string? tenantId,
        IReadOnlyDictionary<string, string>? agentOptions,
        CancellationToken cancellationToken = default)
    {
        return new ChatClientResolution(await GetClientAsync(name, tenantId, agentOptions, cancellationToken));
    }
}

/// <summary>The outcome of resolving a chat client for an agent run.</summary>
/// <param name="Client">The client, or <see langword="null"/> when none resolves.</param>
/// <param name="AppliedOptions">The agent provider options that took effect (normalised, never secret).</param>
/// <param name="IgnoredOptions">The agent provider options that were not applied as given, with the reason.</param>
public sealed record ChatClientResolution(
    IChatClient? Client,
    IReadOnlyDictionary<string, string>? AppliedOptions = null,
    IReadOnlyList<AgentProviderOptionIssue>? IgnoredOptions = null)
{
    /// <summary>True when the agent's options changed the client or some were ignored.</summary>
    public bool HasOptionDetails => AppliedOptions is { Count: > 0 } || IgnoredOptions is { Count: > 0 };
}
