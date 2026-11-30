namespace Lari.AI.Core.Status.Domain;

/// <summary>
/// One line of the "Needs attention" list. <paramref name="Severity"/> is <c>critical</c> or <c>warning</c>.
/// <paramref name="Link"/> is a frontend route hint (<c>modules</c>, <c>modules?category=ModelProvider</c>, <c>storage</c>), never a secret.
/// </summary>
public sealed record StatusAttentionItem(string Severity, string Code, string Title, string Detail, string? Link);
