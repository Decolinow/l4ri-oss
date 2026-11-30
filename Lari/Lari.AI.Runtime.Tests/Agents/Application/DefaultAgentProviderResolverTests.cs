using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class DefaultAgentProviderResolverTests
{
    private static readonly string[] Providers = ["anthropic", "google-gemini", "openrouter", "amazon", "google", "zai", "pollinations", "local-echo"];

    private readonly InMemoryModuleEnablementStore _enablement = new();
    private readonly InMemoryModuleConfigStore _config = new();

    private static ModuleDescriptor Descriptor(string name, bool requiresKey, string? modelParameter = "Model", string? model = null)
    {
        var parameters = new List<ModuleParameterDefinition>();
        if (requiresKey)
        {
            parameters.Add(new ModuleParameterDefinition("ApiKey", "API key", null, IsRequired: true, IsSecret: true));
        }

        if (modelParameter is not null)
        {
            parameters.Add(new ModuleParameterDefinition(modelParameter, "Model", null, IsRequired: false, IsSecret: false, DefaultValue: model ?? $"{name}-model"));
        }

        return new ModuleDescriptor(name, ModuleCategory.ModelProvider, name.ToUpperInvariant()) { Parameters = parameters };
    }

    private DefaultAgentProviderResolver Create(
        IEnumerable<string>? registered = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        DefaultAgentProviderOptions? options = null)
    {
        var names = (registered ?? Providers).ToArray();
        var descriptors = names.Select(name => name switch
        {
            "local-echo" => Descriptor(name, requiresKey: false),
            "pollinations" => Descriptor(name, requiresKey: false),
            "amazon" => Descriptor(name, requiresKey: false, modelParameter: "ModelId") with
            {
                Parameters =
                [
                    new ModuleParameterDefinition("ModelId", "Model", null, IsRequired: false, IsSecret: false, DefaultValue: "amazon-model"),
                    new ModuleParameterDefinition("ApiKey", "Key", null, IsRequired: false, IsSecret: true),
                    new ModuleParameterDefinition("AccessKey", "Access", null, IsRequired: false, IsSecret: true),
                    new ModuleParameterDefinition("SecretKey", "Secret", null, IsRequired: false, IsSecret: true),
                    new ModuleParameterDefinition("ProfileName", "Profile", null, IsRequired: false, IsSecret: false)
                ]
            },
            _ => Descriptor(name, requiresKey: true)
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build();
        return new DefaultAgentProviderResolver(
            new InMemoryModuleRegistry(descriptors),
            _enablement,
            names.Select(name => (IChatClientFactory)new Factory(name)),
            options,
            _config,
            encryption: null,
            configuration: configuration);
    }

    private async Task EnableAsync(string tenant, params string[] modules)
    {
        foreach (var module in modules)
        {
            await _enablement.UpsertAsync(
                new ModuleEnablementRecord(tenant, module, true, DateTimeOffset.UtcNow, "test"),
                TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void LogsTheEffectiveProviderOrderOnceAtConstruction()
    {
        var logger = new OrderLogger();
        _ = new DefaultAgentProviderResolver(
            new InMemoryModuleRegistry([]),
            _enablement,
            [],
            new DefaultAgentProviderOptions { ProviderPreference = ["anthropic", "google-gemini", "openrouter"] },
            logger: logger);

        var line = Assert.Single(logger.Lines);
        Assert.Contains("anthropic, google-gemini, openrouter", line);
        Assert.Equal(["anthropic", "google-gemini", "openrouter"], DefaultAgentProviderOptions.DefaultPreference.Take(3));
    }

    private sealed class OrderLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Information)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task PicksTheFirstEnabledAndConfiguredProviderInPreferenceOrder()
    {
        await EnableAsync("t1", "openrouter", "anthropic");
        var resolver = Create(settings: new Dictionary<string, string?>
        {
            ["Modules:openrouter:ApiKey"] = "key-1",
            ["Modules:anthropic:ApiKey"] = "key-2",
        });

        var resolution = await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken);

        Assert.NotNull(resolution);
        Assert.Equal("anthropic", resolution.Provider);
        Assert.Equal("ANTHROPIC", resolution.DisplayName);
        Assert.Equal("anthropic-model", resolution.Model);
        Assert.Single(resolution.Considered);
    }

    [Fact]
    public async Task SkipsAnEnabledProviderWithMissingRequiredParametersAndSaysWhy()
    {
        await EnableAsync("t1", "openrouter", "anthropic");
        var resolver = Create(settings: new Dictionary<string, string?> { ["Modules:openrouter:ApiKey"] = "key-2" });

        var resolution = await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken);

        Assert.NotNull(resolution);
        Assert.Equal("openrouter", resolution.Provider);
        Assert.Collection(
            resolution.Considered,
            first =>
            {
                Assert.Equal("anthropic", first.Module);
                Assert.False(first.Usable);
                Assert.Equal("not configured: ApiKey", first.Reason);
            },
            second => Assert.False(second.Usable), // google-gemini: not enabled
            third => Assert.True(third.Usable));
    }

    [Fact]
    public async Task SkipsAConfiguredProviderThatIsNotEnabledForTheTenant()
    {
        await EnableAsync("t1", "openrouter");
        var resolver = Create(settings: new Dictionary<string, string?>
        {
            ["Modules:openrouter:ApiKey"] = "key-1",
            ["Modules:anthropic:ApiKey"] = "key-2",
        });

        var resolution = await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken);

        Assert.Equal("openrouter", resolution!.Provider);
        Assert.Equal("not enabled", resolution.Considered[0].Reason);
    }

    [Fact]
    public async Task EnablementIsPerTenant()
    {
        await EnableAsync("t1", "openrouter");
        await EnableAsync("t2", "anthropic");
        var resolver = Create(settings: new Dictionary<string, string?>
        {
            ["Modules:openrouter:ApiKey"] = "key-1",
            ["Modules:anthropic:ApiKey"] = "key-2",
        });

        Assert.Equal("openrouter", (await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken))!.Provider);
        Assert.Equal("anthropic", (await resolver.ResolveAsync("t2", TestContext.Current.CancellationToken))!.Provider);
        Assert.Null(await resolver.ResolveAsync("t3", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ATenantStoredValueSatisfiesARequiredParameter()
    {
        await EnableAsync("t1", "openrouter");
        await EnableAsync("t2", "openrouter");
        await _config.UpsertAsync(
            new ModuleConfigValue("t1", "openrouter", "ApiKey", "stored-key", false, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);
        var resolver = Create();

        Assert.Equal("openrouter", (await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken))!.Provider);
        Assert.Null(await resolver.ResolveAsync("t2", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FallsBackToLocalEchoOnlyWhenItIsRegisteredAndEnabled()
    {
        await EnableAsync("t1", "local-echo");
        var resolver = Create();

        var resolution = await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken);

        Assert.Equal("local-echo", resolution!.Provider);
        Assert.Equal("local-echo-model", resolution.Model);
        Assert.Equal(DefaultAgentProviderOptions.DefaultPreference.Count, resolution.Considered.Count);

        var withoutEcho = Create(registered: Providers.Where(name => name != "local-echo"));
        Assert.Null(await withoutEcho.ResolveAsync("t1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReturnsNothingWhenNoProviderIsUsable()
    {
        await EnableAsync("t1", "openrouter");
        var resolver = Create();

        Assert.Null(await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken));
        var explanation = await resolver.ExplainAsync("t1", TestContext.Current.CancellationToken);
        Assert.Equal("not enabled", explanation[0].Reason);
        Assert.Equal("not enabled", explanation[1].Reason);
        Assert.Equal("not configured: ApiKey", explanation[2].Reason);
    }

    [Fact]
    public async Task AmazonNeedsOneOfItsCredentialSetsEvenWithoutRequiredParameters()
    {
        await EnableAsync("t1", "amazon");
        var bare = Create(registered: ["amazon", "pollinations"]);
        Assert.Null(await bare.ResolveAsync("t1", TestContext.Current.CancellationToken));

        var credentialed = Create(
            registered: ["amazon"],
            settings: new Dictionary<string, string?> { ["Modules:amazon:AccessKey"] = "a", ["Modules:amazon:SecretKey"] = "b" });
        var resolution = await credentialed.ResolveAsync("t1", TestContext.Current.CancellationToken);
        Assert.Equal("amazon", resolution!.Provider);
        Assert.Equal("amazon-model", resolution.Model);
    }

    [Fact]
    public async Task OpenRouterWithoutADeclaredModelUsesTheCatalogDefault()
    {
        await EnableAsync("t1", "openrouter");
        var descriptor = new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
        {
            Parameters = [new ModuleParameterDefinition("ApiKey", "API key", null, IsRequired: true, IsSecret: true)]
        };
        var resolver = new DefaultAgentProviderResolver(
            new InMemoryModuleRegistry([descriptor]),
            _enablement,
            [new Factory("openrouter")],
            configuration: new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:openrouter:ApiKey"] = "k" }).Build());

        Assert.Equal("google/gemini-3.5-flash-lite", (await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken))!.Model);
    }

    [Fact]
    public async Task ACustomPreferenceListReordersTheProviders()
    {
        await EnableAsync("t1", "openrouter", "anthropic");
        var resolver = Create(
            settings: new Dictionary<string, string?> { ["Modules:openrouter:ApiKey"] = "k1", ["Modules:anthropic:ApiKey"] = "k2" },
            options: new DefaultAgentProviderOptions { ProviderPreference = ["openrouter", "anthropic"] });

        Assert.Equal("openrouter", (await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken))!.Provider);
    }

    [Fact]
    public async Task AnUnregisteredModuleIsReportedAndSkipped()
    {
        await EnableAsync("t1", "openrouter");
        var resolver = Create(
            registered: ["openrouter"],
            settings: new Dictionary<string, string?> { ["Modules:openrouter:ApiKey"] = "k" });

        var resolution = await resolver.ResolveAsync("t1", TestContext.Current.CancellationToken);

        Assert.Equal("openrouter", resolution!.Provider);
        Assert.Equal("not registered", resolution.Considered[0].Reason);
    }

    [Theory]
    [InlineData("anthropic,openrouter", new[] { "anthropic", "openrouter" })]
    [InlineData(" OpenRouter ; zai ,openrouter", new[] { "openrouter", "zai" })]
    public void PreferenceReadsACommaSeparatedValue(string value, string[] expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DefaultAgent:ProviderPreference"] = value }).Build();

        Assert.Equal(expected, DefaultAgentProviderOptions.FromConfiguration(configuration).ProviderPreference);
    }

    [Fact]
    public void PreferenceReadsAnIndexedListAndFallsBackToTheDefaultWhenEmpty()
    {
        var indexed = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DefaultAgent:ProviderPreference:0"] = "zai",
                ["DefaultAgent:ProviderPreference:1"] = "anthropic"
            }).Build();
        Assert.Equal(["zai", "anthropic"], DefaultAgentProviderOptions.FromConfiguration(indexed).ProviderPreference);

        var empty = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DefaultAgent:ProviderPreference"] = "" }).Build();
        Assert.Equal(DefaultAgentProviderOptions.DefaultPreference, DefaultAgentProviderOptions.FromConfiguration(empty).ProviderPreference);
        Assert.Equal(DefaultAgentProviderOptions.DefaultPreference, DefaultAgentProviderOptions.FromConfiguration(null).ProviderPreference);
        Assert.Equal(
            ["anthropic", "google-gemini", "openrouter", "amazon", "google", "openai", "zai", "pollinations", "local-echo"],
            DefaultAgentProviderOptions.DefaultPreference);
    }

    private sealed class Factory(string moduleName) : IChatClientFactory
    {
        public string ModuleName => moduleName;

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
            => throw new NotSupportedException();
    }
}
