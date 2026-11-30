using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>Entity extraction is on by default in the installs, so a missing chat client at start must not stop the host.</summary>
public sealed class LateBoundChatModelEntityExtractorTests
{
    [Fact]
    public async Task WithoutAChatClient_ReturnsNoEntitiesInsteadOfThrowing()
    {
        var provider = new Mock<IChatClientProvider>();
        provider.Setup(p => p.GetClient(It.IsAny<string?>())).Returns((IChatClient?)null);
        var extractor = new LateBoundChatModelEntityExtractor(provider.Object);

        var entities = await extractor.ExtractAsync("Microsoft is based in Seattle.", TestContext.Current.CancellationToken);

        Assert.Empty(entities);
    }

    [Fact]
    public async Task OnceAChatClientExists_TheNextChunkIsExtracted()
    {
        IChatClient? current = null;
        var provider = new Mock<IChatClientProvider>();
        provider.Setup(p => p.GetClient(It.IsAny<string?>())).Returns(() => current);
        var extractor = new LateBoundChatModelEntityExtractor(provider.Object);

        Assert.Empty(await extractor.ExtractAsync("Microsoft is based in Seattle.", TestContext.Current.CancellationToken));

        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """[{"name": "Microsoft", "type": "organization"}]""")));
        current = chat.Object;
        var entities = await extractor.ExtractAsync("Microsoft is based in Seattle.", TestContext.Current.CancellationToken);

        Assert.Equal("Microsoft", Assert.Single(entities).Name);
    }

    [Fact]
    public async Task WithATenant_UsesTheProviderTheAutomaticDefaultAgentWouldUse()
    {
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """[{"name": "Seattle", "type": "location"}]""")));
        var provider = new Mock<IChatClientProvider>();
        provider.Setup(p => p.GetClient(It.IsAny<string?>())).Returns((IChatClient?)null); // no pinned default client
        provider.Setup(p => p.GetClientAsync("anthropic", "tenant-1", It.IsAny<CancellationToken>())).Returns(new ValueTask<IChatClient?>(chat.Object));
        var resolver = new Mock<IDefaultAgentProviderResolver>();
        resolver.Setup(r => r.ResolveAsync("tenant-1", It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<DefaultAgentProviderResolution?>(new DefaultAgentProviderResolution("anthropic", "Anthropic", "claude-haiku-5-5", [])));
        var extractor = new LateBoundChatModelEntityExtractor(provider.Object, resolver: resolver.Object);

        var entities = await extractor.ExtractAsync("Seattle is rainy.", "tenant-1", TestContext.Current.CancellationToken);

        Assert.Equal("Seattle", Assert.Single(entities).Name);
    }
}
