using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>How a sole approver's code was judged.</summary>
public enum SoleApproverCheck
{
    /// <summary>The code is right and this person is the only one who could approve.</summary>
    Accepted,
    /// <summary>Someone else could approve, the tenant requires a second person, or no authenticator is enrolled.</summary>
    NotAllowed,
    /// <summary>The code does not match, or was already used.</summary>
    WrongCode,
    /// <summary>Too many wrong codes; nothing is accepted for a while.</summary>
    Locked
}

/// <summary>
/// Lets the person who asked for a privileged call approve it when nobody else in the tenant could, with a code from their
/// authenticator typed at that moment. Everything it cannot establish counts against the approval.
/// </summary>
public sealed class SoleApproverStepUp(
    IUserAccessStore users,
    IEffectiveAccessResolver access,
    ISecretEncryptionService encryption,
    ILoginAttemptStore attempts,
    ToolApprovalOptions options,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null)
{
    private const int TriesPerUser = 5;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The verifier over the host's services, or null when the host lacks one of them.</summary>
    public static SoleApproverStepUp? TryCreate(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService(typeof(IUserAccessStore)) is IUserAccessStore users
            && services.GetService(typeof(IEffectiveAccessResolver)) is IEffectiveAccessResolver access
            && services.GetService(typeof(ISecretEncryptionService)) is ISecretEncryptionService encryption
            && services.GetService(typeof(ILoginAttemptStore)) is ILoginAttemptStore attempts
            && services.GetService(typeof(ToolApprovalOptions)) is ToolApprovalOptions options
                ? new SoleApproverStepUp(
                    users, access, encryption, attempts, options,
                    services.GetService(typeof(ISecurityAuditStore)) as ISecurityAuditStore,
                    services.GetService(typeof(TimeProvider)) as TimeProvider)
                : null;
    }

    /// <summary>
    /// Whether <paramref name="userId"/> is the only active person of the tenant who may approve privileged calls, has an
    /// authenticator, and the tenant does not require a second person.
    /// </summary>
    public async ValueTask<bool> IsSoleApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || options.RequiresSecondPerson(tenantId)) return false;
        var account = await users.GetByIdAsync(tenantId, userId, cancellationToken);
        if (account is not { Profile.IsActive: true, MfaSecret: not null }) return false;
        if (!await HoldsPrivilegedAsync(tenantId, userId, cancellationToken)) return false;

        // A backup who can act is another possible approver.
        if (options.BackupApproverOf(tenantId) is { } backup
            && !string.Equals(backup, userId, StringComparison.OrdinalIgnoreCase)
            && await IsEnrolledAsync(tenantId, backup, cancellationToken))
        {
            return false;
        }

        return !await AnyOtherHolderAsync(tenantId, userId, null, cancellationToken);
    }

    /// <summary>The same for a background action of the person's own: a backup approver decides those too.</summary>
    public ValueTask<bool> IsSoleBackgroundApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => IsSoleApproverAsync(tenantId, userId, cancellationToken);

    /// <summary>
    /// Whether <paramref name="backupUserId"/> may decide, as the tenant's backup approver, a privileged call that
    /// <paramref name="requesterUserId"/> asked for: the configured person, active and with an authenticator, never the requester,
    /// and only when the requester holds the privileged permission and nobody else does.
    /// </summary>
    public async ValueTask<bool> IsBackupApproverForAsync(
        string tenantId, string backupUserId, string requesterUserId, CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(requesterUserId)
            && string.Equals(options.BackupApproverOf(tenantId), backupUserId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(backupUserId, requesterUserId, StringComparison.OrdinalIgnoreCase)
            && await IsEnrolledAsync(tenantId, backupUserId, cancellationToken)
            && await HoldsPrivilegedAsync(tenantId, requesterUserId, cancellationToken)
            && !await AnyOtherHolderAsync(tenantId, requesterUserId, backupUserId, cancellationToken);

    /// <summary>Judges the code of a backup approver, under the same single use and lockout as the sole approver's.</summary>
    public async ValueTask<SoleApproverCheck> VerifyBackupAsync(
        string tenantId, string backupUserId, string requesterUserId, string code, string toolCallId,
        CancellationToken cancellationToken = default)
        => await IsBackupApproverForAsync(tenantId, backupUserId, requesterUserId, cancellationToken)
            ? await CheckCodeAsync(
                tenantId, backupUserId, code, toolCallId,
                "A wrong authenticator code was typed by the backup approver of a privileged tool call.", cancellationToken)
            : SoleApproverCheck.NotAllowed;

    private async ValueTask<bool> IsEnrolledAsync(string tenantId, string userId, CancellationToken cancellationToken)
        => await users.GetByIdAsync(tenantId, userId, cancellationToken) is { Profile.IsActive: true, MfaSecret: not null };

    private async ValueTask<bool> HoldsPrivilegedAsync(string tenantId, string userId, CancellationToken cancellationToken)
        => await access.ResolveAsync(tenantId, userId, cancellationToken) is { } held
            && held.Holds(LariPermissions.ToolsPrivileged);

    private async ValueTask<bool> AnyOtherHolderAsync(
        string tenantId, string userId, string? alsoIgnored, CancellationToken cancellationToken)
    {
        foreach (var profile in await users.ListProfilesAsync(tenantId, cancellationToken))
        {
            if (!profile.IsActive || string.Equals(profile.UserId, userId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(profile.UserId, alsoIgnored, StringComparison.OrdinalIgnoreCase)) continue;
            if (await HoldsPrivilegedAsync(tenantId, profile.UserId, cancellationToken)) return true;
        }

        return false;
    }

    /// <summary>
    /// Approves the requester's own privileged background action under the same conditions as an inline call: the only possible
    /// approver, a fresh code and a reason. The caller must have checked that this is a person at the screen with the privileged
    /// permission. A null check means the code was taken and <c>Result</c> is the service's answer.
    /// </summary>
    public async ValueTask<(SoleApproverCheck Check, BackgroundActionDecisionResult? Result)> ApproveBackgroundAsync(
        IBackgroundActionService actions, BackgroundAction action, string userId, string code, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(action);
        if (action.Status != BackgroundActionStatus.PendingApproval
            || !string.Equals(userId, action.UserId, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3)
        {
            return (SoleApproverCheck.NotAllowed, null);
        }

        var check = await VerifyAsync(action.TenantId, userId, code, action.Id, cancellationToken);
        if (check != SoleApproverCheck.Accepted) return (check, null);

        using var pass = SoleApproverGrant.For(new AgentRunId(action.RunId), action.Id, userId, reason.Trim());
        var result = await actions.ApproveAsync(action.TenantId, action.Id, userId, cancellationToken);
        if (result.Outcome == BackgroundActionDecisionOutcome.Ok)
        {
            await ToolDecisionAudit.RecordAsync(
                audit, SecurityAuditAction.ToolApprovalGranted, action.TenantId, userId, action.RunId, action.Id, cancellationToken,
                reason.Trim(), action.ToolName, ToolRisk.Privileged, "own request, sole approver, authenticator code");
        }

        return (check, result);
    }

    /// <summary>
    /// Approves another person's privileged background action as the tenant's backup approver: the conditions of
    /// <see cref="IsBackupApproverForAsync"/>, a fresh code and a reason. The caller must have checked that this is a person at the
    /// screen and that the action is privileged. A null <c>Result</c> means nothing was decided.
    /// </summary>
    public async ValueTask<(SoleApproverCheck Check, BackgroundActionDecisionResult? Result)> ApproveBackgroundAsBackupAsync(
        IBackgroundActionService actions, BackgroundAction action, string backupUserId, string code, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(action);
        if (action.Status != BackgroundActionStatus.PendingApproval || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3)
        {
            return (SoleApproverCheck.NotAllowed, null);
        }

        var check = await VerifyBackupAsync(action.TenantId, backupUserId, action.UserId, code, action.Id, cancellationToken);
        if (check != SoleApproverCheck.Accepted) return (check, null);

        // The pass carries the reason onto the action's own record.
        using var pass = SoleApproverGrant.For(new AgentRunId(action.RunId), action.Id, backupUserId, reason.Trim());
        var result = await actions.ApproveAsync(action.TenantId, action.Id, backupUserId, cancellationToken);
        if (result.Outcome == BackgroundActionDecisionOutcome.Ok)
        {
            await ToolDecisionAudit.RecordAsync(
                audit, SecurityAuditAction.ToolApprovalGranted, action.TenantId, backupUserId, action.RunId, action.Id, cancellationToken,
                reason.Trim(), action.ToolName, ToolRisk.Privileged, "backup approver, authenticator code");
        }

        return (check, result);
    }

    /// <summary>Denies another person's background action as the backup approver: a reason, no code.</summary>
    public async ValueTask<BackgroundActionDecisionResult?> RejectBackgroundAsBackupAsync(
        IBackgroundActionService actions, BackgroundAction action, string backupUserId, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(action);
        if (string.IsNullOrWhiteSpace(reason)
            || !await IsBackupApproverForAsync(action.TenantId, backupUserId, action.UserId, cancellationToken))
        {
            return null;
        }

        var result = await actions.RejectAsync(action.TenantId, action.Id, backupUserId, reason.Trim(), cancellationToken);
        if (result.Outcome == BackgroundActionDecisionOutcome.Ok)
        {
            await ToolDecisionAudit.RecordAsync(
                audit, SecurityAuditAction.ToolApprovalRejected, action.TenantId, backupUserId, action.RunId, action.Id, cancellationToken,
                reason.Trim(), action.ToolName, ToolRisk.Privileged, "backup approver");
        }

        return result;
    }

    /// <summary>Judges <paramref name="code"/>. A right code works once; wrong ones lock the user out for a while.</summary>
    public async ValueTask<SoleApproverCheck> VerifyAsync(
        string tenantId, string userId, string code, string toolCallId, CancellationToken cancellationToken = default)
    {
        if (!await IsSoleApproverAsync(tenantId, userId, cancellationToken)) return SoleApproverCheck.NotAllowed;
        return await CheckCodeAsync(
            tenantId, userId, code, toolCallId,
            "A wrong authenticator code was typed to approve the person's own privileged tool call.", cancellationToken);
    }

    private async ValueTask<SoleApproverCheck> CheckCodeAsync(
        string tenantId, string userId, string code, string toolCallId, string wrongCodeDetail, CancellationToken cancellationToken)
    {
        var tenant = tenantId.Trim().ToLowerInvariant();
        var key = $"sole-approver-totp:{tenant}:{userId}";
        if (await attempts.GetAsync(key, cancellationToken) is { LockedUntil: { } locked } && locked > _clock.GetUtcNow())
        {
            return SoleApproverCheck.Locked;
        }

        // The try is counted before the code is read, so parallel guesses cannot all slip under the limit.
        var counted = await attempts.IncrementAsync(key, TriesPerUser, Lockout, cancellationToken);
        if (counted.AlreadyLocked) return SoleApproverCheck.Locked;

        var account = await users.GetByIdAsync(tenantId, userId, cancellationToken);
        if (account?.MfaSecret is { } encrypted
            && encryption.Decrypt(encrypted.CipherText, encrypted.Iv) is var secret
            && Totp.MatchStep(secret, code, _clock.GetUtcNow()) is { } step
            && !(await attempts.IncrementAsync(Totp.UsedStepKey(tenant, userId, secret, step), 1, Totp.UsedStepLifetime, cancellationToken)).AlreadyLocked)
        {
            await attempts.ResetAsync(key, cancellationToken);
            return SoleApproverCheck.Accepted;
        }

        if (audit is not null)
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), tenantId, userId, ToolDecisionAudit.SafeId(toolCallId), SecurityAuditAction.MfaChallengeFailed,
                    wrongCodeDetail, _clock.GetUtcNow()),
                cancellationToken);
        }

        return counted.State.LockedUntil is not null ? SoleApproverCheck.Locked : SoleApproverCheck.WrongCode;
    }
}

/// <summary>
/// The pass a verified sole approver gets for one call, visible only to the decision being taken. Only the decision path
/// can create it.
/// </summary>
internal static class SoleApproverGrant
{
    private static readonly AsyncLocal<(AgentRunId Run, string Call, string User, string? Reason)?> Current = new();

    public static IDisposable For(AgentRunId runId, string toolCallId, string userId, string? reason = null)
    {
        Current.Value = (runId, toolCallId, userId, reason);
        return new Release();
    }

    public static bool Covers(AgentRunId runId, string toolCallId, string? userId)
        => Current.Value is { } grant
            && grant.Run == runId
            && string.Equals(grant.Call, toolCallId, StringComparison.Ordinal)
            && string.Equals(grant.User, userId, StringComparison.OrdinalIgnoreCase);

    /// <summary>The reason given with the pass in force.</summary>
    public static string? Reason => Current.Value?.Reason;

    private sealed class Release : IDisposable
    {
        public void Dispose() => Current.Value = null;
    }
}
