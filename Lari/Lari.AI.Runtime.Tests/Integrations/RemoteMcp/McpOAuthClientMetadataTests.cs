using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Lari.AI.Testing.FakeOAuth;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

/// <summary>The client ID metadata document is preferred to dynamic registration, only when both sides allow it.</summary>
public sealed class McpOAuthClientMetadataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, true, "metadataDocument")]
    [InlineData(false, true, "dynamic")]
    [InlineData(true, false, "dynamic")]
    public async Task ThePreviewPicksTheRegistration(bool hostAllows, bool serverSupports, string expected)
    {
        await using var h = McpOAuthHarness.Create(
            new FakeOAuthServer { AdvertiseClientMetadataDocument = serverSupports },
            settings =>
            {
                settings["Lari:Runtime:Mcp:OAuth:PublicBaseUrl"] = "https://console.example.test";
                settings["Lari:Runtime:Mcp:OAuth:AllowClientMetadataDocument"] = hostAllows.ToString();
            });
        var server = await h.SaveServerAsync("metadata");

        var preview = await h.Flow.PreviewAsync(McpOAuthHarness.Tenant, server.Id, null, Ct);

        Assert.Equal(expected, preview.Registration);
    }

    [Theory]
    [InlineData("https://console.example.test/app", "https://console.example.test/app/.well-known/lari-mcp-client.json")]
    [InlineData("http://127.0.0.1:5173", null)]
    public void TheDocumentNeedsAnHttpsAddress(string publicBaseUrl, string? expected)
    {
        var options = new McpOAuthOptions { AllowClientMetadataDocument = true, PublicBaseUrl = publicBaseUrl };

        Assert.Equal(expected, options.ClientMetadataUri?.AbsoluteUri);
    }
}
