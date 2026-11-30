using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>The pre-flight estimate is a pure function of the agent definition and the options: no shared state, the same on every replica.</summary>
public sealed class AgentPreflightEstimatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ToolDescriptor[] Tools =
    [
        new("lookup_order", "Looks up an order by its number and returns the status.", [new ToolParameterDescriptor("orderNumber", "The order number", "string", true)]),
        new("refund_order", "Refunds an order.", [])
    ];

    private static AgentDefinition Agent(
        string prompt = "You are a careful support agent.", int? maxOutput = null, IReadOnlyList<ToolDescriptor>? tools = null,
        string chatClient = "prov", string model = "model-x")
        => AgentDefinitions.CreateDefault("Support", "Answers customers", prompt, tools: tools ?? Tools) with
        {
            MaxOutputTokens = maxOutput,
            ChatClientName = chatClient,
            ModelId = model,
        };

    private sealed class FixedPricing(ModelPricing? pricing) : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(pricing);
    }

    private static PreflightOptions NoAssumptions() => new() { BuiltInToolTokens = 0, TypicalHistoryTokens = 0, TypicalUserTurnTokens = 0 };

    [Fact]
    public async Task SystemPromptToolsAndOutputCapAreCounted()
    {
        var estimator = new AgentPreflightEstimator(options: new PreflightOptions { BuiltInToolTokens = 400, TypicalHistoryTokens = 1_500, TypicalUserTurnTokens = 300 });
        var agent = Agent(prompt: new string('p', 4_000), maxOutput: 700);

        var estimate = await estimator.EstimateAsync(agent, Ct);

        Assert.NotNull(estimate);
        Assert.Equal(1_000, estimate.SystemPromptTokens);
        Assert.True(estimate.ToolSchemaTokens > 400);
        Assert.Equal(1_500, estimate.HistoryTokens);
        Assert.Equal(300, estimate.UserTurnTokens);
        Assert.Equal(700, estimate.OutputCapTokens);
        Assert.Equal(
            estimate.SystemPromptTokens + estimate.ToolSchemaTokens + estimate.HistoryTokens + estimate.UserTurnTokens + estimate.OutputCapTokens,
            estimate.Tokens);
    }

    [Fact]
    public async Task NoOutputCapCountsNoOutput()
    {
        var estimate = await new AgentPreflightEstimator(options: NoAssumptions()).EstimateAsync(Agent(maxOutput: null), Ct);

        Assert.Equal(0, estimate!.OutputCapTokens);
    }

    [Fact]
    public async Task ToolSchemaTokensEqualTheRuntimeFunctionEstimate()
    {
        var context = new RuntimeContextOptions();
        var estimator = new AgentPreflightEstimator(context, NoAssumptions());
        var agent = Agent();
        var functions = agent.Tools.Select(tool => (AITool)new DescriptorAIFunction(tool)).ToList();
        var budget = context.Resolve(new ChatClientMetadata("prov", null, "model-x"));

        var estimate = await estimator.EstimateAsync(agent, Ct);

        Assert.Equal(ContextBudgetManager.EstimateToolTokens(functions, budget.CharactersPerToken), estimate!.ToolSchemaTokens);
    }

    [Fact]
    public async Task TwoInstancesGiveTheSameEstimate()
    {
        var agent = Agent(maxOutput: 500);

        var first = await new AgentPreflightEstimator().EstimateAsync(agent, Ct);
        var second = await new AgentPreflightEstimator().EstimateAsync(agent, Ct);
        var again = await new AgentPreflightEstimator().EstimateAsync(agent, Ct);

        Assert.Equal(first, second);
        Assert.Equal(first, again);
    }

    [Fact]
    public async Task AnEditedVersionChangesTheEstimate()
    {
        var estimator = new AgentPreflightEstimator();
        var agent = Agent();
        var before = await estimator.EstimateAsync(agent, Ct);

        var edited = agent with { VersionId = AgentVersionId.Create(), SystemPrompt = agent.SystemPrompt + new string('x', 4_000) };
        var after = await estimator.EstimateAsync(edited, Ct);

        Assert.True(after!.Tokens > before!.Tokens);
    }

    [Fact]
    public async Task AnOverrideOfTheDefinitionUnderTheSameVersionIdChangesTheEstimate()
    {
        // A tenant override (AgentOverlayRegistry) edits fields without a new version id: the memo must not serve the old figure.
        var estimator = new AgentPreflightEstimator();
        var agent = Agent();
        var before = await estimator.EstimateAsync(agent, Ct);

        var overridden = agent with { SystemPrompt = agent.SystemPrompt + new string('x', 4_000), MaxOutputTokens = 900 };
        var after = await estimator.EstimateAsync(overridden, Ct);

        Assert.True(after!.Tokens > before!.Tokens + 1_000);
        Assert.Equal(900, after.OutputCapTokens);
    }

    private sealed class ResolvingProvider(string providerName) : Lari.AI.Core.Providers.Ports.IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => new MetadataClient(providerName);

        public IReadOnlyList<string> GetRegisteredClientNames() => [];
    }

    private sealed class MetadataClient(string providerName) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata(providerName, null, "model-x") : null;

        public void Dispose()
        {
        }
    }

    private sealed class KeyedPricing(string provider, string model, ModelPricing pricing) : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string requestedProvider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(requestedProvider == provider && modelId == model ? pricing : null);
    }

    [Fact]
    public async Task ThePriceIsLookedUpUnderTheProviderOfTheResolvedChatClient()
    {
        // The agent names its client "default"; the runtime bills the call to the client's provider, which is where the price is.
        var pricing = new ModelPricing("model-x", PricePer1MInput: 1m, PricePer1MOutput: 2m);
        var estimator = new AgentPreflightEstimator(
            options: NoAssumptions(), pricing: new KeyedPricing("resolved-provider", "model-x", pricing), clients: new ResolvingProvider("resolved-provider"));

        var estimate = await estimator.EstimateAsync(Agent(chatClient: "default"), Ct);

        Assert.NotNull(estimate!.Usd);
    }

    [Fact]
    public async Task WithoutAResolvableClientThePriceKeyIsTheClientName()
    {
        var pricing = new ModelPricing("model-x", PricePer1MInput: 1m, PricePer1MOutput: 2m);
        var estimator = new AgentPreflightEstimator(options: NoAssumptions(), pricing: new KeyedPricing("prov", "model-x", pricing));

        Assert.NotNull((await estimator.EstimateAsync(Agent(chatClient: "prov"), Ct))!.Usd);
    }

    [Fact]
    public async Task CliAgentsHaveNoEstimate()
    {
        var estimator = new AgentPreflightEstimator();

        Assert.Null(await estimator.EstimateAsync(Agent() with { ExecutionKind = AgentExecutionKinds.ClaudeCode }, Ct));
        Assert.Null(await estimator.EstimateAsync(Agent() with { ExecutionKind = AgentExecutionKinds.Codex }, Ct));
    }

    [Fact]
    public async Task UsdUsesInputAndOutputPrices()
    {
        var pricing = new ModelPricing("model-x", PricePer1MInput: 1_000_000m, PricePer1MOutput: 3_000_000m, Currency: "USD");
        var estimator = new AgentPreflightEstimator(options: NoAssumptions(), pricing: new FixedPricing(pricing));

        var estimate = await estimator.EstimateAsync(Agent(prompt: new string('p', 400), maxOutput: 10), Ct);

        var input = estimate!.SystemPromptTokens + estimate.ToolSchemaTokens;
        Assert.Equal(input * 1m + 10 * 3m, estimate.Usd);
        Assert.Equal("USD", estimate.Currency);
    }

    [Fact]
    public async Task UnpricedModelHasNoUsd()
    {
        var estimator = new AgentPreflightEstimator(pricing: new FixedPricing(null));

        var estimate = await estimator.EstimateAsync(Agent(), Ct);

        Assert.Null(estimate!.Usd);
        Assert.Null(estimate.Currency);
    }

    [Fact]
    public void OptionsValidateTheirRanges()
    {
        Assert.Throws<InvalidOperationException>(() => new PreflightOptions { TypicalHistoryTokens = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new PreflightOptions { BuiltInToolTokens = 1_000_001 }.Validate());
        Assert.Equal(1_500, PreflightOptions.FromConfiguration(null).TypicalHistoryTokens);
    }
}
