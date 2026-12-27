using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Application;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Domain;
using Lari.AI.Channels.Email.Ports;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Lari.AI.Channels.Email.Tests;

public sealed class EmailPasswordResetNotifierTests
{
    [Fact]
    public async Task SendsTheLinkOnTheConfiguredAddress_WithTheTokenInTheFragment()
    {
        EmailProviderMessage? sent = null;
        var provider = new Mock<IEmailProviderClient>();
        provider.Setup(client => client.SendAsync(It.IsAny<EmailProviderMessage>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((EmailProviderMessage message, string _, CancellationToken _) => sent = message)
            .ReturnsAsync(OutboundSendResult.Success("m1"));
        var notifier = new EmailPasswordResetNotifier(
            provider.Object, Options.Create(new EmailOptions { FromAddress = "lari@example.test" }), "https://console.example.test/");

        await notifier.SendAsync(new PasswordResetNotification("acme", "u1", "ana@example.test", "Ana", "tok", DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        Assert.Equal("ana@example.test", sent!.ToAddress);
        Assert.Contains("https://console.example.test/reset-password#tenant=acme&token=tok", sent.TextBody);
    }
}
