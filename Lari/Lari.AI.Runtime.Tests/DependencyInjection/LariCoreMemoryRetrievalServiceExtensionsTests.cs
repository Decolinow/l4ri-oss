using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class LariCoreMemoryRetrievalServiceExtensionsTests
{
    [Fact]
    public void FromConfiguration_UsesSharedDefaultsAndMemoryFallsBackToRagDimensions()
    {
        var options = LariCoreMemoryRetrievalOptions.FromConfiguration(
            new ConfigurationBuilder().Build());

        Assert.False(options.EnableEntityExtraction);
        Assert.False(options.EnableHyDE);
        Assert.False(options.AllowProcessLocalKeywordIndex);
        Assert.Equal(1536, options.EmbeddingDimensions);
        Assert.Equal(1536, options.MemoryEmbeddingDimensions);
        Assert.Equal(500, options.MaxTokensPerChunk);
        Assert.Equal(TimeSpan.FromSeconds(20), options.LlmDescriptionTimeout);
        Assert.Equal(RagDocumentPreviewSettings.CreateDefault(), options.PreviewSettings);
        Assert.Equal(RagMetadataSuggestionSettings.CreateDefault(), options.SuggestionSettings);
    }

    [Fact]
    public void FromConfiguration_BindsSharedSettingsAndPreservesIndependentMemoryDimensions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rag:EntityExtraction:Enabled"] = "true",
                ["Rag:HyDE:Enabled"] = "true",
                ["Rag:Keyword:AllowProcessLocalIndex"] = "true",
                ["Rag:EmbeddingDimensions"] = "1024",
                ["Memory:EmbeddingDimensions"] = "768",
                ["Rag:MaxTokensPerChunk"] = "320",
                ["Rag:DocumentPreview:Enabled"] = "false",
                ["Rag:DocumentPreview:TtlMinutes"] = "27",
                ["Rag:MetadataSuggestions:Enabled"] = "false",
                ["Rag:MetadataSuggestions:MaxKeywords"] = "7",
                ["Rag:MetadataSuggestions:LlmTimeoutSeconds"] = "33"
            })
            .Build();

        var options = LariCoreMemoryRetrievalOptions.FromConfiguration(configuration);

        Assert.True(options.EnableEntityExtraction);
        Assert.True(options.EnableHyDE);
        Assert.True(options.AllowProcessLocalKeywordIndex);
        Assert.Equal(1024, options.EmbeddingDimensions);
        Assert.Equal(768, options.MemoryEmbeddingDimensions);
        Assert.Equal(320, options.MaxTokensPerChunk);
        Assert.False(options.PreviewSettings.Enabled);
        Assert.Equal(27, options.PreviewSettings.TtlMinutes);
        Assert.False(options.SuggestionSettings.Enabled);
        Assert.Equal(7, options.SuggestionSettings.MaxKeywords);
        Assert.Equal(TimeSpan.FromSeconds(33), options.LlmDescriptionTimeout);
    }

    [Fact]
    public void FromConfiguration_EntityExtractionThresholdsHaveCheapDefaultsAndAreBound()
    {
        var defaults = LariCoreMemoryRetrievalOptions.FromConfiguration(new ConfigurationBuilder().Build()).EntityExtraction;
        Assert.Equal(4, defaults.BatchSize);
        Assert.Equal(8, defaults.MaxEntitiesPerChunk);
        Assert.Equal(80, defaults.MinChunkCharacters);
        Assert.Equal(2, defaults.MinMentions);

        var bound = LariCoreMemoryRetrievalOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rag:EntityExtraction:BatchSize"] = "1",
                ["Rag:EntityExtraction:MaxEntitiesPerChunk"] = "12",
                ["Rag:EntityExtraction:MinChunkCharacters"] = "200",
                ["Rag:EntityExtraction:MinMentions"] = "1"
            })
            .Build()).EntityExtraction;
        Assert.Equal(1, bound.BatchSize);
        Assert.Equal(12, bound.MaxEntitiesPerChunk);
        Assert.Equal(200, bound.MinChunkCharacters);
        Assert.Equal(1, bound.MinMentions);

        var clamped = LariCoreMemoryRetrievalOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rag:EntityExtraction:BatchSize"] = "0",
                ["Rag:EntityExtraction:MinMentions"] = "-3"
            })
            .Build()).EntityExtraction;
        Assert.Equal(1, clamped.BatchSize);
        Assert.Equal(1, clamped.MinMentions);
    }

    [Fact]
    public void AddLariCoreMemoryRetrievalServices_RegistersGenericServicesIdempotently()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        Assert.Same(services, services.AddLariCoreMemoryRetrievalServices(configuration));
        var hostedServices = services.Count(descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        Assert.Same(services, services.AddLariCoreMemoryRetrievalServices(configuration));

        // The vector job worker is registered once however often the registration runs.
        Assert.Equal(hostedServices, services.Count(descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagManagementService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(Lari.AI.Runtime.Memory.Vector.IMemoryEmbeddingProfileResolver));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(Lari.AI.Runtime.Memory.Vector.MemoryVectorJobOptions));
    }

    [Fact]
    public void AddLariMemoryVector_WithTheWorkerDisabled_RegistersNoWorker()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Memory:VectorJobs:Enabled"] = "false", ["Memory:EmbeddingReindex:Enabled"] = "false" })
            .Build();

        services.AddLariMemoryVector(configuration);

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
    }

    [Fact]
    public void AddLariMemoryVector_WithAnInvalidSetting_StopsTheHostWithTheKeyNamed()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Memory:VectorJobs:BatchSize"] = "0" })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariMemoryVector(configuration));

        Assert.Contains("Memory:VectorJobs", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddLariMemoryVector_RegistersTheReindexServiceOnce_AndTheGuardAndTheAdminAlways()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Memory:VectorJobs:Enabled"] = "false" })
            .Build();

        services.AddLariMemoryVector(configuration);
        services.AddLariMemoryVector(configuration);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(Lari.AI.Runtime.Memory.Vector.IMemoryEmbeddingChangeGuard));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(Lari.AI.Runtime.Memory.Vector.IMemoryEmbeddingReindexAdmin));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(Lari.AI.Runtime.Memory.Vector.MemoryEmbeddingReindexOptions));
    }

    [Fact]
    public void AddLariMemoryVector_WithAnInvalidReindexSetting_StopsTheHostWithTheKeyNamed()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Memory:EmbeddingReindex:PageSize"] = "1000" })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariMemoryVector(configuration));

        Assert.Contains("Memory:EmbeddingReindex", exception.Message, StringComparison.Ordinal);
    }
}
