using Lari.AI.Core.Conversations.Domain;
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
    /// <exception cref="InvalidOperationException">
    /// Another serializer was already in place for <see cref="Guid"/> (other than the standard representation), <see cref="JsonElement"/> or
    /// <see cref="object"/>.
    /// </exception>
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

            if (!TryRegister(typeof(Guid), new GuidSerializer(GuidRepresentation.Standard)))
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
            RegisterRequiredSerializer(typeof(JsonElement), new JsonElementSerializer());

            // Configure ObjectSerializer to allow JsonElement (required for IDictionary<string, object?> in FunctionCallContent)
            var objectSerializer = new ObjectSerializer(type =>
                type.FullName?.StartsWith("System.Text.Json") == true ||
                ObjectSerializer.DefaultAllowedTypes(type));
            RegisterRequiredSerializer(typeof(object), objectSerializer);

            _dateTimeOffsetMode = options.StoreDateTimeOffsetAsUtc ? RegisterUtcDateTimeOffset() : UtcDateTimeOffsetMode.Disabled;
            // After the DateTimeOffset setup, which the automatic mapping of the session picks up.
            RegisterChatSessionClassMap();

            _isConfigured = true;
        }
    }

    // The driver returns false only when an equal serializer is already registered; for any other one (a host's, or the default the driver
    // cached when the type was first looked up) it throws.
    private static bool TryRegister(Type type, IBsonSerializer serializer)
    {
        try
        {
            return BsonSerializer.TryRegisterSerializer(type, serializer);
        }
        catch (BsonSerializationException)
        {
            return false;
        }
    }

    // For the types that have no narrower fallback: LARI's documents cannot be written correctly with another serializer.
    private static void RegisterRequiredSerializer(Type type, IBsonSerializer serializer)
    {
        try
        {
            BsonSerializer.TryRegisterSerializer(type, serializer);
        }
        catch (BsonSerializationException exception)
        {
            throw new InvalidOperationException(
                $"MongoDB {type.Name} serialization was configured before LARI. "
                + "Call LariMongoSerialization.Configure() before using MongoDB serializers.",
                exception);
        }
    }

    // One serializer for every DateTimeOffset (and DateTimeOffset?, which the driver builds around it) of the process, so no store has to
    // normalize by hand. BsonSerializer registration is process-global and is refused once anything looked the type up: in that case the same
    // serializer is attached to the DateTimeOffset members of the LARI document types instead, which leaves the host's own types alone.
    private static UtcDateTimeOffsetMode RegisterUtcDateTimeOffset()
    {
        if (TryRegister(typeof(DateTimeOffset), UtcDateTimeOffsetSerializer.Instance)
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

    private static void RegisterChatSessionClassMap()
    {
        if (!BsonClassMap.IsClassMapRegistered(typeof(ChatSession)))
        {
            BsonClassMap.RegisterClassMap<ChatSession>(classMap =>
            {
                classMap.AutoMap();
                classMap.GetMemberMap(session => session.ModelUsage).SetSerializer(new ModelUsageMapSerializer());
            });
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
