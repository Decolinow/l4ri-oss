using System.Collections.Concurrent;

namespace Lari.AI.Channels.Grpc.Endpoints;

/// <summary>
/// Thread-safe in-memory endpoint registry. Endpoints discovered through DI
/// (any <see cref="IGrpcAgentExecutionEndpoint"/> registration) are registered
/// on construction; additional endpoints can be registered programmatically.
/// </summary>
public sealed class GrpcEndpointRegistry : IGrpcEndpointRegistry
{
    private readonly ConcurrentDictionary<string, IGrpcAgentExecutionEndpoint> _endpoints =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates an empty registry.</summary>
    public GrpcEndpointRegistry()
    {
    }

    /// <summary>Creates a registry pre-populated with the given endpoints (the DI-registered ones).</summary>
    /// <param name="endpoints">The endpoints to register; a duplicate name makes construction throw <see cref="InvalidOperationException"/>.</param>
    public GrpcEndpointRegistry(IEnumerable<IGrpcAgentExecutionEndpoint> endpoints)
    {
        foreach (var endpoint in endpoints)
        {
            Register(endpoint);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Names are compared case-insensitively. Throws <see cref="ArgumentNullException"/> for null, <see cref="ArgumentException"/> for a blank name, and <see cref="InvalidOperationException"/> when the name is already registered.</remarks>
    public void Register(IGrpcAgentExecutionEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (string.IsNullOrWhiteSpace(endpoint.Name))
        {
            throw new ArgumentException("Endpoint name must not be empty.", nameof(endpoint));
        }

        if (!_endpoints.TryAdd(endpoint.Name, endpoint))
        {
            throw new InvalidOperationException(
                $"An endpoint named '{endpoint.Name}' is already registered.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>The name is matched case-insensitively.</remarks>
    public bool TryGet(string name, out IGrpcAgentExecutionEndpoint endpoint)
        => _endpoints.TryGetValue(name, out endpoint!);

    /// <inheritdoc/>
    /// <remarks>Sorted by name with ordinal comparison.</remarks>
    public IReadOnlyList<IGrpcAgentExecutionEndpoint> List()
        => _endpoints.Values
            .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .ToArray();
}
