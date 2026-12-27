using System.Collections.Concurrent;
using System.Globalization;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// The entry of a model in its provider's model list (context length, capabilities), remembered per provider endpoint and model.
/// A list that cannot be read, is slow or does not name the model answers null, and the caller falls back to its configuration.
/// </summary>
internal sealed class ModelCatalogLookup(ILogger? logger, TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan FoundLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan UnknownLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Provider, string Endpoint, string Model), (LariModelInfo? Entry, DateTimeOffset Until)> _cache = new();

    public async ValueTask<LariModelInfo?> FindAsync(IChatClient client, ChatClientMetadata? metadata, CancellationToken cancellationToken)
    {
        var model = metadata?.DefaultModelId;
        if (string.IsNullOrWhiteSpace(model) || client.GetService<ILariModelProvider>() is not { } catalog)
        {
            return null;
        }

        var key = (metadata!.ProviderName ?? string.Empty, metadata.ProviderUri?.ToString() ?? string.Empty, model);
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Entry;
        }

        LariModelInfo? match = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(LookupTimeout);
            var models = await catalog.ListModelsAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            match = models.FirstOrDefault(candidate => string.Equals(candidate.Id, model, StringComparison.OrdinalIgnoreCase))
                // An alias ("claude-haiku-4-5") is listed under its dated id.
                ?? models.FirstOrDefault(candidate => IsDatedIdOf(candidate.Id, model));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(
                "The model list could not be read for model {Model} ({ErrorType}).", model, exception.GetType().Name);
        }

        _cache[key] = (match, now + (match is null ? UnknownLifetime : FoundLifetime));
        return match;
    }

    private static bool IsDatedIdOf(string listed, string alias)
        => listed.Length == alias.Length + 9
            && listed.StartsWith(alias + "-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(listed.AsSpan(alias.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _);
}
