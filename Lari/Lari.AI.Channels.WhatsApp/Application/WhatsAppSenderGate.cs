using Lari.AI.Core.Home.Domain;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>Who a WhatsApp number answers.</summary>
public enum WhatsAppAudience
{
    /// <summary>Only linked and confirmed numbers; each run is the linked user's.</summary>
    Team,
    /// <summary>Anyone who writes; the run belongs to the phone number.</summary>
    Public
}

/// <summary>Settings of <see cref="WhatsAppSenderGate"/>.</summary>
public sealed class WhatsAppSenderGateOptions
{
    /// <summary>
    /// Who is answered (<c>Modules:whatsapp:Audience</c>) by a number whose saved settings do not say. Null: <see cref="WhatsAppAudience.Team"/> when the host registered link
    /// verification (<c>AddLariChannelLinkVerification</c>), else <see cref="WhatsAppAudience.Public"/>.
    /// </summary>
    public WhatsAppAudience? Audience { get; set; }

    /// <summary>
    /// The most a run started over WhatsApp may use, on top of what the user holds. Calls that change something also ask for approval.
    /// </summary>
    public IReadOnlyList<string> ProfilePermissions { get; set; } =
        [LariPermissions.RunsExecute, LariPermissions.ToolsExecute, LariPermissions.PlansRead];

    /// <summary>Messages of one sender per minute; zero or less is no limit.</summary>
    public int MessagesPerMinute { get; set; } = 20;

    /// <summary>Messages of one sender per 24 hours; zero or less is no limit.</summary>
    public int MessagesPerDay { get; set; } = 300;

    /// <summary>Sent once when a sender goes over a limit.</summary>
    public string WaitMessage { get; set; } = "Muitas mensagens seguidas. Aguarde um pouco antes de escrever de novo.";

    /// <summary>After a brand change; <c>{0}</c> is its name.</summary>
    public string BrandChangedMessage { get; set; } = "Marca ativa: {0}.";

    /// <summary>For an unknown brand; <c>{0}</c> lists the names the user has.</summary>
    public string UnknownBrandMessage { get; set; } = "Não achei essa marca. Suas marcas: {0}.";
}

/// <summary>A brand a user can work on.</summary>
public sealed record ChannelBrand(string Id, string Name);

/// <summary>The brands of a user; a host with brands registers one, and <c>marca Nome</c> then changes the active brand.</summary>
public interface IChannelBrandDirectory
{
    /// <summary>The brands the user may work on.</summary>
    ValueTask<IReadOnlyList<ChannelBrand>> ListAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

/// <summary>The linked user a run started over WhatsApp belongs to.</summary>
public sealed record WhatsAppRunOwner(Guid LinkId, string UserId, IReadOnlyList<string> PermissionCeiling, string? BrandId)
{
    /// <summary>Whether the link may approve low-risk actions from the chat.</summary>
    public bool CanApproveLow { get; init; }

    /// <summary>Whether the link may approve medium-risk actions from the chat.</summary>
    public bool CanApproveMedium { get; init; }

    /// <summary>
    /// The home tools whose own policy decides, so they skip the console approval added for chat changes: a low action runs, and a
    /// medium one asks the person for a typed "sim" first. It follows what the link may approve; high risk is never listed.
    /// </summary>
    public IReadOnlyList<string>? HomeToolsDecidedInChat()
        => CanApproveMedium ? [HomeToolNames.ActLow, HomeToolNames.ActMedium]
            : CanApproveLow ? [HomeToolNames.ActLow]
            : null;

    /// <summary>The agent session: the conversation's own, or one per brand so that histories of brands do not mix.</summary>
    public string? SessionId(Guid? conversationSessionId)
        => conversationSessionId is not { } session ? null
            : BrandId is null ? session.ToString()
            : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{session:N}:{BrandId}")).AsSpan(0, 16)).ToString();
}

/// <summary>What is left of a batch of one sender after the gate. An owner is set only for a team number.</summary>
public sealed record WhatsAppGateResult(IReadOnlyList<InboundChannelMessage> Messages, WhatsAppRunOwner? Owner);

/// <summary>
/// Stands between the inbox and the agent. It takes the messages about a sender link (<c>VINCULAR code</c>, <c>PARAR</c>), and for a
/// team number drops the senders without an active link (counted, never answered), applies the limits per sender, changes the active
/// brand and says which user the run belongs to. The active brand is kept on the sender link and the count of ignored messages in
/// an <see cref="IChannelUnknownSenderCounter"/>. The audience saved for a number wins over <see cref="Audience"/>.
/// </summary>
public sealed partial class WhatsAppSenderGate(
    WhatsAppSenderGateOptions options,
    ChannelRateLimiter limiter,
    ChannelLinkVerificationService? verification = null,
    IChannelSenderLinkStore? links = null,
    IChannelBrandDirectory? brands = null,
    IChannelUnknownSenderCounter? unknownSenders = null,
    IWhatsAppSettingsStore? settingsStore = null,
    TimeProvider? clock = null)
{
    private readonly IChannelUnknownSenderCounter _unknown = unknownSenders ?? new InMemoryChannelUnknownSenderCounter();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Who is answered when the settings of the number do not say.</summary>
    public WhatsAppAudience Audience
        => options.Audience ?? (verification is null ? WhatsAppAudience.Public : WhatsAppAudience.Team);

    /// <summary>
    /// Filters the messages of one sender, oldest first. <paramref name="reply"/> sends a text back at once, in answer to a message.
    /// </summary>
    public async Task<WhatsAppGateResult> AdmitAsync(
        string tenantId,
        IReadOnlyList<InboundChannelMessage> messages,
        Func<InboundChannelMessage, string, Task> reply,
        CancellationToken cancellationToken = default)
    {
        var rest = new List<InboundChannelMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (verification is null)
            {
                rest.Add(message);
                continue;
            }

            var handled = await verification.TryHandleAsync(
                message with { TenantId = tenantId }, message.SenderUserId, cancellationToken);
            if (handled.Outcome == ChannelLinkOutcome.NotHandled)
            {
                rest.Add(message);
            }
            else if (handled.Reply is { } text)
            {
                await reply(message, text);
            }
        }

        if (rest.Count == 0
            || await AudienceAsync(tenantId, rest[0].ChannelAccountId, cancellationToken) == WhatsAppAudience.Public)
        {
            return new WhatsAppGateResult(rest, Owner: null);
        }

        // Without a link store nobody can be told apart, so nobody is answered.
        var link = links is null
            ? null
            : await links.FindActiveAsync(
                tenantId, WhatsAppInboxWorker.ChannelName, rest[0].ChannelAccountId,
                ChannelSenderLink.NormalizeSender(rest[0].SenderId), cancellationToken);
        if (link is null)
        {
            await _unknown.AddAsync(
                tenantId, WhatsAppInboxWorker.ChannelName, rest.Count, _clock.GetUtcNow(), cancellationToken);
            return new WhatsAppGateResult([], Owner: null);
        }

        var admitted = new List<InboundChannelMessage>(rest.Count);
        foreach (var message in rest)
        {
            var decision = limiter.Register(
                $"{tenantId}|{link.Id:N}", message.ExternalMessageId, options.MessagesPerMinute, options.MessagesPerDay, message.OccurredAt);
            if (decision == ChannelRateDecision.FirstRefused)
            {
                await reply(message, options.WaitMessage);
            }
            else if (decision == ChannelRateDecision.Allowed)
            {
                if (await TryChangeBrandAsync(link, message, reply, cancellationToken) is { } changed)
                {
                    link = changed;
                }
                else
                {
                    admitted.Add(message);
                }
            }
        }

        return new WhatsAppGateResult(
            admitted,
            new WhatsAppRunOwner(
                link.Id, link.UserId, options.ProfilePermissions, await ActiveBrandAsync(link, cancellationToken))
            {
                CanApproveLow = link.CanApproveLow,
                CanApproveMedium = link.CanApproveMedium
            });
    }

    // Null when the message is not about the brand; otherwise the link as it now stands.
    private async Task<ChannelSenderLink?> TryChangeBrandAsync(
        ChannelSenderLink link,
        InboundChannelMessage message,
        Func<InboundChannelMessage, string, Task> reply,
        CancellationToken cancellationToken)
    {
        if (brands is null || BrandPattern().Match(message.Text?.Trim() ?? string.Empty) is not { Success: true } match)
        {
            return null;
        }

        var available = await brands.ListAsync(link.TenantId, link.UserId, cancellationToken);
        var brand = available.FirstOrDefault(item =>
            string.Equals(item.Name, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
        if (brand is null)
        {
            await reply(message, string.Format(options.UnknownBrandMessage, string.Join(", ", available.Select(item => item.Name))));
            return link;
        }

        var saved = await SaveBrandAsync(link, brand.Id, cancellationToken);
        await reply(message, string.Format(options.BrandChangedMessage, brand.Name));
        return saved;
    }

    private async Task<ChannelSenderLink> SaveBrandAsync(ChannelSenderLink link, string brandId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var next = link with { ActiveBrandId = brandId };
            if (await links!.TryUpdateAsync(next, cancellationToken))
            {
                return next with { Version = next.Version + 1 };
            }

            link = await links.FindActiveAsync(
                    link.TenantId, link.Channel, link.ChannelAccountId, link.SenderId, cancellationToken)
                ?? throw new InvalidOperationException("The sender link ended while its brand was being changed.");
        }

        // The batch is retried, so the person is never told of a brand that was not kept.
        throw new InvalidOperationException("The sender link kept changing while its brand was being saved.");
    }

    // Checked on every batch: the user may have lost the brand since it was chosen.
    private async Task<string?> ActiveBrandAsync(ChannelSenderLink link, CancellationToken cancellationToken)
        => brands is not null && link.ActiveBrandId is { } id
            && (await brands.ListAsync(link.TenantId, link.UserId, cancellationToken)).Any(item => item.Id == id)
                ? id
                : null;

    // Read on every batch, so a change on the settings screen answers the next message.
    private async ValueTask<WhatsAppAudience> AudienceAsync(string tenantId, string channelAccountId, CancellationToken cancellationToken)
    {
        var saved = settingsStore is null ? null : await settingsStore.GetAsync(tenantId, cancellationToken);
        return saved is not null && (saved.PhoneNumberId is null || saved.PhoneNumberId == channelAccountId)
            && Enum.TryParse<WhatsAppAudience>(saved.Audience, ignoreCase: true, out var audience)
                ? audience
                : Audience;
    }

    [GeneratedRegex(@"^(?:(?:troque|trocar|troca|mude|mudar|muda)\s+(?:(?:para|pra)\s+)?(?:a\s+)?)?marca\s+(?:(?:para|pra)\s+(?:a\s+)?)?(\S.{0,79}?)[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrandPattern();
}
