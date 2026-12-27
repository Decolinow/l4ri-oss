using Lari.AI.Channels.Alexa;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Voice.Links;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composition root of the Alexa skill channel.</summary>
public static class AlexaServiceExtensions
{
    /// <summary>
    /// Registers the channel with the options <c>Modules:alexa:*</c>. It stays off until <c>Enabled</c>, a skill id and a
    /// tenant are configured. Linked-account tokens are accepted when the host also adds the account-linking server, and a voice
    /// is a visitor until its person links it with a code. Links are kept in memory unless a persistence package registers its own
    /// <see cref="IVoiceLinkStore"/>.
    /// </summary>
    public static IServiceCollection AddAlexaSkill(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor("alexa", ModuleCategory.Channels, "Alexa", "Alexa custom skill; off by default.")
        {
            Parameters =
            [
                ModuleParameterDefinition.HostOnly("Enabled", "Enabled", "Turns the channel on. Read from host configuration at start.", "false", ModuleParameterType.Bool),
                ModuleParameterDefinition.HostOnly("SkillId", "Skill ID", "Id of the skill; requests of other skills are refused.", null),
                ModuleParameterDefinition.HostOnly("TenantId", "Tenant ID", "Tenant the skill serves.", null),
                ModuleParameterDefinition.HostOnly("RouterAgentId", "Router agent ID", "Agent that answers linked people.", null),
                ModuleParameterDefinition.HostOnly("VisitorAgentId", "Visitor agent ID", "Agent that answers unrecognized voices; empty refuses them.", null)
            ]
        });

        services.AddOptions<AlexaOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                var section = config.GetSection("Modules:alexa");
                options.Enabled = bool.TryParse(section["Enabled"], out var enabled) && enabled;
                options.SkillId = section["SkillId"]?.Trim();
                options.TenantId = section["TenantId"]?.Trim();
                options.RouterAgentId = Guid.TryParse(section["RouterAgentId"], out var router) ? router : null;
                options.VisitorAgentId = Guid.TryParse(section["VisitorAgentId"], out var visitor) ? visitor : null;
            });

        services.AddHttpClient(AlexaRequestVerifier.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(3);
                client.MaxResponseContentBufferSize = 64 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });

        // Factories, because the constructors have optional dependencies.
        services.TryAddSingleton<IVoiceLinkStore, InMemoryVoiceLinkStore>();
        services.TryAddSingleton(provider => ActivatorUtilities.CreateInstance<VoiceLinkService>(provider));
        services.TryAddSingleton<IAlexaAccessTokenValidator>(
            provider => ActivatorUtilities.CreateInstance<OAuthAlexaAccessTokens>(provider));
        services.TryAddSingleton<IAlexaSpeakerResolver>(
            provider => ActivatorUtilities.CreateInstance<LinkedAlexaSpeakers>(provider));
        services.TryAddSingleton(provider => ActivatorUtilities.CreateInstance<AlexaRequestVerifier>(provider));
        services.TryAddSingleton(provider => ActivatorUtilities.CreateInstance<AlexaVoiceRuns>(provider));
        services.TryAddSingleton(provider => ActivatorUtilities.CreateInstance<AlexaProgressiveResponder>(provider));
        services.TryAddSingleton<IAlexaSpendGate>(provider => ActivatorUtilities.CreateInstance<BudgetAlexaSpendGate>(provider));
        services.TryAddSingleton(provider => ActivatorUtilities.CreateInstance<AlexaSkillHandler>(provider));
        return services;
    }

    /// <summary>
    /// Maps the skill <c>POST</c>. It is anonymous to ASP.NET Core and authenticated by the request signature; it
    /// answers 404 while the channel is off. Replayed requests are remembered in each replica's memory, so with several replicas
    /// one may be accepted once by each while its timestamp is still fresh.
    /// </summary>
    public static IEndpointRouteBuilder MapAlexaSkill(this IEndpointRouteBuilder endpoints, string path = "/api/channels/alexa")
    {
        endpoints.MapPost(path, HandleAsync).AllowAnonymous();
        return endpoints;
    }

    private static async Task<IResult> HandleAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var services = request.HttpContext.RequestServices;
        if (!services.GetRequiredService<IOptions<AlexaOptions>>().Value.IsOn)
        {
            return Results.NotFound();
        }

        using var body = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            body.Write(chunk, 0, read);
            if (body.Length > AlexaRequestVerifier.MaxBodyBytes)
            {
                // Enough to fail the size check; the rest is not read.
                break;
            }
        }

        var result = await services.GetRequiredService<AlexaSkillHandler>().HandleAsync(
            body.ToArray(),
            request.Headers["SignatureCertChainUrl"],
            request.Headers["Signature-256"],
            cancellationToken);
        return result.Body is null ? Results.StatusCode(result.Status) : Results.Json(result.Body, statusCode: result.Status);
    }
}
