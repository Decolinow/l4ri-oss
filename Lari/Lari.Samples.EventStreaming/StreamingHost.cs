using Confluent.Kafka;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Observability.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Data.Streaming;
using Lari.AI.Data.Streaming.Kafka;
using Lari.AI.Runtime.DependencyInjection;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.Samples.EventStreaming;

/// <summary>The two tenants of the sample and the marker texts the scripted model reacts to.</summary>
public static class StreamingNames
{
    /// <summary>The tenant whose events reach the Kafka route.</summary>
    public const string TenantA = "tenant-a";

    /// <summary>A second tenant, whose events the Kafka route must not receive.</summary>
    public const string TenantB = "tenant-b";

    /// <summary>Marker in the specialist's system prompt.</summary>
    public const string SpecialistMarker = "ROLE:SPECIALIST";

    /// <summary>Marker in the tenant B agent's system prompt.</summary>
    public const string TenantBMarker = "ROLE:TENANT-B";

    /// <summary>The event types the Kafka route forwards (the others are filtered out on purpose).</summary>
    public static readonly string[] KafkaEventTypes =
    [
        "ToolCallRequested", "ApprovalRequested", "ToolCallCompleted", "DelegationStarted", "DelegationCompleted", "UsageRecorded", "RunCompleted"
    ];
}

/// <summary>Options of <see cref="StreamingHost"/>.</summary>
public sealed class StreamingHostOptions
{
    /// <summary>The file the offline Kafka-shaped producer appends to.</summary>
    public required string RecordsPath { get; init; }

    /// <summary>
    /// A broker address for the real mode (from <c>LARI_SAMPLE_KAFKA_BOOTSTRAP</c>). When null the sample never builds a
    /// broker-backed sink: the real <c>KafkaEventSink</c> publishes through the file producer.
    /// </summary>
    public string? KafkaBootstrap { get; init; }
}

/// <summary>
/// The producer side: an ASP.NET Core host on a loopback port that composes the sample host, the web API with the run hub,
/// the event router with three sinks and a scripted agent team. Nothing listens outside the machine.
/// </summary>
public sealed class StreamingHost : IAsyncDisposable
{
    private StreamingHost(WebApplication app, CollectingSink console, FileKafkaProducer? producer, ScriptedChatClient chat, Uri baseAddress)
    {
        App = app;
        Console = console;
        Producer = producer;
        Chat = chat;
        BaseAddress = baseAddress;
    }

    /// <summary>The running application.</summary>
    public WebApplication App { get; }

    /// <summary>The custom <c>console</c> sink.</summary>
    public CollectingSink Console { get; }

    /// <summary>The offline producer behind the Kafka sink; null in real mode.</summary>
    public FileKafkaProducer? Producer { get; }

    /// <summary>The scripted model, to inspect what it was sent.</summary>
    public ScriptedChatClient Chat { get; }

    /// <summary>The loopback address of the host, for example <c>http://127.0.0.1:5000/</c>.</summary>
    public Uri BaseAddress { get; }

    /// <summary>The run hub address.</summary>
    public Uri HubAddress => new(BaseAddress, "hubs/lari/runs");

    /// <summary>Builds, starts and seeds the host.</summary>
    public static async Task<StreamingHost> StartAsync(StreamingHostOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var chat = new ScriptedChatClient();
        chat.WhenRequest(request => HasSystemMarker(request, StreamingNames.SpecialistMarker)
            ? ScriptStep.Text("Order ORD-1001 is eligible for a refund.")
            : null);
        chat.WhenRequest(request => HasSystemMarker(request, StreamingNames.TenantBMarker)
            ? ScriptStep.Text("Tenant B status: all quiet.")
            : null);
        chat.Then(
            ScriptStep.ToolCall("delegate_to_specialist", new Dictionary<string, object?> { ["task"] = "Is order ORD-1001 refundable?" }, "call-delegate-1"),
            ScriptStep.ToolCall("lookup_order", new Dictionary<string, object?> { ["orderId"] = "ORD-1001" }, "call-lookup-1"),
            ScriptStep.ToolCall("refund_order", new Dictionary<string, object?> { ["orderId"] = "ORD-1001", ["reason"] = "damaged item" }, "call-refund-1"),
            ScriptStep.Text("Refund for ORD-1001 is done."));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Host.UseDefaultServiceProvider(o => o.ValidateScopes = true);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            // Lets /api/auth/bootstrap create the first user of these two synthetic tenants.
            ["Authentication:TenantBootstrapAllowlist"] = $"{StreamingNames.TenantA},{StreamingNames.TenantB}",
            ["Frontend:BaseUrl"] = string.Empty
        });

        var services = builder.Services;
        services.AddLariSampleHost(new SampleOptions { ChatClient = chat });
        services.AddLariWebApi().AddControllersAsServices();
        services.AddLariSystemStatus(builder.Configuration);
        // Off until Lari:Guardrails:Mode is set; without it a configured mode would be ignored.
        services.AddLariGuardrails(builder.Configuration);
        // Detailed hub errors put the server-side reason in the error a client sees (without it the client reads only
        // "An unexpected error occurred"). Fine for a loopback demo; keep it off on a host that serves other people.
        services.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(o => o.EnableDetailedErrors = true);
        // UseLariWebApi maps /api/lari/status, which needs this service. AddLariWeb registers it too, but it also registers
        // the provider store and module registry that the sample host already added, so only the status service is added.
        services.AddSingleton<ILariStatusService, DefaultLariStatusService>();
        services.AddLariCoreAuthentication(builder.Configuration);
        services.AddLariCoreAuthorization();
        services.AddLariCoreRateLimiting();
        services.AddCors();
        // AddLariWebApi brings the personal access token and webhook controllers, so their services are required.
        services.AddLariPersonalAccessTokens();
        services.AddLariWebhooks(builder.Configuration);

        // The durable history sink (the hub replays from it), the custom console sink and the Kafka sink.
        services.AddLariPersistentRunEventHistoryStreaming();
        var console = new CollectingSink();
        services.AddSingleton<ILariEventSink>(console);

        FileKafkaProducer? producer = null;
        void ConfigureKafka(KafkaStreamingOptions kafka)
        {
            kafka.DefaultTopic = "lari-events";
            kafka.TopicMap["ToolCallRequested"] = "lari-tool-calls";
        }

        if (options.KafkaBootstrap is { Length: > 0 } bootstrap)
        {
            // Real mode only: the sink builds its own broker-backed producer from these options.
            services.AddLariKafkaEventSink(kafka =>
            {
                ConfigureKafka(kafka);
                kafka.BootstrapServers = bootstrap;
            });
        }
        else
        {
            producer = new FileKafkaProducer(options.RecordsPath);
            // The public producer seam: the real KafkaEventSink, a fake producer, no broker.
            services.AddLariKafkaEventSink(_ => producer, ConfigureKafka);
        }

        // Routes. The Kafka route is configured here, before the package adds its catch-all default, so the filters win.
        services.Configure<StreamingOptions>(streaming =>
        {
            streaming.Routes.Add(new SinkRouteOptions { SinkName = CollectingSink.SinkName });
            streaming.Routes.Add(new SinkRouteOptions
            {
                SinkName = KafkaEventSink.SinkName,
                IncludedEventTypes = [.. StreamingNames.KafkaEventTypes],
                MetadataFilters = { ["TenantId"] = StreamingNames.TenantA }
            });
        });

        var app = builder.Build();
        app.UseLariWebApi();
        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var host = new StreamingHost(app, console, producer, chat, new Uri(address.EndsWith('/') ? address : address + "/"));
        await host.SeedAsync().ConfigureAwait(false);
        return host;
    }

    /// <summary>The routes the router uses, one line each, for printing.</summary>
    public IReadOnlyList<string> DescribeRoutes()
    {
        var routes = App.Services.GetRequiredService<IOptions<StreamingOptions>>().Value.Routes;
        return routes.Select(route =>
        {
            var types = route.IncludedEventTypes.Count == 0 ? "all event types" : $"{route.IncludedEventTypes.Count} event types";
            var filters = route.MetadataFilters.Count == 0
                ? "no filter"
                : string.Join(", ", route.MetadataFilters.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}={f.Value}"));
            return $"{route.SinkName,-16} {types}; {filters}";
        }).OrderBy(line => line, StringComparer.Ordinal).ToList();
    }

    private async Task SeedAsync()
    {
        var provider = App.Services;
        await InMemoryToolRegistryRegisterAsync().ConfigureAwait(false);

        // The built-in registry; the composite registry lists managed (tenant-owned) tools too and needs a tenant.
        var tools = await provider.GetRequiredService<InMemoryToolRegistry>().ListAsync(ToolQuery.All).ConfigureAwait(false);
        var registry = provider.GetRequiredService<IMutableAgentRegistry>();

        foreach (var tenant in new[] { StreamingNames.TenantA, StreamingNames.TenantB })
        {
            await provider.EnableSampleModulesAsync(tenant).ConfigureAwait(false);
        }

        var specialist = AgentDefinitions.CreateDefault(
            "specialist", "Answers refund questions.", $"{StreamingNames.SpecialistMarker}. Answer briefly.",
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model", tenantId: StreamingNames.TenantA);
        var ops = AgentDefinitions.CreateDefault(
            "ops-agent", "Handles order operations.", "You are an operations assistant.",
            tools: tools.Where(tool => tool.Name is "lookup_order" or "refund_order").ToList(),
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model", tenantId: StreamingNames.TenantA,
            delegationTargets: [specialist.Id]);
        var statusAgent = AgentDefinitions.CreateDefault(
            "status-agent", "Reports status.", $"{StreamingNames.TenantBMarker}. Answer briefly.",
            chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model", tenantId: StreamingNames.TenantB);

        await registry.RegisterAsync(specialist).ConfigureAwait(false);
        await registry.RegisterAsync(ops).ConfigureAwait(false);
        await registry.RegisterAsync(statusAgent).ConfigureAwait(false);
    }

    private async Task InMemoryToolRegistryRegisterAsync()
        => await App.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(new OrderTools()).ConfigureAwait(false);

    private static bool HasSystemMarker(ScriptedRequest request, string marker)
        => request.Messages.Any(message => message.Role == Microsoft.Extensions.AI.ChatRole.System
            && message.Text.Contains(marker, StringComparison.Ordinal));

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await App.StopAsync().ConfigureAwait(false);
        await App.DisposeAsync().ConfigureAwait(false);
    }
}
