namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// A JSON Schema the agent's final answer must follow. Set on <see cref="AgentDefinition.ResponseSchema"/>; an agent
/// without one keeps free-text answers.
/// </summary>
/// <param name="Name">
/// Schema name sent to providers that take one (letters, digits, underscore and hyphen, at most 64 characters).
/// </param>
/// <param name="SchemaJson">The JSON Schema document, as JSON text. It must be a JSON object.</param>
/// <param name="Strict">
/// Asks the provider to enforce the schema exactly where its API has a strict switch. Providers that always enforce,
/// or never do, ignore the flag; the runtime validates the final answer either way.
/// </param>
public sealed record AgentResponseSchema(string Name, string SchemaJson, bool Strict = true)
{
    /// <summary>The longest accepted <see cref="Name"/>.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The largest accepted <see cref="SchemaJson"/>, in characters.</summary>
    public const int MaxSchemaLength = 64 * 1024;

    /// <summary>
    /// The first problem with this schema, or <c>null</c> when it can be sent and enforced. The check covers the name,
    /// the size and that the document is a JSON object; it does not judge which keywords a provider accepts.
    /// </summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return "The response schema needs a name.";
        }

        if (Name.Length > MaxNameLength || !Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            return $"The response schema name must use letters, digits, '_' or '-' and be at most {MaxNameLength} characters.";
        }

        if (string.IsNullOrWhiteSpace(SchemaJson))
        {
            return "The response schema document is empty.";
        }

        if (SchemaJson.Length > MaxSchemaLength)
        {
            return $"The response schema document is larger than {MaxSchemaLength} characters.";
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(SchemaJson);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return "The response schema document must be a JSON object.";
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return "The response schema document is not valid JSON.";
        }

        return null;
    }
}
