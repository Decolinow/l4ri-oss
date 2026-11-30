using Lari.AI.Social.TikTok.Infrastructure;
using Lari.AI.Social.TikTok.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Composition.Tests;

/// <summary>The TikTok clients resolve, never follow redirects and leave their deadlines to the client code.</summary>
public sealed class OutboundHandlerCompositionTests
{
    [Fact]
    public void TikTok_clients_resolve_and_their_primary_handler_does_not_follow_redirects()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton<IStorageUsageResolver, UnusedStorageUsageResolver>();
        services.AddTikTok(configuration);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ITikTokClient>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<TikTokPublishingStatusAdapter>());

        foreach (var name in new[] { nameof(ITikTokClient), nameof(TikTokPublishingStatusAdapter) })
        {
            var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
            var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
            foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
            {
                action(builder);
            }

            using var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
            Assert.False(handler.AllowAutoRedirect);
            Assert.Equal(Timeout.InfiniteTimeSpan, provider.GetRequiredService<IHttpClientFactory>().CreateClient(name).Timeout);
        }
    }

    private sealed class UnusedStorageUsageResolver : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The composition tests never resolve storage.");
    }
}
