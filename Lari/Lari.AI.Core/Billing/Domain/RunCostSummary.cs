namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// What the usage ledger holds for one run in one currency: the sum of the priced rows whose <c>RunId</c> is the run (the model calls and
/// supporting calls of that run; a delegated child has its own run id and its own rows). Unpriced rows add nothing.
/// <paramref name="Estimated"/> is true when at least one of the rows carries an estimated token count.
/// </summary>
public sealed record RunCostSummary(string RunId, string Currency, decimal Cost, bool Estimated);
