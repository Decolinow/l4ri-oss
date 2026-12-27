using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Transcription;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

public sealed class OpenAITranscriptionFactoryTests
{
    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void AMissingOrBlankApiKeyIsAnInvalidRequestThatNamesIt(string? value)
    {
        var config = new Dictionary<string, string>();
        if (value is not null)
        {
            config["ApiKey"] = value;
        }

        var error = Assert.Throws<LariException>(() => new OpenAITranscriptionClientFactory(new NoHttpClientFactory()).CreateClient("openai-transcription", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("'ApiKey'", error.Message);
    }

    [Fact]
    public void TheTenantCanOnlyLowerTheHostCeilingsAndNarrowTheHosts()
    {
        var policy = new OpenAITranscriptionHostPolicy { MaxAudioBytes = 1000, MaxTimeoutSeconds = 60, MaxResponseBytes = 2000 };

        var options = OpenAITranscriptionClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ApiKey"] = "k", ["MaxAudioBytes"] = "999999", ["TimeoutSeconds"] = "30", ["MaxResponseBytes"] = "5000" }, policy);

        Assert.Equal((1000L, 30, 2000L), (options.MaxAudioBytes, options.TimeoutSeconds, options.MaxResponseBytes));
        Assert.Equal(OpenAITranscriptionOptions.DefaultModel, options.Model);
    }

    [Fact]
    public void ABaseUrlOutsideTheHostListIsRejectedBeforeAnyRequest()
    {
        Assert.Throws<ArgumentException>(() => OpenAITranscriptionClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ApiKey"] = "k", ["BaseUrl"] = "https://evil.example/v1" }));
    }

    [Fact]
    public void TheModuleRegistersItsDescriptorFactoryAndCatalog()
    {
        var services = new ServiceCollection();
        services.AddOpenAITranscription();
        using var provider = services.AddHttpClient().BuildServiceProvider();

        var factory = Assert.Single(provider.GetServices<Lari.AI.Core.Generation.Ports.ITranscriptionClientFactory>());
        Assert.Equal("openai-transcription", factory.ModuleName);
        Assert.Contains(provider.GetServices<Lari.AI.Core.Modules.Domain.ModuleDescriptor>(), d => d.Name == "openai-transcription");
        Assert.Contains(provider.GetServices<Lari.AI.Core.Providers.Ports.IMediaModelCatalog>(), c => c.ModuleName == "openai-transcription");
    }
}
