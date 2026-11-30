using System.Text.Json.Serialization;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Binds an enum by name only: a JSON number (or a numeric string) for the field is refused, so the request fails binding with
/// HTTP 400 instead of being accepted as an ordinal that depends on the declaration order. The host-wide converter still
/// accepts integers for the other fields; a request field opts in to the strict reading with this converter.
/// </summary>
public sealed class NamedEnumConverter<TEnum> : JsonStringEnumConverter<TEnum> where TEnum : struct, Enum
{
    /// <summary>Creates the converter: names are written and read as declared (no naming policy) and integer values are rejected.</summary>
    public NamedEnumConverter() : base(namingPolicy: null, allowIntegerValues: false)
    {
    }
}
