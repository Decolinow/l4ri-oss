using Lari.AI.Core.Guardrails.Domain;

namespace Lari.AI.Core.Guardrails.Ports;

/// <summary>Evaluates a text through the layers its policy enables. The runtime and the tool pipeline call it.</summary>
public interface IGuardrailEvaluator
{
    /// <summary>The policy of the tenant and agent.</summary>
    ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default);

    /// <summary>Evaluates one text. A layer that fails never throws out of here; only a cancellation does.</summary>
    ValueTask<GuardrailDecision> EvaluateAsync(GuardrailRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Where policies come from. A product registers its own to keep them in a store.</summary>
public interface IGuardrailPolicyProvider
{
    /// <summary>The policy that applies to the tenant and agent.</summary>
    ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default);
}

/// <summary>A local check. Implementations belong to the deterministic or the heuristic layer and must not send the text anywhere.</summary>
public interface IGuardrailCheck
{
    /// <summary><see cref="GuardrailLayer.Deterministic"/> or <see cref="GuardrailLayer.Heuristic"/>.</summary>
    GuardrailLayer Layer { get; }

    /// <summary>Returns what it found. Spans are indexes into <see cref="GuardrailRequest.Content"/>.</summary>
    ValueTask<IReadOnlyList<GuardrailFinding>> CheckAsync(
        GuardrailRequest request, GuardrailPolicy policy, CancellationToken cancellationToken = default);
}

/// <summary>A yes/no question for a decision model.</summary>
/// <param name="Id">The reason code a "yes" is reported with.</param>
/// <param name="Question">What is asked about the text.</param>
/// <param name="TrueCriteria">What counts as yes.</param>
/// <param name="FalseCriteria">What counts as no.</param>
public sealed record GuardrailQuestion(string Id, string Question, string TrueCriteria, string FalseCriteria);

/// <summary>What a decision model is asked.</summary>
/// <param name="Stage">The stage of the text.</param>
/// <param name="Content">The text, with the spans the local layers found already replaced.</param>
/// <param name="Questions">The questions.</param>
public sealed record GuardrailModelRequest(GuardrailStage Stage, string Content, IReadOnlyList<GuardrailQuestion> Questions)
{
    /// <summary>The tenant the text belongs to, so an adapter can use that tenant's key.</summary>
    public string? TenantId { get; init; }
}

/// <summary>What a decision model answered.</summary>
/// <param name="Probabilities">For each question id, the probability of "yes", between 0 and 1. Every asked question must be answered.</param>
/// <param name="ModelId">The model that answered.</param>
public sealed record GuardrailModelAnswer(IReadOnlyDictionary<string, double> Probabilities, string ModelId)
{
    /// <summary>The input tokens the provider counted.</summary>
    public long InputTokens { get; init; }

    /// <summary>The cost in USD, when the adapter knows the price.</summary>
    public decimal? CostUsd { get; init; }
}

/// <summary>A typed decision model. Implementations live in provider packages.</summary>
public interface IGuardrailDecisionModel
{
    /// <summary>The provider name, recorded with the usage.</summary>
    string Name { get; }

    /// <summary>Answers the questions about the text. Throws when it cannot: the policy's failure mode decides then.</summary>
    Task<GuardrailModelAnswer> EvaluateAsync(GuardrailModelRequest request, CancellationToken cancellationToken = default);
}

/// <summary>What the judge concluded.</summary>
/// <param name="Verdict">Pass, review or block.</param>
/// <param name="ReasonCode">A stable code; ignored for a pass.</param>
public sealed record GuardrailJudgement(GuardrailVerdict Verdict, string ReasonCode);

/// <summary>A language model that reads a text, by default only one an earlier layer flagged.</summary>
public interface IGuardrailJudge
{
    /// <summary>Judges the text. Throws when it cannot: the policy's failure mode decides then.</summary>
    Task<GuardrailJudgement> JudgeAsync(
        GuardrailRequest request,
        IReadOnlyList<GuardrailFinding> findings,
        GuardrailJudgeSettings settings,
        CancellationToken cancellationToken = default);
}

/// <summary>What is recorded about an evaluation. It has no field for the text.</summary>
/// <param name="Timestamp">When it ended.</param>
/// <param name="Stage">The stage.</param>
/// <param name="Mode">Observe or enforce.</param>
/// <param name="Verdict">What the layers concluded.</param>
/// <param name="Findings">The findings: codes, layers, scores and positions.</param>
/// <param name="Layers">The layers that ran.</param>
/// <param name="ContentCharacters">The size of the text.</param>
/// <param name="Duration">The time the evaluation took.</param>
/// <param name="TenantId">The tenant.</param>
public sealed record GuardrailAuditRecord(
    DateTimeOffset Timestamp,
    GuardrailStage Stage,
    GuardrailMode Mode,
    GuardrailVerdict Verdict,
    IReadOnlyList<GuardrailFinding> Findings,
    IReadOnlyList<GuardrailLayer> Layers,
    int ContentCharacters,
    TimeSpan Duration,
    string TenantId)
{
    /// <summary>The agent.</summary>
    public string? AgentId { get; init; }

    /// <summary>The user of the run.</summary>
    public string? UserId { get; init; }

    /// <summary>The run.</summary>
    public Guid? RunId { get; init; }

    /// <summary>The tool.</summary>
    public string? ToolName { get; init; }

    /// <summary>How long each layer that ran took and how it ended.</summary>
    public IReadOnlyList<GuardrailLayerTiming> LayerTimings { get; init; } = [];

    /// <summary>What the decision model charged, when its adapter knows the price. The judge is priced by the usage ledger.</summary>
    public decimal? CostUsd { get; init; }

    /// <summary>The channel.</summary>
    public string? Channel { get; init; }

    /// <summary>The version of the policy that was applied.</summary>
    public int? PolicyVersion { get; init; }

    /// <summary>What a candidate policy running in the shadow would have concluded.</summary>
    public GuardrailVerdict? ShadowVerdict { get; init; }
}

/// <summary>One layer of an evaluation.</summary>
/// <param name="Layer">The layer.</param>
/// <param name="Duration">The time it took.</param>
/// <param name="Outcome"><c>completed</c>, <c>failed</c> or <c>timeout</c>.</param>
public sealed record GuardrailLayerTiming(GuardrailLayer Layer, TimeSpan Duration, string Outcome);

/// <summary>Keeps the record of evaluations. Every registered sink receives every evaluation; a sink that throws is logged and ignored.</summary>
public interface IGuardrailAuditSink
{
    /// <summary>Records one evaluation.</summary>
    ValueTask RecordAsync(GuardrailAuditRecord record, CancellationToken cancellationToken = default);
}

/// <summary>
/// Receives the texts whose verdict is review, so a person can look. It is the one place the text is handed over for keeping: the
/// implementation owns its access control and retention.
/// </summary>
public interface IGuardrailReviewQueue
{
    /// <summary>Queues one text.</summary>
    ValueTask EnqueueAsync(GuardrailRequest request, GuardrailDecision decision, CancellationToken cancellationToken = default);
}
