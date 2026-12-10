using System.Net;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Providers.Google.Media;

/// <summary>Builds the <see cref="LariException"/> that the Imagen and Veo clients throw for a failure of the provider.</summary>
internal static class GoogleMediaErrors
{
    /// <summary>A non-success HTTP answer: 401 and 403 are unauthorized, 429 rate limited, 408, 502, 503 and 504 model unavailable, 400, 404 and 422 invalid request, anything else a provider error.</summary>
    internal static LariException Http(string description, HttpStatusCode status, string payload)
        => new(CategoryOf(status), $"{description} ({(int)status}): {Bounded(payload)}");

    /// <summary>A Veo operation that finished with an error, or a result asked for before the operation completed.</summary>
    internal static LariException Operation(LariErrorCategory category, string message)
        => new(category, message);

    internal static string Bounded(string payload)
        => string.IsNullOrWhiteSpace(payload) ? "provider returned no details" : payload[..Math.Min(payload.Length, 500)];

    private static LariErrorCategory CategoryOf(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LariErrorCategory.Unauthorized,
        HttpStatusCode.TooManyRequests => LariErrorCategory.RateLimited,
        HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => LariErrorCategory.ModelUnavailable,
        HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity => LariErrorCategory.InvalidRequest,
        _ => LariErrorCategory.ProviderError
    };
}
