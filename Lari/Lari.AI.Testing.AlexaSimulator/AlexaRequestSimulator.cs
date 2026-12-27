using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Testing.AlexaSimulator;

/// <summary>What a request says, before it is serialized and signed.</summary>
public sealed record AlexaRequestSpec
{
    /// <summary><c>LaunchRequest</c>, <c>IntentRequest</c> or <c>SessionEndedRequest</c>.</summary>
    public string Type { get; init; } = "LaunchRequest";

    public string? IntentName { get; init; }

    /// <summary>The value of the <c>query</c> slot.</summary>
    public string? Query { get; init; }

    public string? PersonId { get; init; }

    public string SessionId { get; init; } = "amzn1.echo-api.session.simulator";

    public bool NewSession { get; init; }

    public string? RequestId { get; init; }

    /// <summary>The linked-account token; null sends none.</summary>
    public string? AccessToken { get; init; }

    public string? ApplicationId { get; init; }

    /// <summary>How far the request timestamp is from the simulator clock.</summary>
    public TimeSpan TimestampOffset { get; init; }

    /// <summary>Extra characters in the session attributes, to make the body large.</summary>
    public int Padding { get; init; }
}

/// <summary>
/// Builds requests signed with a test certificate chain. Give the verifier the same <see cref="TimeProvider"/> and
/// <see cref="AlexaTestCertificates.Root"/> as its only trusted root.
/// </summary>
public sealed class AlexaRequestSimulator : IDisposable
{
    private readonly TimeProvider _timeProvider;

    public AlexaRequestSimulator(AlexaSimulatorOptions? options = null, TimeProvider? timeProvider = null)
    {
        Options = options ?? new AlexaSimulatorOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        Certificates = new AlexaTestCertificates(_timeProvider);
    }

    public AlexaSimulatorOptions Options { get; }

    public AlexaTestCertificates Certificates { get; }

    public AlexaRequestSpec Launch() => Linked() with { Type = "LaunchRequest", NewSession = true };

    public AlexaRequestSpec Ask(string query) => Intent("AskIntent") with { Query = query };

    public AlexaRequestSpec Resume() => Intent("ResumeIntent");

    public AlexaRequestSpec Stop() => Intent("AMAZON.StopIntent");

    public AlexaRequestSpec Cancel() => Intent("AMAZON.CancelIntent");

    /// <summary>Speech without a carrier phrase: Alexa sends no text.</summary>
    public AlexaRequestSpec Fallback() => Intent("AMAZON.FallbackIntent");

    public AlexaRequestSpec SessionEnded() => Linked() with { Type = "SessionEndedRequest" };

    /// <summary>A correctly signed request.</summary>
    public AlexaSimulatedRequest Create(AlexaRequestSpec spec)
        => Create(spec, Certificates.Valid, Options.CertificateUrl.OriginalString);

    /// <summary>A request signed by the given certificate, announcing the given chain URL.</summary>
    public AlexaSimulatedRequest Create(AlexaRequestSpec spec, AlexaSigningCertificate certificate, string certificateUrl)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(certificate);
        var requestId = spec.RequestId ?? $"amzn1.echo-api.request.{Guid.NewGuid()}";
        var body = JsonSerializer.SerializeToUtf8Bytes(Envelope(spec, requestId));
        return new AlexaSimulatedRequest(requestId, body, certificateUrl, certificate.Sign(body));
    }

    /// <inheritdoc />
    public void Dispose() => Certificates.Dispose();

    private AlexaRequestSpec Linked() => new() { AccessToken = Options.AccessToken };

    private AlexaRequestSpec Intent(string name) => Linked() with { Type = "IntentRequest", IntentName = name };

    private JsonObject Envelope(AlexaRequestSpec spec, string requestId)
    {
        var applicationId = spec.ApplicationId ?? Options.SkillId;
        var request = new JsonObject
        {
            ["type"] = spec.Type,
            ["requestId"] = requestId,
            ["timestamp"] = (_timeProvider.GetUtcNow() + spec.TimestampOffset).UtcDateTime
                .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["locale"] = Options.Locale,
        };
        if (spec.IntentName is not null)
        {
            var intent = new JsonObject { ["name"] = spec.IntentName, ["confirmationStatus"] = "NONE" };
            if (spec.Query is not null)
            {
                intent["slots"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["name"] = "query", ["value"] = spec.Query },
                };
            }

            request["intent"] = intent;
        }

        if (spec.Type == "SessionEndedRequest")
        {
            request["reason"] = "USER_INITIATED";
        }

        var system = new JsonObject
        {
            ["application"] = new JsonObject { ["applicationId"] = applicationId },
            ["user"] = User(spec),
            ["device"] = new JsonObject
            {
                ["deviceId"] = "amzn1.ask.device.SIMULATOR",
                ["supportedInterfaces"] = new JsonObject(),
            },
            ["apiEndpoint"] = Options.ApiEndpoint.GetLeftPart(UriPartial.Authority),
            ["apiAccessToken"] = "sim-api-access-token",
        };
        if (spec.PersonId is not null)
        {
            system["person"] = new JsonObject { ["personId"] = spec.PersonId };
        }

        var attributes = new JsonObject();
        if (spec.Padding > 0)
        {
            attributes["padding"] = new string('x', spec.Padding);
        }

        return new JsonObject
        {
            ["version"] = "1.0",
            ["session"] = new JsonObject
            {
                ["new"] = spec.NewSession,
                ["sessionId"] = spec.SessionId,
                ["application"] = new JsonObject { ["applicationId"] = applicationId },
                ["attributes"] = attributes,
                ["user"] = User(spec),
            },
            ["context"] = new JsonObject { ["System"] = system },
            ["request"] = request,
        };
    }

    private JsonObject User(AlexaRequestSpec spec)
    {
        var user = new JsonObject { ["userId"] = Options.UserId };
        if (spec.AccessToken is not null)
        {
            user["accessToken"] = spec.AccessToken;
        }

        return user;
    }
}
