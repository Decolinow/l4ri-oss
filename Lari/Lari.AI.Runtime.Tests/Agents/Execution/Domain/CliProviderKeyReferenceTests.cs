using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// <c>ApiKey = "provider:anthropic"</c> on a CLI connection: the key is the <c>ApiKey</c> of the Anthropic provider module (Admin > Modules) of the
/// request's tenant, resolved when the attempt starts the way the module's chat client does (host configuration, then the tenant's stored value).
/// </summary>
public sealed class CliProviderKeyReferenceTests : IDisposable
{
    private const string StoredKey = "sk-ant-from-the-module-key-0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-cli-provkey-" + Guid.NewGuid().ToString("N"));
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class ReversingEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (new string(plainText.Reverse().ToArray()), "iv");
        public string Decrypt(string encryptedValue, string iv) => new string(encryptedValue.Reverse().ToArray());
    }

    private sealed class Registry : IModuleRegistry
    {
        public IReadOnlyList<ModuleDescriptor> ListRegistered() =>
        [
            new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic")
            {
                Parameters = [new ModuleParameterDefinition("ApiKey", "API Key", "key", IsRequired: true, IsSecret: true)]
            }
        ];
    }

    private static async Task<InMemoryModuleConfigStore> StoreWithKeyAsync(string tenant, string key)
    {
        var store = new InMemoryModuleConfigStore();
        var (encrypted, iv) = new ReversingEncryption().Encrypt(key);
        await store.UpsertAsync(new ModuleConfigValue(tenant, "anthropic", "ApiKey", iv + "." + encrypted, true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        return store;
    }

    private CliAgentOptions Options(string apiKey = "provider:anthropic", string provider = "anthropic", string kind = AgentExecutionKinds.ClaudeCode) => new()
    {
        Enabled = true,
        WorkspaceRoot = _root,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = kind, Executable = Exe,
                Connections = [new CliConnectionOptions { Id = "c", Provider = provider, ApiKey = apiKey, Models = ["m1"] }]
            }
        ]
    };

    private static AgentExecutionContext Context(string tenant = "t") =>
        new(AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1", SystemPrompt = "be brief"
        }, new AgentRunRequest(AgentId.Create(), "hello") { TenantId = tenant }, AgentRunId.Create(), RuntimeLimits.Default);

    private static async Task<CliExecutionPlan> PlanAsync(CliAgentOptions options, IModuleConfigStore? store, IConfiguration? configuration = null, string tenant = "t", bool encryption = true)
    {
        var factory = new DefaultCliExecutionPlanFactory(options, tenantSettings: store, moduleRegistry: new Registry(), configuration: configuration,
            encryption: encryption ? new ReversingEncryption() : null);
        return await new CatalogCliExecutionPlanResolver(options.BuildCatalog(), factory).ResolveAsync(Context(tenant), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TheTenantsAnthropicModuleKeyIsTheCliKeyAndTheReferenceNeverReachesTheProcess()
    {
        var plan = await PlanAsync(Options(), await StoreWithKeyAsync("t", StoredKey));

        Assert.Equal(StoredKey, plan.Environment["ANTHROPIC_API_KEY"]);
        Assert.DoesNotContain(plan.Environment.Values, value => value.StartsWith("provider:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheKeyOfAnotherTenantIsNotUsed()
    {
        var store = await StoreWithKeyAsync("other-tenant", StoredKey);

        var error = await Assert.ThrowsAsync<LariException>(() => PlanAsync(Options(), store, tenant: "t"));

        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
    }

    [Fact]
    public async Task HostConfigurationOfTheModuleWinsOverTheTenantValue()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:anthropic:ApiKey"] = "sk-ant-pinned-by-the-host-0123456789" }).Build();

        var plan = await PlanAsync(Options(), await StoreWithKeyAsync("t", StoredKey), configuration);

        Assert.Equal("sk-ant-pinned-by-the-host-0123456789", plan.Environment["ANTHROPIC_API_KEY"]);
    }

    [Fact]
    public async Task AModuleWithoutAKeyFailsClearlyAndTheMessageNamesTheModuleNeverAValue()
    {
        var error = await Assert.ThrowsAsync<LariException>(() => PlanAsync(Options(), new InMemoryModuleConfigStore()));

        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
        Assert.Contains("anthropic provider module has no ApiKey", error.Message);
        Assert.Contains("Admin > Modules", error.Message);
        Assert.DoesNotContain("provider:", error.Message);
    }

    [Fact]
    public async Task AStoredKeyThatCannotBeDecryptedFailsWithoutEchoingIt()
    {
        var store = await StoreWithKeyAsync("t", StoredKey);
        var error = await Assert.ThrowsAsync<LariException>(() => PlanAsync(Options(), store, encryption: false));

        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
        Assert.DoesNotContain(StoredKey, error.Message);
        Assert.DoesNotContain("0123456789", error.Message);
    }

    [Fact]
    public async Task TheResolvedKeyIsScrubbedFromDiagnosticsLikeAnyOtherSecret()
    {
        var plan = await PlanAsync(Options(), await StoreWithKeyAsync("t", StoredKey));

        var scrubbed = CliDiagnosticScrubber.Scrub($"401 invalid x-api-key {StoredKey} for the request", plan.Environment);

        Assert.DoesNotContain(StoredKey, scrubbed);
        Assert.DoesNotContain("0123456789", scrubbed);
    }

    [Fact]
    public void TheReferenceIsValidOnlyForTheConnectionsOwnProviderModule()
    {
        Options().Validate();
        Options("provider:openai", "openai", AgentExecutionKinds.Codex).Validate();
        Options("provider:openrouter", "openrouter", AgentExecutionKinds.OpenCode).Validate();

        var mismatch = Assert.Throws<InvalidOperationException>(Options("provider:openai", "anthropic").Validate);
        Assert.Contains("does not match the connection's provider", mismatch.Message);
        var unknown = Assert.Throws<InvalidOperationException>(Options("provider:mongodb", "anthropic").Validate);
        Assert.Contains("provider reference", unknown.Message);
    }

    [Fact]
    public async Task TheSameReferenceWorksForTheOpenAiModuleOfACodexConnection()
    {
        var store = new InMemoryModuleConfigStore();
        var (encrypted, iv) = new ReversingEncryption().Encrypt("sk-openai-from-the-module-0123456789");
        await store.UpsertAsync(new ModuleConfigValue("t", "openai", "ApiKey", iv + "." + encrypted, true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = Exe,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "provider:openai", Models = ["m1"] }]
                }
            ]
        };
        var context = Context() with { Agent = Context().Agent with { ExecutionKind = AgentExecutionKinds.Codex } };

        var plan = await new CatalogCliExecutionPlanResolver(options.BuildCatalog(),
            new DefaultCliExecutionPlanFactory(options, tenantSettings: store, encryption: new ReversingEncryption())).ResolveAsync(context, TestContext.Current.CancellationToken);

        Assert.Contains("sk-openai-from-the-module-0123456789", plan.Environment.Values);
    }
}
