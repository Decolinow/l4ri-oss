namespace Lari.AI.Core.Tools.Ports;

/// <summary>Supplies the tools of a module to the registry.</summary>
public interface IModuleToolProvider
{
    /// <summary>Name of the module.</summary>
    string ModuleName { get; }
    /// <summary>
    /// Returns the objects that implement the module tools (see <see cref="LariToolAttribute"/>).
    /// </summary>
    IReadOnlyList<object> GetTools(IServiceProvider serviceProvider);
}
