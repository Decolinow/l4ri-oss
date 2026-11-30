using System.Security.Cryptography;
using System.Text;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class MetaWebhookSignatureTests
{
    private const string AppSecret = "test-app-secret";

    private static string ComputeSignature(string body)
    {
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(AppSecret),
            Encoding.UTF8.GetBytes(body));
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    [Fact]
    public void IsValid_TrueForSignatureComputedOverTheSameBody()
    {
        const string body = """{"object":"whatsapp_business_account"}""";
        var signature = ComputeSignature(body);

        var valid = MetaWebhookSignature.IsValid(
            Encoding.UTF8.GetBytes(body),
            signature,
            AppSecret);

        Assert.True(valid);
    }

    [Fact]
    public void IsValid_FalseWhenBodyWasTamperedWith()
    {
        const string original = """{"object":"whatsapp_business_account"}""";
        const string tampered = """{"object":"whatsapp_business_accountx"}""";
        var signature = ComputeSignature(original);

        var valid = MetaWebhookSignature.IsValid(
            Encoding.UTF8.GetBytes(tampered),
            signature,
            AppSecret);

        Assert.False(valid);
    }

    [Fact]
    public void IsValid_FalseForSignatureWithWrongSecret()
    {
        const string body = """{"object":"whatsapp_business_account"}""";
        var signature = ComputeSignature(body);

        var valid = MetaWebhookSignature.IsValid(
            Encoding.UTF8.GetBytes(body),
            signature,
            "another-secret");

        Assert.False(valid);
    }

    [Fact]
    public void IsValid_FalseWhenPrefixIsMissing()
    {
        const string body = """{"object":"whatsapp_business_account"}""";
        var signature = ComputeSignature(body).Replace("sha256=", "md5=", StringComparison.Ordinal);

        var valid = MetaWebhookSignature.IsValid(
            Encoding.UTF8.GetBytes(body),
            signature,
            AppSecret);

        Assert.False(valid);
    }

    [Fact]
    public void IsValid_FalseWhenSignatureEmpty()
    {
        var valid = MetaWebhookSignature.IsValid(
            Encoding.UTF8.GetBytes("{}"),
            null,
            AppSecret);

        Assert.False(valid);
    }

    [Fact]
    public void IsValid_FalseWhenAppSecretEmpty()
    {
        const string body = """{"object":"whatsapp_business_account"}""";
        var signature = ComputeSignature(body);

        var valid = MetaWebhookSignature.IsValid(
            Encoding.UTF8.GetBytes(body),
            signature,
            string.Empty);

        Assert.False(valid);
    }
}
