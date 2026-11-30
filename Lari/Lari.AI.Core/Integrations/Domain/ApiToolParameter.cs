namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// A parameter of a managed API tool.
/// </summary>
/// <param name="Name">Parameter name, used in the endpoint, headers and body templates.</param>
/// <param name="Description">What the parameter means, shown to the model.</param>
/// <param name="Type">Data type name shown to the model (for example <c>string</c> or <c>number</c>).</param>
/// <param name="IsRequired">Whether the model must supply a value.</param>
/// <param name="DefaultValue">Value used when the model supplies none; <c>null</c> for no default.</param>
public sealed record ApiToolParameter(
    string Name,
    string Description,
    string Type,
    bool IsRequired,
    string? DefaultValue = null);
