using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Domain;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

/// <summary>One example file per wire format, in <c>Fixtures</c>.</summary>
public sealed class WhatsAppMessageFormatTests
{
    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));

    private static async Task<InboundChannelEvent> NormalizeAsync(string name)
        => Assert.Single(await new WhatsAppInboundNormalizer().NormalizeAsync(
            Encoding.UTF8.GetBytes(Fixture(name)), TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("inbound-button-reply", ChannelMessageType.Interactive, "approve:1", "Aprovar")]
    [InlineData("inbound-list-reply", ChannelMessageType.Interactive, "brand:2", "Aurora")]
    [InlineData("inbound-template-button", ChannelMessageType.Button, "open:1", "Ver pedido")]
    public async Task Reply_CarriesIdTitleAndQuotedMessage(string name, ChannelMessageType type, string id, string title)
    {
        var message = (await NormalizeAsync(name)).Message!;

        Assert.Equal(type, message.Type);
        Assert.Equal(id, message.ReplyId);
        Assert.Equal(title, message.Text);
        Assert.Equal("wamid.prompt", message.ReplyToExternalMessageId);
        Assert.Empty(message.Attachments);
    }

    [Theory]
    [InlineData("inbound-user-id-with-phone", "15550001111")]
    [InlineData("inbound-user-id-without-phone", "US.1000000000000001")]
    public async Task UserId_IsReadAndStandsInForAMissingPhone(string name, string sender)
    {
        var message = (await NormalizeAsync(name)).Message!;

        Assert.Equal("US.1000000000000001", message.SenderUserId);
        Assert.Equal(sender, message.SenderId);
        Assert.Equal(sender, message.ExternalConversationId);
        Assert.Equal("Test Person", message.SenderName);
    }

    [Fact]
    public async Task PlayedStatus_IsReadAndCountsAsRead()
    {
        var update = (await NormalizeAsync("status-played")).StatusUpdate!;

        Assert.Equal(ChannelMessageStatus.Played, update.Status);
        Assert.True(OutboxStatusTransition.TryApply(OutboxEntryStatus.Delivered, update.Status, out var next));
        Assert.Equal(OutboxEntryStatus.Read, next);
    }

    [Fact]
    public async Task DeliveredStatus_CarriesPricing()
    {
        var update = (await NormalizeAsync("status-delivered-pricing")).StatusUpdate!;

        Assert.Equal("PMP", update.PricingModel);
        Assert.Equal("utility", update.PricingCategory);
        Assert.True(update.Billable);
        Assert.Null(update.Errors);
    }

    [Fact]
    public async Task FailedStatus_CarriesErrors()
    {
        var update = (await NormalizeAsync("status-failed")).StatusUpdate!;

        var error = Assert.Single(update.Errors!);
        Assert.Equal(131047, error.Code);
        Assert.Equal("Re-engagement message", error.Title);
        Assert.StartsWith("More than 24 hours", error.Details);
        Assert.Equal("Re-engagement message", update.ErrorDescription);
    }

    [Fact]
    public async Task Status_WithoutBillable_TakesItFromThePricingType()
    {
        var payload = Fixture("status-delivered-pricing").Replace("\"billable\": true,", string.Empty, StringComparison.Ordinal)
            .Replace("\"regular\"", "\"free_customer_service\"", StringComparison.Ordinal);

        var events = await new WhatsAppInboundNormalizer().NormalizeAsync(
            Encoding.UTF8.GetBytes(payload), TestContext.Current.CancellationToken);

        Assert.False(Assert.Single(events).StatusUpdate!.Billable);
    }

    [Fact]
    public async Task Send_ToABusinessScopedUserId_UsesTheRecipientField()
    {
        string? body = null;
        var sender = Sender(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"messages":[{"id":"wamid.out"}]}""", Encoding.UTF8, "application/json"),
            };
        });

        await sender.SendAsync(
            Base with { ExternalConversationId = "US.1000000000000001" }, TestContext.Current.CancellationToken);

        var json = JsonNode.Parse(body!)!;
        Assert.Equal("US.1000000000000001", (string?)json["recipient"]);
        Assert.Null(json["to"]);
    }

    private static readonly OutboundChannelMessage Base = new("whatsapp", "1234", "15550001111", "Criar lembrete?");

    private static readonly ChannelInteractiveButton[] Buttons = [new("approve:1", "Aprovar"), new("reject:1", "Recusar")];

    private static readonly ChannelInteractiveList List = new(
        "Escolher", [new("brand:1", "Boreal"), new("brand:2", "Aurora", "Marca")], "Marcas");

    private static readonly ChannelInteractiveLink Link = new("Abrir", "https://example.com/review/1");

    public static TheoryData<string, OutboundChannelMessage> Outbound => new()
    {
        { "outbound-buttons", Base with { InteractiveButtons = Buttons } },
        { "outbound-list", Base with { Text = "Qual marca?", InteractiveList = List } },
        { "outbound-cta-url", Base with { Text = "Pedido esperando revisão.", InteractiveLink = Link } },
    };

    [Theory]
    [MemberData(nameof(Outbound), DisableDiscoveryEnumeration = true)]
    public async Task Send_PostsTheExpectedBody(string name, OutboundChannelMessage message)
    {
        string? body = null;
        var sender = Sender(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"messages":[{"id":"wamid.out"}]}""", Encoding.UTF8, "application/json"),
            };
        });

        var result = await sender.SendAsync(message, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture(name)), JsonNode.Parse(body!)), body);
    }

    public static TheoryData<string, OutboundChannelMessage> OverTheLimit => new()
    {
        { "1 to 3 buttons", Base with { InteractiveButtons = [new("1", "a"), new("2", "b"), new("3", "c"), new("4", "d")] } },
        { "button title is longer than 20", Base with { InteractiveButtons = [new("1", new string('a', 21))] } },
        { "button id is longer than 256", Base with { InteractiveButtons = [new(new string('a', 257), "a")] } },
        { "ids must be unique", Base with { InteractiveButtons = [new("1", "a"), new("1", "b")] } },
        { "body text is longer than 1024", Base with { Text = new string('a', 1025), InteractiveButtons = Buttons } },
        { "body text is longer than 4096", Base with { Text = new string('a', 4097), InteractiveList = List } },
        { "titles must be unique", Base with { InteractiveButtons = [new("1", "a"), new("2", "a")] } },
        { "1 to 10 rows", Base with { InteractiveList = List with { Rows = [.. Enumerable.Range(0, 11).Select(i => new ChannelInteractiveListRow($"{i}", "a"))] } } },
        { "row title is longer than 24", Base with { InteractiveList = List with { Rows = [new("1", new string('a', 25))] } } },
        { "link button text is longer than 20", Base with { InteractiveLink = Link with { Title = new string('a', 21) } } },
        { "absolute http or https URL", Base with { InteractiveLink = Link with { Url = "/review/1" } } },
    };

    [Theory]
    [MemberData(nameof(OverTheLimit), DisableDiscoveryEnumeration = true)]
    public async Task Send_OverALimit_FailsWithoutCallingTheApi(string reason, OutboundChannelMessage message)
    {
        var called = false;
        var sender = Sender(_ =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var result = await sender.SendAsync(message, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.False(result.Retryable);
        Assert.Contains(reason, result.ErrorDescription);
        Assert.False(called);
    }

    private static WhatsAppChannelOutboundSender Sender(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
    {
        var options = new WhatsAppOptions { PhoneNumberId = "1234", AccessToken = "token-123" };
        var http = new HttpClient(new Handler(handler)) { BaseAddress = new Uri("https://graph.facebook.com/") };
        return new WhatsAppChannelOutboundSender(new WhatsAppCloudApiClient(http, Options.Create(options)));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
