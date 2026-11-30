
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class ChatClientProviderTests
{
    [Fact]
    public void GetRegisteredClientNames_ReturnsProviderNamesInStableOrder()
    {
        var provider = new DefaultChatClientProvider();
        provider.RegisterClient("ZAI", Mock.Of<IChatClient>());
        provider.RegisterClient("OpenRouter", Mock.Of<IChatClient>());

        Assert.Equal(
            ["OpenRouter", "ZAI"],
            provider.GetRegisteredClientNames());
    }
}
