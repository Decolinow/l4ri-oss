using System.Security.Cryptography;
using System.Text;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Ports;

namespace Lari.AI.Channels.Application;

/// <summary>Whether a prompt waits for an authenticator code.</summary>
public enum ChannelStepUpState
{
    /// <summary>No code was asked for.</summary>
    None,
    /// <summary>A code was asked for and is still accepted.</summary>
    Waiting,
    /// <summary>A code was asked for and its time ended.</summary>
    Expired
}

/// <summary>What a code did.</summary>
public enum ChannelStepUpResult
{
    /// <summary>The code is right and was not used before.</summary>
    Accepted,
    /// <summary>Wrong, or already used.</summary>
    Wrong,
    /// <summary>Too many wrong codes.</summary>
    Exhausted,
    /// <summary>The time to send the code ended.</summary>
    Expired,
    /// <summary>A redelivery of a message already counted.</summary>
    Duplicate
}

/// <summary>
/// The second proof of a medium-risk approval: a code of the approver's authenticator, within two minutes, with three tries, and
/// each 30-second code accepted once. Its counters live in the login attempt store, so replicas share them. Without the user,
/// encryption and attempt stores nobody can step up.
/// </summary>
public sealed class ChannelStepUpVerifier(
    IUserAccessStore? users = null,
    ISecretEncryptionService? encryption = null,
    ILoginAttemptStore? attempts = null,
    TimeProvider? clock = null) : IChannelStepUpAvailability
{
    private const int TriesPerPrompt = 3;
    // Over every prompt of a user, so a new prompt does not buy new guesses.
    private const int TriesPerUser = 10;
    private static readonly TimeSpan CodeWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The six digits of a typed message ("123456" or "123 456"), or null when it is not a code.</summary>
    public static string? ReadCode(InboundChannelMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.IsFromVoice || message.Type != ChannelMessageType.Text || message.Attachments.Count > 0)
        {
            return null;
        }

        var text = (message.Text ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return text.Length == 6 && text.All(char.IsAsciiDigit) ? text : null;
    }

    /// <summary>Whether the user has an authenticator that can be checked.</summary>
    public async ValueTask<bool> CanStepUpAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => attempts is not null && await SecretOwnerAsync(tenantId, userId, cancellationToken) is not null;

    /// <summary>Starts the time to send the code for <paramref name="prompt"/>.</summary>
    public async ValueTask BeginAsync(ChannelApprovalPrompt prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (attempts is not null)
        {
            await attempts.SetAsync(PendingKey(prompt), new LoginAttemptState(0, _clock.GetUtcNow() + CodeWindow), cancellationToken);
        }
    }

    /// <summary>Whether <paramref name="prompt"/> waits for a code.</summary>
    public async ValueTask<ChannelStepUpState> GetStateAsync(ChannelApprovalPrompt prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (attempts is null || await attempts.GetAsync(PendingKey(prompt), cancellationToken) is not { LockedUntil: { } until })
        {
            return ChannelStepUpState.None;
        }

        return until > _clock.GetUtcNow() ? ChannelStepUpState.Waiting : ChannelStepUpState.Expired;
    }

    /// <summary>Checks <paramref name="code"/> of <paramref name="userId"/> for <paramref name="prompt"/>.</summary>
    public async ValueTask<ChannelStepUpResult> VerifyAsync(
        ChannelApprovalPrompt prompt, string userId, string code, string inboundMessageId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (attempts is null || await GetStateAsync(prompt, cancellationToken) != ChannelStepUpState.Waiting)
        {
            return ChannelStepUpResult.Expired;
        }

        var message = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inboundMessageId)));
        if ((await attempts.IncrementAsync($"channel-totp-message:{prompt.Id:N}:{message}", 1, Lockout, cancellationToken)).AlreadyLocked)
        {
            return ChannelStepUpResult.Duplicate;
        }

        var tenant = Tenant(prompt.TenantId);
        var userKey = $"channel-totp-user:{tenant}:{userId}";
        if (await attempts.GetAsync(userKey, cancellationToken) is { LockedUntil: { } locked } && locked > _clock.GetUtcNow())
        {
            return ChannelStepUpResult.Exhausted;
        }

        if (await SecretOwnerAsync(prompt.TenantId, userId, cancellationToken) is { MfaSecret: { } encrypted }
            && encryption!.Decrypt(encrypted.CipherText, encrypted.Iv) is var secret
            && Totp.MatchStep(secret, code, _clock.GetUtcNow()) is { } step
            && !(await attempts.IncrementAsync(Totp.UsedStepKey(tenant, userId, secret, step), 1, Totp.UsedStepLifetime, cancellationToken)).AlreadyLocked)
        {
            await attempts.ResetAsync(userKey, cancellationToken);
            await attempts.ResetAsync(PendingKey(prompt), cancellationToken);
            return ChannelStepUpResult.Accepted;
        }

        var ofPrompt = await attempts.IncrementAsync($"channel-totp:{prompt.Id:N}", TriesPerPrompt, Lockout, cancellationToken);
        var ofUser = await attempts.IncrementAsync(userKey, TriesPerUser, Lockout, cancellationToken);
        return ofPrompt.AlreadyLocked || ofPrompt.State.LockedUntil is not null || ofUser.State.LockedUntil is not null
            ? ChannelStepUpResult.Exhausted
            : ChannelStepUpResult.Wrong;
    }

    private async ValueTask<UserAccessAccount?> SecretOwnerAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        if (users is null || encryption is null)
        {
            return null;
        }

        var account = await users.GetByIdAsync(Tenant(tenantId), userId, cancellationToken);
        return account is { MfaEnabled: true, MfaSecret: not null, Profile.IsActive: true } ? account : null;
    }

    private static string PendingKey(ChannelApprovalPrompt prompt) => $"channel-totp-pending:{prompt.Id:N}";

    private static string Tenant(string tenantId) => tenantId.Trim().ToLowerInvariant();
}
