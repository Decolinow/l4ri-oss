using System.Text.Json;
using Lari.AI.Extensions.Web.Status;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

/// <summary>The MCP part of the host status tells the console whether the OAuth sign-in is on, under the name the screen reads.</summary>
public sealed class SystemStatusMcpOAuthTests
{
    [Fact]
    public void TheOperatorSwitch_IsSerializedAsOauthEnabled()
    {
        var json = JsonSerializer.Serialize(new SystemStatusMcp(1, ["mcp.example.test"], true), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("oauthEnabled").GetBoolean());
        Assert.Equal(1, document.RootElement.GetProperty("allowedHostCount").GetInt32());
    }

    [Fact]
    public void TheSwitch_IsOffUnlessTheHostSaysOtherwise()
        => Assert.False(new SystemStatusMcp(0, []).OAuthEnabled);
}
