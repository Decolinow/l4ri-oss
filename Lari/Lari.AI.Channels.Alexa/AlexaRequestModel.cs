namespace Lari.AI.Channels.Alexa;

// The part of the Alexa request envelope the channel reads.
internal sealed record AlexaEnvelope(AlexaSession? Session, AlexaContext? Context, AlexaRequest? Request);

internal sealed record AlexaSession(string? SessionId);

internal sealed record AlexaContext(AlexaSystem? System);

internal sealed record AlexaSystem(
    AlexaApplication? Application,
    AlexaUser? User,
    AlexaPerson? Person,
    AlexaDevice? Device,
    string? ApiEndpoint,
    string? ApiAccessToken);

internal sealed record AlexaApplication(string? ApplicationId);

internal sealed record AlexaUser(string? UserId, string? AccessToken);

internal sealed record AlexaPerson(string? PersonId);

internal sealed record AlexaDevice(string? DeviceId);

internal sealed record AlexaRequest(
    string? Type,
    string? RequestId,
    DateTimeOffset? Timestamp,
    AlexaIntent? Intent,
    string? Reason);

internal sealed record AlexaIntent(string? Name, Dictionary<string, AlexaSlot>? Slots);

internal sealed record AlexaSlot(string? Value);
