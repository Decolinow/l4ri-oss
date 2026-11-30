using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class MemoryGraphServiceExtensionsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();

    [Fact]
    public void Disabled_ByDefault_RegistersNoHookNoExtractorNoWorkerAndNoReconciliation()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryGraph(Config());

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMemoryGraphSaveHook));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMemoryGraphExtractor));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMemoryGraphChatClientResolver));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMemoryGraphRecall));
        // A delete still removes graph data written while the feature was on.
        Assert.Contains(services, d => d.ServiceType == typeof(IMemoryGraphErasure));
    }

    [Fact]
    public void Disabled_IgnoresTheRecallSwitch()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryGraph(Config(("Memory:Graph:Recall:Enabled", "true")));

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMemoryGraphRecall));
    }

    [Fact]
    public void Enabled_RegistersTheHookTheExtractorTheWorkerAndTheReconciliation_ButNotTheRecall()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryGraph(Config(("Memory:Graph:Enabled", "true")));

        Assert.Single(services, d => d.ServiceType == typeof(IMemoryGraphSaveHook));
        Assert.Single(services, d => d.ServiceType == typeof(IMemoryGraphExtractor));
        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IHostedService)));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMemoryGraphRecall));
    }

    [Fact]
    public void Enabled_WithTheRecallSwitch_RegistersTheRecall()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryGraph(Config(("Memory:Graph:Enabled", "true"), ("Memory:Graph:Recall:Enabled", "true")));

        Assert.Single(services, d => d.ServiceType == typeof(IMemoryGraphRecall));
    }

    [Fact]
    public void Enabled_BuildsTheWholeGraphFromTheHostServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IMemoryService>());
        services.AddSingleton(Mock.Of<IChatClientProvider>());
        services.AddLariMemoryGraph(Config(("Memory:Graph:Enabled", "true"), ("Memory:Graph:Recall:Enabled", "true")));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<MemoryGraphSaveHook>(provider.GetRequiredService<IMemoryGraphSaveHook>());
        Assert.IsType<GroundedMemoryGraphExtractor>(provider.GetRequiredService<IMemoryGraphExtractor>());
        Assert.IsType<MemoryGraphErasure>(provider.GetRequiredService<IMemoryGraphErasure>());
        Assert.True(provider.GetRequiredService<IMemoryGraphRecall>().Enabled);
        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.Single(hosted, service => service is MemoryGraphExtractionService);
        Assert.Single(hosted, service => service is MemoryGraphReconciliationService);
        Assert.Same(provider.GetRequiredService<IMemoryGraphJobStore>(), provider.GetRequiredService<IMemoryGraphJobQueue>());
    }

    [Fact]
    public async Task WithoutAGraphStorageModule_TheGraphStoreIsUnavailable()
    {
        var services = new ServiceCollection();
        services.AddLariMemoryGraph(Config());
        using var provider = services.BuildServiceProvider();

        Assert.Null(await provider.GetRequiredService<IMemoryGraphStoreResolver>().ResolveAsync("t1", CancellationToken.None));
    }

    [Theory]
    [InlineData("Memory:Graph:Extraction:MinConfidence", "2")]
    [InlineData("Memory:Graph:Extraction:MaxEntities", "40")]
    [InlineData("Memory:Graph:Worker:MaxConcurrency", "0")]
    [InlineData("Memory:Graph:Recall:Boost", "0.9")]
    [InlineData("Memory:Graph:Retention:FailedJobDays", "0")]
    public void ABadSettingStopsTheHost_AndNamesTheKey(string key, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddLariMemoryGraph(Config((key, value))));

        Assert.Contains(string.Join(":", key.Split(':').Take(3)), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABadVocabularyStopsTheHost()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariMemoryGraph(
            Config(("Memory:Graph:Extraction:Vocabulary:EntityTypes:0", "Not A Valid Id"))));

        Assert.Contains("Vocabulary", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultsAreOffAndConservative()
    {
        var options = MemoryGraphOptions.FromConfiguration(Config());

        Assert.False(options.Enabled);
        Assert.False(options.Recall.Enabled);
        Assert.Equal(MemoryGraphVerificationMode.Relations, options.Verification.Mode);
        Assert.Equal(7, options.Retention.FailedJobDays);
        Assert.Equal(0.6, options.Extraction.MinConfidence);
    }

    [Fact]
    public void TheHostModelSettingsBindToTheExtractionAndTheVerification()
    {
        var options = MemoryGraphOptions.FromConfiguration(Config(
            ("Memory:Graph:Extraction:ChatClient", "anthropic"),
            ("Memory:Graph:Extraction:Model", "claude-small"),
            ("Memory:Graph:Verification:ChatClient", "google"),
            ("Memory:Graph:Verification:Model", "gemini-check")));

        Assert.Equal(("anthropic", "claude-small"), (options.Extraction.ChatClient, options.Extraction.Model));
        Assert.Equal(("google", "gemini-check"), (options.Verification.ChatClient, options.Verification.Model));
        Assert.Null(MemoryGraphOptions.FromConfiguration(Config()).Extraction.Model);
    }

    [Fact]
    public void TheSettingsResolverExistsOnlyWhenTheHostEnablesTheGraph_AndTheMemoryPolicyReachesTheHook()
    {
        var disabled = new ServiceCollection();
        disabled.AddLariMemoryGraph(Config());
        Assert.DoesNotContain(disabled, d => d.ServiceType == typeof(IMemoryGraphSettingsResolver));

        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IMemoryService>());
        services.AddSingleton(Mock.Of<IChatClientProvider>());
        services.AddSingleton(Mock.Of<IMemoryPolicyStore>());
        services.AddLariMemoryGraph(Config(("Memory:Graph:Enabled", "true")));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<MemoryGraphSettingsResolver>(provider.GetRequiredService<IMemoryGraphSettingsResolver>());
        Assert.Same(
            provider.GetRequiredService<IMemoryGraphSettingsResolver>(), provider.GetRequiredService<IMemoryGraphSettingsResolver>());
    }

    [Fact]
    public void AValidExtendedVocabularyIsAccepted()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryGraph(Config(
            ("Memory:Graph:Extraction:Vocabulary:EntityTypes:0", "pet"),
            ("Memory:Graph:Extraction:Vocabulary:RelationTypes:0:Id", "adopted"),
            ("Memory:Graph:Extraction:Vocabulary:RelationTypes:0:Subjects:0", "user"),
            ("Memory:Graph:Extraction:Vocabulary:RelationTypes:0:Objects:0", "pet"),
            ("Memory:Graph:Extraction:Vocabulary:RelationTypes:0:UserSubjectAllowed", "true")));

        using var provider = services.BuildServiceProvider();
        var vocabulary = provider.GetRequiredService<MemoryGraphVocabulary>();
        Assert.Contains("pet", vocabulary.EntityTypes);
        Assert.True(vocabulary.TryGetRelation("adopted", out _));
    }
}
