using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Core.Tools.Domain;

/// <summary>The kind of statement an <see cref="ApprovalField"/> collects.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApprovalFieldType>))]
public enum ApprovalFieldType
{
    /// <summary>A checkbox; the value is <c>true</c> or <c>false</c>.</summary>
    Boolean,
    /// <summary>One value out of the field's options.</summary>
    Choice,
    /// <summary>
    /// The person may drop items of the call argument named by the field (a list, or one value as a single item). The value lists
    /// the dropped zero-based indexes separated by commas; no value keeps everything. It is never required.
    /// </summary>
    Items
}

/// <summary>One option of a <see cref="ApprovalFieldType.Choice"/> field.</summary>
/// <param name="Value">The value recorded.</param>
/// <param name="Label">The text the person reads.</param>
public sealed record ApprovalFieldOption(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string Label);

/// <summary>A statement a person makes when approving a tool call.</summary>
/// <param name="Name">Key of the value.</param>
/// <param name="Label">The text the person reads.</param>
/// <param name="Type">Checkbox or choice.</param>
/// <param name="Required">Whether the approval needs it: a required checkbox must be ticked, a required choice picked.</param>
public sealed record ApprovalField(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("type")] ApprovalFieldType Type,
    [property: JsonPropertyName("required")] bool Required = true)
{
    /// <summary>The values of a choice field; empty for a checkbox.</summary>
    [JsonPropertyName("options")]
    public IReadOnlyList<ApprovalFieldOption> Options { get; init; } = Array.Empty<ApprovalFieldOption>();
}

/// <summary>
/// What a person must state to approve a call of a tool. The values come from the person who decides, never from the model.
/// </summary>
/// <param name="Title">Short heading shown above the fields.</param>
/// <param name="Fields">The statements to collect.</param>
public sealed record ApprovalRequirement(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("fields")] IReadOnlyList<ApprovalField> Fields)
{
    /// <summary>Metadata key under which <see cref="TermsHash"/> reaches the tool.</summary>
    public const string TermsHashKey = "termsHash";
    /// <summary>Metadata key under which <see cref="TermsVersion"/> reaches the tool.</summary>
    public const string TermsVersionKey = "termsVersion";

    /// <summary>Text the person must see before deciding.</summary>
    [JsonPropertyName("notice")]
    public string? Notice { get; init; }

    /// <summary>Version of the terms, chosen by the tool's author.</summary>
    [JsonPropertyName("termsVersion")]
    public string? TermsVersion { get; init; }

    /// <summary>SHA-256 of everything the person reads; it changes when the terms change.</summary>
    [JsonPropertyName(TermsHashKey)]
    public string TermsHash => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { Title, Notice, TermsVersion, Fields }))));

    /// <summary>
    /// The reasons why <paramref name="values"/> do not satisfy the requirement; empty when they do. Names that are not fields are refused.
    /// </summary>
    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string>? values)
    {
        values ??= new Dictionary<string, string>();
        var errors = new List<string>();
        foreach (var name in values.Keys)
        {
            if (!Fields.Any(field => string.Equals(field.Name, name, StringComparison.Ordinal)))
            {
                errors.Add($"'{name}' is not a field of this approval.");
            }
        }

        foreach (var field in Fields)
        {
            var given = values.TryGetValue(field.Name, out var value);
            var valid = field.Type switch
            {
                ApprovalFieldType.Boolean => value is "true" || (value is "false" && !field.Required),
                ApprovalFieldType.Items => value is not null
                    && value.Split(',').All(index => index.Length > 0 && index.All(char.IsAsciiDigit)),
                _ => field.Options.Any(option => string.Equals(option.Value, value, StringComparison.Ordinal))
            };
            if (given ? !valid : field.Required && field.Type != ApprovalFieldType.Items)
            {
                errors.Add($"'{field.Name}' is {(given ? "not valid" : "required")}.");
            }
        }

        return errors;
    }
}

/// <summary>An approval was refused because its statements are missing or invalid.</summary>
public sealed class ApprovalAttestationException : Exception
{
    /// <summary>The error code of the refusal.</summary>
    public const string Code = "approval_attestation_required";

    /// <summary>Creates the exception with one reason per problem.</summary>
    public ApprovalAttestationException(IReadOnlyList<string> errors)
        : base("The approval is missing required statements: " + string.Join(" ", errors))
        => Errors = errors;

    /// <summary>One reason per problem.</summary>
    public IReadOnlyList<string> Errors { get; }
}
