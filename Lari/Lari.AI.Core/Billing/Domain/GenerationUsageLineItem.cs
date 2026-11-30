namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// One non-token usage/cost record for a generation call (image, video,
/// speech synthesis). Recorded alongside <see cref="LariUsageRecorded"/>
/// token usage so the existing budget-enforcement path (currently
/// token-only) also sees and bounds generation spend, instead of a
/// parallel, unmetered cost mechanism.
/// </summary>
/// <param name="Units">
/// The billed quantity. It is fractional because speech is billed per thousand characters and video per
/// fraction of a minute.
/// </param>
public sealed record GenerationUsageLineItem(
    string Operation,
    string ProviderName,
    decimal Units,
    decimal UnitCost,
    decimal TotalCost,
    string Currency = "USD");
