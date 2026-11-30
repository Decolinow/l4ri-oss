namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Position of a keyset page in the usage ledger or the session list: the last row of the previous page. The ledger is
/// ordered by <c>(Timestamp ascending, Id ascending)</c> and sessions by <c>(CreatedAt descending, Id descending)</c>, so a
/// cursor names a row and the next page starts strictly after it, even when many rows share one timestamp.
/// </summary>
public sealed record UsagePageCursor(DateTimeOffset Timestamp, Guid Id);
