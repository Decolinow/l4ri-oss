using System.Security.Claims;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;

namespace Lari.AI.Extensions.Web;

/// <summary>What one sweep runs with.</summary>
/// <param name="Cases">The eval cases of the host.</param>
/// <param name="Variants">Makes the throw-away copies of the agent; disposed when the sweep ends if it is disposable.</param>
/// <param name="Judge">Reads the answers against the rubrics, on the tenant's own provider.</param>
public sealed record EvalSweepSetup(IReadOnlyList<EvalCase> Cases, IEvalVariantProvider Variants, IEvalJudge Judge)
{
    /// <summary>The model of the throw-away specialist some cases use.</summary>
    public string FixtureModelId { get; init; } = "";

    /// <summary>The most one sweep may cost in US dollars; <c>null</c> for no ceiling of the host.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>The longest one sweep may take in minutes; <c>null</c> for no ceiling of the host.</summary>
    public double? MaxMinutes { get; init; }
}

/// <summary>
/// The product side of the sweep routes (<c>api/lari/evals/sweeps</c>): register it to expose them.
/// </summary>
public interface IEvalSweepHost
{
    /// <summary>The permission a caller needs, the one the host already asks to run evaluations.</summary>
    string Permission { get; }

    /// <summary>The cases, variants and judge for the caller.</summary>
    Task<EvalSweepSetup> PrepareAsync(ClaimsPrincipal user, CancellationToken cancellationToken);
}
