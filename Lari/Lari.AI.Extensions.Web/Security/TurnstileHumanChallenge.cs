using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Lari.AI.Api.Security;

/// <summary>
/// The <c>Lari:HumanChallenge</c> settings. The challenge is off until both keys are set; the secret key belongs in a secret or an
/// environment variable, never in a committed file.
/// </summary>
public sealed class LariHumanChallengeOptions
{
    /// <summary>Configuration section the options are bound from.</summary>
    public const string SectionName = "Lari:HumanChallenge";

    /// <summary>Public key of the Turnstile widget.</summary>
    public string? SiteKey { get; set; }

    /// <summary>Secret key the answers are checked with. Never logged.</summary>
    public string? SecretKey { get; set; }

    /// <summary>Failed sign-ins of one identifier after which the challenge is asked for. Default 3; at least 1.</summary>
    public int AfterFailures { get; set; } = 3;

    /// <summary>Whether both keys are set.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(SiteKey) && !string.IsNullOrWhiteSpace(SecretKey);
}

/// <summary>Checks Cloudflare Turnstile answers.</summary>
public sealed class TurnstileHumanChallengeVerifier : IHumanChallengeVerifier
{
    /// <summary>Name of the HTTP client the verifier asks its factory for.</summary>
    public const string HttpClientName = "lari-turnstile";
    private static readonly Uri VerifyUri = new("https://challenges.cloudflare.com/turnstile/v0/siteverify");
    private readonly IHttpClientFactory _clients;
    private readonly LariHumanChallengeOptions _options;
    private readonly ILogger<TurnstileHumanChallengeVerifier> _logger;

    /// <summary>Creates the verifier.</summary>
    /// <exception cref="InvalidOperationException">A key is missing.</exception>
    public TurnstileHumanChallengeVerifier(
        IHttpClientFactory clients,
        LariHumanChallengeOptions options,
        ILogger<TurnstileHumanChallengeVerifier> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsConfigured)
        {
            throw new InvalidOperationException("Lari:HumanChallenge needs SiteKey and SecretKey.");
        }

        _clients = clients;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Provider => "turnstile";

    /// <inheritdoc />
    public string SiteKey => _options.SiteKey!;

    /// <inheritdoc />
    public int AfterFailures => Math.Max(1, _options.AfterFailures);

    /// <inheritdoc />
    public async ValueTask<bool> VerifyAsync(string response, string? remoteIp, CancellationToken cancellationToken = default)
    {
        // The provider's answers are at most 2048 characters.
        if (string.IsNullOrWhiteSpace(response) || response.Length > 2048)
        {
            return false;
        }

        var form = new Dictionary<string, string> { ["secret"] = _options.SecretKey!, ["response"] = response };
        if (!string.IsNullOrEmpty(remoteIp))
        {
            form["remoteip"] = remoteIp;
        }

        try
        {
            using var client = _clients.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(10);
            using var content = new FormUrlEncodedContent(form);
            using var reply = await client.PostAsync(VerifyUri, content, cancellationToken);
            if (!reply.IsSuccessStatusCode)
            {
                return false;
            }

            using var document = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException
            && !cancellationToken.IsCancellationRequested)
        {
            // Only the type: the request carries the secret.
            _logger.LogWarning("The human challenge could not be checked ({Error}).", exception.GetType().Name);
            return false;
        }
    }
}
