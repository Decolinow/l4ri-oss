using Lari.AI.Core.ChannelApprovals;

namespace Lari.AI.Core.ChannelSettings;

/// <summary>How a tool is approved over WhatsApp. A tool the server classes as high risk is never anything but the console.</summary>
public enum WhatsAppApprovalChoice
{
    /// <summary>The approve button is enough.</summary>
    Low,
    /// <summary>The button and a code from the authenticator.</summary>
    Medium,
    /// <summary>Only in the console.</summary>
    Console
}

/// <summary>The rules of one tenant's WhatsApp channel: approvals, notices and limits.</summary>
public sealed record WhatsAppRules
{
    /// <summary>Owning tenant; one set of rules per tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>Whether approving on WhatsApp is on; null keeps the host's configuration.</summary>
    public bool? ApprovalsEnabled { get; init; }
    /// <summary>Minutes a reply is accepted; never longer than the tool approval timeout.</summary>
    public int ReplyWindowMinutes { get; init; } = 60;
    /// <summary>The choice per tool; a tool that is not here keeps the host's.</summary>
    public Dictionary<string, WhatsAppApprovalChoice> ToolChoices { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Notice of an approval waiting.</summary>
    public bool NotifyApprovals { get; init; } = true;
    /// <summary>Notice of a publication waiting for review.</summary>
    public bool NotifyReviews { get; init; } = true;
    /// <summary>Notice of spend reaching the warning share.</summary>
    public bool NotifySpend { get; init; } = true;
    /// <summary>Notice of a failed video.</summary>
    public bool NotifyVideoFailures { get; init; } = true;
    /// <summary>Notice of a publication that failed; rules saved before this setting existed have it on.</summary>
    public bool NotifyPublishFailures { get; init; } = true;
    /// <summary>A summary of the day.</summary>
    public bool DailySummary { get; init; }
    /// <summary>Hour of the summary, 0 to 23.</summary>
    public int DailySummaryHour { get; init; } = 18;
    /// <summary>First quiet hour, 0 to 23.</summary>
    public int QuietFromHour { get; init; } = 22;
    /// <summary>First hour after the quiet ones, 0 to 23.</summary>
    public int QuietToHour { get; init; } = 7;

    /// <summary>Monthly spend ceiling, in BRL.</summary>
    public decimal MonthlyCap { get; init; } = 50m;
    /// <summary>Share of the ceiling that raises the warning, 1 to 100.</summary>
    public int WarningPercent { get; init; } = 80;
    /// <summary>Free replies of each business number in a month.</summary>
    public int FreeServiceMessages { get; init; } = 1000;
    /// <summary>Price of a reply past the free ones.</summary>
    public decimal ServicePrice { get; init; } = 0.04m;
    /// <summary>Price of a utility template.</summary>
    public decimal UtilityPrice { get; init; } = 0.04m;
    /// <summary>Price of an authentication template.</summary>
    public decimal AuthenticationPrice { get; init; } = 0.04m;
    /// <summary>Price of a marketing template.</summary>
    public decimal MarketingPrice { get; init; } = 0.35m;
    /// <summary>Messages of one sender per minute.</summary>
    public int MessagesPerMinute { get; init; } = 20;
    /// <summary>Messages of one sender per 24 hours.</summary>
    public int MessagesPerDay { get; init; } = 300;

    /// <summary>When it was saved.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
    /// <summary>Who saved it.</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>Keeps the WhatsApp rules of each tenant.</summary>
public interface IWhatsAppRulesStore
{
    /// <summary>The saved rules of the tenant, or null.</summary>
    ValueTask<WhatsAppRules?> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the tenant's rules.</summary>
    ValueTask SaveAsync(WhatsAppRules rules, CancellationToken cancellationToken = default);
}

/// <summary>A tool that can be rendered for approval by reply.</summary>
/// <param name="ToolName">Id used to save the choice; not for display.</param>
/// <param name="Label">What the tool does, in words.</param>
/// <param name="Choice">How it is approved now.</param>
/// <param name="Locked">The server does not allow it on WhatsApp.</param>
public sealed record WhatsAppApprovalTool(string ToolName, string Label, WhatsAppApprovalChoice Choice, bool Locked);

/// <summary>The month's WhatsApp spend.</summary>
public sealed record WhatsAppMonthSpend(decimal Spent, decimal Committed, decimal Cap, string Currency, int FreeServiceUsed);

/// <summary>The rules in force, the tools they speak of and the month's spend.</summary>
public sealed record WhatsAppRulesState(WhatsAppRules Rules, IReadOnlyList<WhatsAppApprovalTool> Tools, WhatsAppMonthSpend Spend);

/// <summary>Outcome of a test message.</summary>
public sealed record WhatsAppTestMessageResult(bool Sent, string Message);

/// <summary>What the administration API needs about the rules; registered by <c>AddWhatsApp</c>.</summary>
public interface IWhatsAppRulesService
{
    /// <summary>The rules in force for the tenant.</summary>
    ValueTask<WhatsAppRulesState> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Saves the rules.</summary>
    ValueTask SaveAsync(WhatsAppRules rules, CancellationToken cancellationToken = default);

    /// <summary>Sends a fixed test text to a linked number, inside its 24-hour window and the spend ceiling.</summary>
    Task<WhatsAppTestMessageResult> SendTestAsync(ChannelSenderLink link, CancellationToken cancellationToken = default);
}

/// <summary>Registered by a host that sends the WhatsApp notices; without one the notice choices are only saved.</summary>
public interface IWhatsAppNoticeDelivery;
