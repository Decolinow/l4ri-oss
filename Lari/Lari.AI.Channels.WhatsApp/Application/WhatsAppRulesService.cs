using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>The rules of a tenant's channel: reading them for the screen, applying them to inbound messages and testing a number.</summary>
public sealed class WhatsAppRulesService(
    IWhatsAppRulesStore store,
    WhatsAppSpendGuard spendGuard,
    ChannelRateLimiter limiter,
    WhatsAppSenderGateOptions gate,
    TimeProvider clock,
    IEnumerable<IApprovalPromptRenderer> renderers,
    ChannelApprovalOptions? approvals = null,
    IToolRegistry? toolRegistry = null,
    IChannelSenderLinkStore? links = null,
    IChannelOutboundSender? sender = null) : IWhatsAppRulesService
{
    private const string TestText = "Mensagem de teste da Lari: este número está ligado.";

    /// <inheritdoc />
    public async ValueTask<WhatsAppRulesState> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var rules = await store.GetAsync(tenantId, cancellationToken) ?? new WhatsAppRules
        {
            TenantId = tenantId,
            ReplyWindowMinutes = approvals?.ReplyWindowMinutes ?? 60,
            MessagesPerMinute = gate.MessagesPerMinute,
            MessagesPerDay = gate.MessagesPerDay
        };
        rules = rules with { ApprovalsEnabled = rules.ApprovalsEnabled ?? approvals?.IsOnFor(tenantId) ?? false };
        var spend = await spendGuard.GetSpendAsync(tenantId, cancellationToken);
        return new WhatsAppRulesState(
            rules,
            await ToolsAsync(rules, cancellationToken),
            new WhatsAppMonthSpend(spend.Spent, spend.Committed, spend.Cap, spend.Currency, spend.FreeServiceUsed));
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(WhatsAppRules rules, CancellationToken cancellationToken = default)
    {
        await store.SaveAsync(rules, cancellationToken);
        await ApplyAsync(rules.TenantId, cancellationToken);
    }

    /// <summary>Puts the saved limits per sender in force; read on every batch, so a change on another replica applies too.</summary>
    public async ValueTask ApplyAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (await store.GetAsync(tenantId, cancellationToken) is { } rules)
        {
            limiter.SetLimits(tenantId, rules.MessagesPerMinute, rules.MessagesPerDay);
        }
    }

    /// <summary>Whether the number of the link may talk to Lari.</summary>
    public async ValueTask<bool> MayConverseAsync(string tenantId, Guid linkId, CancellationToken cancellationToken = default)
        => links is null
            || (await links.ListAsync(tenantId, cancellationToken)).FirstOrDefault(link => link.Id == linkId) is not { CanConverse: false };

    /// <inheritdoc />
    public async Task<WhatsAppTestMessageResult> SendTestAsync(ChannelSenderLink link, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        var now = clock.GetUtcNow();
        if (sender is null)
        {
            return new(false, "This installation cannot send messages.");
        }

        if (link.State != ChannelSenderLinkState.Active || link.ValidUntil <= now)
        {
            return new(false, "Only an active number receives a test message.");
        }

        if (link.LastSeenAt is not { } seen || seen.AddHours(24) <= now)
        {
            return new(false, "This number has not written in the last 24 hours. Ask the person to send a message first.");
        }

        var message = new OutboundChannelMessage(WhatsAppInboxWorker.ChannelName, link.ChannelAccountId, link.SenderId, TestText);
        var entry = new ChannelOutboxEntry(
            Guid.CreateVersion7(), link.TenantId, Guid.Empty, WhatsAppInboxWorker.ChannelName, link.ChannelAccountId, link.SenderId,
            ReplyToExternalMessageId: null, message, seen.AddHours(24), OutboxEntryStatus.Pending, ProviderMessageId: null,
            Attempts: 0, now, NextAttemptAt: null, SentAt: null, LastError: null);
        if (await spendGuard.TryReserveAsync(entry, now, cancellationToken) is not null)
        {
            return new(false, "The monthly ceiling was reached, so nothing was sent.");
        }

        var accepted = false;
        try
        {
            var result = await sender.SendAsync(message with { SpendReserved = true }, cancellationToken);
            if (!result.IsSuccess)
            {
                return new(false, "The message was refused. Test the connection.");
            }

            accepted = true;
            await spendGuard.AcceptedAsync(entry.Id, result.ExternalMessageId);
            return new(true, "Test message sent.");
        }
        finally
        {
            if (!accepted)
            {
                await spendGuard.ReleaseAsync(entry.Id);
            }
        }
    }

    // Every tool that has a renderer; only one the host classes below high can be changed.
    private async ValueTask<IReadOnlyList<WhatsAppApprovalTool>> ToolsAsync(WhatsAppRules rules, CancellationToken cancellationToken)
    {
        if (approvals is null || toolRegistry is null)
        {
            return [];
        }

        var tools = new List<WhatsAppApprovalTool>();
        foreach (var name in renderers.Select(renderer => renderer.ToolName).Distinct(StringComparer.Ordinal))
        {
            if (await toolRegistry.GetDescriptorAsync(name, rules.TenantId, cancellationToken) is not { } descriptor)
            {
                continue;
            }

            var hostRisk = ChannelApprovalRiskPolicy.Classify(descriptor, approvals);
            var locked = hostRisk == ChannelApprovalRisk.High;
            var choice = locked ? WhatsAppApprovalChoice.Console
                : rules.ToolChoices.TryGetValue(name, out var saved) ? saved
                : !approvals.Tools.Contains(name, StringComparer.Ordinal) ? WhatsAppApprovalChoice.Console
                : hostRisk == ChannelApprovalRisk.Low ? WhatsAppApprovalChoice.Low
                : WhatsAppApprovalChoice.Medium;
            tools.Add(new WhatsAppApprovalTool(name, Label(descriptor), choice, locked));
        }

        return tools;
    }

    private static string Label(ToolDescriptor descriptor)
    {
        if (descriptor.Annotation is { Length: > 0 } annotation && !annotation.Contains("${", StringComparison.Ordinal))
        {
            return annotation;
        }

        var end = descriptor.Description.IndexOf('.', StringComparison.Ordinal);
        return end > 0 ? descriptor.Description[..end] : descriptor.Description;
    }
}
