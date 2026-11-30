namespace Lari.AI.Distribution.Ports;

/// <summary>Registry of <see cref="IControlPlaneQueryHandler"/> instances by capability.</summary>
public interface IControlPlaneQueryHandlerRegistry
{
    /// <summary>Registers a handler under its capability.</summary>
    /// <param name="handler">The handler to add.</param>
    void Register(IControlPlaneQueryHandler handler);

    /// <summary>Looks up the handler of a capability.</summary>
    /// <param name="capability">The capability name.</param>
    /// <param name="handler">The handler when found.</param>
    /// <returns><see langword="true"/> when a handler is registered for the capability.</returns>
    bool TryGet(string capability, out IControlPlaneQueryHandler handler);
}
