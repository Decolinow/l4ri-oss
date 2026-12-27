using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Channels.Application;

/// <summary>Proof of possession of a linked number.</summary>
public sealed class ChannelLinkOptions
{
    /// <summary>Minutes a confirmation code works.</summary>
    public int CodeMinutes { get; set; } = 10;

    /// <summary>Wrong codes after which the pending code is dropped.</summary>
    public int MaxCodeAttempts { get; set; } = 5;

    /// <summary>Days without a message after which a link ends; zero or less keeps it.</summary>
    public int InactivityDays { get; set; } = 90;

    /// <summary>Days before that end on which the person is told.</summary>
    public int InactivityWarningDays { get; set; } = 7;

    /// <summary>The business number people write to, for the <c>wa.me</c> link; null leaves the link out.</summary>
    public string? BusinessPhoneNumber { get; set; }

    /// <summary>What sending the code accepts.</summary>
    public string ConsentText { get; set; } =
        "Aceito receber mensagens da Lari neste número e conversar com ela por aqui. Para sair, envio PARAR.";

    /// <summary>After a confirmation.</summary>
    public string ConfirmedMessage { get; set; } = "Pronto. Você pode conversar com a Lari por aqui. Envie PARAR para sair.";
    /// <summary>After the person leaves.</summary>
    public string LeftMessage { get; set; } = "Pronto, este número saiu. Para voltar, peça a um administrador uma nova autorização.";
    /// <summary>For a wrong code.</summary>
    public string WrongCodeMessage { get; set; } = "Código errado. Confira na tela e envie de novo.";
    /// <summary>For a code that expired or was dropped.</summary>
    public string ExpiredCodeMessage { get; set; } = "Esse código não vale mais. Gere outro na tela.";
    /// <summary>For a code from a number already confirmed.</summary>
    public string AlreadyConfirmedMessage { get; set; } = "Este número já está confirmado.";
}

/// <summary>What an inbound message did to the sender's link.</summary>
public enum ChannelLinkOutcome
{
    /// <summary>Not about the link; the caller goes on and decides whether the sender may be answered.</summary>
    NotHandled,
    /// <summary>The number is now confirmed.</summary>
    Confirmed,
    /// <summary>The person left.</summary>
    Left,
    /// <summary>The code was not accepted.</summary>
    Refused,
    /// <summary>Taken, with nothing to answer.</summary>
    Ignored
}

/// <summary>The outcome and the text to send back to the sender, if any.</summary>
public sealed record ChannelLinkResult(ChannelLinkOutcome Outcome, string? Reply = null);

/// <summary>
/// Sender links of channels that need proof. A number an administrator registers works at once, without the person confirming
/// it; a link that awaits confirmation is confirmed by the code shown in the console, sent from the number. Every change is
/// audited with the number masked.
/// </summary>
public sealed partial class ChannelLinkVerificationService(
    ChannelLinkOptions options,
    IChannelSenderLinkStore links,
    IEffectiveAccessResolver access,
    ISecurityAuditStore? audit = null,
    IChannelLinkNotifier? notifier = null,
    ILogger<ChannelLinkVerificationService>? logger = null,
    TimeProvider? clock = null) : IChannelLinkVerification
{
    private static readonly TimeSpan SeenResolution = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<ChannelSenderLink?> AuthorizeAsync(
        string tenantId, string channel, string channelAccountId, string senderId, string userId, string createdBy,
        CancellationToken cancellationToken = default)
    {
        channel = ChannelSenderLink.NormalizeChannel(channel);
        channelAccountId = channelAccountId.Trim();
        // A phone number is accepted as people write it; anything but digits and its punctuation is refused.
        if (senderId.Any(character => !char.IsAsciiDigit(character) && character is not ('+' or ' ' or '-' or '(' or ')' or '.')))
        {
            return null;
        }

        var number = string.Concat(senderId.Where(char.IsAsciiDigit));
        if (number.Length is < 8 or > 15
            || await links.FindBySenderAsync(tenantId, channel, channelAccountId, number, cancellationToken) is not null)
        {
            return null;
        }

        var link = new ChannelSenderLink
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Channel = channel,
            ChannelAccountId = channelAccountId,
            SenderId = number,
            UserId = userId,
            CreatedBy = createdBy,
            CreatedAt = _clock.GetUtcNow(),
            State = ChannelSenderLinkState.Active
        };
        if (!await links.TryAddAsync(link, cancellationToken))
        {
            return null;
        }

        await AuditAsync(SecurityAuditAction.ChannelSenderLinked, link, createdBy, "registered by an administrator, active without confirmation");

        // A change of number: the user's other numbers on the account stop speaking for them.
        foreach (var other in (await links.ListAsync(tenantId, cancellationToken)).Where(item => !item.Revoked && item.Id != link.Id
                     && item.UserId == userId && item.Channel == channel && item.ChannelAccountId == channelAccountId))
        {
            await RevokeAsync(other, createdBy, "number changed", cancellationToken);
        }

        await NotifyAsync(link, ChannelLinkNoticeKind.Registered, cancellationToken);
        return link;
    }

    /// <inheritdoc />
    public async Task<ChannelLinkCode?> CreateCodeAsync(string tenantId, Guid linkId, string userId, CancellationToken cancellationToken = default)
    {
        var link = await GetAsync(tenantId, linkId, cancellationToken);
        if (link is null || link.UserId != userId || link.State != ChannelSenderLinkState.AwaitingConfirmation
            || !ChannelSenderLink.RequiresProof(link.Channel))
        {
            return null;
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var expires = _clock.GetUtcNow().AddMinutes(options.CodeMinutes);
        if (!await links.TryUpdateAsync(link with { CodeHash = Hash(link.Id, code), CodeExpiresAt = expires, CodeAttempts = 0 }, cancellationToken))
        {
            return null;
        }

        var message = $"VINCULAR {code}";
        var phone = string.Concat((options.BusinessPhoneNumber ?? string.Empty).Where(char.IsAsciiDigit));
        return new ChannelLinkCode(
            code, message, expires, options.ConsentText,
            phone.Length == 0 ? null : $"https://wa.me/{phone}?text={Uri.EscapeDataString(message)}");
    }

    /// <inheritdoc />
    public async Task<ChannelSenderLink?> RestartConfirmationAsync(
        string tenantId, Guid linkId, string by, CancellationToken cancellationToken = default)
    {
        var link = await GetAsync(tenantId, linkId, cancellationToken);
        if (link is null || link.State != ChannelSenderLinkState.AwaitingConfirmation)
        {
            return null;
        }

        var changed = link with { CodeHash = null, CodeExpiresAt = null, CodeAttempts = 0 };
        if (!await links.TryUpdateAsync(changed, cancellationToken))
        {
            return null;
        }

        await AuditAsync(SecurityAuditAction.ChannelSenderLinked, changed, by, "confirmation asked again");
        await NotifyAsync(changed, ChannelLinkNoticeKind.Authorized, cancellationToken);
        return changed with { Version = changed.Version + 1 };
    }

    /// <inheritdoc />
    public async Task<ChannelSenderLink?> SetPausedAsync(
        string tenantId, Guid linkId, bool paused, string by, CancellationToken cancellationToken = default)
    {
        var link = await GetAsync(tenantId, linkId, cancellationToken);
        var from = paused ? ChannelSenderLinkState.Active : ChannelSenderLinkState.Paused;
        if (link is null || link.Revoked || link.State != from)
        {
            return null;
        }

        var changed = link with
        {
            State = paused ? ChannelSenderLinkState.Paused : ChannelSenderLinkState.Active,
            // The pause does not count as lack of use.
            LastSeenAt = paused ? link.LastSeenAt : _clock.GetUtcNow(),
            InactivityWarnedAt = null
        };
        if (!await links.TryUpdateAsync(changed, cancellationToken))
        {
            return null;
        }

        await AuditAsync(
            paused ? SecurityAuditAction.ChannelSenderPaused : SecurityAuditAction.ChannelSenderResumed,
            changed, by, paused ? "paused" : "resumed");
        return changed with { Version = changed.Version + 1 };
    }

    /// <summary>
    /// Takes the messages about a link: <c>VINCULAR code</c> and <c>PARAR</c>; any other message of an active link is noted as use.
    /// <paramref name="message"/> must come from a transport that verified its origin.
    /// </summary>
    public async Task<ChannelLinkResult> TryHandleAsync(
        InboundChannelMessage message, string? businessScopedUserId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!ChannelSenderLink.RequiresProof(message.Channel))
        {
            return new ChannelLinkResult(ChannelLinkOutcome.NotHandled);
        }

        // Another writer may change the link between the read and the write; then read again.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await HandleOnceAsync(message, businessScopedUserId, cancellationToken) is { } result)
            {
                return result;
            }
        }

        return new ChannelLinkResult(ChannelLinkOutcome.Ignored);
    }

    /// <summary>Warns about, and then ends, the active links that nobody uses.</summary>
    public async Task SweepInactiveAsync(CancellationToken cancellationToken = default)
    {
        if (options.InactivityDays <= 0)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var notice = TimeSpan.FromDays(options.InactivityWarningDays);
        var limit = TimeSpan.FromDays(options.InactivityDays);
        foreach (var link in await links.ListActiveByChannelAsync("whatsapp", cancellationToken))
        {
            var idle = now - (link.LastSeenAt ?? link.ConfirmedAt ?? link.CreatedAt);
            // Ends only after the warning had its days, also when the sweep was down for a while.
            if (idle >= limit && link.InactivityWarnedAt <= now - notice)
            {
                await RevokeAsync(link, "system", "not used", cancellationToken);
            }
            else if (idle >= limit - notice && link.InactivityWarnedAt is null
                     && await links.TryUpdateAsync(link with { InactivityWarnedAt = now }, cancellationToken))
            {
                await NotifyAsync(link, ChannelLinkNoticeKind.ExpiringForInactivity, cancellationToken);
            }
        }
    }

    // Null when the link changed under us.
    private async Task<ChannelLinkResult?> HandleOnceAsync(
        InboundChannelMessage message, string? businessScopedUserId, CancellationToken cancellationToken)
    {
        var channel = ChannelSenderLink.NormalizeChannel(message.Channel);
        var link = await links.FindBySenderAsync(
            message.TenantId, channel, message.ChannelAccountId, ChannelSenderLink.NormalizeSender(message.SenderId), cancellationToken);
        var text = message.Text?.Trim() ?? string.Empty;
        var match = ConfirmPattern().Match(text);
        var code = match.Success ? match.Groups[1].Value : null;

        // A right code from a number other than the authorized one: refused in silence, and audited.
        if (code is not null && (link is null || !Matches(link, code)))
        {
            foreach (var other in (await links.ListAsync(message.TenantId, cancellationToken)).Where(item => !item.Revoked
                         && item.Id != link?.Id && item.Channel == channel && item.ChannelAccountId == message.ChannelAccountId
                         && Matches(item, code)))
            {
                await AuditAsync(SecurityAuditAction.ChannelSenderRefused, other, other.UserId,
                    $"code sent from {ChannelSenderLink.Mask(message.SenderId)}");
            }
        }

        if (link is null)
        {
            return new ChannelLinkResult(ChannelLinkOutcome.NotHandled);
        }

        if (string.Equals(text, "PARAR", StringComparison.OrdinalIgnoreCase))
        {
            await RevokeAsync(link, link.UserId, "left by message", cancellationToken);
            return new ChannelLinkResult(ChannelLinkOutcome.Left, options.LeftMessage);
        }

        if (await access.ResolveAsync(link.TenantId, link.UserId, cancellationToken) is null)
        {
            await RevokeAsync(link, "system", "user without access", cancellationToken);
            return new ChannelLinkResult(ChannelLinkOutcome.Ignored);
        }

        var now = _clock.GetUtcNow();
        if (link.State == ChannelSenderLinkState.AwaitingConfirmation && code is not null)
        {
            return await ConfirmAsync(link, code, message.ExternalMessageId, businessScopedUserId, now, cancellationToken);
        }

        if (link.State != ChannelSenderLinkState.Active)
        {
            return new ChannelLinkResult(ChannelLinkOutcome.NotHandled);
        }

        if (code is not null)
        {
            return link.ConfirmingMessageId == message.ExternalMessageId
                ? new ChannelLinkResult(ChannelLinkOutcome.Ignored)
                : new ChannelLinkResult(ChannelLinkOutcome.Refused, options.AlreadyConfirmedMessage);
        }

        // The id can appear or change after the confirmation; it is what names the sender once the phone stops coming.
        var newUserId = businessScopedUserId is not null && businessScopedUserId != link.BusinessScopedUserId;
        if (newUserId || link.LastSeenAt is not { } seen || now - seen >= SeenResolution)
        {
            // A lost write only loses this mark; the next message makes it again.
            await links.TryUpdateAsync(link with
            {
                BusinessScopedUserId = businessScopedUserId ?? link.BusinessScopedUserId,
                LastSeenAt = now,
                InactivityWarnedAt = null
            }, cancellationToken);
        }

        return new ChannelLinkResult(ChannelLinkOutcome.NotHandled);
    }

    private async Task<ChannelLinkResult?> ConfirmAsync(
        ChannelSenderLink link, string code, string messageId, string? businessScopedUserId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (link.CodeHash is null || now >= link.CodeExpiresAt)
        {
            await AuditAsync(SecurityAuditAction.ChannelSenderRefused, link, link.UserId, "code expired or missing");
            return new ChannelLinkResult(ChannelLinkOutcome.Refused, options.ExpiredCodeMessage);
        }

        if (!Matches(link, code))
        {
            var attempts = link.CodeAttempts + 1;
            var spent = attempts >= options.MaxCodeAttempts;
            if (!await links.TryUpdateAsync(link with { CodeAttempts = attempts, CodeHash = spent ? null : link.CodeHash }, cancellationToken))
            {
                return null;
            }

            await AuditAsync(SecurityAuditAction.ChannelSenderRefused, link, link.UserId, spent ? "too many wrong codes" : "wrong code");
            return new ChannelLinkResult(ChannelLinkOutcome.Refused, spent ? options.ExpiredCodeMessage : options.WrongCodeMessage);
        }

        var confirmed = link with
        {
            State = ChannelSenderLinkState.Active,
            CodeHash = null,
            CodeExpiresAt = null,
            CodeAttempts = 0,
            ConfirmedAt = now,
            ConfirmingMessageId = messageId,
            ConsentText = options.ConsentText,
            BusinessScopedUserId = businessScopedUserId,
            LastSeenAt = now
        };
        if (!await links.TryUpdateAsync(confirmed, cancellationToken))
        {
            return null;
        }

        await AuditAsync(SecurityAuditAction.ChannelSenderConfirmed, confirmed, link.UserId, "confirmed with consent");
        return new ChannelLinkResult(ChannelLinkOutcome.Confirmed, options.ConfirmedMessage);
    }

    private async Task<ChannelSenderLink?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken)
        => (await links.ListAsync(tenantId, cancellationToken)).FirstOrDefault(item => item.Id == id);

    private async Task RevokeAsync(ChannelSenderLink link, string by, string cause, CancellationToken cancellationToken)
    {
        if (await links.RevokeAsync(link.TenantId, link.Id, by, _clock.GetUtcNow(), cancellationToken) is { } revoked)
        {
            await AuditAsync(SecurityAuditAction.ChannelSenderRevoked, revoked, by, cause);
        }
    }

    private async Task NotifyAsync(ChannelSenderLink link, ChannelLinkNoticeKind kind, CancellationToken cancellationToken)
    {
        if (notifier is null || await access.ResolveAsync(link.TenantId, link.UserId, cancellationToken) is not { } user)
        {
            return;
        }

        try
        {
            await notifier.SendAsync(
                new ChannelLinkNotification(
                    link.TenantId, link.UserId, user.Email, user.DisplayName, ChannelSenderLink.Mask(link.SenderId), kind),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The link stands; the console shows it to the person anyway.
            logger?.LogWarning(exception, "The {Kind} notice of the channel link {LinkId} was not sent.", kind, link.Id);
        }
    }

    // Not the request token: the change is made, so its trace must be written.
    private async Task AuditAsync(SecurityAuditAction action, ChannelSenderLink link, string by, string cause)
    {
        if (audit is not null)
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), link.TenantId, by, link.Id.ToString(), action,
                    $"Channel {link.Channel}, account {link.ChannelAccountId}, number {ChannelSenderLink.Mask(link.SenderId)}, user {link.UserId}: {cause}.",
                    _clock.GetUtcNow()),
                CancellationToken.None);
        }
    }

    private static string Hash(Guid linkId, string code)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{linkId:N}:{code}")));

    private static bool Matches(ChannelSenderLink link, string code)
        => link.CodeHash is { } expected
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(Hash(link.Id, code)));

    [GeneratedRegex(@"^VINCULAR\s+([0-9]{6})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConfirmPattern();
}

/// <summary>Runs <see cref="ChannelLinkVerificationService.SweepInactiveAsync"/> a few times a day.</summary>
public sealed class ChannelLinkInactivitySweeper(
    ChannelLinkVerificationService links, ILogger<ChannelLinkInactivitySweeper>? logger = null) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await links.SweepInactiveAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogWarning(exception, "Ending unused channel links failed; it is tried again later.");
            }
        }
    }
}
