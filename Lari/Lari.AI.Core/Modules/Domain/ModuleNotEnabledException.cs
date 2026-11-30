namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// Thrown when runtime code attempts to use a module that is not enabled
/// for the current tenant. The caller should translate this into an
/// appropriate HTTP response (400/403) at the API boundary.
/// </summary>
public sealed class ModuleNotEnabledException : Exception
{
    /// <summary>Name of the module.</summary>
    public string ModuleName { get; }

    /// <summary>Creates the exception for a module that is not enabled for the tenant.</summary>
    public ModuleNotEnabledException(string moduleName)
        : base($"Module '{moduleName}' is not enabled for the current tenant.")
    {
        ModuleName = moduleName;
    }

    /// <summary>Creates the exception with a custom message.</summary>
    public ModuleNotEnabledException(string moduleName, string message)
        : base(message)
    {
        ModuleName = moduleName;
    }

    /// <summary>Creates the exception with a custom message and the exception that caused it.</summary>
    public ModuleNotEnabledException(string moduleName, string message, Exception inner)
        : base(message, inner)
    {
        ModuleName = moduleName;
    }
}
