using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Providers.Google.Configuration;

/// <summary>Applies the operator endpoint list to the endpoint a Vertex AI client will connect to.</summary>
internal static class VertexAIEndpointPolicy
{
    /// <summary>
    /// Checks the <see cref="VertexAIOptions.ApiEndpoint"/> (or, when none is set, the endpoint derived from the
    /// location) against <see cref="GoogleVertexHostPolicy.AllowedApiEndpoints"/>. The value is normalized first, so
    /// <c>host</c>, <c>host:443</c> and <c>https://host</c> are the same endpoint.
    /// </summary>
    public static void Validate(VertexAIOptions options, GoogleVertexHostPolicy? policy)
    {
        var endpoint = string.IsNullOrWhiteSpace(options.ApiEndpoint)
            ? $"{options.Location}-aiplatform.googleapis.com"
            : options.ApiEndpoint;
        ProviderEndpointPolicy.ValidateEndpointHost(endpoint, (policy ?? new GoogleVertexHostPolicy()).AllowedApiEndpoints, "Vertex AI");
    }
}
