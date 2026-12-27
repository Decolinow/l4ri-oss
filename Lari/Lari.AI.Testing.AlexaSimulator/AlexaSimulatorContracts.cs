using System.Net.Http.Headers;

namespace Lari.AI.Testing.AlexaSimulator;

/// <summary>The identifiers the simulator writes in requests. The verifier under test is set up with the same values.</summary>
public sealed record AlexaSimulatorOptions
{
    public string SkillId { get; init; } = "amzn1.ask.skill.00000000-0000-0000-0000-000000000001";

    public string OtherSkillId { get; init; } = "amzn1.ask.skill.00000000-0000-0000-0000-000000000002";

    /// <summary>A linked-account token the verifier must treat as valid, with the scope <c>home.voice</c>.</summary>
    public string AccessToken { get; init; } = "sim-access-token";

    /// <summary>A token the verifier must treat as revoked.</summary>
    public string RevokedAccessToken { get; init; } = "sim-revoked-token";

    /// <summary>A valid token the verifier must treat as lacking the scope <c>home.voice</c>.</summary>
    public string WrongScopeAccessToken { get; init; } = "sim-wrong-scope-token";

    public string UserId { get; init; } = "amzn1.ask.account.SIMULATOR";

    public string Locale { get; init; } = "pt-BR";

    public Uri CertificateUrl { get; init; } = new("https://s3.amazonaws.com/echo.api/sim-cert.pem");

    /// <summary>Where progressive responses go. A reserved name, so a forgotten stub never reaches Amazon.</summary>
    public Uri ApiEndpoint { get; init; } = new("https://api.alexa-simulator.test");
}

/// <summary>A request as Alexa sends it: the exact bytes and the two verification headers.</summary>
public sealed record AlexaSimulatedRequest(
    string RequestId,
    ReadOnlyMemory<byte> Body,
    string? SignatureCertChainUrl,
    string? Signature256)
{
    public const string CertificateUrlHeader = "SignatureCertChainUrl";

    public const string SignatureHeader = "Signature-256";

    /// <summary>A new HTTP message for the skill route; each call can be sent once.</summary>
    public HttpRequestMessage ToHttpRequest(string route = "/api/channels/alexa")
    {
        var content = new ByteArrayContent(Body.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        var message = new HttpRequestMessage(HttpMethod.Post, new Uri(route, UriKind.RelativeOrAbsolute))
        {
            Content = content,
        };
        if (SignatureCertChainUrl is not null)
        {
            message.Headers.TryAddWithoutValidation(CertificateUrlHeader, SignatureCertChainUrl);
        }

        if (Signature256 is not null)
        {
            message.Headers.TryAddWithoutValidation(SignatureHeader, Signature256);
        }

        return message;
    }
}

/// <summary>What the endpoint must do with the last request of a scenario.</summary>
public enum AlexaExpectedOutcome
{
    /// <summary>Verified and handled.</summary>
    Accepted,

    /// <summary>Answered with status 400.</summary>
    Rejected,

    /// <summary>Answered with the card that asks to link the account.</summary>
    LinkAccountRequired,
}

/// <summary>The check a rejected request must fail at, in the order the endpoint runs them.</summary>
public enum AlexaCheck
{
    None,
    BodySize,
    CertificateUrl,
    CertificateChain,
    Signature,
    Timestamp,
    ApplicationId,
    Replay,
    AccessToken,
}

/// <summary>Requests to send in order. All but the last must be accepted; the last has <see cref="Outcome"/>.</summary>
public sealed record AlexaScenario(
    string Name,
    IReadOnlyList<AlexaSimulatedRequest> Requests,
    AlexaExpectedOutcome Outcome,
    AlexaCheck FailedCheck = AlexaCheck.None)
{
    /// <inheritdoc />
    public override string ToString() => Name;
}
