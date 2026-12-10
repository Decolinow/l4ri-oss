using Amazon.Runtime;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

public sealed class BedrockCredentialTests
{
    [Fact]
    public async Task ResolveCredentials_WithSessionToken_ReturnsSessionCredentialsCarryingTheToken()
    {
        var credentials = BedrockChatClient.ResolveCredentials(new BedrockOptions
        {
            AccessKey = "AKIAIOSFODNN7EXAMPLE",
            SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            SessionToken = "session-token"
        });

        var session = Assert.IsType<SessionAWSCredentials>(credentials);
        var immutable = await session.GetCredentialsAsync();
        Assert.Equal("session-token", immutable.Token);
    }

    [Fact]
    public void ResolveCredentials_WithKeysOnly_ReturnsBasicCredentials()
    {
        var credentials = BedrockChatClient.ResolveCredentials(new BedrockOptions
        {
            AccessKey = "AKIAIOSFODNN7EXAMPLE",
            SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"
        });

        Assert.IsType<BasicAWSCredentials>(credentials);
    }

    [Fact]
    public void ResolveCredentials_WithNothing_ReturnsNullSoTheDefaultChainApplies()
        => Assert.Null(BedrockChatClient.ResolveCredentials(new BedrockOptions()));

    [Theory]
    [InlineData(null, null)]
    [InlineData("AKIAIOSFODNN7EXAMPLE", null)]
    [InlineData(null, "secret")]
    public void ResolveCredentials_WithSessionTokenButMissingKeys_Throws(string? accessKey, string? secretKey)
    {
        var exception = Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => BedrockChatClient.ResolveCredentials(new BedrockOptions
        {
            AccessKey = accessKey,
            SecretKey = secretKey,
            SessionToken = "session-token"
        }));

        Assert.DoesNotContain("session-token", exception.Message);
    }
}
