using System.Collections.Concurrent;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>Process-local <see cref="IWhatsAppSpendStore"/> for a host without a database; lost on restart.</summary>
public sealed class InMemoryWhatsAppSpendStore : IWhatsAppSpendStore
{
    private readonly ConcurrentDictionary<Guid, WhatsAppSpendCharge> _charges = new();
    private readonly ConcurrentDictionary<(string, string, bool), bool> _warned = new();

    private readonly Lock _reserving = new();

    /// <inheritdoc/>
    public ValueTask<WhatsAppSpendReservation> ReserveAsync(
        WhatsAppSpendRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var charge = request.Charge;
        lock (_reserving)
        {
            _charges.TryRemove(charge.EntryId, out _);
            var reservation = request.Decide(_charges.Values
                .Where(c => c.TenantId == charge.TenantId && c.Month == charge.Month && c.Simulated == charge.Simulated)
                .ToArray());
            if (reservation.Charge is { } reserved)
            {
                _charges[reserved.EntryId] = reserved;
            }

            return ValueTask.FromResult(reservation);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<WhatsAppSpendCharge>> ListAsync(
        string tenantId, string month, bool simulated, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<WhatsAppSpendCharge>>(_charges.Values
            .Where(c => c.TenantId == tenantId && c.Month == month && c.Simulated == simulated)
            .ToArray());

    /// <inheritdoc/>
    public ValueTask<WhatsAppSpendCharge?> FindByProviderMessageIdAsync(
        string providerMessageId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_charges.Values.FirstOrDefault(
            c => string.Equals(c.ProviderMessageId, providerMessageId, StringComparison.Ordinal)));

    /// <inheritdoc/>
    public ValueTask<WhatsAppSpendCharge?> GetAsync(Guid entryId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_charges.GetValueOrDefault(entryId));

    /// <inheritdoc/>
    public ValueTask SaveAsync(WhatsAppSpendCharge charge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(charge);
        _charges[charge.EntryId] = charge;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RemoveAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        _charges.TryRemove(entryId, out _);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<bool> TryMarkWarnedAsync(
        string tenantId, string month, bool simulated, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_warned.TryAdd((tenantId, month, simulated), true));
}
