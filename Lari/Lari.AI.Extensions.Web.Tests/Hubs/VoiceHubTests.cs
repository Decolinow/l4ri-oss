using System.Security.Claims;
using Lari.AI.Api.Hubs;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Hubs;

public sealed class VoiceHubTests
{
    private static VoiceHub Hub()
    {
        var context = new Mock<HubCallerContext>();
        context.Setup(c => c.ConnectionId).Returns("connection-1");
        context.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "u"), new Claim(LariClaimTypes.TenantId, "t")], "TestAuth")));
        context.Setup(c => c.Features).Returns(new FeatureCollection());
        return new VoiceHub { Context = context.Object };
    }

    [Fact]
    public async Task WithoutVoiceRegisteredStartingSaysSo()
    {
        var error = await Assert.ThrowsAsync<HubException>(() => Hub().StartSession());

        Assert.StartsWith("voice_not_configured:", error.Message);
    }

    [Fact]
    public void AudioBeforeASessionIsRefused()
    {
        var error = Assert.Throws<HubException>(() => { _ = Hub().SendAudio([1, 2]); });

        Assert.StartsWith("voice_session_not_started:", error.Message);
    }
}
