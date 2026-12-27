using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>Body of <c>POST api/admin/channels/whatsapp/test-message</c>.</summary>
public sealed record SendWhatsAppTestMessageRequest(Guid LinkId);

/// <summary>A tool as the API carries it.</summary>
public sealed record WhatsAppApprovalToolView(string ToolName, string Label, string Choice, bool Locked);

/// <summary>The rules as the API carries them; <c>PUT</c> sends all of them.</summary>
public sealed record WhatsAppRulesBody(
    bool ApprovalsEnabled,
    int ReplyWindowMinutes,
    Dictionary<string, string>? ToolChoices,
    bool NotifyApprovals,
    bool NotifyReviews,
    bool NotifySpend,
    bool NotifyVideoFailures,
    bool DailySummary,
    int DailySummaryHour,
    int QuietFromHour,
    int QuietToHour,
    decimal MonthlyCap,
    int WarningPercent,
    int FreeServiceMessages,
    decimal ServicePrice,
    decimal UtilityPrice,
    decimal AuthenticationPrice,
    decimal MarketingPrice,
    int MessagesPerMinute,
    int MessagesPerDay,
    bool NotifyPublishFailures = true);

/// <summary>Answer of <c>GET rules</c>.</summary>
public sealed record WhatsAppRulesView(
    WhatsAppRulesBody Rules, IReadOnlyList<WhatsAppApprovalToolView> Tools, WhatsAppMonthSpend Spend,
    DateTimeOffset? UpdatedAt, string? UpdatedBy, bool NoticesSent = false);

/// <summary>
/// The approvals, notices and limits of the tenant's WhatsApp channel, and a test message (<c>lari.channels.manage</c>). Answers
/// 404 when the host did not register the channel.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.ChannelsManage)]
[RequireTenantClaim]
[Route("api/admin/channels/whatsapp")]
public sealed class WhatsAppRulesController(
    IWhatsAppRulesService? rules = null,
    IChannelSenderLinkStore? links = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    IWhatsAppNoticeDelivery? notices = null) : ControllerBase
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary><c>GET rules</c>. The rules in force, the tools and the month's spend.</summary>
    [HttpGet("rules")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
        => rules is null ? NotFound() : Ok(View(await rules.GetAsync(TenantId, cancellationToken)));

    /// <summary>
    /// <c>PUT rules</c>. Saves them. 400 for a value out of range, or for letting a tool the server keeps in the console be
    /// approved on WhatsApp.
    /// </summary>
    [HttpPut("rules")]
    public async Task<IActionResult> Save([FromBody] WhatsAppRulesBody request, CancellationToken cancellationToken)
    {
        if (rules is null)
        {
            return NotFound();
        }

        if (Problem(request) is { } problem)
        {
            return BadRequest(new { message = problem });
        }

        var current = await rules.GetAsync(TenantId, cancellationToken);
        var choices = new Dictionary<string, WhatsAppApprovalChoice>(current.Rules.ToolChoices, StringComparer.Ordinal);
        foreach (var (name, value) in request.ToolChoices ?? [])
        {
            if (!Enum.TryParse<WhatsAppApprovalChoice>(value, ignoreCase: true, out var choice) || !Enum.IsDefined(choice))
            {
                return BadRequest(new { message = "A tool is approved with low, medium or console." });
            }

            // High risk is never lowered, and neither is a tool the screen was not offered.
            if (current.Tools.FirstOrDefault(tool => tool.ToolName == name) is not { } tool
                || (tool.Locked && choice != WhatsAppApprovalChoice.Console))
            {
                return BadRequest(new { message = "This action can only be approved in the console." });
            }

            if (!tool.Locked)
            {
                choices[name] = choice;
            }
        }

        var saved = new WhatsAppRules
        {
            TenantId = TenantId,
            ApprovalsEnabled = request.ApprovalsEnabled,
            ReplyWindowMinutes = request.ReplyWindowMinutes,
            ToolChoices = choices,
            NotifyApprovals = request.NotifyApprovals,
            NotifyReviews = request.NotifyReviews,
            NotifySpend = request.NotifySpend,
            NotifyVideoFailures = request.NotifyVideoFailures,
            NotifyPublishFailures = request.NotifyPublishFailures,
            DailySummary = request.DailySummary,
            DailySummaryHour = request.DailySummaryHour,
            QuietFromHour = request.QuietFromHour,
            QuietToHour = request.QuietToHour,
            MonthlyCap = request.MonthlyCap,
            WarningPercent = request.WarningPercent,
            FreeServiceMessages = request.FreeServiceMessages,
            ServicePrice = request.ServicePrice,
            UtilityPrice = request.UtilityPrice,
            AuthenticationPrice = request.AuthenticationPrice,
            MarketingPrice = request.MarketingPrice,
            MessagesPerMinute = request.MessagesPerMinute,
            MessagesPerDay = request.MessagesPerDay,
            UpdatedAt = _clock.GetUtcNow(),
            UpdatedBy = UserId
        };
        await rules.SaveAsync(saved, cancellationToken);

        if (audit is not null)
        {
            // Not the request token: the change is made, so its trace must be written.
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), TenantId, UserId, "whatsapp-rules", SecurityAuditAction.WhatsAppSettingsChanged,
                    $"Ceiling {current.Rules.MonthlyCap} to {saved.MonthlyCap}, per minute {saved.MessagesPerMinute}, per day "
                        + $"{saved.MessagesPerDay}, approvals {(request.ApprovalsEnabled ? "on" : "off")}.",
                    _clock.GetUtcNow()),
                CancellationToken.None);
        }

        return Ok(View(await rules.GetAsync(TenantId, cancellationToken)));
    }

    /// <summary><c>POST test-message</c>. Sends the test text to one linked number.</summary>
    [HttpPost("test-message")]
    public async Task<IActionResult> SendTestMessage(
        [FromBody] SendWhatsAppTestMessageRequest request, CancellationToken cancellationToken)
    {
        if (rules is null || links is null
            || (await links.ListAsync(TenantId, cancellationToken)).FirstOrDefault(
                link => link.Id == request.LinkId && !link.Revoked && link.Channel == "whatsapp") is not { } link)
        {
            return NotFound();
        }

        return Ok(await rules.SendTestAsync(link, cancellationToken));
    }

    private static string? Problem(WhatsAppRulesBody body)
    {
        static bool Hour(int value) => value is >= 0 and <= 23;
        static bool Price(decimal value) => value is >= 0 and <= 100;

        if (body.ReplyWindowMinutes is < 1 or > 1440)
        {
            return "The time to answer is 1 to 1440 minutes.";
        }

        if (!Hour(body.DailySummaryHour) || !Hour(body.QuietFromHour) || !Hour(body.QuietToHour))
        {
            return "An hour is 0 to 23.";
        }

        if (body.MonthlyCap is < 0 or > 1_000_000 || body.WarningPercent is < 1 or > 100
            || body.FreeServiceMessages is < 0 or > 100_000)
        {
            return "The ceiling is 0 to 1000000, the warning 1 to 100 percent and the free messages 0 to 100000.";
        }

        if (!Price(body.ServicePrice) || !Price(body.UtilityPrice) || !Price(body.AuthenticationPrice) || !Price(body.MarketingPrice))
        {
            return "A price is 0 to 100.";
        }

        return body.MessagesPerMinute is < 1 or > 1000 || body.MessagesPerDay is < 1 or > 100_000
            ? "Messages are 1 to 1000 a minute and 1 to 100000 a day."
            : null;
    }

    private WhatsAppRulesView View(WhatsAppRulesState state)
    {
        var value = state.Rules;
        return new WhatsAppRulesView(
            new WhatsAppRulesBody(
                value.ApprovalsEnabled ?? false, value.ReplyWindowMinutes,
                state.Tools.ToDictionary(tool => tool.ToolName, tool => Name(tool.Choice)),
                value.NotifyApprovals, value.NotifyReviews, value.NotifySpend, value.NotifyVideoFailures, value.DailySummary,
                value.DailySummaryHour, value.QuietFromHour, value.QuietToHour, value.MonthlyCap, value.WarningPercent,
                value.FreeServiceMessages, value.ServicePrice, value.UtilityPrice, value.AuthenticationPrice, value.MarketingPrice,
                value.MessagesPerMinute, value.MessagesPerDay, value.NotifyPublishFailures),
            state.Tools.Select(tool => new WhatsAppApprovalToolView(tool.ToolName, tool.Label, Name(tool.Choice), tool.Locked)).ToArray(),
            state.Spend,
            value.UpdatedAt,
            value.UpdatedBy,
            notices is not null);
    }

    private static string Name(WhatsAppApprovalChoice choice) => choice.ToString().ToLowerInvariant();

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
}
