namespace Lari.AI.Core.ChannelSettings;

/// <summary>The metered cost of one outbound WhatsApp message. Holds no recipient and no text.</summary>
public sealed record WhatsAppSpendCharge
{
    /// <summary>The outbox entry the amount was reserved for.</summary>
    public required Guid EntryId { get; init; }

    /// <summary>Owning tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>Month of the reservation, UTC, as <c>yyyy-MM</c>.</summary>
    public required string Month { get; init; }

    /// <summary>True for the simulator; kept apart from real spend.</summary>
    public bool Simulated { get; init; }

    /// <summary>The business number that sends.</summary>
    public required string Account { get; init; }

    /// <summary>Pricing category.</summary>
    public required string Category { get; init; }

    /// <summary>Amount reserved or spent.</summary>
    public decimal Cost { get; init; }

    /// <summary>True once the provider reported delivery.</summary>
    public bool Delivered { get; init; }

    /// <summary>The provider's message id, once accepted.</summary>
    public string? ProviderMessageId { get; init; }
}

/// <summary>Why a reservation was refused.</summary>
public enum WhatsAppSpendHold
{
    /// <summary>Not refused.</summary>
    None,
    /// <summary>A paid message while paid sends are not allowed.</summary>
    PaidNotAllowed,
    /// <summary>The message would pass the monthly ceiling.</summary>
    Cap,
}

/// <summary>A reservation to be checked against the ceiling and written by the store.</summary>
public sealed record WhatsAppSpendRequest
{
    /// <summary>The charge to write, with the price it has when it is not free.</summary>
    public required WhatsAppSpendCharge Charge { get; init; }

    /// <summary>The monthly ceiling.</summary>
    public required decimal MonthlyCap { get; init; }

    /// <summary>Messages of the charge's number and category that cost nothing each month.</summary>
    public int FreeAllowance { get; init; }

    /// <summary>False when only a free message may be sent.</summary>
    public bool PaidAllowed { get; init; }

    /// <summary>
    /// Decides the reservation against the other charges of the same tenant, month and kind. A store calls this
    /// while no other reservation of that scope can be written.
    /// </summary>
    public WhatsAppSpendReservation Decide(IReadOnlyList<WhatsAppSpendCharge> others)
    {
        ArgumentNullException.ThrowIfNull(others);
        var isFree = others.Count(c => c.Account == Charge.Account && c.Category == Charge.Category) < FreeAllowance;
        var charge = isFree ? Charge with { Cost = 0m } : Charge;

        if (charge.Cost > 0 && !PaidAllowed)
        {
            return new(WhatsAppSpendHold.PaidNotAllowed, null, others);
        }

        if (charge.Cost > 0 && others.Sum(c => c.Cost) + charge.Cost > MonthlyCap)
        {
            return new(WhatsAppSpendHold.Cap, null, others);
        }

        return new(WhatsAppSpendHold.None, charge, [.. others, charge]);
    }
}

/// <summary>The outcome of a reservation.</summary>
/// <param name="Hold">Why it was refused, or <see cref="WhatsAppSpendHold.None"/>.</param>
/// <param name="Charge">The charge written, or null when refused.</param>
/// <param name="Charges">The charges of the scope after the operation.</param>
public sealed record WhatsAppSpendReservation(
    WhatsAppSpendHold Hold, WhatsAppSpendCharge? Charge, IReadOnlyList<WhatsAppSpendCharge> Charges);

/// <summary>Keeps the WhatsApp spend of each tenant, so the monthly ceiling survives a restart.</summary>
public interface IWhatsAppSpendStore
{
    /// <summary>The charges of one tenant and month, real or simulated.</summary>
    ValueTask<IReadOnlyList<WhatsAppSpendCharge>> ListAsync(
        string tenantId, string month, bool simulated, CancellationToken cancellationToken = default);

    /// <summary>The charge the provider's message id belongs to, or null.</summary>
    ValueTask<WhatsAppSpendCharge?> FindByProviderMessageIdAsync(
        string providerMessageId, CancellationToken cancellationToken = default);

    /// <summary>The charge of the outbox entry, or null.</summary>
    ValueTask<WhatsAppSpendCharge?> GetAsync(Guid entryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the ceiling and writes the charge as one operation, also across processes that share the store. The
    /// entry's earlier charge is replaced, or dropped when the reservation is refused.
    /// </summary>
    ValueTask<WhatsAppSpendReservation> ReserveAsync(
        WhatsAppSpendRequest request, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the charge of <see cref="WhatsAppSpendCharge.EntryId"/>.</summary>
    ValueTask SaveAsync(WhatsAppSpendCharge charge, CancellationToken cancellationToken = default);

    /// <summary>Drops the charge of the outbox entry, if any.</summary>
    ValueTask RemoveAsync(Guid entryId, CancellationToken cancellationToken = default);

    /// <summary>Records that the month's spend warning was raised; true only for the first call.</summary>
    ValueTask<bool> TryMarkWarnedAsync(
        string tenantId, string month, bool simulated, CancellationToken cancellationToken = default);
}
