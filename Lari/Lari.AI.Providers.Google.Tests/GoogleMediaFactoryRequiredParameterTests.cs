using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Media;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>A missing or blank ProjectId is a LariException (InvalidRequest) that names the parameter, for the Imagen and Veo factories.</summary>
public sealed class GoogleMediaFactoryRequiredParameterTests
{
    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void AMissingOrBlankProjectId_ThrowsALariExceptionThatNamesIt(string? value)
    {
        var config = new Dictionary<string, string>();

        if (value is not null)
        {
            config["ProjectId"] = value;
        }

        var r0 = Assert.Throws<LariException>(() => new GoogleImagenGenerationClientFactory(new NoHttpClientFactory()).CreateClient("google-media", config));
        var r1 = Assert.Throws<LariException>(() => new GoogleVeoGenerationClientFactory(new NoHttpClientFactory()).CreateClient("google-media", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, r0.Category);
        Assert.Contains("'ProjectId'", r0.Message);
        Assert.Equal(LariErrorCategory.InvalidRequest, r1.Category);
        Assert.Contains("'ProjectId'", r1.Message);
    }

    [Fact]
    public void ABaseUrlOutsideTheHostPolicy_StaysAnArgumentException()
    {
        var config = new Dictionary<string, string> { ["ProjectId"] = "p", ["BaseUrl"] = "https://evil.example.org" };

        Assert.Throws<ArgumentException>(() => new GoogleImagenGenerationClientFactory(new NoHttpClientFactory()).CreateClient("google-media", config));
    }

    [Fact]
    public void PollingAndDownloadValuesAreCappedAtTheDeclaredMaximum()
    {
        var options = Lari.AI.Providers.Google.Media.GoogleImagenGenerationClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ProjectId"] = "project",
            ["TimeoutSeconds"] = int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PollIntervalSeconds"] = "86400",
            ["MaxPollAttempts"] = "1000000000",
            ["MaxDownloadBytes"] = long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });

        Assert.Equal(3600, options.TimeoutSeconds);
        Assert.Equal(60, options.PollIntervalSeconds);
        Assert.Equal(720, options.MaxPollAttempts);
        Assert.Equal(2L * 1024 * 1024 * 1024, options.MaxDownloadBytes);
    }
}
