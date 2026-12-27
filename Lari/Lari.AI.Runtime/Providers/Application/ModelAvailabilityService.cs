using System.Collections.Concurrent;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// The default <see cref="IModelAvailabilityService"/>. One request of a few output tokens per model and tenant, remembered for
/// <see cref="CacheDuration"/> when it gives a clear answer. A failure that says nothing about the model is not remembered.
/// </summary>
public sealed class ModelAvailabilityService(IChatClientProvider clients, TimeProvider? time = null) : IModelAvailabilityService
{
    /// <summary>How long a clear answer is remembered.</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);

    /// <summary>Key of <see cref="ChatOptions.AdditionalProperties"/> that marks the probe request, so a test double or a gateway can tell it from a real turn.</summary>
    public const string ProbeOption = "lari.model_probe";

    private const int MaxEntries = 512;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (ModelAvailability Value, DateTimeOffset At)> _known = new();

    /// <inheritdoc />
    public ModelAvailability? GetKnown(string tenantId, string? clientName, string modelId)
        => _known.TryGetValue(Key(tenantId, clientName, modelId), out var entry) && _time.GetUtcNow() - entry.At < CacheDuration
            ? entry.Value
            : null;

    /// <inheritdoc />
    public async Task<ModelAvailability> CheckAsync(
        string tenantId, string? clientName, string modelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return new ModelAvailability(ModelAvailabilityStatus.Unknown);
        }

        if (GetKnown(tenantId, clientName, modelId) is { } known)
        {
            return known;
        }

        ModelAvailability result;
        try
        {
            var chat = await clients.GetClientAsync(clientName, tenantId, cancellationToken).ConfigureAwait(false);
            if (chat is null)
            {
                return new ModelAvailability(ModelAvailabilityStatus.Unknown);
            }

            await chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "ok")],
                new ChatOptions
                {
                    ModelId = modelId,
                    MaxOutputTokens = 16,
                    Temperature = 0f,
                    AdditionalProperties = new AdditionalPropertiesDictionary { [ProbeOption] = true }
                },
                cancellationToken).ConfigureAwait(false);
            result = new ModelAvailability(ModelAvailabilityStatus.Available);
        }
        catch (LariException error) when (error.Category == LariErrorCategory.ModelUnavailable && !error.IsRetryable)
        {
            result = new ModelAvailability(
                ModelAvailabilityStatus.Unavailable,
                $"The provider does not offer model '{modelId}' to this account. Pick another model for the agent.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ModelAvailability(ModelAvailabilityStatus.Unknown);
        }

        Remember(tenantId, clientName, modelId, result);
        return result;
    }

    private void Remember(string tenantId, string? clientName, string modelId, ModelAvailability value)
    {
        if (_known.Count >= MaxEntries)
        {
            _known.Clear();
        }

        _known[Key(tenantId, clientName, modelId)] = (value, _time.GetUtcNow());
    }

    private static string Key(string tenantId, string? clientName, string modelId)
        => $"{tenantId}|{clientName?.Trim().ToLowerInvariant()}|{modelId.Trim().ToLowerInvariant()}";
}
