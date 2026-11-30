namespace Lari.AI.Persistence.MongoDB.Serialization;

/// <summary>Options of <see cref="LariMongoSerialization.Configure(LariMongoSerializationOptions)"/>.</summary>
public sealed class LariMongoSerializationOptions
{
    /// <summary>
    /// Store every <see cref="DateTimeOffset"/> (and use it in filters) as the UTC reading of the instant, in the driver's usual document shape.
    /// On by default; turn it off only when the host registers its own <see cref="DateTimeOffset"/> serializer.
    /// </summary>
    public bool StoreDateTimeOffsetAsUtc { get; set; } = true;
}

/// <summary>Where the UTC <see cref="DateTimeOffset"/> serialization is in effect.</summary>
public enum UtcDateTimeOffsetMode
{
    /// <summary><see cref="LariMongoSerialization.Configure()"/> has not run yet.</summary>
    NotConfigured,

    /// <summary>Registered as the process-wide serializer of <see cref="DateTimeOffset"/>.</summary>
    Global,

    /// <summary>
    /// Another <see cref="DateTimeOffset"/> serializer was already in use, so only the members of LARI document types are serialized as UTC.
    /// </summary>
    LariTypesOnly,

    /// <summary>Switched off by <see cref="LariMongoSerializationOptions.StoreDateTimeOffsetAsUtc"/>.</summary>
    Disabled
}
