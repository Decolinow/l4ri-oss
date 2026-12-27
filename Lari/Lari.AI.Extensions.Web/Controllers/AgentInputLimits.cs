namespace Lari.AI.Api.Controllers;

/// <summary>
/// The server-side ceilings of what an agent may be saved with. A value above one of them is refused; a value already stored
/// above it is kept until somebody changes that field.
/// </summary>
public static class AgentInputLimits
{
    /// <summary>Most characters of an agent name.</summary>
    public const int MaxNameLength = 120;

    /// <summary>Most characters of an agent description.</summary>
    public const int MaxDescriptionLength = 1_000;

    /// <summary>Most characters of a system prompt when the organization sets no ceiling of its own.</summary>
    public const int MaxSystemPromptLength = Lari.AI.Core.Identity.Configuration.TenantRunLimits.DefaultMaxSystemPromptLength;

    /// <summary>Highest answer token limit, whatever the model declares.</summary>
    public const int MaxOutputTokens = 1_000_000;

    /// <summary>Highest model iteration limit of one run.</summary>
    public const int MaxIterations = 100;

    /// <summary>Highest tool call limit of one run.</summary>
    public const int MaxToolCalls = 100;
}
