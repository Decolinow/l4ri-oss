using Lari.AI.Api.DependencyInjection;
using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// <c>Lari:Modules:SeedDefaults=true</c> (set by the Compose file and the Helm chart) enables the default module set for the
/// bootstrap tenant; <c>Modules:{id}:Enabled</c> and <c>Lari:Modules:DefaultEnabled</c> adjust it.
/// </summary>
public sealed class CoreApiDefaultModuleSeedingTests
{
    private static readonly string[] CoreDefaults =
        ["usage-analytics", "documents", "in-memory-eventbus", "prompts", "skills", "storage-local", "openrouter", "anthropic", "google-gemini"];

    private static Dictionary<string, string?> Seeded(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?> { ["Lari:Modules:SeedDefaults"] = "true" };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static Dictionary<string, string?> WithStores(params (string Key, string Value)[] extra)
        => Seeded([
            ("Modules:qdrant:Host", "qdrant"),
            ("Modules:neo4j:Uri", "bolt://neo4j:7687"),
            ("Modules:neo4j:Password", "synthetic-neo4j-test-password"),
            ("Memory:Audit:RequireDurable", "false"),
            .. extra]);

    private static async Task<bool> IsEnabledAsync(CoreApiFactory factory, string module)
        => (await factory.Services.GetRequiredService<IModuleEnablementStore>()
            .GetAsync("default", module, TestContext.Current.CancellationToken)).IsEnabled;

    [Fact]
    public async Task WithoutTheSwitch_NothingBeyondTheConfiguredStoresIsEnabled()
    {
        using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        foreach (var module in CoreDefaults.Where(name => name != "storage-local"))
        {
            Assert.False(await IsEnabledAsync(factory, module), module);
        }
    }

    [Fact]
    public async Task WithTheSwitch_TheCoreModulesAndTheInMemoryVectorStoreAreEnabledWhenNoQdrantIsConfigured()
    {
        using var factory = new CoreApiFactory { Settings = Seeded() };
        using var client = factory.CreateClient();

        foreach (var module in CoreDefaults)
        {
            Assert.True(await IsEnabledAsync(factory, module), module);
        }

        Assert.True(await IsEnabledAsync(factory, "in-memory-vector"));
    }

    [Fact]
    public async Task WithTheStores_QdrantAndNeo4jAreEnabledAndTheInMemoryVectorStoreStaysOff()
    {
        using var factory = new CoreApiFactory { Settings = WithStores() };
        using var client = factory.CreateClient();

        Assert.True(await IsEnabledAsync(factory, "qdrant"));
        Assert.True(await IsEnabledAsync(factory, "neo4j"));
        Assert.True(await IsEnabledAsync(factory, "openrouter"));
        Assert.False(await IsEnabledAsync(factory, "in-memory-vector"));
    }

    [Fact]
    public async Task TheOfflineProviderIsEnabledWhenTheHostSelectsIt()
    {
        using var factory = new CoreApiFactory
        {
            Settings = Seeded(("DefaultAgent:ChatClientName", "local-echo"), ("DefaultAgent:ModelId", "local-echo-1"))
        };
        using var client = factory.CreateClient();

        Assert.True(await IsEnabledAsync(factory, "local-echo"));
    }

    [Fact]
    public async Task AnExplicitDisableWins_EvenOverTheGenericBootstrapOfAConfiguredModule()
    {
        using var factory = new CoreApiFactory
        {
            Settings = WithStores(("Modules:neo4j:Enabled", "false"), ("Modules:openrouter:Enabled", "false"))
        };
        using var client = factory.CreateClient();

        Assert.False(await IsEnabledAsync(factory, "neo4j"));
        Assert.False(await IsEnabledAsync(factory, "openrouter"));
        Assert.True(await IsEnabledAsync(factory, "anthropic"));
    }

    [Fact]
    public async Task AnExplicitEnableAddsAModuleOutsideTheDefaultSet()
    {
        using var factory = new CoreApiFactory
        {
            Settings = Seeded(("Lari:Modules:DefaultEnabled", "openrouter"), ("Modules:skills:Enabled", "true"))
        };
        using var client = factory.CreateClient();

        Assert.True(await IsEnabledAsync(factory, "openrouter"));
        Assert.True(await IsEnabledAsync(factory, "skills"));
        Assert.False(await IsEnabledAsync(factory, "anthropic"));
        Assert.False(await IsEnabledAsync(factory, "documents"));
    }

    [Fact]
    public async Task AnExplicitDefaultList_IsNotExtendedWithTheInMemoryVectorStore()
    {
        using var factory = new CoreApiFactory { Settings = Seeded(("Lari:Modules:DefaultEnabled", "openrouter")) };
        using var client = factory.CreateClient();

        Assert.True(await IsEnabledAsync(factory, "openrouter"));
        Assert.False(await IsEnabledAsync(factory, "in-memory-vector"));
    }

    [Fact]
    public async Task AnExplicitDefaultList_MayNameTheInMemoryVectorStore()
    {
        using var factory = new CoreApiFactory { Settings = Seeded(("Lari:Modules:DefaultEnabled", "openrouter,in-memory-vector")) };
        using var client = factory.CreateClient();

        Assert.True(await IsEnabledAsync(factory, "in-memory-vector"));
    }

    [Theory]
    [InlineData("qdrant")]
    [InlineData("neo4j")]
    public async Task AnExplicitDisable_HoldsEvenWhenTheDefaultsAreNotSeeded(string module)
    {
        using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:qdrant:Host"] = "qdrant",
                ["Modules:neo4j:Uri"] = "bolt://neo4j:7687",
                ["Modules:neo4j:Password"] = "synthetic-neo4j-test-password",
                ["Memory:Audit:RequireDurable"] = "false",
                [$"Modules:{module}:Enabled"] = "false"
            }
        };
        using var client = factory.CreateClient();

        Assert.False(await IsEnabledAsync(factory, module));
        // The other configured backend is still enabled.
        var other = module == "qdrant" ? "neo4j" : "qdrant";
        Assert.True(await IsEnabledAsync(factory, other));
    }

    [Theory]
    [InlineData("", "usage-analytics,documents,in-memory-eventbus,prompts,skills,storage-local,openrouter,anthropic,google-gemini,local-echo,redis")]
    [InlineData("a, b;c", "a,b,c")]
    public void TheDefaultSetComesFromConfigurationOrTheBuiltInList(string configured, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Modules:DefaultEnabled"] = configured })
            .Build();

        var set = DefaultModuleSeeding.ResolveDefaultSet(configuration);

        Assert.True(set.SetEquals(expected.Split(',')));
    }
}
