namespace Lari.AI.Core.Skills.Domain;

/// <summary>
/// Provenance of a <see cref="SkillDefinition"/>. Export/import behavior is
/// identical for both values; this is metadata only, not a behavior switch.
/// </summary>
public enum SkillSourceFormat
{
    /// <summary>Written in Lari.</summary>
    Native,
    /// <summary>Imported from a Markdown skill file.</summary>
    ImportedMarkdown
}

/// <summary>
/// A versionable, tenant-scoped skill: a named unit of "how to do X"
/// instructions an agent discovers via <c>search_skills</c> and loads on
/// demand via <c>read_skill</c>. Unlike <see cref="Lari.AI.Core.Prompts.Domain.PromptDefinition"/>,
/// reading a skill can expand the tool metadata sent to the model for the
/// remainder of the run (see <see cref="AllowedTools"/>).
/// </summary>
public sealed record SkillDefinition
{
    /// <summary>
    /// The identifier: lowercase letters and digits separated by single <c>.</c>, <c>_</c> or <c>-</c> (see <see cref="SkillValidation"/>).
    /// Compared case-insensitively. A tenant definition with the same key overrides the shared one for that tenant.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>A human label for the admin UI; empty falls back to the key.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// One-line trigger condition shown in the always-loaded skill index
    /// (e.g. <c>${{agent.skillIndex}}</c>). This is the model's only signal
    /// for deciding whether to call <c>read_skill</c>, so it must read like
    /// a condition ("Use when..."), not a title.
    /// </summary>
    public required string Description { get; init; }

    /// <summary>
    /// Full Markdown body, injected verbatim (after placeholder expansion)
    /// into the <c>read_skill</c> tool result. Never sent to the model
    /// until the skill is read.
    /// </summary>
    public required string Instructions { get; init; }

    /// <summary>
    /// Tool names granted to the calling agent once this skill is read.
    /// Still subject to <c>IToolRegistry</c> resolution and
    /// <c>IToolExposurePolicy</c> authorization — a skill can only narrow,
    /// never widen, what the agent/tenant/user is already permitted to use.
    /// </summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();

    /// <summary>The module that owns the definition (<c>skills</c> for tenant-authored ones). Required.</summary>
    public string OwnerModule { get; init; } = "skills";

    /// <summary>Free labels; <c>search_skills</c> matches them like the key, name and description.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    /// <summary>A disabled skill is neither found by <c>search_skills</c> nor readable, and drops out of the active skills of a conversation.</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>Starts at 1 and must be positive. A conversation that read an older version of a skill no longer counts it as active once the version changes.</summary>
    public int Version { get; init; } = 1;

    /// <summary>Owning tenant. An empty value marks a system-shared definition visible to every tenant.</summary>
    public required string TenantId { get; init; }
    /// <summary>How the definition was authored: natively or imported from a <c>SKILL.md</c> document.</summary>
    public SkillSourceFormat SourceFormat { get; init; } = SkillSourceFormat.Native;

    /// <summary>When the definition was created (UTC).</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>When the definition was last changed (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>The user or process that made the last change.</summary>
    public string? UpdatedBy { get; init; }
}
