using System.Net;
using System.Net.Sockets;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>Gateway profiles in the plan factory, the catalog, the options and the runtime.</summary>
public sealed class CliGatewayIntegrationTests : IDisposable
{
    private const string RealKey = "secret-real-key";
    private const string UpstreamHost = "upstream.example.test";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-cli-gw-" + Guid.NewGuid().ToString("N"));
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private CliAgentOptions Options(string kind, string provider, string? baseUrl = null,
        CliBudgetContainment containment = CliBudgetContainment.Gateway) => new()
    {
        Enabled = true,
        WorkspaceRoot = _root,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = kind, Executable = Exe, BudgetContainment = containment,
                Connections = [new CliConnectionOptions { Id = "c", Provider = provider, ApiKey = RealKey, BaseUrl = baseUrl, Models = ["m1"] }]
            }
        ]
    };

    private static AgentExecutionContext Context(string kind) =>
        new(AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = kind, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1", SystemPrompt = "be brief"
        }, new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { Usage = new AgentExecutionUsage() };

    [Theory]
    [InlineData(AgentExecutionKinds.ClaudeCode, "anthropic", "https://" + UpstreamHost, "ANTHROPIC_API_KEY")]
    [InlineData(AgentExecutionKinds.Codex, "openai", "https://" + UpstreamHost + "/v1", "CODEX_API_KEY")]
    [InlineData(AgentExecutionKinds.Codex, "azure-openai", "https://" + UpstreamHost + "/openai", "AZURE_OPENAI_API_KEY")]
    [InlineData(AgentExecutionKinds.OpenCode, "openrouter", "https://" + UpstreamHost + "/api/v1", "OPENROUTER_API_KEY")]
    [InlineData(AgentExecutionKinds.OpenCode, "openai-compatible", "https://" + UpstreamHost + "/v1", "LARI_PROVIDER_API_KEY")]
    [InlineData(AgentExecutionKinds.OpenCode, "anthropic", null, "ANTHROPIC_API_KEY")]
    public async Task AGatewayPlanHoldsTheAttemptTokenAndTheLoopbackUrlButNeitherTheRealKeyNorTheUpstream(
        string kind, string provider, string? baseUrl, string keyVariable)
    {
        var options = Options(kind, provider, baseUrl);
        var context = Context(kind);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));

        var plan = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);

        var token = plan.Environment[keyVariable];
        Assert.NotEqual(RealKey, token);
        Assert.True(context.Usage!.GatewayMetered);
        // Everything the CLI can see: its environment, its arguments, and every file generated for the attempt.
        var attempt = Directory.GetParent(plan.WorkingDirectory)!.FullName;
        var files = Directory.GetFiles(attempt, "*", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        var visible = string.Join("\n", plan.Environment.Select(pair => pair.Key + "=" + pair.Value)
            .Concat(plan.Arguments).Concat(files).Append(plan.Prompt));
        Assert.DoesNotContain(RealKey, visible);
        Assert.DoesNotContain(UpstreamHost, visible);
        Assert.DoesNotContain("api.anthropic.com", visible);
        Assert.Contains("http://127.0.0.1:", visible);
        var url = System.Text.RegularExpressions.Regex.Match(visible, @"http://127\.0\.0\.1:(\d+)").Groups[1].Value;

        await plan.Cleanup!();
        // The listener goes away with the attempt: a refused connection proves it. The system hands out ports, so another
        // test's listener can take this one a moment after the attempt released it; that one is short lived, so the check
        // retries for a while instead of failing on a connection that something else accepted.
        var refused = false;
        for (var tries = 0; tries < 100 && !refused; tries++)
        {
            using var late = new TcpClient();
            try
            {
                await late.ConnectAsync(IPAddress.Loopback, int.Parse(url), TestContext.Current.CancellationToken);
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            catch (SocketException)
            {
                refused = true;
            }
        }

        Assert.True(refused, "The gateway listener still accepted connections after the attempt was cleaned up.");
    }

    [Fact]
    public async Task WithoutTheGatewayTheKeyAndTheBaseUrlReachTheCliAsBefore()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic", "https://" + UpstreamHost, CliBudgetContainment.Enforced);
        var context = Context(AgentExecutionKinds.ClaudeCode);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));

        var plan = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(RealKey, plan.Environment["ANTHROPIC_API_KEY"]);
        Assert.Equal("https://" + UpstreamHost, plan.Environment["ANTHROPIC_BASE_URL"]);
        Assert.False(context.Usage!.GatewayMetered);
        await plan.Cleanup!();
    }

    [Theory]
    [InlineData(CliBudgetPolicy.RequireContainment, CliBudgetContainment.None, true, false, false)]
    [InlineData(CliBudgetPolicy.RequireContainment, CliBudgetContainment.Enforced, true, true, false)]
    [InlineData(CliBudgetPolicy.RequireContainment, CliBudgetContainment.Gateway, true, true, true)]
    [InlineData(CliBudgetPolicy.Estimate, CliBudgetContainment.Gateway, false, false, true)]
    public void AGatewayProfileProvidesContainmentAndDerivesItsAllowanceFromTheBudget(
        CliBudgetPolicy policy, CliBudgetContainment containment, bool required, bool provided, bool capFromBudget)
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic", containment: containment);
        options.BudgetPolicy = policy;
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options), options);

        Assert.Equal(new BudgetContainment(required, provided, capFromBudget), resolver.Assess(Context(AgentExecutionKinds.ClaudeCode)));
    }

    [Fact]
    public void GatewayOptionsAndTheContainmentValueBindFromConfigurationAndAreValidated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Gateway:MaxRequestBytes"] = "2048",
            ["Runtime:CliAgents:Gateway:MaxConcurrentUpstream"] = "2",
            ["Runtime:CliAgents:Profiles:0:BudgetContainment"] = "Gateway"
        }).Build();

        var options = CliAgentOptions.Load(configuration);

        Assert.Equal(2048, options.Gateway.MaxRequestBytes);
        Assert.Equal(2, options.Gateway.MaxConcurrentUpstream);
        Assert.Equal(CliBudgetContainment.Gateway, options.Profiles[0].BudgetContainment);
        options.Gateway.MaxConcurrentUpstream = 0;
        options.Enabled = true;
        Assert.Contains("MaxConcurrentUpstream", Assert.Throws<InvalidOperationException>(options.Validate).Message);
    }

    [Theory]
    [InlineData("bedrock")]
    [InlineData("gemini")]
    public void OnlyTheListedProviderFamiliesAreSupportedByTheGateway(string provider)
    {
        Assert.False(CliGatewayRouting.IsSupported(provider));
        // A provider the CLI adapters do not know is refused at start-up before the gateway matters.
        var options = Options(AgentExecutionKinds.OpenCode, provider);
        options.Profiles[0].Executable = Exe;
        Assert.Contains(provider, Assert.Throws<InvalidOperationException>(options.Validate).Message);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    [InlineData("azure-openai")]
    [InlineData("openai-compatible")]
    [InlineData("openrouter")]
    [InlineData("opencode")]
    public void EverySupportedProviderPassesValidationWithTheGateway(string provider)
    {
        var kind = provider == "anthropic" ? AgentExecutionKinds.ClaudeCode : provider == "azure-openai" ? AgentExecutionKinds.Codex : AgentExecutionKinds.OpenCode;
        var options = Options(kind, provider, provider is "azure-openai" or "openai-compatible" ? "https://" + UpstreamHost : null);

        options.Validate();
    }

    // --- the runtime end to end: a fake CLI that makes real HTTP calls through the gateway to a scripted upstream ---

    private sealed class FakeCliFactory(ICliExecutionPlanFactory inner, (string Executable, string[] Arguments) cli) : ICliExecutionPlanFactory
    {
        public async ValueTask<CliExecutionPlan> CreateAsync(AgentExecutionContext context, CliExecutionSelection selection, CancellationToken cancellationToken)
        {
            var plan = await inner.CreateAsync(context, selection, cancellationToken);
            return plan with { Executable = cli.Executable, Arguments = cli.Arguments };
        }
    }

    private static (string Executable, string[] Arguments) CallingCli(int calls) => FakeCli.Script(
        "$n = 0\n"
        + $"foreach ($i in 1..{calls}) {{ try {{ Invoke-WebRequest -UseBasicParsing -Uri ($env:ANTHROPIC_BASE_URL + '/v1/messages') -Method Post -ContentType 'application/json' "
        + "-Headers @{ 'x-api-key' = $env:ANTHROPIC_API_KEY } -Body '{\"max_tokens\":300,\"messages\":[]}' | Out-Null; $n++ } catch { break } }\n"
        + "[Console]::Out.WriteLine('{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"calls ' + $n + '\",\"usage\":{\"input_tokens\":5000,\"output_tokens\":5000}}')",
        "cat > /dev/null\nn=0\n"
        + $"for i in $(seq 1 {calls}); do curl -sf -X POST -H \"x-api-key: $ANTHROPIC_API_KEY\" -H 'content-type: application/json' "
        + "-d '{\"max_tokens\":300,\"messages\":[]}' \"$ANTHROPIC_BASE_URL/v1/messages\" > /dev/null || break; n=$((n+1)); done\n"
        + "printf '%s\\n' \"{\\\"type\\\":\\\"result\\\",\\\"subtype\\\":\\\"success\\\",\\\"result\\\":\\\"calls $n\\\",\\\"usage\\\":{\\\"input_tokens\\\":5000,\\\"output_tokens\\\":5000}}\"");

    private async Task<(List<AgentRunEvent> Events, ScriptedUpstream Upstream, InMemoryEmbeddingUsageStore Ledger)> RunAsync(
        CliBudgetContainment containment, int budgetLimit, int calls)
    {
        var token = TestContext.Current.CancellationToken;
        var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200,
            "{\"type\":\"message\",\"usage\":{\"input_tokens\":300,\"output_tokens\":100}}"));
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic", upstream.Url, containment);
        options.BudgetPolicy = CliBudgetPolicy.RequireContainment;
        var factory = new FakeCliFactory(new DefaultCliExecutionPlanFactory(options), CallingCli(calls));
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), factory, options);
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode,
            new CliExecutionRunner(new CliProcessSupervisor(2, TimeSpan.FromSeconds(5))), resolver);

        var sessions = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var budgets = new BudgetService(budgetStore, ledger);
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Tokens, Limit: budgetLimit), token);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: sessions, runStore: new InMemoryRunStore(),
            budgetService: budgets, ledgerWriter: UsageLedgerWriter.Over(ledger), executionBackends: [backend]);
        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t" }, token).ToListAsync(cancellationToken: token);
        return (events, upstream, ledger);
    }

    [Fact]
    public async Task TheCapStopsTheThirdCallAndTheRunEndsBudgetExceededWithTheMeteredTokensLedgered()
    {
        var (events, upstream, ledger) = await RunAsync(CliBudgetContainment.Gateway, budgetLimit: 1000, calls: 3);
        await using var gateway = upstream;

        Assert.Equal(2, upstream.Requests.Count);
        Assert.All(upstream.Requests, request => Assert.Equal(RealKey, request.Headers["x-api-key"]));
        Assert.Equal(AgentRunEventType.BudgetExceeded, events.Last().Type);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(800, Assert.Single(await ledger.ListAsync("t", cancellationToken: TestContext.Current.CancellationToken)).Tokens);
    }

    [Fact]
    public async Task WhatTheCliReportsItselfIsNotCountedAgainWhenTheGatewayMetersTheCalls()
    {
        var (events, upstream, ledger) = await RunAsync(CliBudgetContainment.Gateway, budgetLimit: 100_000, calls: 3);
        await using var gateway = upstream;

        Assert.Equal(3, upstream.Requests.Count);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        // 3 x 400 from the gateway; the 10,000 in the CLI's own result line is ignored.
        Assert.Equal(1200, Assert.Single(await ledger.ListAsync("t", cancellationToken: TestContext.Current.CancellationToken)).Tokens);
    }

    [Fact]
    public async Task TheSameLimitedBudgetRefusesAProfileWithoutContainment()
    {
        var (events, upstream, _) = await RunAsync(CliBudgetContainment.None, budgetLimit: 1000, calls: 3);
        await using var gateway = upstream;

        Assert.Empty(upstream.Requests);
        Assert.Equal(AgentRunEventType.BudgetExceeded, events.Last().Type);
    }
}
