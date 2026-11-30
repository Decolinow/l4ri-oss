namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// A tenant administrator's customization of an agent the host defines (a system-shared agent: empty
/// <see cref="AgentDefinition.TenantId"/>, such as the DefaultAgent or an agent registered in code).
///
/// It is a field-level patch, not a copy: only the fields the administrator changed are stored, each as the JSON of its value.
/// The host definition stays the source of every other field, so a later change of the host to a field nobody customized
/// still reaches every tenant. Removing the override ("reset to default") returns the agent to the host definition.
/// </summary>
/// <param name="TenantId">The tenant that owns the customization. Another tenant never sees it.</param>
/// <param name="AgentId">The host agent it customizes.</param>
/// <param name="Fields">Field name (the API name, for example <c>systemPrompt</c>) to the JSON text of the customized value.</param>
/// <param name="Revision">Starts at 1 and grows with every save; it versions the effective agent (see the registry overlay).</param>
/// <param name="UpdatedAt">When the customization was last saved.</param>
/// <param name="UpdatedBy">The administrator who saved it.</param>
public sealed record AgentOverride(
    string TenantId,
    Guid AgentId,
    IReadOnlyDictionary<string, string> Fields,
    int Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);
