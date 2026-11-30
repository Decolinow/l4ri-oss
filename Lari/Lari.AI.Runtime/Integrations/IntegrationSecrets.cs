using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;

namespace Lari.AI.Runtime.Integrations;

/// <summary>How a secret was obtained for a migrated credential.</summary>
public enum IntegrationSecretOutcome
{
    /// <summary>A new secret was stored under the requested key.</summary>
    Created,

    /// <summary>A secret with the requested key already held the same value and was reused.</summary>
    Reused,

    /// <summary>The requested key was taken by a different value, which was left untouched; a suffixed key was used.</summary>
    Suffixed
}

/// <summary>
/// Reads and writes the tenant secrets that API tool authentication and MCP environment references point to. Values leave this
/// type only through <see cref="ResolveAsync"/>, which callers use at the moment a request or process is built.
/// </summary>
public sealed class IntegrationSecrets
{
    private readonly ISecretStore? _store;
    private readonly ISecretEncryptionService? _encryption;

    /// <summary>
    /// Creates the accessor; it is available only when both the store and the encryption service are given.
    /// </summary>
    public IntegrationSecrets(ISecretStore? store = null, ISecretEncryptionService? encryption = null)
    {
        _store = store;
        _encryption = encryption;
    }

    /// <summary>Whether secrets can be stored and read.</summary>
    public bool IsAvailable => _store is not null && _encryption is not null;

    /// <summary>Whether the tenant has a secret with the key.</summary>
    public async ValueTask<bool> ExistsAsync(string tenantId, string key, CancellationToken cancellationToken = default)
        => _store is not null && await _store.GetAsync(tenantId, key, cancellationToken) is not null;

    /// <summary>Returns the secret value for the tenant. The message of the exception names the key, never a value.</summary>
    public async ValueTask<string> ResolveAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException(
                $"The secret '{key}' cannot be resolved because no secret store is configured.");
        }

        var record = await _store!.GetAsync(tenantId, key, cancellationToken)
            ?? throw new InvalidOperationException(
                $"The secret '{key}' referenced by this integration does not exist for the tenant.");
        try
        {
            return _encryption!.Decrypt(record.EncryptedValue, record.Iv);
        }
        catch (Exception)
        {
            // The inner exception is dropped on purpose: it must not carry cipher text.
            throw new InvalidOperationException($"The secret '{key}' could not be decrypted.");
        }
    }

    /// <summary>
    /// Reads the tokens of an OAuth connection (the JSON document under a reserved key). The message of the exception names the
    /// key only, never a value.
    /// </summary>
    public async ValueTask<Mcp.OAuth.McpOAuthTokenSet> ResolveOAuthAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        var text = await ResolveAsync(tenantId, key, cancellationToken).ConfigureAwait(false);
        return Mcp.OAuth.McpOAuthTokenSet.TryParse(text)
            ?? throw new InvalidOperationException($"The secret '{key}' is not a valid OAuth token document.");
    }

    /// <summary>Stores (or replaces) the tokens of an OAuth connection as one sealed secret.</summary>
    public ValueTask StoreOAuthAsync(string tenantId, string key, Mcp.OAuth.McpOAuthTokenSet tokens, CancellationToken cancellationToken = default)
        => StoreAsync(tenantId, key, tokens.ToJson(), cancellationToken);

    /// <summary>Stores a secret, replacing a secret with the same key. For host-managed (reserved) keys only; a user secret goes through the Secrets API.</summary>
    public async ValueTask StoreAsync(string tenantId, string key, string value, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("No secret store is configured.");
        }

        var existing = await _store!.GetAsync(tenantId, key, cancellationToken).ConfigureAwait(false);
        var (cipher, iv) = _encryption!.Encrypt(value);
        var now = DateTimeOffset.UtcNow;
        await _store.UpsertAsync(new SecretRecord(tenantId, key, cipher, iv, existing?.CreatedAt ?? now, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a secret. Returns false when there was none (or no store).</summary>
    public async ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default)
        => _store is not null && await _store.DeleteAsync(tenantId, key, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Stores <paramref name="value"/> under <paramref name="baseKey"/> without ever overwriting a secret: an existing secret
    /// with the same value is reused, one with another value is kept and a suffixed key (<c>-2</c>, <c>-3</c>, ...) is used.
    /// </summary>
    public async ValueTask<(string Key, IntegrationSecretOutcome Outcome)> StoreWithoutOverwriteAsync(
        string tenantId,
        string baseKey,
        string value,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("No secret store is configured.");
        }

        for (var attempt = 1; attempt < 1000; attempt++)
        {
            var key = attempt == 1 ? baseKey : $"{baseKey}-{attempt}";
            var existing = await _store!.GetAsync(tenantId, key, cancellationToken);
            if (existing is null)
            {
                var (cipher, iv) = _encryption!.Encrypt(value);
                var now = DateTimeOffset.UtcNow;
                await _store.UpsertAsync(new SecretRecord(tenantId, key, cipher, iv, now, now), cancellationToken);
                return (key, attempt == 1 ? IntegrationSecretOutcome.Created : IntegrationSecretOutcome.Suffixed);
            }

            string? current;
            try
            {
                current = _encryption!.Decrypt(existing.EncryptedValue, existing.Iv);
            }
            catch (Exception)
            {
                current = null;
            }

            if (string.Equals(current, value, StringComparison.Ordinal))
            {
                return (key, attempt == 1 ? IntegrationSecretOutcome.Reused : IntegrationSecretOutcome.Suffixed);
            }
        }

        throw new InvalidOperationException($"No free secret key was found for '{baseKey}'.");
    }
}
