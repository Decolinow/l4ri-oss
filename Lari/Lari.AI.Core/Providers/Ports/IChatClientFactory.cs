using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>Creates the chat clients of one provider module.</summary>
public interface IChatClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
