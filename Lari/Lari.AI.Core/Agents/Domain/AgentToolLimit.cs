namespace Lari.AI.Core.Agents.Domain;

/// <summary>The limits one agent puts on one of its tools. A <see langword="null"/> value sets no limit of its own.</summary>
public sealed record AgentToolLimit
{
    /// <summary>Highest call count of one run that may be set.</summary>
    public const int MaxCallsCeiling = 100;

    /// <summary>Highest time of one call that may be set, in seconds.</summary>
    public const int TimeoutSecondsCeiling = 600;

    /// <summary>Most tools one agent may limit.</summary>
    public const int MaxEntries = 100;

    /// <summary>The tool these limits are for.</summary>
    public string ToolName { get; init; } = string.Empty;

    /// <summary>Most calls of the tool in one run; 0 refuses every call.</summary>
    public int? MaxCalls { get; init; }

    /// <summary>Longest one call of the tool may take, in seconds. A shorter timeout declared by the tool still applies.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Why these tool limits cannot be saved, or <see langword="null"/>.</summary>
    public static string? Validate(IReadOnlyList<AgentToolLimit> limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.Count > MaxEntries)
        {
            return $"At most {MaxEntries} tools may have their own limits.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var limit in limits)
        {
            if (limit is null || string.IsNullOrWhiteSpace(limit.ToolName))
            {
                return "Every tool limit needs the name of the tool.";
            }

            if (!names.Add(limit.ToolName.Trim()))
            {
                return $"The tool '{limit.ToolName}' has more than one limit.";
            }

            if (limit.MaxCalls is < 0 or > MaxCallsCeiling)
            {
                return $"The calls of a tool must be between 0 and {MaxCallsCeiling}.";
            }

            if (limit.TimeoutSeconds is < 1 or > TimeoutSecondsCeiling)
            {
                return $"The time of a tool call must be between 1 and {TimeoutSecondsCeiling} seconds.";
            }
        }

        return null;
    }
}
