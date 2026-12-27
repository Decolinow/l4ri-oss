using Lari.AI.Core.ChannelSettings;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

public sealed class WhatsAppRulesSerializationTests
{
    public WhatsAppRulesSerializationTests() => LariMongoSerialization.Configure();

    [Fact]
    public void RulesSavedBeforeThePublicationFailureSettingHaveItOn()
    {
        var saved = new WhatsAppRules { TenantId = "tenant-1", NotifyPublishFailures = false }.ToBsonDocument();
        Assert.False(BsonSerializer.Deserialize<WhatsAppRules>(saved).NotifyPublishFailures);

        saved.Remove(nameof(WhatsAppRules.NotifyPublishFailures));

        Assert.True(BsonSerializer.Deserialize<WhatsAppRules>(saved).NotifyPublishFailures);
    }
}
