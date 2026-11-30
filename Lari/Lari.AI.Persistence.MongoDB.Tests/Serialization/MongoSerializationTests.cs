using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Serialization;

public sealed class MongoSerializationTests
{
    [Fact]
    public void Configure_SerializesAndDeserializesTypedAgentIdsAsStandardUuids()
    {
        LariMongoSerialization.Configure();
        var agent = AgentDefinitions.CreateDefault(
            "mongo-agent",
            "MongoDB serialization test") with
        {
            ChatClientName = "OpenRouter",
            ModelId = "openai/gpt-4o-mini",
            Temperature = 0.4f,
            TopP = 0.9f,
            TopK = 40,
            MaxOutputTokens = 2048
        };

        var document = agent.ToBsonDocument();
        var deserialized = BsonSerializer.Deserialize<AgentDefinition>(document);

        Assert.Equal(agent.Id, deserialized.Id);
        Assert.Equal(agent.VersionId, deserialized.VersionId);
        Assert.Equal(agent.ChatClientName, deserialized.ChatClientName);
        Assert.Equal(agent.ModelId, deserialized.ModelId);
        Assert.Equal(agent.Temperature, deserialized.Temperature);
        Assert.Equal(agent.TopP, deserialized.TopP);
        Assert.Equal(agent.TopK, deserialized.TopK);
        Assert.Equal(agent.MaxOutputTokens, deserialized.MaxOutputTokens);
        Assert.Equal(
            BsonBinarySubType.UuidStandard,
            document["_id"]["Value"].AsBsonBinaryData.SubType);
    }

    [Fact]
    public void Configure_RoundTripsTheResponseSchemaAndLoadsADocumentWithoutIt()
    {
        LariMongoSerialization.Configure();
        var agent = AgentDefinitions.CreateDefault("schema-agent", "response-schema") with
        {
            ResponseSchema = new AgentResponseSchema("classification", """{"type":"object","required":["label"]}""", Strict: false)
        };

        var document = agent.ToBsonDocument();
        var loaded = BsonSerializer.Deserialize<AgentDefinition>(document);

        Assert.Equal(agent.ResponseSchema, loaded.ResponseSchema);

        // A record stored before the member existed has no such element and loads with no schema.
        document.Remove("ResponseSchema");
        Assert.Null(BsonSerializer.Deserialize<AgentDefinition>(document).ResponseSchema);
    }

    [Fact]
    public void CoreJson_RoundTripsTheResponseSchemaAndLoadsAnOlderRecordWithoutIt()
    {
        var agent = AgentDefinitions.CreateDefault("schema-agent", "response-schema") with
        {
            ResponseSchema = new AgentResponseSchema("classification", """{"type":"object"}""", Strict: false)
        };

        // The options of PostgresStoreBase (the PostgreSQL agent store writes the record as JSONB through them).
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General) { AllowOutOfOrderMetadataProperties = true };
        var json = JsonSerializer.Serialize(agent, options);
        Assert.Equal(agent.ResponseSchema, JsonSerializer.Deserialize<AgentDefinition>(json, options)!.ResponseSchema);

        var legacy = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        legacy.Remove("ResponseSchema");
        Assert.Null(JsonSerializer.Deserialize<AgentDefinition>(legacy.ToJsonString(), options)!.ResponseSchema);
    }

    [Fact]
    public void Configure_RoundTripsReasoningAndDelegationModeAndLoadsADocumentWithoutThem()
    {
        LariMongoSerialization.Configure();
        var agent = AgentDefinitions.CreateDefault("reasoning-agent", "reasoning") with
        {
            ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh,
            ReasoningOutput = Microsoft.Extensions.AI.ReasoningOutput.Summary,
            DelegationMode = AgentDelegationMode.FirstLevelAgents
        };

        var document = agent.ToBsonDocument();
        var loaded = BsonSerializer.Deserialize<AgentDefinition>(document);

        Assert.Equal(agent.ReasoningEffort, loaded.ReasoningEffort);
        Assert.Equal(agent.ReasoningOutput, loaded.ReasoningOutput);
        Assert.Equal(AgentDelegationMode.FirstLevelAgents, loaded.DelegationMode);

        // A record stored before the members existed loads with no reasoning and the Explicit mode.
        document.Remove("ReasoningEffort");
        document.Remove("ReasoningOutput");
        document.Remove("DelegationMode");
        var legacy = BsonSerializer.Deserialize<AgentDefinition>(document);
        Assert.Null(legacy.ReasoningEffort);
        Assert.Null(legacy.ReasoningOutput);
        Assert.Equal(AgentDelegationMode.Explicit, legacy.DelegationMode);
    }

    [Fact]
    public void CoreJson_RoundTripsReasoningAndDelegationModeAndLoadsAnOlderRecordWithoutThem()
    {
        var agent = AgentDefinitions.CreateDefault("reasoning-agent", "reasoning") with
        {
            ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort.Low,
            ReasoningOutput = Microsoft.Extensions.AI.ReasoningOutput.Full,
            DelegationMode = AgentDelegationMode.AllVisibleAgents
        };

        var options = new JsonSerializerOptions(JsonSerializerDefaults.General) { AllowOutOfOrderMetadataProperties = true };
        var json = JsonSerializer.Serialize(agent, options);
        var loaded = JsonSerializer.Deserialize<AgentDefinition>(json, options)!;
        Assert.Equal(agent.ReasoningEffort, loaded.ReasoningEffort);
        Assert.Equal(agent.ReasoningOutput, loaded.ReasoningOutput);
        Assert.Equal(agent.DelegationMode, loaded.DelegationMode);

        var legacy = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        legacy.Remove("ReasoningEffort");
        legacy.Remove("ReasoningOutput");
        legacy.Remove("DelegationMode");
        var old = JsonSerializer.Deserialize<AgentDefinition>(legacy.ToJsonString(), options)!;
        Assert.Null(old.ReasoningEffort);
        Assert.Null(old.ReasoningOutput);
        Assert.Equal(AgentDelegationMode.Explicit, old.DelegationMode);
    }

    [Fact]
    public void Configure_RoundTripsProviderOptionsAndLoadsADocumentWithoutThem()
    {
        LariMongoSerialization.Configure();
        var agent = AgentDefinitions.CreateDefault("tuned-agent", "provider options") with
        {
            ProviderOptions = new Dictionary<string, string> { ["PromptCaching"] = "true", ["CacheTtl"] = "1h" }
        };

        var document = agent.ToBsonDocument();
        var loaded = BsonSerializer.Deserialize<AgentDefinition>(document);

        Assert.Equal("true", loaded.ProviderOptions!["PromptCaching"]);
        Assert.Equal("1h", loaded.ProviderOptions["CacheTtl"]);
        Assert.Equal(2, loaded.ProviderOptions.Count);

        // A record stored before the member existed loads with no provider options.
        document.Remove("ProviderOptions");
        Assert.Null(BsonSerializer.Deserialize<AgentDefinition>(document).ProviderOptions);
    }

    [Fact]
    public void CoreJson_RoundTripsProviderOptionsAndLoadsAnOlderRecordWithoutThem()
    {
        var agent = AgentDefinitions.CreateDefault("tuned-agent", "provider options") with
        {
            ProviderOptions = new Dictionary<string, string> { ["MaxOutputTokens"] = "1500" }
        };

        var options = new JsonSerializerOptions(JsonSerializerDefaults.General) { AllowOutOfOrderMetadataProperties = true };
        var json = JsonSerializer.Serialize(agent, options);
        Assert.Equal("1500", JsonSerializer.Deserialize<AgentDefinition>(json, options)!.ProviderOptions!["MaxOutputTokens"]);

        var legacy = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        legacy.Remove("ProviderOptions");
        Assert.Null(JsonSerializer.Deserialize<AgentDefinition>(legacy.ToJsonString(), options)!.ProviderOptions);
    }

    [Fact]
    public void AnAccessProfileAndAMembershipWithProfileIdsRoundTripThroughBson()
    {
        LariMongoSerialization.Configure();
        var now = DateTimeOffset.UtcNow;
        var profile = new AccessProfile(
            AccessProfileRules.NewCustomId(), "default", "Run auditor", AccessProfileRules.NameKey("Run auditor"), "Reads every run.",
            [LariPermissions.RunsExecute, LariPermissions.RunsReadAll], BuiltIn: false, Version: 3, now, "creator", now, "editor");
        var membership = new TenantMembership("user-1", "default", [], [LariPermissions.TenantsManage], true, now, now)
        {
            ProfileIds = ["viewer", profile.Id]
        };

        var profileBack = BsonSerializer.Deserialize<AccessProfile>(profile.ToBsonDocument());
        var membershipBack = BsonSerializer.Deserialize<TenantMembership>(membership.ToBsonDocument());

        Assert.Equal(profile.Id, profileBack.Id);
        Assert.Equal(profile.NameKey, profileBack.NameKey);
        Assert.Equal(profile.Permissions, profileBack.Permissions);
        Assert.Equal(3, profileBack.Version);
        Assert.Equal(["viewer", profile.Id], membershipBack.ProfileIds);
        Assert.Equal([LariPermissions.TenantsManage], membershipBack.Permissions);

        // A membership document written before profile ids existed reads with an empty list, not null.
        var legacy = membership.ToBsonDocument();
        legacy.Remove("ProfileIds");
        Assert.Empty(BsonSerializer.Deserialize<TenantMembership>(legacy).ProfileIds);
    }

    [Fact]
    public void Configure_IgnoresMongoGeneratedIdForDocumentsWithoutAnIdProperty()
    {
        LariMongoSerialization.Configure();
        var now = DateTimeOffset.UtcNow;
        var account = new UserAccessAccount(
            new UserAccessProfile(
                "user-1",
                "default",
                "admin@example.com",
                "Administrator",
                [LariRoles.Administrator],
                [LariPermissions.RunsExecute],
                true,
                now,
                now),
            "password-hash",
            "password-salt",
            100_000);
        var document = account.ToBsonDocument();
        document.InsertAt(0, new BsonElement("_id", ObjectId.GenerateNewId()));

        var deserialized = BsonSerializer.Deserialize<UserAccessAccount>(document);

        Assert.Equal(account.Profile.UserId, deserialized.Profile.UserId);
        Assert.Equal(account.Profile.TenantId, deserialized.Profile.TenantId);
        Assert.Equal(account.PasswordHash, deserialized.PasswordHash);
    }

    [Fact]
    public void Configure_RoundTripsPlaceholderDefinitionIncludingSourceEnum()
    {
        LariMongoSerialization.Configure();
        var definition = new PlaceholderDefinition
        {
            Name = "greeting",
            Description = "Greets the caller",
            Source = PlaceholderSourceKind.ToolResult,
            ToolName = "get_greeting",
            ToolArguments = "{\"lang\":\"pt\"}",
            DefaultValue = "Olá",
            TenantId = "tenant-1"
        };

        var document = definition.ToBsonDocument();
        var deserialized = BsonSerializer.Deserialize<PlaceholderDefinition>(document);

        Assert.Equal(definition.Name, deserialized.Name);
        Assert.Equal(definition.Description, deserialized.Description);
        Assert.Equal(PlaceholderSourceKind.ToolResult, deserialized.Source);
        Assert.Equal(definition.ToolName, deserialized.ToolName);
        Assert.Equal(definition.ToolArguments, deserialized.ToolArguments);
        Assert.Equal(definition.DefaultValue, deserialized.DefaultValue);
        Assert.Equal(definition.TenantId, deserialized.TenantId);
        Assert.Null(deserialized.Value);
    }

    [Fact]
    public void Configure_RoundTripsSkillDefinitionIncludingAllowedToolsAndSourceFormat()
    {
        LariMongoSerialization.Configure();
        var skill = new SkillDefinition
        {
            Key = "finance.reconcile",
            DisplayName = "Reconcile Bank Statement",
            Description = "Use when the user asks to reconcile a bank statement.",
            Instructions = "Call read_bank_statement then match invoices.",
            AllowedTools = ["search_invoices", "read_bank_statement"],
            Tags = ["finance", "reconciliation"],
            Version = 2,
            TenantId = "tenant-1",
            SourceFormat = SkillSourceFormat.ImportedMarkdown,
        };

        var document = skill.ToBsonDocument();
        var deserialized = BsonSerializer.Deserialize<SkillDefinition>(document);

        Assert.Equal(skill.Key, deserialized.Key);
        Assert.Equal(skill.DisplayName, deserialized.DisplayName);
        Assert.Equal(skill.Description, deserialized.Description);
        Assert.Equal(skill.Instructions, deserialized.Instructions);
        Assert.Equal(skill.AllowedTools, deserialized.AllowedTools);
        Assert.Equal(skill.Tags, deserialized.Tags);
        Assert.Equal(skill.Version, deserialized.Version);
        Assert.Equal(skill.TenantId, deserialized.TenantId);
        Assert.Equal(SkillSourceFormat.ImportedMarkdown, deserialized.SourceFormat);
    }

    [Fact]
    public void CoreJson_DoesNotPersistClrTypeIdentity()
    {
        var agent = AgentDefinitions.CreateDefault(
            "json-agent",
            "Namespace migration guard");

        var json = JsonSerializer.Serialize(agent);

        Assert.DoesNotContain("$type", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Lari.AI.", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Version=", json, StringComparison.Ordinal);
    }
}
