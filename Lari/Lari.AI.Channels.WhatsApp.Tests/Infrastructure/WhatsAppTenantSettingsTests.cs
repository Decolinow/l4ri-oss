using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.ChannelSettings;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class WhatsAppTenantSettingsTests
{
    [Fact]
    public async Task WithNothingSaved_TheHostConfigurationApplies_OnlyToItsTenant()
    {
        var service = Service(new InMemoryWhatsAppSettingsStore());
        var token = TestContext.Current.CancellationToken;

        var host = await service.GetAsync("default", token);
        var other = await service.GetAsync("other", token);

        Assert.Equal((WhatsAppMode.Meta, "999", true, true), (host.Settings.Mode, host.Settings.PhoneNumberId, host.FromHost, host.AccessTokenSet));
        Assert.Equal((WhatsAppMode.Off, false), (other.Settings.Mode, other.AccessTokenSet));
        Assert.Null(await service.ResolveSecretAsync("other", null, "host-token", token));
        Assert.False(await service.TrySaveAsync(new WhatsAppTenantSettings { TenantId = "other", PhoneNumberId = "999" }, token));
    }

    [Fact]
    public async Task TwoNumbersOfTwoTenantsDoNotMix()
    {
        var store = new InMemoryWhatsAppSettingsStore();
        var token = TestContext.Current.CancellationToken;
        await store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = "a", PhoneNumberId = "111" }, token);
        await store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = "b", PhoneNumberId = "222" }, token);
        var resolver = new DurableChannelConversationResolver(new Conversations(), Service(store));
        var at = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

        var first = await resolver.ResolveAsync(Message("111", at), token);
        var second = await resolver.ResolveAsync(Message("222", at), token);
        var later = await resolver.ResolveAsync(Message("111", at.AddHours(1)), token);
        var older = await resolver.ResolveAsync(Message("111", at), token);
        var nextDay = await resolver.ResolveAsync(Message("111", at.AddHours(26)), token);

        Assert.Equal(("a", "b"), (first.TenantId, second.TenantId));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal((first.Id, first.AgentSessionId), (later.Id, later.AgentSessionId));
        Assert.Equal(later.CustomerServiceWindowExpiresAt, older.CustomerServiceWindowExpiresAt);
        Assert.NotEqual(first.AgentSessionId, nextDay.AgentSessionId);
    }

    [Fact]
    public async Task ASavedNumberUsesItsOwnCredentials_NeverTheHostsForAnotherTenant()
    {
        var store = new InMemoryWhatsAppSettingsStore();
        var token = TestContext.Current.CancellationToken;
        await store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = "b", PhoneNumberId = "222", Mode = WhatsAppMode.Meta }, token);
        await store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = "c", PhoneNumberId = "333", Mode = WhatsAppMode.Simulator }, token);
        var service = Service(store);

        var meta = await service.FindSavedAccountAsync("222", token);
        var simulated = await service.FindSavedAccountAsync("333", token);

        Assert.Equal(("b", null), (meta!.TenantId, meta.AccessToken));
        Assert.Equal(("c", null), (simulated!.TenantId, simulated.AccessToken));
        Assert.Null(await service.FindSavedAccountAsync("999", token));
    }

    private static WhatsAppTenantSettingsService Service(IWhatsAppSettingsStore store)
        => new(store, Options.Create(new WhatsAppOptions { PhoneNumberId = "999", AccessToken = "host-token" }), new NoHttp());

    private static InboundChannelMessage Message(string account, DateTimeOffset at)
        => new(
            TenantId: string.Empty,
            Channel: "whatsapp",
            ChannelAccountId: account,
            ExternalConversationId: "5500900000001",
            ExternalMessageId: Guid.NewGuid().ToString("N"),
            SenderId: "5500900000001",
            SenderName: null,
            Type: ChannelMessageType.Text,
            Text: "oi",
            OccurredAt: at,
            ReplyToExternalMessageId: null,
            Attachments: [],
            Metadata: JsonDocument.Parse("{}"));

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No network in this test.");
    }

    private sealed class Conversations : IChannelConversationStore
    {
        private readonly Dictionary<(string, string, string, string), ChannelConversationRecord> _records = [];

        public ValueTask<ChannelConversationRecord?> GetAsync(
            string tenantId, string channel, string channelAccountId, string externalConversationId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_records.GetValueOrDefault((tenantId, channel, channelAccountId, externalConversationId)));

        public ValueTask<bool> TryAddAsync(ChannelConversationRecord conversation, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_records.TryAdd(Key(conversation), conversation));

        public ValueTask<bool> TryReplaceAsync(
            ChannelConversationRecord expected, ChannelConversationRecord next, CancellationToken cancellationToken = default)
        {
            _records[Key(expected)] = next;
            return ValueTask.FromResult(true);
        }

        private static (string, string, string, string) Key(ChannelConversationRecord record)
            => (record.TenantId, record.Channel, record.ChannelAccountId, record.ExternalConversationId);
    }
}
