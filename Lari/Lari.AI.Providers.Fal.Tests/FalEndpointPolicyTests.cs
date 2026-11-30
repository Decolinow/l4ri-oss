using Lari.AI.Providers.Fal.Media;
using Xunit;

namespace Lari.AI.Providers.Fal.Tests;

/// <summary>The fal API key goes to the tenant BaseUrl, so that URL must stay inside the operator host list.</summary>
public sealed class FalEndpointPolicyTests
{
    private static Dictionary<string, string> Config(string? baseUrl)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "k" };
        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        return config;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://queue.fal.run")]
    [InlineData("https://fal.run")]
    public void ADefaultOrFalHost_IsAccepted(string? baseUrl)
        => Assert.NotNull(FalImageToVideoGenerationClientFactory.BuildOptions(Config(baseUrl)));

    [Theory]
    [InlineData("http://queue.fal.run")]
    [InlineData("https://evil.example")]
    [InlineData("https://fal.run.evil.example")]
    [InlineData("https://evilfal.run")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://user:pw@queue.fal.run")]
    [InlineData("queue.fal.run")]
    public void AnythingElse_IsRejected(string baseUrl)
        => Assert.Throws<ArgumentException>(() => FalImageToVideoGenerationClientFactory.BuildOptions(Config(baseUrl)));

    [Fact]
    public void TheOperatorList_CanAddAProxyHost_AndNarrowsTheDefault()
    {
        var proxy = new[] { "fal-proxy.corp.example" };
        Assert.NotNull(FalImageToVideoGenerationClientFactory.BuildOptions(Config("https://fal-proxy.corp.example"), null, proxy));
        Assert.Throws<ArgumentException>(() => FalImageToVideoGenerationClientFactory.BuildOptions(Config("https://queue.fal.run"), null, proxy));
    }
}
