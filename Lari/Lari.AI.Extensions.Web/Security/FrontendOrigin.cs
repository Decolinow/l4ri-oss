using Microsoft.Extensions.Configuration;

namespace Lari.AI.Api.Security;

/// <summary>
/// Resolves the browser frontend origin used for OAuth redirects. The default matches the
/// reference host and the frontend development server.
/// </summary>
internal static class FrontendOrigin
{
    public const string DefaultBaseUrl = "http://localhost:3000";

    public static string Resolve(IConfiguration configuration)
    {
        var configured = configuration["Frontend:BaseUrl"];
        return (string.IsNullOrWhiteSpace(configured) ? DefaultBaseUrl : configured).TrimEnd('/');
    }
}
