using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.CostGovernance;

/// <summary>Entry point of the sample: the offline scenario by default, a short real run on explicit opt-in.</summary>
public static class CostGovernanceApp
{
    /// <summary>Variables real mode needs. None has a default, and their values are never printed.</summary>
    public static readonly string[] RealModeVariables = ["OPENROUTER_API_KEY", "OPENROUTER_MODEL", "LARI_SAMPLE_PRICING_FILE"];

    /// <summary>Runs the sample. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Usage analytics and cost governance", mode);
        if (mode.IsReal)
        {
            return await RunRealAsync(console, output, mode, cancellationToken);
        }

        await CostScenario.RunAsync(PriceTable.LoadSample(), console, seedHistory: true, chat: null, cancellationToken);
        console.WriteResults();
        return 0;
    }

    private static async Task<int> RunRealAsync(SampleConsole console, TextWriter output, SampleMode mode, CancellationToken ct)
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

        console.Line("Real mode: three short prompts are sent to the model provider, priced with your own table.");
        var model = Environment.GetEnvironmentVariable("OPENROUTER_MODEL")!;
        var table = PriceTable.Load(Environment.GetEnvironmentVariable("LARI_SAMPLE_PRICING_FILE")!);
        var chat = new OpenRouterChatClient(new OpenRouterOptions
        {
            ApiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")!,
            Model = model,
            SiteName = "LARI cost governance sample"
        });
        var services = new ServiceCollection();
        services.AddSingleton<IPricingProvider>(new FilePricingProvider(table));
        services.AddLariSampleHost(new SampleOptions { ChatClient = chat, ChatClientName = "openrouter" });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "openrouter");
        var agent = AgentDefinitions.CreateDefault(
            name: "real-usage", description: "Answers briefly.", systemPrompt: "Answer in one short sentence.", tools: [],
            chatClientName: "openrouter", modelId: model, tenantId: Workload.Tenant);
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, ct);
        foreach (var prompt in new[] { "What is a ledger?", "What is a budget?", "What is a price table?" })
        {
            await foreach (var evt in provider.GetRequiredService<IAgentRuntime>().RunAsync(
                new AgentRunRequest(agent.Id, prompt) { TenantId = Workload.Tenant, UserId = "u-real" }, ct))
            {
                if (evt.Type is AgentRunEventType.RunFailed)
                {
                    console.Line("A run failed: " + evt.Message);
                }
            }
        }

        await Task.Delay(500, ct);
        var report = await provider.GetRequiredService<IUsageAnalyticsService>()
            .GetReportAsync(Workload.Tenant, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddMinutes(1), ct);
        console.Line($"Sessions {report.SessionCount}, tokens {report.TotalTokens}, cost {report.TotalCost} {report.Currency} (unknown cost means the provider name of the table does not match the provider of the model).");
        return 0;
    }
}
