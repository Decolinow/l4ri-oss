using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Core.Voice.Links;

/// <summary>A new code and when it stops working. The code is shown once.</summary>
public sealed record IssuedVoiceLinkCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>Links a voice to the user who asked for a code on screen and then said it.</summary>
public sealed class VoiceLinkService(IVoiceLinkStore store, ISecurityAuditStore? audit = null, TimeProvider? timeProvider = null)
{
    /// <summary>Tries after which a pending code is dropped.</summary>
    public const int MaxCodeAttempts = 5;

    /// <summary>How long a code works.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>A new six-digit code for the user; the earlier one stops working.</summary>
    public async ValueTask<IssuedVoiceLinkCode> IssueCodeAsync(
        string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var expiresAt = _clock.GetUtcNow() + CodeLifetime;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            if (await store.SaveCodeAsync(new VoiceLinkCode(tenantId, userId, Hash(tenantId, code), expiresAt, 0), cancellationToken))
            {
                return new(code, expiresAt);
            }
        }

        throw new InvalidOperationException("No code could be created. Try again.");
    }

    /// <summary>Links the voice to the user of the code; null when the code is wrong, expired or out of tries.</summary>
    public async ValueTask<VoiceLink?> RedeemAsync(
        string tenantId, string personId, string code, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personId);
        var now = _clock.GetUtcNow();
        if (await store.RedeemCodeAsync(tenantId, Hash(tenantId, code), MaxCodeAttempts, now, cancellationToken) is not { } pending)
        {
            return null;
        }

        var link = new VoiceLink(Guid.CreateVersion7(), tenantId, pending.UserId, Hash(tenantId, personId), now);
        await store.SaveLinkAsync(link, cancellationToken);
        await AuditAsync(tenantId, link.UserId, link.Id, SecurityAuditAction.AlexaVoiceLinked, "A voice was linked with a code.", cancellationToken);
        return link;
    }

    /// <summary>The link of the voice, or null.</summary>
    public ValueTask<VoiceLink?> FindAsync(string tenantId, string personId, CancellationToken cancellationToken = default)
        => store.FindAsync(tenantId, Hash(tenantId, personId), cancellationToken);

    /// <summary>The voices linked to the user.</summary>
    public ValueTask<IReadOnlyList<VoiceLink>> ListAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => store.ListAsync(tenantId, userId, cancellationToken);

    /// <summary>Unlinks a voice of the user, effective at once.</summary>
    public async ValueTask<bool> UnlinkAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default)
    {
        if (!await store.DeleteAsync(tenantId, userId, id, cancellationToken))
        {
            return false;
        }

        await AuditAsync(tenantId, userId, id, SecurityAuditAction.AlexaVoiceUnlinked, "A voice was unlinked.", cancellationToken);
        return true;
    }

    private async ValueTask AuditAsync(
        string tenantId, string userId, Guid linkId, SecurityAuditAction action, string detail, CancellationToken cancellationToken)
    {
        if (audit is not null)
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), tenantId, userId, linkId.ToString(), action, detail, _clock.GetUtcNow()),
                cancellationToken);
        }
    }

    private static string Hash(string tenantId, string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}\n{value}")));
}
