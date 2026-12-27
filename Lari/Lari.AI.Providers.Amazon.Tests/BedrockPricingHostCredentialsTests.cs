using System.Net;
using Amazon;
using Amazon.Bedrock;
using Amazon.Bedrock.Model;
using Amazon.Runtime;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

/// <summary>
/// The price table is read for every host that registers the module. On a machine with no AWS identity, listing the foundation
/// models made the SDK probe the instance metadata address on every read.
/// </summary>
public sealed class BedrockPricingHostCredentialsTests
{
    [Theory]
    [InlineData(null, null, 0)]
    [InlineData("Modules:amazon:ApiKey", "key", 1)]
    [InlineData("Modules:amazon:ProfileName", "dev", 1)]
    [InlineData("Lari:Providers:Bedrock:AllowHostCredentials", "true", 1)]
    [InlineData("AWS_WEB_IDENTITY_TOKEN_FILE", "/var/run/token", 1)]
    [InlineData("AWS_CONTAINER_CREDENTIALS_FULL_URI", "http://127.0.0.1/creds", 1)]
    public async Task ThePriceTableListsBedrockModels_OnlyWhenTheHostHasAnAwsIdentity(string? key, string? value, int calls)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(key is null ? [] : new Dictionary<string, string?> { [key] = value })
            .Build();
        var control = new CountingBedrockClient();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddBedrockChatClient();
        // The default client, but with a control plane that only counts: ProfileName "dev" need not exist on this machine.
        services.AddSingleton(new BedrockChatClient(new BedrockOptions(), bedrockClient: control));
        services.AddHttpClient("lari-bedrock-pricing").ConfigurePrimaryHttpMessageHandler(() => new Offline());
        using var provider = services.BuildServiceProvider();

        var prices = await provider.GetServices<IPricingProvider>().Single().GetAllPricingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(calls, control.Calls);
        Assert.NotEmpty(prices);
    }

    private sealed class CountingBedrockClient() : AmazonBedrockClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public int Calls { get; private set; }

        public override Task<ListFoundationModelsResponse> ListFoundationModelsAsync(ListFoundationModelsRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ListFoundationModelsResponse { ModelSummaries = [] });
        }
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
