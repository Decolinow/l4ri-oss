using Lari.AI.Channels.WhatsApp.Simulator;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.WhatsAppBot;

/// <summary>
/// The offline composition: the support-bot agent on the sample host, the WhatsApp adapter with its webhook mapped on a
/// loopback Kestrel server, a fake Graph API on a second loopback port, a manual clock and the simulator. The two worker
/// steps (drain the inbox, dispatch the outbox) are called by <see cref="PumpAsync"/> instead of by the hosted worker,
/// so every run of the sample takes the same steps in the same order.
/// </summary>
public sealed class BotHarness : IAsyncDisposable
{
    /// <summary>The synthetic business phone number id.</summary>
    public const string PhoneNumberId = "100000000000001";

    /// <summary>The longest the sample waits for a run that is made to hang, in whole seconds (the adapter's timeout unit).</summary>
    public const int AgentRunTimeoutSeconds = 1;

    private readonly WebApplication _app;
    private readonly HttpClient _http;

    private BotHarness(
        WebApplication app,
        HttpClient http,
        FakeGraphServer graph,
        ManualTimeProvider clock,
        SupportBotChatClient model,
        WhatsAppSimulator simulator,
        CapturingLoggerProvider logs,
        string[] secrets)
    {
        _app = app;
        _http = http;
        Graph = graph;
        Clock = clock;
        Model = model;
        Simulator = simulator;
        Logs = logs;
        Secrets = secrets;
    }

    /// <summary>The fake Graph API the adapter sends to.</summary>
    public FakeGraphServer Graph { get; }

    /// <summary>The simulated clock.</summary>
    public ManualTimeProvider Clock { get; }

    /// <summary>The support bot's model.</summary>
    public SupportBotChatClient Model { get; }

    /// <summary>The webhook simulator.</summary>
    public WhatsAppSimulator Simulator { get; }

    /// <summary>The log lines the host wrote.</summary>
    public CapturingLoggerProvider Logs { get; }

    /// <summary>The three random secrets of this run (verify token, app secret, access token). Never printed.</summary>
    public string[] Secrets { get; }

    /// <summary>The services of the in-process host.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>Every outbox entry, in no particular order.</summary>
    public IReadOnlyCollection<ChannelOutboxEntry> Outbox
        => ((InMemoryChannelOutboxStore)Services.GetRequiredService<IChannelOutboxStore>()).All;

    /// <summary>The conversations the in-memory resolver created.</summary>
    public IReadOnlyCollection<Lari.AI.Channels.Domain.ChannelConversation> Conversations
        => ((InMemoryChannelConversationResolver)Services.GetRequiredService<IChannelConversationResolver>()).All;

    /// <summary>The conversations that currently have a human handoff.</summary>
    public IReadOnlyCollection<ActiveHandoff> Handoffs
        => ((InMemoryHumanHandoffService)Services.GetRequiredService<IHumanHandoffService>()).Active;

    /// <summary>Starts the fake Graph API and the in-process host.</summary>
    public static async Task<BotHarness> StartAsync(CancellationToken cancellationToken)
    {
        var graph = await FakeGraphServer.StartAsync();
        var clock = new ManualTimeProvider(manualTimers: true);
        var model = new SupportBotChatClient();
        var logs = new CapturingLoggerProvider();
        var verifyToken = RandomSecret();
        var appSecret = RandomSecret();
        var accessToken = RandomSecret();
        var workspace = Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N"));

        var builder = WebApplication.CreateBuilder();
        // Offline means nothing from the environment: only the values below configure the host.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:WorkingDirectory"] = workspace,
            ["Agent:WorkspaceDirectory"] = workspace,
            ["Modules:whatsapp:VerifyToken"] = verifyToken,
            ["Modules:whatsapp:AppSecret"] = appSecret,
            ["Modules:whatsapp:AccessToken"] = accessToken,
            ["Modules:whatsapp:PhoneNumberId"] = PhoneNumberId,
            ["Modules:whatsapp:TenantId"] = SampleHostDefaults.TenantId,
            ["Modules:whatsapp:StoreMode"] = "memory",
            ["Modules:whatsapp:DebounceWindowSeconds"] = "2",
            ["Modules:whatsapp:AgentRunTimeoutSeconds"] = AgentRunTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Modules:whatsapp:HandoffCommands"] = "atendente,falar com humano",
            ["Modules:whatsapp:UserQuestionsEnabled"] = "true",
            // The Graph address and its policy: a loopback http address is accepted only when the operator
            // opts in and lists the host by its exact name.
            ["Modules:whatsapp:GraphApiBaseUrl"] = graph.BaseAddress.ToString(),
            ["Modules:whatsapp:RequestTimeoutSeconds"] = "5",
            ["Lari:Providers:WhatsApp:AllowedBaseHosts"] = graph.BaseAddress.Host,
            ["Lari:Providers:WhatsApp:AllowInsecureLoopback"] = "true"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        builder.Services.AddLariSampleHost(new SampleOptions { ChatClient = model, WorkspaceDirectory = workspace });
        builder.Services.AddWhatsApp(builder.Configuration);
        // Last registration wins: the adapter registers the system clock, the sample wants its own.
        builder.Services.AddSingleton<TimeProvider>(clock);
        RemoveWorkerService(builder.Services);
        builder.Services.AddSingleton<IChannelActivityObserver, HandBackObserver>();

        var app = builder.Build();
        app.MapWhatsAppWebhooks();

        await app.Services.EnableSampleModulesAsync();
        var tools = app.Services.GetRequiredService<InMemoryToolRegistry>();
        await tools.RegisterAsync(new FaqTools(FaqTools.LoadFaq()), cancellationToken: cancellationToken);
        await tools.RegisterAsync(new UserQuestionTools(), cancellationToken: cancellationToken);
        var faqTool = (await tools.ListAsync(ToolQuery.All, cancellationToken)).First(tool => tool.Name == "lookup_faq");
        var agent = SupportBotAgent.Create(faqTool, SampleHostDefaults.ChatClientName, "support-bot-model");
        agent = agent with { Tools = [faqTool, UserQuestionTool.Descriptor] };
        await app.Services.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);
        // The options read this when the host starts.
        app.Configuration["Modules:whatsapp:RouterAgentId"] = agent.Id.Value.ToString();

        await app.StartAsync(cancellationToken);
        var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var simulator = new WhatsAppSimulator(http, appSecret, verifyToken, PhoneNumberId, clock);
        return new BotHarness(app, http, graph, clock, model, simulator, logs, [verifyToken, appSecret, accessToken]);
    }

    /// <summary>The hosted worker would poll on a timer; the sample calls its two steps itself.</summary>
    public async Task PumpAsync(CancellationToken cancellationToken)
    {
        await Services.GetRequiredService<WhatsAppInboxWorker>().ProcessInboxAsync(10, cancellationToken);
        await Services.GetRequiredService<WhatsAppOutboxDispatcher>().DispatchDueAsync(10, cancellationToken);
    }

    /// <summary>Moves the clock past the debounce window and runs the two worker steps.</summary>
    public async Task SettleAsync(CancellationToken cancellationToken, TimeSpan? advance = null)
    {
        Clock.Advance(advance ?? TimeSpan.FromSeconds(3));
        await PumpAsync(cancellationToken);
    }

    /// <summary>
    /// Settles a message whose run is made to hang: starts the two worker steps, waits until the model is waiting, then moves
    /// the simulated clock past the run timeout, which is what ends the run. Nothing here waits for wall time.
    /// </summary>
    public async Task SettleHangingRunAsync(CancellationToken cancellationToken)
    {
        Clock.Advance(TimeSpan.FromSeconds(3));
        var pump = PumpAsync(cancellationToken);
        // Bounded only so a defect cannot hang the sample; a healthy run reaches the wait in milliseconds.
        await Model.HangStarted.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        Clock.Advance(TimeSpan.FromSeconds(AgentRunTimeoutSeconds + 1));
        await pump;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await Graph.DisposeAsync();
    }

    private static void RemoveWorkerService(IServiceCollection services)
    {
        var worker = services.FirstOrDefault(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WhatsAppChannelWorkerService));
        if (worker is not null)
        {
            services.Remove(worker);
        }
    }

    private static string RandomSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
}

/// <summary>Keeps every log line in memory so a test (and the privacy step) can search them.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    /// <summary>Every formatted log line, with its category and exception text.</summary>
    public IReadOnlyCollection<string> Lines => _lines.ToArray();

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _lines);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
    }
}
