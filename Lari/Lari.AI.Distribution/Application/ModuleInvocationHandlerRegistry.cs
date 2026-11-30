using System.Collections.Concurrent;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Application;

/// <summary>
/// Thread-safe, in-memory <see cref="IModuleInvocationHandlerRegistry"/>: one handler per capability, looked up case-insensitively.
/// </summary>
public sealed class ModuleInvocationHandlerRegistry : IModuleInvocationHandlerRegistry
{
    private readonly ConcurrentDictionary<string, IModuleInvocationHandler> _handlers =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="DistributionException"/> with <see cref="DistributionErrorCode.InvalidRequest"/> when a handler is already registered for the capability, and <see cref="ArgumentNullException"/> for a null handler.</remarks>
    public void Register(IModuleInvocationHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        if (!_handlers.TryAdd(handler.Capability, handler))
        {
            throw new DistributionException(
                DistributionErrorCode.InvalidRequest,
                $"A module invocation handler for capability '{handler.Capability}' is already registered.");
        }
    }

    /// <inheritdoc/>
    public bool TryGet(string capability, out IModuleInvocationHandler handler)
        => _handlers.TryGetValue(capability, out handler!);
}
