using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// One-time migration for hosts that stored module secrets before an encryption service was
/// configured. Secret values that are not in the <c>iv.encryptedValue</c> shape are encrypted
/// in place; values that already are encrypted are left untouched.
/// </summary>
public static class ModuleSecretMigration
{
    /// <summary>
    /// Encrypts every plaintext secret value of one tenant and module, and returns how many it changed.
    /// Run it once per tenant and module before removing the plaintext compatibility option.
    /// </summary>
    public static async ValueTask<int> ReencryptPlaintextAsync(
        IModuleConfigStore configStore,
        ISecretEncryptionService encryptionService,
        string tenantId,
        string moduleName,
        string updatedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(encryptionService);

        var changed = 0;
        foreach (var value in await configStore.ListAsync(tenantId, moduleName, cancellationToken))
        {
            if (!value.IsSecret || string.IsNullOrEmpty(value.Value) || IsEncrypted(value.Value))
            {
                continue;
            }

            var (encryptedValue, iv) = encryptionService.Encrypt(value.Value);
            await configStore.UpsertAsync(
                value with { Value = iv + "." + encryptedValue, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = updatedBy },
                cancellationToken);
            changed++;
        }

        return changed;
    }

    private static bool IsEncrypted(string storedValue)
    {
        var separatorIndex = storedValue.IndexOf('.');
        return separatorIndex > 0 && SecretIvFormat.LooksLikeIv(storedValue[..separatorIndex]);
    }
}
