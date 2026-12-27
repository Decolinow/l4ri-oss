using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Fusion;

namespace Lari.AI.ContractTests;

/// <summary>
/// Same <see cref="MemoryResultRankerContractTests"/> suite, run against the
/// pilot worker's in-process ranker: <see cref="FusedMemoryRanker"/> over
/// <see cref="ReciprocalRankFusion"/> — the reference implementation the
/// distributed path must match exactly.
/// </summary>
public sealed class FusedMemoryRankerContractTests : MemoryResultRankerContractTests
{
    protected override IMemoryResultRanker CreateRanker() => new FusedMemoryRanker(new ReciprocalRankFusion(), MemoryRankingStrategyKind.ReciprocalRankFusion);
}
