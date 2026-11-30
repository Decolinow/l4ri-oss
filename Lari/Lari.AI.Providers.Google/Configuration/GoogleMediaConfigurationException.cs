namespace Lari.AI.Providers.Google.Configuration;

/// <summary>Stable failure codes of the <c>google-media</c> module.</summary>
public static class GoogleMediaErrorCodes
{
    /// <summary>A model id the call needs is not configured. Permanent until the module parameter is set; never retried.</summary>
    public const string ModelNotConfigured = "google_media_model_not_configured";
}

/// <summary>
/// The <c>google-media</c> module is missing configuration that a call needs. It is thrown before any request is sent,
/// so nothing was billed, and retrying cannot help until the configuration changes.
/// </summary>
public sealed class GoogleMediaConfigurationException(string code, string parameterName, string message)
    : InvalidOperationException(message)
{
    /// <summary>The stable failure code, one of <see cref="GoogleMediaErrorCodes"/>.</summary>
    public string Code { get; } = code;

    /// <summary>The module parameter that has to be set.</summary>
    public string ParameterName { get; } = parameterName;

    internal static GoogleMediaConfigurationException ModelNotConfigured(string parameterName, string purpose)
        => new(
            GoogleMediaErrorCodes.ModelNotConfigured,
            parameterName,
            $"The google-media module has no '{parameterName}' configured for {purpose}. Set it to a model id that is available in your Vertex AI project.");
}
