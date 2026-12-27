using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliPlanFactoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-cli-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly string Exe = OperatingSystem.IsWindows()
        ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private CliAgentOptions Options(string kind, string provider) => new()
    {
        Enabled = true,
        WorkspaceRoot = _root,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = kind, Executable = Exe,
                Connections = [new CliConnectionOptions { Id = "c", Provider = provider, ApiKey = "secret-key", Models = ["m1"] }]
            }
        ]
    };

    private static AgentExecutionContext Context(string kind) =>
        new(AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = kind, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1",
            SystemPrompt = "be brief"
        }, new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default);

    private async Task<CliExecutionPlan> Plan(CliAgentOptions options, string kind)
    {
        var context = Context(kind);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        return await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(AgentExecutionKinds.ClaudeCode, "anthropic", "ANTHROPIC_API_KEY")]
    [InlineData(AgentExecutionKinds.Codex, "openai", "CODEX_API_KEY")]
    [InlineData(AgentExecutionKinds.OpenCode, "openrouter", "OPENROUTER_API_KEY")]
    public async Task PlanIsolatesWorkspaceAndInjectsOnlySelectedCredential(string kind, string provider, string keyVariable)
    {
        var plan = await Plan(Options(kind, provider), kind);

        Assert.Equal("secret-key", plan.Environment[keyVariable]);
        Assert.Single(plan.Environment, pair => pair.Value == "secret-key");
        Assert.DoesNotContain(plan.Arguments, argument => argument.Contains("secret-key"));
        Assert.StartsWith(_root, plan.WorkingDirectory);
        Assert.StartsWith(_root, plan.Environment["HOME"]);
        Assert.Contains("\"current_user_message\":\"hello\"", plan.Prompt);
        Assert.Contains("m1", plan.Arguments.Single(argument => argument.EndsWith("m1")));
        Assert.True(Directory.Exists(plan.WorkingDirectory));

        await plan.Cleanup!();
        Assert.False(Directory.Exists(plan.WorkingDirectory));
    }

    [Theory]
    [InlineData(CliBudgetPolicy.Estimate, CliBudgetContainment.Enforced, false, false)]
    [InlineData(CliBudgetPolicy.RequireContainment, CliBudgetContainment.None, true, false)]
    [InlineData(CliBudgetPolicy.RequireContainment, CliBudgetContainment.Enforced, true, true)]
    public void ResolverAssessesBudgetContainmentFromPolicyAndProfileAttestation(
        CliBudgetPolicy policy, CliBudgetContainment containment, bool required, bool provided)
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.BudgetPolicy = policy;
        options.Profiles[0].BudgetContainment = containment;
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options), options);

        Assert.Equal(new BudgetContainment(required, provided), resolver.Assess(Context(AgentExecutionKinds.ClaudeCode)));
    }

    [Fact]
    public void BudgetPolicyAndContainmentBindFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:BudgetPolicy"] = "RequireContainment",
            ["Runtime:CliAgents:Profiles:0:BudgetContainment"] = "Enforced"
        }).Build();
        var options = CliAgentOptions.Load(configuration);
        Assert.Equal(CliBudgetPolicy.RequireContainment, options.BudgetPolicy);
        Assert.Equal(CliBudgetContainment.Enforced, options.Profiles[0].BudgetContainment);
    }

    [Fact]
    public void ConfiguredAttachmentExtensionsReplaceTheDefaults()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:Attachments:AllowedExtensions:0"] = ".md"
        }).Build();

        var allowed = CliAgentOptions.Load(configuration).Profiles[0].Attachments.AllowedExtensions;

        Assert.Equal([".md"], allowed);
    }

    [Fact]
    public void WithoutConfiguredExtensionsTheDefaultsRemain()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:1:Id"] = "q",
            ["Runtime:CliAgents:Profiles:1:Attachments:AllowedExtensions:0"] = ".csv"
        }).Build();

        var profiles = CliAgentOptions.Load(configuration).Profiles;

        Assert.Contains(".txt", profiles[0].Attachments.AllowedExtensions);
        Assert.Contains(".md", profiles[0].Attachments.AllowedExtensions);
        Assert.Equal([".csv"], profiles[1].Attachments.AllowedExtensions);
    }

    [Fact]
    public async Task ResolverReportsTheConnectionProviderAndModelForPricing()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        var usage = new AgentExecutionUsage();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.ClaudeCode) with { Usage = usage }, TestContext.Current.CancellationToken);
        Assert.Equal(("anthropic", "m1"), usage.Route);
        await plan.Cleanup!();
    }

    [Fact]
    public async Task CodexSkipsGitCheckAndSendsPromptOnStdin()
    {
        var plan = await Plan(Options(AgentExecutionKinds.Codex, "openai"), AgentExecutionKinds.Codex);
        Assert.Equal("-", plan.Arguments[^1]);
        Assert.Contains("--skip-git-repo-check", plan.Arguments);
        Assert.Equal("be brief", await File.ReadAllTextAsync(Path.Combine(plan.WorkingDirectory, "AGENTS.md"), TestContext.Current.CancellationToken));
        await plan.Cleanup!();
    }

    [Fact]
    public async Task OpenCodeUsesProviderQualifiedModel()
    {
        var plan = await Plan(Options(AgentExecutionKinds.OpenCode, "openai"), AgentExecutionKinds.OpenCode);
        Assert.Equal("openai/m1", plan.Arguments[^1]);
        await plan.Cleanup!();
    }

    [Fact]
    public async Task UnknownTenantOrModelIsRejected()
    {
        var options = Options(AgentExecutionKinds.Codex, "openai");
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var context = Context(AgentExecutionKinds.Codex);
        var other = context with { Request = context.Request with { TenantId = "other" } };
        await Assert.ThrowsAsync<LariException>(async () => await resolver.ResolveAsync(other, TestContext.Current.CancellationToken));
        var badModel = context with { Agent = context.Agent with { ModelId = "nope" } };
        await Assert.ThrowsAsync<LariException>(async () => await resolver.ResolveAsync(badModel, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ValidationRejectsUnqualifiedProviderAndRelativeExecutable()
    {
        Assert.Throws<InvalidOperationException>(() => Options(AgentExecutionKinds.ClaudeCode, "openai").Validate());
        var options = Options(AgentExecutionKinds.Codex, "openai");
        options.Profiles[0].Executable = "codex";
        Assert.Throws<InvalidOperationException>(options.Validate);
        options = Options(AgentExecutionKinds.Codex, "openai");
        options.Profiles[0].Connections[0].ApiKey = null;
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Theory]
    [InlineData("claude.cmd")]
    [InlineData("claude.BAT")]
    public void ACmdOrBatExecutableIsRejected(string name)
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.Profiles[0].Executable = Path.Combine(_root, name);

        var failure = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("must be a native executable", failure.Message);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(-1, 30)]
    [InlineData(8, -1)]
    public void ProcessLimitsMustBePositiveAndTheQueueNotNegative(int processes, int queueSeconds)
    {
        var options = Options(AgentExecutionKinds.Codex, "openai");
        options.MaxConcurrentProcesses = processes;
        options.ProcessQueueSeconds = queueSeconds;

        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void TheProcessLimitsHaveSafeDefaults()
    {
        var options = new CliAgentOptions();

        Assert.Equal(8, options.MaxConcurrentProcesses);
        Assert.Equal(30, options.ProcessQueueSeconds);
        Options(AgentExecutionKinds.Codex, "openai").Validate();
    }

    [Fact]
    public void RegistrationIsDisabledByDefaultAndRegistersOnlyConfiguredKinds()
    {
        var empty = new ServiceCollection().AddLariCliAgentExecution(new ConfigurationBuilder().Build());
        Assert.DoesNotContain(empty, d => d.ServiceType == typeof(IAgentExecutionBackend));

        var values = new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "t",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "claude-code",
            ["Runtime:CliAgents:Profiles:0:Executable"] = Exe,
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "c",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "anthropic",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "k",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "m1"
        };
        var services = new ServiceCollection()
            .AddLariCliAgentExecution(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        using var provider = services.BuildServiceProvider();
        var backend = Assert.Single(provider.GetServices<IAgentExecutionBackend>());
        Assert.Equal(AgentExecutionKinds.ClaudeCode, backend.ExecutionKind);
    }

    private IConfiguration ConfigurationWith(string executable, bool profileEnabled = true) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "t",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "claude-code",
            ["Runtime:CliAgents:Profiles:0:Enabled"] = profileEnabled ? "true" : "false",
            ["Runtime:CliAgents:Profiles:0:Executable"] = executable,
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "c",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "anthropic",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "k",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "m1"
        }).Build();

    [Fact]
    public void RegistrationFailsWhenAnEnabledProfileExecutableIsMissing()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariCliAgentExecution(ConfigurationWith(Path.Combine(_root, "missing-cli"))));

        Assert.Contains("was not found", failure.Message);
    }

    [Fact]
    public void ADisabledProfileWithAMissingExecutableIsAccepted()
    {
        var services = new ServiceCollection()
            .AddLariCliAgentExecution(ConfigurationWith(Path.Combine(_root, "missing-cli"), profileEnabled: false));

        Assert.NotNull(services);
    }

    [Fact]
    public void AWorkspaceCommandWithAMissingExecutableFailsRegistration()
    {
        var options = Options(AgentExecutionKinds.Codex, "openai");
        options.Profiles[0].Workspace = new CliWorkspaceOptions
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = "build", Executable = Path.Combine(_root, "missing-tool") }]
        };

        var failure = Assert.Throws<InvalidOperationException>(options.ValidateExecutables);

        Assert.Contains("was not found", failure.Message);
        Assert.Contains("build", failure.Message);
    }

    private sealed class OneToolGateway : IAgentToolGateway
    {
        public ValueTask<IReadOnlyList<Lari.AI.Core.Tools.Domain.ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<Lari.AI.Core.Tools.Domain.ToolDescriptor>>([new("lookup", "d", [])]);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentToolCallOutcome("c", toolName, "ok", false));
    }

    [Theory]
    [InlineData(AgentExecutionKinds.ClaudeCode, "anthropic")]
    [InlineData(AgentExecutionKinds.Codex, "openai")]
    [InlineData(AgentExecutionKinds.OpenCode, "openrouter")]
    public async Task BridgeEndpointIsConfiguredWithoutWritingTheTokenToDiskOrArguments(string kind, string provider)
    {
        var options = Options(kind, provider);
        var context = Context(kind) with { ToolGateway = new OneToolGateway() };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);

        var token = plan.Environment["LARI_BRIDGE_TOKEN"];
        var attempt = Directory.GetParent(plan.WorkingDirectory)!.FullName;
        var files = Directory.GetFiles(attempt, "*", SearchOption.AllDirectories);
        var config = string.Concat(files.Select(File.ReadAllText));
        Assert.Matches(@"http://127\.0\.0\.1:\d+/mcp", config);
        Assert.DoesNotContain(token, config);
        Assert.DoesNotContain(plan.Arguments, argument => argument.Contains(token));
        if (kind == AgentExecutionKinds.ClaudeCode) Assert.Contains("mcp__lari", plan.Arguments);

        var port = new Uri(System.Text.RegularExpressions.Regex.Match(config, @"http://127\.0\.0\.1:\d+/mcp").Value);
        await plan.Cleanup!();
        using var client = new System.Net.Sockets.TcpClient();
        await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(async () =>
            await client.ConnectAsync("127.0.0.1", port.Port, TestContext.Current.CancellationToken));
    }

    private static string ReadAttemptFile(CliExecutionPlan plan, params string[] relative) =>
        File.ReadAllText(Path.Combine([Directory.GetParent(plan.WorkingDirectory)!.FullName, .. relative]));

    [Fact]
    public async Task CodexConfigurationApprovesBridgeToolsAndDisablesEverythingElse()
    {
        var options = Options(AgentExecutionKinds.Codex, "openai");
        options.Profiles[0].Connections[0].BaseUrl = "http://127.0.0.1:9/v1";
        var context = Context(AgentExecutionKinds.Codex) with { ToolGateway = new OneToolGateway() };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);

        var toml = ReadAttemptFile(plan, "home", ".codex", "config.toml");
        // Under approval_policy "never" Codex refuses MCP calls that need approval, so the bridge's tools are pre-approved.
        Assert.Contains("default_tools_approval_mode = \"approve\"", toml);
        Assert.Contains("openai_base_url = \"http://127.0.0.1:9/v1\"", toml);
        Assert.Contains("shell_tool = false", toml);
        Assert.Contains("web_search = \"disabled\"", toml);
        Assert.Contains("inherit = \"none\"", toml);
        // Top-level keys precede every table, or TOML would attach them to the wrong table.
        Assert.True(toml.IndexOf("openai_base_url", StringComparison.Ordinal) < toml.IndexOf('['));
        await plan.Cleanup!();
    }

    [Theory]
    [InlineData(0, 1.5, "1.5")]    // no profile value: the remaining budget is the cap
    [InlineData(3, 1.5, "1.5")]    // the budget is lower than the profile value
    [InlineData(1, 1.5, "1")]      // the profile value is lower
    public async Task ClaudeCodeDollarCapIsDerivedFromTheRemainingUsdBudgetWhenTheProfileOptsIn(decimal profileCap, decimal remaining, string expected)
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.Profiles[0].MaxBudgetUsd = profileCap;
        options.Profiles[0].CapFromBudget = true;
        options.Validate();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var usage = new AgentExecutionUsage();
        usage.SetHeadroom(null, remaining);
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.ClaudeCode) with { Usage = usage }, TestContext.Current.CancellationToken);
        var arguments = plan.Arguments.ToList();
        Assert.Equal(expected, arguments[arguments.IndexOf("--max-budget-usd") + 1]);
        await plan.Cleanup!();
    }

    [Fact]
    public async Task ClaudeCodeKeepsTheProfileDollarCapWhenTheOptionIsOffOrNoUsdBudgetApplies()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.Profiles[0].MaxBudgetUsd = 3;
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var usage = new AgentExecutionUsage();
        usage.SetHeadroom(null, 1.5m);
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.ClaudeCode) with { Usage = usage }, TestContext.Current.CancellationToken);
        var arguments = plan.Arguments.ToList();
        Assert.Equal("3", arguments[arguments.IndexOf("--max-budget-usd") + 1]);
        await plan.Cleanup!();

        options.Profiles[0].CapFromBudget = true;
        options.Profiles[0].MaxBudgetUsd = 0;
        var noBudget = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var free = await noBudget.ResolveAsync(Context(AgentExecutionKinds.ClaudeCode) with { Usage = new AgentExecutionUsage() }, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("--max-budget-usd", free.Arguments);
        await free.Cleanup!();
    }

    [Fact]
    public void MaxApprovalPausesPerRunDefaultsToFiveBindsFromConfigurationAndMustBePositive()
    {
        Assert.Equal(5, new CliAgentOptions().MaxApprovalPausesPerRun);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:MaxApprovalPausesPerRun"] = "2"
        }).Build();
        var options = CliAgentOptions.Load(configuration);
        options.Validate();
        Assert.Equal(2, options.MaxApprovalPausesPerRun);

        options.MaxApprovalPausesPerRun = 0;
        Assert.Contains("MaxApprovalPausesPerRun", Assert.Throws<InvalidOperationException>(options.Validate).Message);
    }

    [Fact]
    public void CapFromBudgetBindsFromConfigurationAndReachesTheCatalog()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "t",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "codex",
            ["Runtime:CliAgents:Profiles:0:Executable"] = Exe,
            ["Runtime:CliAgents:Profiles:0:CapFromBudget"] = "true",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "c",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "openai",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "k",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "m1"
        }).Build();
        var options = CliAgentOptions.Load(configuration);
        options.Validate();

        Assert.True(options.Profiles[0].CapFromBudget);
        Assert.True(Assert.Single(options.BuildCatalog().ListForTenant("t")).CapFromBudget);
        Assert.False(new CliProfileOptions().CapFromBudget);
    }

    [Fact]
    public async Task ClaudeCodeReceivesTheProfileBudgetCapAndOtherKindsRejectIt()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.Profiles[0].MaxBudgetUsd = 1.5m;
        options.Validate();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.ClaudeCode), TestContext.Current.CancellationToken);
        var arguments = plan.Arguments.ToList();
        Assert.Equal("1.5", arguments[arguments.IndexOf("--max-budget-usd") + 1]);
        await plan.Cleanup!();

        var codex = Options(AgentExecutionKinds.Codex, "openai");
        codex.Profiles[0].MaxBudgetUsd = 1;
        Assert.Throws<InvalidOperationException>(codex.Validate);
    }

    [Fact]
    public async Task CodexAzureConnectionUsesAScopedProviderAndItsOwnKeyVariable()
    {
        var options = Options(AgentExecutionKinds.Codex, "azure-openai");
        options.Profiles[0].Connections[0].BaseUrl = "https://res.openai.azure.com/openai";
        options.Profiles[0].Connections[0].ApiVersion = "2025-01-01";
        options.Validate();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.Codex), TestContext.Current.CancellationToken);

        var toml = ReadAttemptFile(plan, "home", ".codex", "config.toml");
        Assert.Contains("model_provider = \"azure\"", toml);
        Assert.Contains("base_url = \"https://res.openai.azure.com/openai\"", toml);
        Assert.Contains("query_params = { api-version = \"2025-01-01\" }", toml);
        Assert.Contains("wire_api = \"responses\"", toml);
        Assert.DoesNotContain("openai_base_url", toml);
        Assert.True(toml.IndexOf("model_provider", StringComparison.Ordinal) < toml.IndexOf('['));
        Assert.True(plan.Environment.ContainsKey("AZURE_OPENAI_API_KEY"));
        Assert.False(plan.Environment.ContainsKey("CODEX_API_KEY"));
        await plan.Cleanup!();

        options.Profiles[0].Connections[0].BaseUrl = null;
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public async Task OpenCodeOpenAiCompatibleConnectionDeclaresACustomProviderWithoutTheKeyInTheFile()
    {
        var options = Options(AgentExecutionKinds.OpenCode, "openai-compatible");
        options.Profiles[0].Connections[0].BaseUrl = "http://gateway.internal/v1";
        options.Validate();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.OpenCode), TestContext.Current.CancellationToken);

        var text = File.ReadAllText(Path.Combine(plan.WorkingDirectory, "opencode.json"));
        Assert.DoesNotContain("secret-key", text);
        using var config = System.Text.Json.JsonDocument.Parse(text);
        var custom = config.RootElement.GetProperty("provider").GetProperty("custom");
        Assert.Equal("@ai-sdk/openai-compatible", custom.GetProperty("npm").GetString());
        Assert.Equal("http://gateway.internal/v1", custom.GetProperty("options").GetProperty("baseURL").GetString());
        Assert.Equal("{env:LARI_PROVIDER_API_KEY}", custom.GetProperty("options").GetProperty("apiKey").GetString());
        Assert.True(custom.GetProperty("models").TryGetProperty("m1", out _));
        Assert.Equal("secret-key", plan.Environment["LARI_PROVIDER_API_KEY"]);
        Assert.Contains("custom/m1", plan.Arguments);
        await plan.Cleanup!();

        options.Profiles[0].Connections[0].BaseUrl = null;
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public async Task OpenCodeConfigurationDeniesBuiltInActionsAndAllowsOnlyTheBridge()
    {
        var options = Options(AgentExecutionKinds.OpenCode, "anthropic");
        options.Profiles[0].Connections[0].BaseUrl = "http://127.0.0.1:9/v1";
        var context = Context(AgentExecutionKinds.OpenCode) with { ToolGateway = new OneToolGateway() };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);

        using var config = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(plan.WorkingDirectory, "opencode.json")));
        var permissions = config.RootElement.GetProperty("permissions").EnumerateArray().Select(p => (p.GetProperty("action").GetString(), p.GetProperty("effect").GetString())).ToArray();
        Assert.Equal([("*", "deny"), ("read", "allow"), ("lari_*", "allow")], permissions);
        Assert.Equal("http://127.0.0.1:9/v1", config.RootElement.GetProperty("provider").GetProperty("anthropic").GetProperty("options").GetProperty("baseURL").GetString());
        Assert.False(config.RootElement.GetProperty("mcp").GetProperty("servers").GetProperty("lari").GetProperty("oauth").GetBoolean());
        await plan.Cleanup!();
    }

    [Fact]
    public void ConnectionBaseUrlMustBeHttpOrHttps()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.Profiles[0].Connections[0].BaseUrl = "ftp://example.test";
        Assert.Throws<InvalidOperationException>(options.Validate);
        options.Profiles[0].Connections[0].BaseUrl = "https://gateway.example.test/v1";
        options.Validate();
    }

    [Fact]
    public async Task AttemptEnvironmentDisablesTelemetryAndPointsClaudeAtTheGateway()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic");
        options.Profiles[0].Connections[0].BaseUrl = "https://gateway.example.test";
        var plan = await Plan(options, AgentExecutionKinds.ClaudeCode);
        Assert.Equal("https://gateway.example.test", plan.Environment["ANTHROPIC_BASE_URL"]);
        Assert.Equal("1", plan.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]);
        Assert.Equal("1", plan.Environment["DISABLE_TELEMETRY"]);
        Assert.Equal("1", plan.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
        await plan.Cleanup!();
    }

    [Fact]
    public async Task WithoutToolsNoBridgeIsConfigured()
    {
        var plan = await Plan(Options(AgentExecutionKinds.ClaudeCode, "anthropic"), AgentExecutionKinds.ClaudeCode);
        Assert.DoesNotContain("LARI_BRIDGE_TOKEN", plan.Environment.Keys);
        Assert.DoesNotContain("--allowedTools", plan.Arguments);
        var mcp = await File.ReadAllTextAsync(Path.Combine(Directory.GetParent(plan.WorkingDirectory)!.FullName, "mcp.json"), TestContext.Current.CancellationToken);
        Assert.Equal("{\"mcpServers\":{}}", mcp);
        await plan.Cleanup!();
    }
}
