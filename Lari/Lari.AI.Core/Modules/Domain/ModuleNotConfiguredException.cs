namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// Thrown when a module (a model provider) is enabled for the tenant but a required setting has no value, so no client can be built.
/// It is the typed, user-facing form of what used to surface as a <see cref="KeyNotFoundException"/> from a provider factory. The
/// message names the module and the missing parameters (names only, never values) and tells the operator where to set them. The
/// API maps it to HTTP 409; a run that hits it ends with <c>RunFailed</c> and the stable code <see cref="ErrorCode"/>.
/// </summary>
public sealed class ModuleNotConfiguredException : Exception
{
    /// <summary>The stable code of this failure on a <c>RunFailed</c> event, an API problem document and a document status.</summary>
    public const string ErrorCode = "provider_not_configured";

    /// <summary>Name of the module.</summary>
    public string ModuleName { get; }

    /// <summary>The required parameters that resolved to no value (host configuration, tenant configuration and default all empty).</summary>
    public IReadOnlyList<string> MissingParameters { get; }

    /// <summary>
    /// Creates the exception for a module that lacks the required parameters in <paramref name="missingParameters"/>.
    /// </summary>
    public ModuleNotConfiguredException(string moduleName, IEnumerable<string> missingParameters, Exception? inner = null)
        : this(moduleName, missingParameters.ToArray(), inner, null)
    {
    }

    private ModuleNotConfiguredException(string moduleName, string[] missing, Exception? inner, object? _)
        : base($"The provider {moduleName} is enabled but not configured: set {string.Join(", ", missing)} in Admin > Modules", inner)
    {
        ModuleName = moduleName;
        MissingParameters = missing;
    }
}
