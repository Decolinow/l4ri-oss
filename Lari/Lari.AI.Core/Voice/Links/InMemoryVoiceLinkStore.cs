namespace Lari.AI.Core.Voice.Links;

/// <summary>Voice links kept in memory, for one replica and tests; links end when the process ends.</summary>
public sealed class InMemoryVoiceLinkStore : IVoiceLinkStore
{
    private readonly Lock _gate = new();
    private readonly List<VoiceLinkCode> _codes = [];
    private readonly List<VoiceLink> _links = [];

    /// <inheritdoc />
    public ValueTask<bool> SaveCodeAsync(VoiceLinkCode code, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_codes.Any(value => value.TenantId == code.TenantId && value.CodeHash == code.CodeHash && value.UserId != code.UserId))
            {
                return ValueTask.FromResult(false);
            }

            _codes.RemoveAll(value => value.TenantId == code.TenantId && value.UserId == code.UserId);
            _codes.Add(code);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<VoiceLinkCode?> RedeemCodeAsync(
        string tenantId, string codeHash, int maxAttempts, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            for (var index = 0; index < _codes.Count; index++)
            {
                if (_codes[index].TenantId == tenantId)
                {
                    _codes[index] = _codes[index] with { Attempts = _codes[index].Attempts + 1 };
                }
            }

            var found = _codes.FirstOrDefault(value => value.TenantId == tenantId && value.CodeHash == codeHash
                && value.ExpiresAt > now && value.Attempts <= maxAttempts);
            _codes.RemoveAll(value => value == found
                || (value.TenantId == tenantId && (value.Attempts >= maxAttempts || value.ExpiresAt <= now)));
            return ValueTask.FromResult(found);
        }
    }

    /// <inheritdoc />
    public ValueTask SaveLinkAsync(VoiceLink link, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _links.RemoveAll(value => value.TenantId == link.TenantId && value.PersonKey == link.PersonKey);
            _links.Add(link);
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<VoiceLink?> FindAsync(string tenantId, string personKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_links.FirstOrDefault(value => value.TenantId == tenantId && value.PersonKey == personKey));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<VoiceLink>> ListAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<VoiceLink>>(
                _links.Where(value => value.TenantId == tenantId && value.UserId == userId).ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(
                _links.RemoveAll(value => value.Id == id && value.TenantId == tenantId && value.UserId == userId) > 0);
        }
    }
}
