using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class InMemoryChannelConversationResolverTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    [Fact]
    public async Task ResolveAsync_NewConversation_UsesConfiguredTenantAndOpensWindow()
    {
        var resolver = CreateResolver("tenant-1");
        var message = TestFixtures.InboundMessage(occurredAt: Now, text: "Hello");

        var conversation = await resolver.ResolveAsync(message, CancellationToken.None);

        Assert.Equal("tenant-1", conversation.TenantId);
        Assert.Equal(ChannelConversationMode.Bot, conversation.Mode);
        Assert.NotNull(conversation.AgentSessionId);
        Assert.Equal(Now, conversation.LastCustomerMessageAt);
        Assert.Equal(Now.AddHours(24), conversation.CustomerServiceWindowExpiresAt);
    }

    [Fact]
    public async Task ResolveAsync_SameConversation_ReusesSessionAndReopensWindow()
    {
        var resolver = CreateResolver("tenant-1");
        var first = TestFixtures.InboundMessage(occurredAt: Now, text: "first");
        var second = TestFixtures.InboundMessage(occurredAt: Now.AddMinutes(30), text: "second");

        var firstConversation = await resolver.ResolveAsync(first, CancellationToken.None);
        var secondConversation = await resolver.ResolveAsync(second, CancellationToken.None);

        Assert.Equal(firstConversation.Id, secondConversation.Id);
        Assert.Equal(firstConversation.AgentSessionId, secondConversation.AgentSessionId);
        Assert.Equal(Now.AddMinutes(30).AddHours(24), secondConversation.CustomerServiceWindowExpiresAt);
        Assert.Single(resolver.All);
    }

    [Fact]
    public async Task ResolveAsync_MessageAfterWindowClosed_RotatesAgentSession()
    {
        var resolver = CreateResolver("tenant-1");
        var first = TestFixtures.InboundMessage(occurredAt: Now, text: "first");
        var reopened = TestFixtures.InboundMessage(occurredAt: Now.AddHours(25), text: "new day");

        var firstConversation = await resolver.ResolveAsync(first, CancellationToken.None);
        var reopenedConversation = await resolver.ResolveAsync(reopened, CancellationToken.None);

        Assert.Equal(firstConversation.Id, reopenedConversation.Id);
        Assert.NotEqual(firstConversation.AgentSessionId, reopenedConversation.AgentSessionId);
        Assert.Equal(Now.AddHours(25).AddHours(24), reopenedConversation.CustomerServiceWindowExpiresAt);
        Assert.Single(resolver.All);
    }

    [Fact]
    public async Task ResolveAsync_DifferentSender_CreatesSeparateConversation()
    {
        var resolver = CreateResolver("tenant-1");
        var first = TestFixtures.InboundMessage(externalConversationId: "15551111111", occurredAt: Now);
        var second = TestFixtures.InboundMessage(externalConversationId: "15552222222", occurredAt: Now);

        var firstConversation = await resolver.ResolveAsync(first, CancellationToken.None);
        var secondConversation = await resolver.ResolveAsync(second, CancellationToken.None);

        Assert.NotEqual(firstConversation.Id, secondConversation.Id);
        Assert.Equal(2, resolver.All.Count);
    }

    private static InMemoryChannelConversationResolver CreateResolver(string tenantId)
        => new(TestFixtures.OptionsWrapper(TestFixtures.Options(tenantId: tenantId)));
}
