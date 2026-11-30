using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.DependencyInjection;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// The admin console creates collections without naming an embedding module. The host setting
/// <c>Rag:DefaultEmbeddingModule</c> names the module that serves such collections; a collection that pins a module keeps it.
/// </summary>
public sealed class DefaultEmbeddingModuleTests
{
    private static readonly IEmbeddingGenerator<string, Embedding<float>> HostDefault =
        new Mock<IEmbeddingGenerator<string, Embedding<float>>>().Object;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ACollectionWithoutAModule_UsesTheConfiguredDefaultModule(string? pinned)
    {
        var provider = new RecordingProvider();
        var factory = new DefaultRagServiceFactory(HostDefault, provider, defaultEmbeddingModuleName: " openrouter ");

        await factory.CreateAsync(new Mock<IVectorStore>().Object, "tenant-a", pinned, TestContext.Current.CancellationToken);

        Assert.Equal("openrouter", Assert.Single(provider.RequestedModules));
    }

    [Fact]
    public async Task ACollectionThatPinsAModule_KeepsIt()
    {
        var provider = new RecordingProvider();
        var factory = new DefaultRagServiceFactory(HostDefault, provider, defaultEmbeddingModuleName: "openrouter");

        await factory.CreateAsync(new Mock<IVectorStore>().Object, "tenant-a", "google-gemini", TestContext.Current.CancellationToken);

        Assert.Equal("google-gemini", Assert.Single(provider.RequestedModules));
    }

    [Fact]
    public async Task WithoutAConfiguredDefault_NoModuleIsRequested()
    {
        var provider = new RecordingProvider();
        var factory = new DefaultRagServiceFactory(HostDefault, provider);

        await factory.CreateAsync(new Mock<IVectorStore>().Object, "tenant-a", null, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(provider.RequestedModules));
    }

    [Fact]
    public async Task TheImplicitDefaultModule_FallsBackToTheHostGenerator_WhenTheTenantHasNotEnabledIt()
    {
        var provider = new RecordingProvider { NotEnabled = true };
        var factory = new DefaultRagServiceFactory(HostDefault, provider, defaultEmbeddingModuleName: "openrouter");

        var service = await factory.CreateAsync(new Mock<IVectorStore>().Object, "tenant-b", null, TestContext.Current.CancellationToken);

        Assert.NotNull(service);
        Assert.Equal("openrouter", Assert.Single(provider.RequestedModules));
    }

    [Fact]
    public async Task AnExplicitlyPinnedModule_StillFails_WhenTheTenantHasNotEnabledIt()
    {
        var provider = new RecordingProvider { NotEnabled = true };
        var factory = new DefaultRagServiceFactory(HostDefault, provider, defaultEmbeddingModuleName: "openrouter");

        await Assert.ThrowsAsync<Lari.AI.Core.Modules.Domain.ModuleNotEnabledException>(async () =>
            await factory.CreateAsync(new Mock<IVectorStore>().Object, "tenant-b", "google-gemini", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("openrouter", "openrouter")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheDefaultModuleBindsFromConfiguration(string? configured, string? expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Rag:DefaultEmbeddingModule"] = configured })
            .Build();

        var options = LariCoreMemoryRetrievalOptions.FromConfiguration(configuration);

        Assert.Equal(expected, string.IsNullOrEmpty(options.DefaultEmbeddingModule) ? null : options.DefaultEmbeddingModule);
    }

    private sealed class RecordingProvider : IEmbeddingGeneratorProvider
    {
        public List<string?> RequestedModules { get; } = [];

        public bool NotEnabled { get; init; }

        public IEmbeddingGenerator<string, Embedding<float>> GetGenerator() => HostDefault;

        public ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetGeneratorAsync(
            string? moduleName, string? tenantId, CancellationToken cancellationToken = default)
        {
            RequestedModules.Add(moduleName);
            if (NotEnabled && !string.IsNullOrWhiteSpace(moduleName))
            {
                throw new Lari.AI.Core.Modules.Domain.ModuleNotEnabledException(moduleName);
            }

            return ValueTask.FromResult(HostDefault);
        }
    }
}
