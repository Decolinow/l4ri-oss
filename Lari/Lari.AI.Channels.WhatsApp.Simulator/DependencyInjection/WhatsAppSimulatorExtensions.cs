using System.Security.Claims;
using System.Security.Cryptography;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Ports;
using Lari.AI.Channels.WhatsApp.Simulator;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration and routes of the WhatsApp simulator.</summary>
public static class WhatsAppSimulatorExtensions
{
    /// <summary>
    /// Registers the simulator. Call it after <c>AddWhatsApp</c>. It does nothing unless <c>Modules:whatsapp:Mode</c> is
    /// <c>simulator</c>; then it replaces the Meta secrets with random ones of this process, answers the Graph API calls
    /// itself and runs the 24-hour window on the simulated clock.
    /// </summary>
    public static IServiceCollection AddWhatsAppSimulator(this IServiceCollection services)
    {
        services.TryAddSingleton<IWhatsAppSimulatorGate, ConfigurationSimulatorGate>();

        // While the simulator is on, what it prices is metered apart from real spend.
        services.Replace(ServiceDescriptor.Singleton<IWhatsAppSpendSettingsSource>(provider => new SimulatorSpendSettingsSource(
            provider.GetRequiredService<IWhatsAppSimulatorGate>(), provider.GetRequiredService<WhatsAppRulesSpendSource>())));

        services.AddOptions<WhatsAppOptions>().PostConfigure<IConfiguration>((options, configuration) =>
        {
            if (!ConfigurationSimulatorGate.IsSimulatorMode(configuration))
            {
                return;
            }

            options.AppSecret = Secret();
            options.VerifyToken = Secret();
            options.AccessToken = Secret();
            options.WabaId = "SIMULATED";
            options.PhoneNumberId = string.IsNullOrWhiteSpace(options.PhoneNumberId) ? "100000000000001" : options.PhoneNumberId;
        });

        services.TryAddSingleton<ISimulatedWebhookTransport>(provider => new InProcessWebhookTransport(provider));
        services.TryAddSingleton<WhatsAppSimulatorEngine>();
        services.AddHttpClient<WhatsAppCloudApiClient>().AddHttpMessageHandler(provider =>
            new SimulatedGraphHandler(provider.GetRequiredService<IWhatsAppSimulatorGate>(), provider));
        services.AddSingleton<IChannelOutboxDeliveryPolicy, SimulatedClockDeliveryPolicy>();
        services.AddHostedService<SimulatedStatusService>();
        return services;
    }

    /// <summary>
    /// Maps the simulator API. Nothing is mapped unless the simulator is on, and every route answers 404 if it is turned
    /// off later. Each route needs <c>lari.channels.simulate</c> in the tenant that owns the WhatsApp number.
    /// </summary>
    public static IEndpointRouteBuilder MapWhatsAppSimulator(
        this IEndpointRouteBuilder endpoints,
        string pathPrefix = "/api/admin/channels/whatsapp/simulator")
    {
        if (!endpoints.ServiceProvider.GetRequiredService<IWhatsAppSimulatorGate>().IsEnabled)
        {
            return endpoints;
        }

        var group = endpoints.MapGroup(pathPrefix).RequireAuthorization(LariPermissions.ChannelsSimulate);
        group.AddEndpointFilter(async (context, next) =>
        {
            var provider = context.HttpContext.RequestServices;
            var tenant = context.HttpContext.User.FindFirstValue(LariClaimTypes.TenantId);
            if (!await provider.GetRequiredService<IWhatsAppSimulatorGate>().RefreshAsync(context.HttpContext.RequestAborted)
                || !string.Equals(tenant, provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value.TenantId, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            try
            {
                return await next(context);
            }
            catch (KeyNotFoundException exception)
            {
                return Results.NotFound(new { message = exception.Message });
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
        });

        group.MapGet("state", (WhatsAppSimulatorEngine engine) => Results.Ok(new
        {
            simulated = true,
            phones = engine.Phones.Select(View),
            templates = engine.Templates,
            spend = engine.Spend
        }));
        group.MapPost("phones", (CreateSimulatedPhoneRequest request, WhatsAppSimulatorEngine engine) =>
            string.IsNullOrWhiteSpace(request.Name)
                ? Results.BadRequest(new { message = "A name is required." })
                : Results.Ok(View(engine.AddPhone(request.Name.Trim(), request.Number, request.Bsuid, request.OnlyBsuid))));
        group.MapGet("phones/{phoneId}/messages", (string phoneId, WhatsAppSimulatorEngine engine) =>
            engine.Conversation(phoneId) is { } messages ? Results.Ok(messages) : Results.NotFound());
        group.MapPost("inbound", async (SimulatedInbound inbound, WhatsAppSimulatorEngine engine, CancellationToken cancellationToken) =>
            Results.Ok(new { webhookStatus = await engine.SendAsync(inbound, cancellationToken) }));
        group.MapGet("timeline", (WhatsAppSimulatorEngine engine) => Results.Ok(engine.Timeline));
        group.MapPut("templates", (SimulatedTemplate template, WhatsAppSimulatorEngine engine) =>
        {
            engine.SetTemplate(template);
            return Results.NoContent();
        });
        group.MapPost("commands", RunCommandAsync);
        return endpoints;
    }

    private static async Task<IResult> RunCommandAsync(
        SimulatorCommandRequest request, WhatsAppSimulatorEngine engine, CancellationToken cancellationToken)
    {
        var phone = request.PhoneId ?? string.Empty;
        var text = request.Text ?? "teste";
        switch (request.Name)
        {
            case "advanceClock":
                engine.AdvanceClock(TimeSpan.FromHours(Math.Clamp(request.Amount ?? 25, 1, 720)));
                return Results.NoContent();
            case "failNext":
                engine.FailNext();
                return Results.NoContent();
            case "outOfOrder":
                engine.Settings.OutOfOrderStatuses = !engine.Settings.OutOfOrderStatuses;
                return Results.Ok(new { engine.Settings.OutOfOrderStatuses });
            case "repeat":
                return Status(await engine.RepeatLastAsync(cancellationToken));
            case "stale":
                return Status(await engine.SendStaleAsync(phone, text, cancellationToken));
            case "badSignature":
                return Status(await engine.SendBadSignatureAsync(phone, text, cancellationToken));
            case "unknownNumber":
                return Status(await engine.SendFromUnknownAsync(text, cancellationToken));
            case "quoteOther":
                return Status(await engine.SendQuotingOtherAsync(phone, text, cancellationToken));
            case "burst":
                return Results.Ok(new { webhookStatuses = await engine.SendBurstAsync(phone, request.Amount ?? 50, cancellationToken) });
            default:
                return Results.BadRequest(new { message = "Unknown command." });
        }

        static IResult Status(int status) => Results.Ok(new { webhookStatus = status });
    }

    private static object View(SimulatedPhone phone) => new
    {
        phone.Id,
        phone.Name,
        Number = WhatsAppSimulatorEngine.Mask(phone.Number),
        phone.Bsuid,
        phone.OnlyBsuid
    };

    private sealed class SimulatorSpendSettingsSource(IWhatsAppSimulatorGate gate, WhatsAppRulesSpendSource saved)
        : IWhatsAppSpendSettingsSource
    {
        public async ValueTask<WhatsAppSpendSettings> GetAsync(string tenantId, CancellationToken cancellationToken)
            => await saved.GetAsync(tenantId, cancellationToken) with { Simulated = await gate.RefreshAsync(cancellationToken) };
    }

    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
