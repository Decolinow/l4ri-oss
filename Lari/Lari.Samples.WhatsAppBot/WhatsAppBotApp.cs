using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.WhatsAppBot;

/// <summary>Entry point of the sample: the offline conversation by default, a real webhook host on explicit opt-in.</summary>
public static class WhatsAppBotApp
{
    /// <summary>Variables real mode needs. Their values are never printed and never read in offline mode.</summary>
    public static readonly string[] RealModeVariables =
    [
        "WHATSAPP_VERIFY_TOKEN", "WHATSAPP_APP_SECRET", "WHATSAPP_ACCESS_TOKEN", "WHATSAPP_PHONE_NUMBER_ID",
        "OPENROUTER_API_KEY", "OPENROUTER_MODEL", "LARI_SAMPLE_WHATSAPP_LISTEN"
    ];

    /// <summary>Runs the sample. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        console.Banner("WhatsApp support bot with human handoff", mode);
        if (mode.IsReal)
        {
            return await RunRealAsync(console, output, mode, cancellationToken);
        }

        await using var bot = await BotHarness.StartAsync(cancellationToken);
        await BotScenario.RunAsync(bot, console, cancellationToken);
        console.WriteResults();
        return 0;
    }

    private static async Task<int> RunRealAsync(SampleConsole console, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        if (!mode.TryConfirmCost(output))
        {
            return 2;
        }

        var missing = RealModeVariables.Where(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))).ToArray();
        if (missing.Length > 0)
        {
            console.Line("Real mode needs these environment variables (values are never printed): " + string.Join(", ", missing));
            return 2;
        }

        console.Line("Real mode: customer messages are sent to the model provider and replies to WhatsApp (billed by Meta).");
        console.Line("Keep the Microsoft.AspNetCore log level at Warning: the verification request carries the verify token in its URL.");
        var model = Environment.GetEnvironmentVariable("OPENROUTER_MODEL")!;
        var chat = new OpenRouterChatClient(new OpenRouterOptions
        {
            ApiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")!,
            Model = model,
            SiteName = "LARI WhatsApp bot sample"
        });

        // The default builder reads the environment, so the adapter's WHATSAPP_* fallbacks apply.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("LARI_SAMPLE_WHATSAPP_LISTEN")!);
        builder.Logging.AddFilter("Microsoft.AspNetCore", Microsoft.Extensions.Logging.LogLevel.Warning);
        const string chatClientName = "openrouter";
        builder.Services.AddLariSampleHost(new SampleOptions { ChatClient = chat, ChatClientName = chatClientName });
        builder.Services.AddWhatsApp(builder.Configuration);
        var app = builder.Build();
        app.MapWhatsAppWebhooks();

        await app.Services.EnableSampleModulesAsync();
        var tools = app.Services.GetRequiredService<InMemoryToolRegistry>();
        await tools.RegisterAsync(new FaqTools(FaqTools.LoadFaq()), cancellationToken: cancellationToken);
        var faqTool = (await tools.ListAsync(ToolQuery.All, cancellationToken)).First(tool => tool.Name == "lookup_faq");
        var agent = SupportBotAgent.Create(faqTool, chatClientName, model);
        await app.Services.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);
        app.Configuration["Modules:whatsapp:RouterAgentId"] = agent.Id.Value.ToString();
        app.Configuration["Modules:whatsapp:TenantId"] = SampleHostDefaults.TenantId;

        console.Line("Listening for webhooks. Press Ctrl+C to stop.");
        await app.StartAsync(cancellationToken);
        await Microsoft.Extensions.Hosting.HostingAbstractionsHostExtensions.WaitForShutdownAsync(app, cancellationToken);
        return 0;
    }
}
