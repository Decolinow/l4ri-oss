using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Tools.Infrastructure.InMemory;

/// <summary>A module tool provider with no tools.</summary>
public sealed class EmptyModuleToolProvider(string moduleName) : IModuleToolProvider
{
    /// <inheritdoc />
    public string ModuleName => moduleName;
    /// <inheritdoc />
    public IReadOnlyList<object> GetTools(IServiceProvider serviceProvider) => [];
}
