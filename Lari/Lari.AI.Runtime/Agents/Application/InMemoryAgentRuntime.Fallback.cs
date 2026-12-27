using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

// Reserve models of an agent: clients built ahead of a model call so the switch itself needs no further awaiting of configuration.
public sealed partial class InMemoryAgentRuntime
{
    private sealed record FallbackClient(IChatClient Client, string ProviderName, string ModelId);

    // Carries a refused answer to the reserve-model switch; it never leaves the model loop.
    private sealed class ModelRefusedException : Exception;

    private async ValueTask<IReadOnlyList<FallbackClient>> ResolveFallbackClientsAsync(
        AgentDefinition agent, string tenantId, AgentRunId runId, CancellationToken cancellationToken)
    {
        if (agent.FallbackModels is not { Count: > 0 })
        {
            return Array.Empty<FallbackClient>();
        }

        var clients = new List<FallbackClient>(agent.FallbackModels.Count);
        foreach (var reserve in agent.FallbackModels)
        {
            if (string.IsNullOrWhiteSpace(reserve.ModelId))
            {
                continue;
            }

            var clientName = string.IsNullOrWhiteSpace(reserve.ChatClientName) ? agent.ChatClientName : reserve.ChatClientName;
            try
            {
                // The agent's provider settings belong to its own provider; a reserve on another provider takes the module defaults.
                var options = string.Equals(clientName, agent.ChatClientName, StringComparison.OrdinalIgnoreCase)
                    ? AgentProviderOptions.ForModel(agent.ProviderOptions, reserve.ModelId)
                    : null;
                var resolution = await _chatClientProvider.ResolveClientAsync(clientName, tenantId, options, cancellationToken);
                if (resolution.Client is { } client)
                {
                    clients.Add(new FallbackClient(
                        client, client.GetService<ChatClientMetadata>()?.ProviderName ?? clientName, reserve.ModelId));
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger?.LogWarning(
                    "Reserve model skipped: its client could not be built. RunId={RunId} Agent={AgentName} Provider={Provider} Model={Model} ExceptionType={ExceptionType}",
                    runId.Value, agent.Name, clientName, reserve.ModelId, exception.GetType().Name);
            }
        }

        return clients;
    }
}
