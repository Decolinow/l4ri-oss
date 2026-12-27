using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Identity.Configuration;

/// <summary>
/// The run limits an organization sets for its agents. A <see langword="null"/> value keeps the host's <see cref="RuntimeLimits"/>.
/// They are the ceiling of its agents: an agent may set a lower value of its own, never a higher one.
/// </summary>
public sealed record TenantRunLimits
{
    /// <summary>Lowest run time an organization or an agent may set, in seconds.</summary>
    public const int MinRunSeconds = 10;

    /// <summary>Highest run time an organization or an agent may set, in seconds.</summary>
    public const int MaxRunSecondsCeiling = 3_600;

    /// <summary>Lowest cost of one run that may be set, in US dollars.</summary>
    public const decimal MinRunCostUsd = 0.01m;

    /// <summary>Highest cost of one run that may be set, in US dollars.</summary>
    public const decimal MaxRunCostUsdCeiling = 100m;

    /// <summary>Highest tool call count of one run that may be set.</summary>
    public const int MaxToolCallsCeiling = 100;

    /// <summary>Highest delegation depth that may be set; 0 refuses every delegation.</summary>
    public const int MaxDelegationDepthCeiling = 10;

    /// <summary>Highest time of one tool call that may be set, in seconds.</summary>
    public const int MaxToolSecondsCeiling = AgentToolLimit.TimeoutSecondsCeiling;

    /// <summary>Highest number of tool calls of one round that may run together.</summary>
    public const int MaxParallelToolCallsCeiling = 16;

    /// <summary>Highest number of delegated agents of one round that may run together.</summary>
    public const int MaxParallelDelegationsCeiling = 8;

    /// <summary>Highest number of child agents of one run that may be set.</summary>
    public const int MaxChildAgentsCeiling = 32;

    /// <summary>Highest number of skills active in one conversation that may be set.</summary>
    public const int MaxActiveSkillsCeiling = 32;

    /// <summary>Highest number of repeats of a model call that may be set.</summary>
    public const int MaxModelCallRetriesCeiling = 5;

    /// <summary>Instruction size allowed when the organization sets none, in characters.</summary>
    public const int DefaultMaxSystemPromptLength = 100_000;

    /// <summary>Smallest instruction size ceiling an organization may set.</summary>
    public const int MinSystemPromptLength = 1_000;

    /// <summary>Largest instruction size the server accepts, whatever the organization sets.</summary>
    public const int MaxSystemPromptLengthCeiling = 500_000;

    /// <summary>Longest one tool call may take, in seconds.</summary>
    public int? MaxToolSeconds { get; init; }

    /// <summary>Tool calls of one round that run together.</summary>
    public int? MaxParallelToolCalls { get; init; }

    /// <summary>Delegated agents of one round that run together.</summary>
    public int? MaxParallelDelegations { get; init; }

    /// <summary>Child agents one run may start.</summary>
    public int? MaxChildAgents { get; init; }

    /// <summary>Skills that can be active in one conversation; 0 keeps a skill for the run that read it.</summary>
    public int? MaxActiveSkills { get; init; }

    /// <summary>Repeats of a model call when the provider is unavailable or at its limit.</summary>
    public int? ModelCallRetries { get; init; }

    /// <summary>Largest instruction (system prompt) an agent may be saved with, in characters.</summary>
    public int? MaxSystemPromptLength { get; init; }

    /// <summary>Tool calls of one run.</summary>
    public int? MaxToolCalls { get; init; }

    /// <summary>Wall-clock time of one run, in seconds.</summary>
    public int? MaxRunSeconds { get; init; }

    /// <summary>Cost of one run and its delegations, in US dollars.</summary>
    public decimal? MaxRunCostUsd { get; init; }

    /// <summary>Depth of agent-to-agent delegation.</summary>
    public int? MaxDelegationDepth { get; init; }

    /// <summary>Why these limits cannot be saved, or <see langword="null"/>.</summary>
    public static string? Validate(int? maxToolCalls, int? maxRunSeconds, decimal? maxRunCostUsd, int? maxDelegationDepth)
    {
        if (maxToolCalls is < 1 or > MaxToolCallsCeiling)
        {
            return $"The tool call limit must be between 1 and {MaxToolCallsCeiling}.";
        }

        if (maxRunSeconds is < MinRunSeconds or > MaxRunSecondsCeiling)
        {
            return $"The run time limit must be between {MinRunSeconds} and {MaxRunSecondsCeiling} seconds.";
        }

        if (maxRunCostUsd is < MinRunCostUsd or > MaxRunCostUsdCeiling)
        {
            return FormattableString.Invariant($"The cost limit must be between {MinRunCostUsd} and {MaxRunCostUsdCeiling} US dollars.");
        }

        return maxDelegationDepth is < 0 or > MaxDelegationDepthCeiling
            ? $"The delegation depth must be between 0 and {MaxDelegationDepthCeiling}."
            : null;
    }

    /// <summary>Why none of these limits can be saved, or <see langword="null"/>.</summary>
    public string? Validate()
        => Validate(MaxToolCalls, MaxRunSeconds, MaxRunCostUsd, MaxDelegationDepth)
            ?? OutOfRange(MaxToolSeconds, 1, MaxToolSecondsCeiling, "The time of a tool call, in seconds,")
            ?? OutOfRange(MaxParallelToolCalls, 1, MaxParallelToolCallsCeiling, "The parallel tool call limit")
            ?? OutOfRange(MaxParallelDelegations, 1, MaxParallelDelegationsCeiling, "The parallel delegation limit")
            ?? OutOfRange(MaxChildAgents, 0, MaxChildAgentsCeiling, "The child agent limit")
            ?? OutOfRange(MaxActiveSkills, 0, MaxActiveSkillsCeiling, "The active skill limit")
            ?? OutOfRange(ModelCallRetries, 0, MaxModelCallRetriesCeiling, "The model call retry limit")
            ?? OutOfRange(MaxSystemPromptLength, MinSystemPromptLength, MaxSystemPromptLengthCeiling, "The instruction size, in characters,");

    private static string? OutOfRange(int? value, int min, int max, string what)
        => value < min || value > max ? $"{what} must be between {min} and {max}." : null;

    /// <summary>Why an agent cannot be saved with these values, because one is above the organization's, or <see langword="null"/>.</summary>
    public string? RefuseAbove(int? maxToolCalls, int? maxRunSeconds, decimal? maxRunCostUsd, int? maxDelegationDepth, int? maxToolSeconds)
    {
        if (maxRunCostUsd > MaxRunCostUsd)
        {
            return FormattableString.Invariant($"The cost limit cannot be above the organization's limit of {MaxRunCostUsd} US dollars.");
        }

        return Above(maxToolCalls, MaxToolCalls, "The tool call limit")
            ?? Above(maxRunSeconds, MaxRunSeconds, "The run time limit, in seconds,")
            ?? Above(maxDelegationDepth, MaxDelegationDepth, "The delegation depth")
            ?? Above(maxToolSeconds, MaxToolSeconds, "The time of a tool call, in seconds,");
    }

    /// <summary>Why the limit of one tool cannot be saved, because it is above the organization's, or <see langword="null"/>.</summary>
    public string? RefuseAbove(AgentToolLimit limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        return Above(limit.MaxCalls, MaxToolCalls, $"The calls of the tool '{limit.ToolName}'")
            ?? Above(limit.TimeoutSeconds, MaxToolSeconds, $"The time of a call of the tool '{limit.ToolName}', in seconds,");
    }

    private static string? Above(int? value, int? ceiling, string what)
        => value > ceiling ? $"{what} cannot be above the organization's limit of {ceiling}." : null;

    // The lower of the agent's value and the organization's; either one alone when the other is not set.
    private static T? Lower<T>(T? agent, T? tenant)
        where T : struct, IComparable<T>
        => agent is { } own && tenant is { } ceiling ? (own.CompareTo(ceiling) < 0 ? own : ceiling) : agent ?? tenant;

    /// <summary>
    /// The limits of one run of <paramref name="agent"/>: the lower of the agent's value and the organization's, else whichever is set,
    /// else the host's.
    /// </summary>
    public static RuntimeLimits Resolve(RuntimeLimits host, TenantRunLimits? tenant, AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(agent);
        var seconds = Lower(agent.MaxRunSeconds, tenant?.MaxRunSeconds);
        var toolSeconds = Lower(agent.MaxToolSeconds, tenant?.MaxToolSeconds);
        return host with
        {
            MaxIndividualToolDuration = toolSeconds is { } tool ? TimeSpan.FromSeconds(tool) : host.MaxIndividualToolDuration,
            MaxParallelToolCalls = tenant?.MaxParallelToolCalls ?? host.MaxParallelToolCalls,
            MaxParallelDelegations = tenant?.MaxParallelDelegations ?? host.MaxParallelDelegations,
            MaxChildAgents = tenant?.MaxChildAgents ?? host.MaxChildAgents,
            MaxActiveSkillsPerConversation = tenant?.MaxActiveSkills ?? host.MaxActiveSkillsPerConversation,
            ModelCallRetries = tenant?.ModelCallRetries ?? host.ModelCallRetries,
            ToolDurationCeiling = tenant?.MaxToolSeconds is { } most ? TimeSpan.FromSeconds(most) : null,
            MaxToolCalls = Lower(agent.MaxToolCalls, tenant?.MaxToolCalls) ?? host.MaxToolCalls,
            MaxExecutionDuration = seconds is { } value ? TimeSpan.FromSeconds(value) : host.MaxExecutionDuration,
            MaxRunCostUsd = Lower(agent.MaxRunCostUsd, tenant?.MaxRunCostUsd) ?? host.MaxRunCostUsd,
            MaxDelegationDepth = Lower(agent.MaxDelegationDepth, tenant?.MaxDelegationDepth) ?? host.MaxDelegationDepth
        };
    }
}
