namespace Lari.AI.Core.Home.Domain;

/// <summary>The limits a tenant can change.</summary>
public sealed record HomeLimits
{
    /// <summary>Actions per user per minute (1 to 120).</summary>
    public int ActionsPerUserPerMinute { get; init; } = 20;

    /// <summary>The least time between two actions on the same entity (0.5 to 30 seconds).</summary>
    public TimeSpan MinEntityActionInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Requests for a high risk approval per user per hour (1 to 30).</summary>
    public int ApprovalRequestsPerUserPerHour { get; init; } = 5;

    /// <summary>The alternation of the same entity in one run that stops it (2 to 10).</summary>
    public int LoopThreshold { get; init; } = 4;

    /// <summary>The most entities one list call returns (20 to 1000).</summary>
    public int MaxListedEntities { get; init; } = 200;

    /// <summary>The longest range of <see cref="NameMaxLength"/>.</summary>
    public const int LongestName = 200;

    /// <summary>Days a history record is kept (7 to 730); null uses <see cref="HomeOptions.AuditRetention"/>.</summary>
    public int? AuditRetentionDays { get; init; }

    /// <summary>The longest entity or area name shown to an agent (20 to 200); null uses <see cref="HomeOptions.NameMaxLength"/>.</summary>
    public int? NameMaxLength { get; init; }

    /// <summary>The names of the values outside their range; empty when all are valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var invalid = new List<string>();
        if (ActionsPerUserPerMinute is < 1 or > 120) invalid.Add(nameof(ActionsPerUserPerMinute));
        if (MinEntityActionInterval < TimeSpan.FromSeconds(0.5) || MinEntityActionInterval > TimeSpan.FromSeconds(30)) invalid.Add(nameof(MinEntityActionInterval));
        if (ApprovalRequestsPerUserPerHour is < 1 or > 30) invalid.Add(nameof(ApprovalRequestsPerUserPerHour));
        if (LoopThreshold is < 2 or > 10) invalid.Add(nameof(LoopThreshold));
        if (MaxListedEntities is < 20 or > 1000) invalid.Add(nameof(MaxListedEntities));
        if (AuditRetentionDays is < 7 or > 730) invalid.Add(nameof(AuditRetentionDays));
        if (NameMaxLength is < 20 or > LongestName) invalid.Add(nameof(NameMaxLength));
        return invalid;
    }
}
