using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Providers.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Security;

public class SensitiveRecordToStringTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ProviderConfiguration_ToString_DoesNotExposeApiKey()
    {
        const string apiKey = "sk-test-PROVIDER-SECRET-123456";
        var configuration = new ProviderConfiguration("openai", "gpt-test", ApiKey: apiKey, BaseUrl: "https://example.test");

        var text = configuration.ToString();

        Assert.DoesNotContain(apiKey, text);
        Assert.Contains("openai", text);
    }

    [Fact]
    public void AuthenticationResult_ToString_DoesNotExposeAccessToken()
    {
        const string accessToken = "eyJhbGciOi.ACCESS-TOKEN-SECRET.signature";
        var profile = new UserAccessProfile("user-1", "tenant-1", "user@example.test", "User", [], [], true, Now, Now);
        var result = new AuthenticationResult(accessToken, Now.AddHours(1), profile);

        var text = result.ToString();

        Assert.DoesNotContain(accessToken, text);
        Assert.DoesNotContain("ACCESS-TOKEN-SECRET", text);
    }

    [Fact]
    public void MfaEnrollmentResult_ToString_DoesNotExposeSecretOrOtpAuthUri()
    {
        const string secret = "JBSWY3DPEHPKSECRETVALUE";
        var otpAuthUri = $"otpauth://totp/Lari:user@example.test?secret={secret}&issuer=Lari";
        var result = new MfaEnrollmentResult(secret, otpAuthUri);

        var text = result.ToString();

        Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain(otpAuthUri, text);
    }

    [Fact]
    public void RegisterUserCommand_ToString_DoesNotExposePassword()
    {
        const string password = "P@ssw0rd-SECRET-XYZ!";
        var command = new RegisterUserCommand("tenant-1", "user@example.test", "User", password);

        var text = command.ToString();

        Assert.DoesNotContain(password, text);
        Assert.Contains("user@example.test", text);
    }
}
