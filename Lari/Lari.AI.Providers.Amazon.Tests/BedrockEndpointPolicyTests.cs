using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

/// <summary>The operator owns the host list of the Bedrock endpoint override.</summary>
public sealed class BedrockEndpointPolicyTests
{
    private static Dictionary<string, string> Tenant(string? endpointOverride = null)
    {
        var config = new Dictionary<string, string> { ["Region"] = "us-east-1", ["AccessKey"] = "AKIATENANT", ["SecretKey"] = "tenant-secret" };
        if (endpointOverride is not null)
        {
            config["EndpointOverride"] = endpointOverride;
        }

        return config;
    }

    private static ServiceProvider Provider(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
        services.AddBedrockChatClient();
        return services.BuildServiceProvider();
    }

    private static IChatClientFactory Factory(ServiceProvider provider)
        => provider.GetServices<IChatClientFactory>().Single(f => f.ModuleName == "amazon");

    [Theory]
    [InlineData("http://169.254.169.254")]
    [InlineData("169.254.169.254")]
    [InlineData("https://evil.example")]
    [InlineData("https://amazonaws.com.evil.example")]
    [InlineData("https://evilamazonaws.com")]
    [InlineData("http://bedrock-runtime.us-east-1.amazonaws.com")]
    [InlineData("https://user:pw@bedrock-runtime.us-east-1.amazonaws.com")]
    [InlineData("https://localhost:8443")]
    [InlineData("https://127.0.0.1")]
    public void AnEndpointOverrideOutsideTheOperatorList_IsRejectedBeforeCredentialsAreUsed(string endpoint)
    {
        using var provider = Provider();

        var exception = Assert.Throws<ArgumentException>(() => Factory(provider).CreateClient("amazon", Tenant(endpoint)));

        Assert.DoesNotContain("tenant-secret", exception.Message);
        Assert.DoesNotContain("AKIATENANT", exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://bedrock-runtime.us-east-1.amazonaws.com")]
    [InlineData("https://vpce-0123456789abcdef0-abcdefgh.bedrock-runtime.us-east-1.vpce.amazonaws.com")]
    [InlineData("https://bedrock-runtime.cn-north-1.amazonaws.com.cn")]
    public void TheDefaultEndpoints_Work(string? endpoint)
    {
        using var provider = Provider();

        using var client = Factory(provider).CreateClient("amazon", Tenant(endpoint));

        Assert.IsType<BedrockChatClient>(client);
    }

    [Fact]
    public void AnOperatorListedGatewayWorks_AndTwoTenantsStayIndependent()
    {
        using var provider = Provider(("Lari:Providers:Bedrock:AllowedEndpointHosts", "gateway.example.com"));
        var factory = Factory(provider);

        using var listed = factory.CreateClient("amazon", Tenant("https://gateway.example.com"));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("amazon", Tenant("https://unlisted.example")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("amazon", Tenant("https://bedrock-runtime.us-east-1.amazonaws.com")));
        using var again = factory.CreateClient("amazon", Tenant("https://gateway.example.com"));

        Assert.NotNull(listed);
        Assert.NotNull(again);
        Assert.Equal(["gateway.example.com"], provider.GetRequiredService<IOptions<BedrockHostPolicy>>().Value.AllowedEndpointHosts);
    }

    [Fact]
    public void AHostWideEndpointOverrideOutsideTheOperatorList_FailsWhenTheOptionsAreResolved()
    {
        using var provider = Provider(("Modules:amazon:EndpointOverride", "http://169.254.169.254"));

        var exception = Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IOptions<BedrockOptions>>().Value);

        Assert.Contains("169.254.169.254", exception.Message);
    }

    [Fact]
    public void TheDefaultList_CoversBothAwsPartitions()
        => Assert.Equal(["amazonaws.com", "amazonaws.com.cn"], new BedrockHostPolicy().AllowedEndpointHosts);
}
