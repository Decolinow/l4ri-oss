using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers.Application;

/// <summary>
/// A provider that is enabled but has no value for a required setting fails with a typed, user-facing error that names the
/// module and the setting (never a value), instead of the factory's bare KeyNotFoundException.
/// </summary>
public sealed class ModuleNotConfiguredTests
{
    private const string Tenant = "tenant-a";

    private static readonly ModuleDescriptor OpenRouter = new("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
    {
        Parameters =
        [
            new ModuleParameterDefinition("ApiKey", "API Key", null, IsRequired: true, IsSecret: true),
            new ModuleParameterDefinition("Model", "Model", null, IsRequired: true, IsSecret: false, DefaultValue: "openrouter/free"),
            new ModuleParameterDefinition("BaseUrl", "Base URL", null, IsRequired: false, IsSecret: false),
        ],
    };

    [Fact]
    public void TheMessageNamesTheModuleAndTheMissingParametersOnly()
    {
        var exception = new ModuleNotConfiguredException("openrouter", ["ApiKey", "OrganizationId"]);

        Assert.Equal("The provider openrouter is enabled but not configured: set ApiKey, OrganizationId in Admin > Modules", exception.Message);
        Assert.Equal(["ApiKey", "OrganizationId"], exception.MissingParameters);
        Assert.Equal("provider_not_configured", ModuleNotConfiguredException.ErrorCode);
    }

    [Fact]
    public void TheGuard_ListsRequiredParametersWithoutAValueOrADefault_AndIgnoresTheRest()
    {
        Assert.Equal(["ApiKey"], ModuleConfigurationGuard.MissingRequired(OpenRouter, new Dictionary<string, string> { ["Model"] = "m", ["ApiKey"] = "  " }));

        // Present, or required with a default, or optional: nothing to report. No descriptor: nothing known to check.
        Assert.Empty(ModuleConfigurationGuard.MissingRequired(OpenRouter, new Dictionary<string, string> { ["ApiKey"] = "k" }));
        Assert.Empty(ModuleConfigurationGuard.MissingRequired(null, new Dictionary<string, string>()));
    }

    [Fact]
    public void TheGuard_OnlyTranslatesAFailedConstruction_AndLeavesTolerantFactoriesAndOtherFailuresAlone()
    {
        var empty = new Dictionary<string, string>();

        // A factory that tolerates the missing key (it has another source for it) builds its client.
        Assert.Equal("client", ModuleConfigurationGuard.Create(OpenRouter, "openrouter", empty, () => "client"));

        // A factory that fails because of the missing key becomes the typed error and keeps the original as its cause.
        var inner = new KeyNotFoundException("The given key 'ApiKey' was not present in the dictionary.");
        var translated = Assert.Throws<ModuleNotConfiguredException>(() =>
            ModuleConfigurationGuard.Create<string>(OpenRouter, "openrouter", empty, () => throw inner));
        Assert.Same(inner, translated.InnerException);

        // A failure with nothing missing (or of another kind) is not hidden behind the typed error.
        Assert.Throws<KeyNotFoundException>(() =>
            ModuleConfigurationGuard.Create<string>(OpenRouter, "openrouter", new Dictionary<string, string> { ["ApiKey"] = "k" }, () => throw new KeyNotFoundException()));
        Assert.Throws<NotSupportedException>(() =>
            ModuleConfigurationGuard.Create<string>(OpenRouter, "openrouter", empty, () => throw new NotSupportedException()));
    }

    [Fact]
    public async Task TheChatClientProvider_TurnsTheFactorysKeyNotFoundIntoTheTypedError_WithoutTheValueOfAnySetting()
    {
        var factory = new ThrowingFactory();
        var provider = await CreateProviderAsync(factory, HostConfiguration());

        var exception = await Assert.ThrowsAsync<ModuleNotConfiguredException>(() =>
            provider.GetClientAsync("openrouter", Tenant, cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(["ApiKey"], exception.MissingParameters);
        Assert.DoesNotContain("x.example", exception.Message);
        Assert.IsType<KeyNotFoundException>(exception.InnerException);
    }

    [Fact]
    public async Task ARunWhoseProviderIsNotConfigured_FailsWithAStableCodeAndOneWarning()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = await CreateProviderAsync(new ThrowingFactory(), HostConfiguration());
        var logger = new CapturingLogger<InMemoryAgentRuntime>();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("not-configured-agent", "Desc", "System") with { ChatClientName = "openrouter", TenantId = Tenant };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: provider, logger: logger);

        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = Tenant, UserId = "u" }, cancellationToken: token)
            .ToListAsync(cancellationToken: token);

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("The provider openrouter is enabled but not configured: set ApiKey in Admin > Modules", failed.Message);
        var data = JsonSerializer.Serialize(failed.Data);
        Assert.Contains("\"errorCode\":\"provider_not_configured\"", data);
        Assert.Contains("\"provider\":\"openrouter\"", data);
        Assert.Contains("ApiKey", data);

        // One line, a Warning, no stack trace, with the stable field names and no raw tenant id.
        var line = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Contains("RunId=", line.Text);
        Assert.Contains("TenantHash=", line.Text);
        Assert.Contains("Agent=not-configured-agent", line.Text);
        Assert.Contains("ErrorCode=provider_not_configured", line.Text);
        Assert.DoesNotContain(Tenant, line.Text);
    }

    private static IConfiguration HostConfiguration()
        => new ConfigurationBuilder().AddInMemoryCollection([new("Modules:openrouter:BaseUrl", "https://x.example")]).Build();

    private static async Task<TenantAwareChatClientProvider> CreateProviderAsync(IChatClientFactory factory, IConfiguration configuration)
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "openrouter", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        return new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            enablement,
            [factory],
            new InMemoryModuleConfigStore(),
            encryptionService: null,
            new InMemoryModuleRegistry([OpenRouter]),
            configuration);
    }

    /// <summary>Reads its settings with an indexer like the real factories: a missing key is a KeyNotFoundException.</summary>
    private sealed class ThrowingFactory : IChatClientFactory
    {
        public string ModuleName => "openrouter";

        public int Calls { get; private set; }

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            Calls++;
            _ = config["ApiKey"];
            throw new InvalidOperationException("unreachable in these tests");
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Warning)
            {
                return;
            }

            var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Where(pair => pair.Key != "{OriginalFormat}").Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            lock (Entries) Entries.Add((logLevel, formatter(state, exception) + " | " + fields, exception));
        }
    }
}
