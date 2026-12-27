using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Channels.Alexa;

/// <summary>Sends the short "one moment" speech while the answer is being worked out.</summary>
internal sealed class AlexaProgressiveResponder(
    IHttpClientFactory httpClients,
    ILogger<AlexaProgressiveResponder> logger,
    AlexaTestTrust? testTrust = null)
{
    private static readonly string[] ApiHosts =
        ["api.amazonalexa.com", "api.eu.amazonalexa.com", "api.fe.amazonalexa.com", "api.fe.amazon.com"];

    public async Task SendAsync(
        AlexaSystem system, string requestId, string text, CancellationToken cancellationToken)
    {
        // The endpoint comes in the request and receives a token, so only Amazon's hosts are called.
        if (!Uri.TryCreate(system.ApiEndpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps
            || !endpoint.IsDefaultPort
            || !(ApiHosts.Contains(endpoint.Host) || endpoint.Host == testTrust?.ApiHost)
            || string.IsNullOrEmpty(system.ApiAccessToken))
        {
            return;
        }

        try
        {
            using var client = httpClients.CreateClient(AlexaRequestVerifier.HttpClientName);
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "/v1/directives"))
            {
                Content = JsonContent.Create(new
                {
                    header = new { requestId },
                    directive = new { type = "VoicePlayer.Speak", speech = AlexaSpeech.Ssml(text) },
                }),
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", system.ApiAccessToken);
            using var response = await client.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Alexa refused a progressive response with status {Status}.", (int)response.StatusCode);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            // Cosmetic: the answer does not depend on it.
            logger.LogDebug(exception, "A progressive response was not sent.");
        }
    }
}
