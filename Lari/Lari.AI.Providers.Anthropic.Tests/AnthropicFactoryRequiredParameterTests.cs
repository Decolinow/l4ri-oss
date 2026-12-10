using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>A missing required parameter is a <see cref="LariException"/> that names the parameter, not a bare <see cref="KeyNotFoundException"/>.</summary>
public sealed class AnthropicFactoryRequiredParameterTests
{
    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static AnthropicChatClientFactory Factory() => new(new NoHttpClientFactory());

    [Theory]
    [InlineData("ApiKey")]
    [InlineData("Model")]
    public void AMissingRequiredParameter_ThrowsALariExceptionThatNamesIt(string missing)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret-key", ["Model"] = "claude-test" };
        config.Remove(missing);

        var error = Assert.Throws<LariException>(() => Factory().CreateClient("anthropic", config));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains($"'{missing}'", error.Message);
        Assert.DoesNotContain("secret-key", error.Message);
    }

    [Theory]
    [InlineData("ApiKey")]
    [InlineData("Model")]
    public void ABlankRequiredParameter_IsTreatedAsMissing(string blank)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret-key", ["Model"] = "claude-test", [blank] = "  " };

        var error = Assert.Throws<LariException>(() => Factory().CreateClient("anthropic", config));

        Assert.Contains($"'{blank}'", error.Message);
    }

    [Fact]
    public void BothParametersPresent_BuildsTheClient()
    {
        using var client = Factory().CreateClient(
            "anthropic", new Dictionary<string, string> { ["ApiKey"] = "k", ["Model"] = "claude-test" });

        Assert.NotNull(client);
    }
}
