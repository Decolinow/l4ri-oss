using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Memory.Ranking;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain.Ranking;

/// <summary>The memory reranker is resolved per tenant by the name of a registered chat client, like the reranker of a RAG search.</summary>
public sealed class ChatClientMemoryRerankerProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheNamedClientOfTheTenantIsResolved()
    {
        var client = new Mock<IChatClient>().Object;
        var clients = new Mock<IChatClientProvider>();
        clients.Setup(c => c.GetClientAsync("cheap-judge", "tenant-a", It.IsAny<CancellationToken>())).Returns(new ValueTask<IChatClient?>(client));
        var provider = new ChatClientMemoryRerankerProvider(clients.Object);

        var adapter = await provider.ResolveAsync("tenant-a", " cheap-judge ", Ct);

        Assert.NotNull(adapter);
        clients.Verify(c => c.GetClientAsync("cheap-judge", "tenant-a", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NoNameUsesTheTenantDefaultClient()
    {
        var clients = new Mock<IChatClientProvider>();
        clients.Setup(c => c.GetClientAsync(null, "tenant-a", It.IsAny<CancellationToken>())).Returns(new ValueTask<IChatClient?>(new Mock<IChatClient>().Object));

        Assert.NotNull(await new ChatClientMemoryRerankerProvider(clients.Object).ResolveAsync("tenant-a", "  ", Ct));
        clients.Verify(c => c.GetClientAsync(null, "tenant-a", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ANameThatDoesNotResolveIsNeverReplacedByAnotherClient()
    {
        var clients = new Mock<IChatClientProvider>();
        clients.Setup(c => c.GetClientAsync("ghost", "tenant-a", It.IsAny<CancellationToken>())).Returns(new ValueTask<IChatClient?>((IChatClient?)null));

        Assert.Null(await new ChatClientMemoryRerankerProvider(clients.Object).ResolveAsync("tenant-a", "ghost", Ct));
        clients.Verify(c => c.GetClientAsync(It.Is<string?>(name => name != "ghost"), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AModuleThatIsNotEnabledForTheTenantMeansUnavailable()
    {
        var clients = new Mock<IChatClientProvider>();
        clients.Setup(c => c.GetClientAsync("judge", "tenant-a", It.IsAny<CancellationToken>())).ThrowsAsync(new ModuleNotEnabledException("judge"));

        Assert.Null(await new ChatClientMemoryRerankerProvider(clients.Object).ResolveAsync("tenant-a", "judge", Ct));
    }

    [Fact]
    public async Task AHostWithoutAChatClientProviderUsesTheLexicalReranker()
        => Assert.NotNull(await new ChatClientMemoryRerankerProvider(null).ResolveAsync("tenant-a", null, Ct));
}
