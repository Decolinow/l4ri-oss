using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Modules.Application;

namespace Lari.AI.Runtime.Secrets.Recryption;

// Every source reads through the port of its store and writes a value back only when it is still what was read (a re-read, or the
// version of the record), so a re-encryption never overwrites a change made at the same time; the value is then taken by a later pass.

/// <summary>The tenant secret store: provider keys, integration credentials and the OAuth tokens of MCP servers.</summary>
public sealed class SecretStoreRecryptionSource(ISecretStore store) : ISecretRecryptionSource
{
    /// <inheritdoc />
    public string Name => "secrets";

    /// <inheritdoc />
    public async ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken)
    {
        foreach (var tenantId in pass.TenantIds)
        {
            foreach (var record in await store.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                if (pass.Process(record.EncryptedValue, record.Iv) is not { } next)
                {
                    continue;
                }

                var current = await store.GetAsync(tenantId, record.Key, cancellationToken).ConfigureAwait(false);
                var unchanged = current is not null && current.EncryptedValue == record.EncryptedValue && current.Iv == record.Iv;
                if (unchanged)
                {
                    await store.UpsertAsync(current! with { EncryptedValue = next.CipherText, Iv = next.Iv }, cancellationToken).ConfigureAwait(false);
                }

                pass.Wrote(unchanged);
            }
        }
    }
}

/// <summary>The secret parameters of modules (stored as <c>{iv}.{cipher}</c>); a value that is not in that shape (plain text) is left to the module secret migration.</summary>
public sealed class ModuleConfigRecryptionSource(IModuleConfigStore store, IModuleRegistry registry) : ISecretRecryptionSource
{
    /// <inheritdoc />
    public string Name => "module-secrets";

    /// <inheritdoc />
    public async ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken)
    {
        foreach (var tenantId in pass.TenantIds)
        {
            foreach (var module in registry.ListRegistered())
            {
                foreach (var value in await store.ListAsync(tenantId, module.Name, cancellationToken).ConfigureAwait(false))
                {
                    if (!value.IsSecret || !TrySplit(value.Value, out var iv, out var cipher))
                    {
                        continue;
                    }

                    if (pass.Process(cipher, iv) is not { } next)
                    {
                        continue;
                    }

                    var current = await store.GetAsync(tenantId, value.ModuleName, value.ParameterName, cancellationToken).ConfigureAwait(false);
                    var unchanged = current is not null && current.Value == value.Value;
                    if (unchanged)
                    {
                        await store.UpsertAsync(current! with { Value = next.Iv + "." + next.CipherText }, cancellationToken).ConfigureAwait(false);
                    }

                    pass.Wrote(unchanged);
                }
            }
        }
    }

    private static bool TrySplit(string stored, out string iv, out string cipher)
    {
        iv = cipher = string.Empty;
        var separator = stored.IndexOf('.', StringComparison.Ordinal);
        if (separator <= 0 || !SecretIvFormat.LooksLikeIv(stored[..separator]))
        {
            return false;
        }

        iv = stored[..separator];
        cipher = stored[(separator + 1)..];
        return true;
    }
}

/// <summary>The MFA secrets (active and pending) of the user accounts.</summary>
public sealed class MfaRecryptionSource(IUserAccessStore users) : ISecretRecryptionSource
{
    /// <inheritdoc />
    public string Name => "mfa";

    /// <inheritdoc />
    public async ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken)
    {
        foreach (var tenantId in pass.TenantIds)
        {
            foreach (var profile in await users.ListProfilesAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                var account = await users.GetByIdAsync(tenantId, profile.UserId, cancellationToken).ConfigureAwait(false);
                if (account is null || (account.MfaSecret is null && account.PendingMfaSecret is null))
                {
                    continue;
                }

                var active = account.MfaSecret is { } mfa ? pass.Process(mfa.CipherText, mfa.Iv) : null;
                var pending = account.PendingMfaSecret is { } wait ? pass.Process(wait.CipherText, wait.Iv) : null;
                if (active is null && pending is null)
                {
                    continue;
                }

                var current = await users.GetByIdAsync(tenantId, profile.UserId, cancellationToken).ConfigureAwait(false);
                var unchanged = current is not null && current.MfaSecret == account.MfaSecret && current.PendingMfaSecret == account.PendingMfaSecret;
                if (unchanged)
                {
                    await users.UpsertAsync(
                        current! with
                        {
                            MfaSecret = active is { } a ? new EncryptedValue(a.CipherText, a.Iv) : current.MfaSecret,
                            PendingMfaSecret = pending is { } p ? new EncryptedValue(p.CipherText, p.Iv) : current.PendingMfaSecret
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                for (var written = (active is null ? 0 : 1) + (pending is null ? 0 : 1); written > 0; written--)
                {
                    pass.Wrote(unchanged);
                }
            }
        }
    }
}

/// <summary>The signing secrets of outbound webhooks.</summary>
public sealed class WebhookRecryptionSource(IWebhookStore store) : ISecretRecryptionSource
{
    /// <inheritdoc />
    public string Name => "webhooks";

    /// <inheritdoc />
    public async ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken)
    {
        foreach (var tenantId in pass.TenantIds)
        {
            foreach (var subscription in await store.ListSubscriptionsAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                if (pass.Process(subscription.EncryptedSecret, subscription.SecretIv) is not { } next)
                {
                    continue;
                }

                var current = await store.GetSubscriptionAsync(tenantId, subscription.Id, cancellationToken).ConfigureAwait(false);
                var unchanged = current is not null && current.EncryptedSecret == subscription.EncryptedSecret && current.SecretIv == subscription.SecretIv;
                if (unchanged)
                {
                    await store.UpsertSubscriptionAsync(current! with { EncryptedSecret = next.CipherText, SecretIv = next.Iv }, cancellationToken).ConfigureAwait(false);
                }

                pass.Wrote(unchanged);
            }
        }
    }
}

/// <summary>The encrypted arguments of background actions that have not ended (they are dropped when the action ends).</summary>
public sealed class BackgroundActionRecryptionSource(IBackgroundActionStore store) : ISecretRecryptionSource
{
    private const int PageSize = BackgroundActionQuery.MaxLimit;

    private static readonly BackgroundActionStatus[] OpenStatuses =
        [BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Approved, BackgroundActionStatus.Running];

    /// <inheritdoc />
    public string Name => "background-actions";

    /// <inheritdoc />
    public async ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken)
    {
        foreach (var tenantId in pass.TenantIds)
        {
            string? cursor = null;
            while (true)
            {
                var page = await store.ListAsync(
                    new BackgroundActionQuery(tenantId) { Statuses = OpenStatuses, Limit = PageSize, Cursor = cursor }, cancellationToken).ConfigureAwait(false);
                foreach (var action in page)
                {
                    if (action.ProtectedArguments is null || action.ArgumentsIv is null || pass.Process(action.ProtectedArguments, action.ArgumentsIv) is not { } next)
                    {
                        continue;
                    }

                    var stored = await store.TryUpdateAsync(
                        action with { ProtectedArguments = next.CipherText, ArgumentsIv = next.Iv }, action.Version, cancellationToken).ConfigureAwait(false);
                    pass.Wrote(stored is not null);
                }

                var nextCursor = page.Count < PageSize ? null : BackgroundActionCursor.Encode(page[^1]);
                if (nextCursor is null || nextCursor == cursor)
                {
                    break;
                }

                cursor = nextCursor;
            }
        }
    }
}

/// <summary>The encrypted provider data of generation jobs that are still pending (it is dropped when the job closes or expires).</summary>
public sealed class GenerationJobRecryptionSource(IGenerationJobLedger ledger) : ISecretRecryptionSource
{
    private const int Limit = 1000;

    /// <inheritdoc />
    public string Name => "generation-jobs";

    /// <inheritdoc />
    public async ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken)
    {
        // The ledger lists the oldest pending jobs first and cannot page, so a tenant with more pending jobs than the limit is reported as incomplete.
        var horizon = pass.Time.GetUtcNow().AddDays(1);
        foreach (var tenantId in pass.TenantIds)
        {
            var jobs = await ledger.ListPendingAsync(tenantId, horizon, Limit, cancellationToken).ConfigureAwait(false);
            if (jobs.Count >= Limit)
            {
                pass.Tally.Incomplete = true;
            }

            foreach (var job in jobs)
            {
                if (job.ProtectedProviderData is null || job.ProviderDataIv is null || pass.Process(job.ProtectedProviderData, job.ProviderDataIv) is not { } next)
                {
                    continue;
                }

                pass.Wrote(await ledger.ReplaceProviderDataAsync(
                    job.TenantId, job.ProviderName, job.ProviderRequestId, job.ProtectedProviderData, next.CipherText, next.Iv, cancellationToken).ConfigureAwait(false));
            }
        }
    }
}
