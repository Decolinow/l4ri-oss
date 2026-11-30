using Lari.AI.Core.Memory.Domain;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Bson.Serialization.Serializers;
using System.Text.Json;

namespace Lari.AI.Persistence.MongoDB.Serialization;

/// <summary>
/// Process-wide MongoDB serialization setup for the LARI documents: ignores unknown elements on types in <c>Lari.AI.*</c> namespaces,
/// stores <see cref="Guid"/> in the standard representation, maps the <c>Microsoft.Extensions.AI</c> content types, keeps
/// <c>MemoryRankingPolicy.AutoInjectUsePreviousMessage</c> on for documents written before it existed, serializes <see cref="JsonElement"/>,
/// and (unless disabled in <see cref="LariMongoSerializationOptions"/>) stores every <see cref="DateTimeOffset"/> as UTC. The registration is
/// global to the driver, so it happens once and the first call decides.
/// </summary>
public static class LariMongoSerialization
{
    private static readonly object SyncRoot = new();
    private static bool _isConfigured;
    private static UtcDateTimeOffsetMode _dateTimeOffsetMode = UtcDateTimeOffsetMode.NotConfigured;

    /// <summary>
    /// How <see cref="DateTimeOffset"/> values are serialized after <see cref="Configure()"/> ran
    /// (<see cref="UtcDateTimeOffsetMode.NotConfigured"/> before that).
    /// </summary>
    public static UtcDateTimeOffsetMode DateTimeOffsetMode
    {
        get { lock (SyncRoot) { return _dateTimeOffsetMode; } }
    }

    /// <summary>Configures the serialization with the defaults (every <see cref="DateTimeOffset"/> stored as UTC).</summary>
    public static void Configure() => Configure(new LariMongoSerializationOptions());

    /// <summary>
    /// Configures the serialization once per process; later calls (with any options) do nothing, so the first call decides.
    /// Call it before any MongoDB class map or serializer for LARI types is built (<c>AddLariMongoPersistence</c> does).
    /// </summary>
    public static void Configure(LariMongoSerializationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (SyncRoot)
        {
            if (_isConfigured)
            {
                return;
            }

            ConventionRegistry.Register(
                "LARI MongoDB document compatibility",
                new ConventionPack
                {
                    new IgnoreExtraElementsConvention(true)
                },
                type => type.Namespace?.StartsWith(
                    "Lari.AI.",
                    StringComparison.Ordinal) == true);

            var standardSerializer = new GuidSerializer(GuidRepresentation.Standard);
            if (!BsonSerializer.TryRegisterSerializer(standardSerializer))
            {
                var registeredSerializer = BsonSerializer.LookupSerializer<Guid>();
                if (registeredSerializer is not GuidSerializer guidSerializer
                    || guidSerializer.GuidRepresentation != GuidRepresentation.Standard)
                {
                    throw new InvalidOperationException(
                        "MongoDB Guid serialization was configured before LARI with a non-standard representation. "
                        + "Call LariMongoSerialization.Configure() before using MongoDB serializers.");
                }
            }

            RegisterAIContentClassMaps();
            RegisterMemoryRankingPolicyClassMap();
            BsonSerializer.TryRegisterSerializer(typeof(JsonElement), new JsonElementSerializer());

            // Configure ObjectSerializer to allow JsonElement (required for IDictionary<string, object?> in FunctionCallContent)
            var objectSerializer = new ObjectSerializer(type =>
                type.FullName?.StartsWith("System.Text.Json") == true ||
                ObjectSerializer.DefaultAllowedTypes(type));
            BsonSerializer.TryRegisterSerializer(typeof(object), objectSerializer);

            _dateTimeOffsetMode = options.StoreDateTimeOffsetAsUtc ? RegisterUtcDateTimeOffset() : UtcDateTimeOffsetMode.Disabled;

            _isConfigured = true;
        }
    }

    // One serializer for every DateTimeOffset (and DateTimeOffset?, which the driver builds around it) of the process, so no store has to
    // normalize by hand. BsonSerializer registration is process-global and is refused once anything looked the type up: in that case the same
    // serializer is attached to the DateTimeOffset members of the LARI document types instead, which leaves the host's own types alone.
    private static UtcDateTimeOffsetMode RegisterUtcDateTimeOffset()
    {
        if (BsonSerializer.TryRegisterSerializer(typeof(DateTimeOffset), UtcDateTimeOffsetSerializer.Instance)
            || BsonSerializer.LookupSerializer<DateTimeOffset>() is UtcDateTimeOffsetSerializer)
        {
            return UtcDateTimeOffsetMode.Global;
        }

        ConventionRegistry.Register(
            "LARI MongoDB UTC DateTimeOffset",
            new ConventionPack { new UtcDateTimeOffsetConvention() },
            type => type.Namespace?.StartsWith("Lari.AI.", StringComparison.Ordinal) == true);
        return UtcDateTimeOffsetMode.LariTypesOnly;
    }

    internal sealed class UtcDateTimeOffsetConvention : ConventionBase, IMemberMapConvention
    {
        public void Apply(BsonMemberMap memberMap)
        {
            if (memberMap.MemberType == typeof(DateTimeOffset))
            {
                memberMap.SetSerializer(UtcDateTimeOffsetSerializer.Instance);
            }
            else if (memberMap.MemberType == typeof(DateTimeOffset?))
            {
                memberMap.SetSerializer(new NullableSerializer<DateTimeOffset>(UtcDateTimeOffsetSerializer.Instance));
            }
        }
    }

    // A ranking policy stored before AutoInjectUsePreviousMessage existed has no such element. The driver passes default(bool) for a missing
    // constructor argument and ignores the default value of the record parameter, so the upgrade would silently turn the setting off.
    private static void RegisterMemoryRankingPolicyClassMap()
    {
        if (!BsonClassMap.IsClassMapRegistered(typeof(MemoryRankingPolicy)))
        {
            BsonClassMap.RegisterClassMap<MemoryRankingPolicy>(classMap =>
            {
                classMap.AutoMap();
                classMap.GetMemberMap(policy => policy.AutoInjectUsePreviousMessage).SetDefaultValue(true);
            });
        }
    }

    private static void RegisterAIContentClassMaps()
    {
        if (!BsonClassMap.IsClassMapRegistered(typeof(TextContent)))
        {
            BsonClassMap.RegisterClassMap<TextContent>(classMap =>
            {
                classMap.AutoMap();
                classMap.MapMember(content => content.Text);
                classMap.MapCreator(content => new TextContent(content.Text));
            });
        }

        if (!BsonClassMap.IsClassMapRegistered(typeof(TextReasoningContent)))
        {
            BsonClassMap.RegisterClassMap<TextReasoningContent>(classMap =>
            {
                classMap.AutoMap();
                classMap.MapMember(content => content.Text);
                classMap.MapMember(content => content.ProtectedData);
                classMap.MapCreator(content => new TextReasoningContent(content.Text)
                {
                    ProtectedData = content.ProtectedData
                });
            });
        }

        if (!BsonClassMap.IsClassMapRegistered(typeof(ToolCallContent)))
        {
            BsonClassMap.RegisterClassMap<ToolCallContent>(classMap =>
            {
                classMap.AutoMap();
                classMap.MapMember(content => content.CallId);
            });
        }

        if (!BsonClassMap.IsClassMapRegistered(typeof(FunctionCallContent)))
        {
            BsonClassMap.RegisterClassMap<FunctionCallContent>(classMap =>
            {
                classMap.AutoMap();
                classMap.MapMember(content => content.Name);
                classMap.MapMember(content => content.Arguments);
                classMap.MapCreator(content => new FunctionCallContent(
                    content.CallId,
                    content.Name,
                    content.Arguments));
            });
        }

        if (!BsonClassMap.IsClassMapRegistered(typeof(ToolResultContent)))
        {
            BsonClassMap.RegisterClassMap<ToolResultContent>(classMap =>
            {
                classMap.AutoMap();
                classMap.MapMember(content => content.CallId);
            });
        }

        if (!BsonClassMap.IsClassMapRegistered(typeof(FunctionResultContent)))
        {
            BsonClassMap.RegisterClassMap<FunctionResultContent>(classMap =>
            {
                classMap.AutoMap();
                classMap.MapMember(content => content.Result);
                classMap.MapCreator(content => new FunctionResultContent(
                    content.CallId,
                    content.Result));
            });
        }
    }
}
