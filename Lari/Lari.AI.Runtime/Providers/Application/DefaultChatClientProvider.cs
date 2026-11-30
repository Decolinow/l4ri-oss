using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>The default <see cref="IChatClientProvider"/>: keeps the registered chat clients by name.</summary>
public sealed class DefaultChatClientProvider : IChatClientProvider
{
    private readonly ConcurrentDictionary<string, IChatClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private IChatClient? _defaultClient;

    private readonly Microsoft.Extensions.Logging.ILogger<DefaultChatClientProvider>? _logger;

    /// <summary>Creates the provider with an optional default client.</summary>
    public DefaultChatClientProvider(
        IChatClient? defaultClient = null,
        Microsoft.Extensions.Logging.ILogger<DefaultChatClientProvider>? logger = null)
    {
        _defaultClient = defaultClient;
        _logger = logger;
    }

    /// <summary>Registers the client under the name.</summary>
    public void RegisterClient(string name, IChatClient client)
    {
        _clients[name] = client;
        _defaultClient ??= client;
    }

    /// <inheritdoc />
    public IChatClient? GetClient(string? name = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return _defaultClient;
        }

        if (_clients.TryGetValue(name, out var client))
        {
            return client;
        }

        // The caller asked for a specific client. Serving the default instead
        // silently attributes the call's usage and cost to the wrong model.
        if (_defaultClient is not null)
        {
            _logger?.LogWarning(
                "Chat client {ClientName} is not registered; falling back to the default client. Usage for this call is attributed to the default client.",
                name);
        }

        return _defaultClient;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetRegisteredClientNames()
        => _clients.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
}
