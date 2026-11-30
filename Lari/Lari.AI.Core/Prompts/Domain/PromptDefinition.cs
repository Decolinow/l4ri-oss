namespace Lari.AI.Core.Prompts.Domain;

/// <summary>
/// A versionable, tenant-scoped prompt template. The key is referenced from
/// text as <c>${{prompt:key}}</c> and the content may contain other prompt or
/// runtime placeholders.
/// </summary>
public sealed record PromptDefinition
{
    /// <summary>
    /// Key that identifies the prompt within its tenant. Lower case letters and digits separated by <c>.</c>, <c>_</c> or <c>-</c>.
    /// </summary>
    public required string Key { get; init; }
    /// <summary>Name shown to people. Empty by default.</summary>
    public string DisplayName { get; init; } = string.Empty;
    /// <summary>What the prompt is for; <c>null</c> for none.</summary>
    public string? Description { get; init; }
    /// <summary>
    /// The prompt text. Required; at most <see cref="PromptValidation.MaxContentCharacters"/> characters.
    /// </summary>
    public required string Content { get; init; }
    /// <summary>The module that owns the prompt. Defaults to <c>prompts</c>.</summary>
    public string OwnerModule { get; init; } = "prompts";
    /// <summary>Free-form labels. Empty by default.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    /// <summary>Whether the prompt can be used. Default <c>true</c>.</summary>
    public bool IsEnabled { get; init; } = true;
    /// <summary>Version number, starting at 1.</summary>
    public int Version { get; init; } = 1;
    /// <summary>The tenant that owns the prompt. Empty by default.</summary>
    public string TenantId { get; init; } = string.Empty;
    /// <summary>When the prompt was created (UTC).</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>When the prompt was last updated (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Who last updated the prompt; <c>null</c> when unknown.</summary>
    public string? UpdatedBy { get; init; }
}
