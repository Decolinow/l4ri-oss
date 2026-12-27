using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Providers.Google.Configuration;

/// <summary>The Vertex AI modules hold no credentials, so building one for a tenant means lending it the host's.</summary>
internal static class GoogleHostCredentials
{
    public static void Require(bool allowed, string section)
    {
        if (!allowed)
        {
            throw new LariException(
                LariErrorCategory.InvalidRequest,
                $"Google Vertex AI would use the credentials of this host, which it does not lend by default. The operator sets {section}:AllowHostCredentials to true.");
        }
    }
}
