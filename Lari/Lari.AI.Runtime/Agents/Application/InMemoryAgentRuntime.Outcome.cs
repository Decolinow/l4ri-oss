using System.Globalization;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

// Deliverable with rubric (AgentDefinition.Outcome): the final answer is scored and, when it does not pass, written again.
public sealed partial class InMemoryAgentRuntime
{
    private const int OutcomeReasonCharacters = 500;

    // What one run segment remembers between reviews.
    private sealed class OutcomeLoop
    {
        public int? Attempts { get; set; }

        public decimal? CostBaseline { get; set; }

        // The best answer scored so far, given when the loop stops without a pass. Lost over a pause.
        public (double Score, string Answer)? Best { get; set; }
    }

    // The events are already published; a non-null feedback message asks the loop for another answer,
    // and a non-null best answer replaces a last one that scored lower.
    private sealed record OutcomeReview(IReadOnlyList<AgentRunEvent> Events, ChatMessage? Feedback = null, string? Best = null);

    private async Task<OutcomeReview> ReviewOutcomeAsync(
        OutcomeLoop loop,
        AgentExecutionContext context,
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        Guid? sessionId,
        RootRunBudget rootBudget,
        string deliverable,
        bool resumed,
        bool canRevise,
        CancellationToken cancellationToken)
    {
        var agent = context.Agent;
        var outcome = agent.Outcome!;
        var events = new List<AgentRunEvent>();
        if (loop.Attempts is null)
        {
            // A run resumed after a pause counts the reviews it already had, so MaxAttempts holds across the pause.
            loop.Attempts = resumed && _runEventStore is not null
                ? (await _runEventStore.GetByRunAsync(tenantId, runId, 0, CancellationToken.None))
                    .Count(e => e.RunId == runId && e.Type == AgentRunEventType.OutcomeEvaluated)
                : 0;
        }

        if (loop.Attempts >= Math.Min(outcome.MaxAttempts, AgentOutcome.MaxAttemptsLimit))
        {
            return new OutcomeReview(events);
        }

        var attempt = loop.Attempts.Value + 1;
        loop.Attempts = attempt;
        loop.CostBaseline ??= rootBudget.CostUsd;

        async Task<OutcomeReview> ReportAsync(bool passed, double? score, IReadOnlyList<OutcomeCriterionScore> criteria, string? stopped, ChatMessage? feedback = null)
        {
            var message = score is null
                ? $"Answer not reviewed ({stopped})."
                : string.Create(CultureInfo.InvariantCulture, $"Answer reviewed, attempt {attempt} of {outcome.MaxAttempts}: {(passed ? "passed" : "not passed")} ({score:0.#}/10).");
            var reviewed = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutcomeEvaluated, message, tenantId) with
            {
                Data = new OutcomeReviewRecorded(attempt, outcome.MaxAttempts, passed, score, criteria, stopped)
            };
            events.Add(await PublishEventAsync(reviewed, context, CancellationToken.None));
            return new OutcomeReview(events, feedback);
        }

        if (outcome.Validate() is { } problem)
        {
            _logger?.LogWarning("Agent {AgentName} has an unusable outcome: {Problem}", agent.Name, problem);
            return await ReportAsync(false, null, [], "invalid_outcome");
        }

        if (context.Limits.MaxRunCostUsd is { } ceiling && rootBudget.CostUsd >= ceiling)
        {
            return await ReportAsync(false, null, [], "run_limit");
        }

        OutcomeEvaluation evaluation;
        BudgetReservation? hold = null;
        var releaseMode = BudgetReleaseMode.Committed;
        try
        {
            if (_budgetService is not null && !string.IsNullOrEmpty(tenantId))
            {
                hold = await _budgetService.ReserveTokensAsync(
                    tenantId,
                    string.IsNullOrEmpty(context.Request.UserId) ? null : context.Request.UserId,
                    agent.Id.Value.ToString(),
                    ((context.Request.Input.Length + deliverable.Length) / 4) + 500,
                    cancellationToken);
            }

            evaluation = await _outcomeEvaluator.EvaluateAsync(
                new OutcomeEvaluationRequest(tenantId, agent, context.Request.Input, deliverable, outcome), cancellationToken);
            var (usageEvent, stored) = await ChargeOutcomeReviewAsync(evaluation, context, runId, seq, tenantId, sessionId, rootBudget);
            releaseMode = stored ? BudgetReleaseMode.Committed : BudgetReleaseMode.KeepUntilExpiry;
            if (usageEvent is not null)
            {
                events.Add(usageEvent);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new OutcomeReview(events);
        }
        catch (Exception exception)
        {
            // The deliverable is not lost because its review failed: it goes out, marked as not reviewed.
            _logger?.LogWarning(exception, "The review of the answer of run {RunId} failed.", runId.Value);
            var reason = exception is LariException { Category: LariErrorCategory.BudgetExceeded } ? "budget" : "evaluator_failed";
            return await ReportAsync(false, null, [], reason);
        }
        finally
        {
            if (hold is not null)
            {
                await _budgetService!.ReleaseReservationAsync(hold, releaseMode, CancellationToken.None);
            }
        }

        var scores = evaluation.Scores;
        if (scores.Count != outcome.Criteria.Count)
        {
            return await ReportAsync(false, null, [], "evaluator_failed");
        }

        var average = scores.Average(score => score.Score);
        if (average >= outcome.PassScore && scores.All(score => score.Score >= outcome.MinCriterionScore))
        {
            return await ReportAsync(true, average, scores, null);
        }

        var stoppedBy = attempt >= outcome.MaxAttempts ? "max_attempts"
            : outcome.MaxCostUsd is { } maxCost && rootBudget.CostUsd - loop.CostBaseline >= maxCost ? "cost_limit"
            : !canRevise || (context.Limits.MaxRunCostUsd is { } limit && rootBudget.CostUsd >= limit) ? "run_limit"
            : null;
        if (stoppedBy is not null)
        {
            var report = await ReportAsync(false, average, scores, stoppedBy);
            return loop.Best is { } best && best.Score > average ? report with { Best = best.Answer } : report;
        }

        if (loop.Best is not { } kept || average >= kept.Score)
        {
            loop.Best = (average, deliverable);
        }

        var notes = string.Join('\n', scores.Select(score =>
            $"- {score.Criterion}: {score.Score}/10. {(score.Reason.Length > OutcomeReasonCharacters ? score.Reason[..OutcomeReasonCharacters] : score.Reason)}"));
        return await ReportAsync(false, average, scores, null, new ChatMessage(
            ChatRole.User,
            $"System notice: a reviewer did not accept your answer (attempt {attempt} of {outcome.MaxAttempts}). Its notes:\n{notes}\n"
            + "Write the complete answer again with these points fixed. Reply with the answer only, without comments about the review."));
    }

    // The review is a model call of this run: it counts toward the cost ceiling, the usage ledger and the run history.
    private async Task<(AgentRunEvent? Event, bool Stored)> ChargeOutcomeReviewAsync(
        OutcomeEvaluation evaluation,
        AgentExecutionContext context,
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        Guid? sessionId,
        RootRunBudget rootBudget)
    {
        if (evaluation.Usage is not { } usage)
        {
            return (null, true);
        }

        var provider = evaluation.Provider ?? "unknown";
        var model = evaluation.ModelId ?? "unknown";
        var tokens = ProviderUsage.ToTokenUsage(usage);
        var pricing = _pricingService is null ? null : await _pricingService.GetPricingAsync(provider, model, CancellationToken.None);
        decimal? cost = pricing is null ? null : _costCalculator.Calculate(tokens, pricing);
        var currency = pricing?.Currency ?? "USD";
        if (cost is { } spent && string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase))
        {
            rootBudget.AddCost(spent);
        }

        var stored = true;
        if (_ledgerWriter is not null && !string.IsNullOrEmpty(tenantId))
        {
            var request = context.Request;
            stored = await _ledgerWriter.WriteWithOutcomeAsync(
                new EmbeddingUsageRecord(
                    Id: Guid.NewGuid(),
                    TenantId: tenantId,
                    Purpose: EmbeddingUsagePurpose.ChatCompletion,
                    Tokens: tokens.TotalTokens,
                    UserId: request.UserId,
                    SessionId: sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(),
                    RunId: runId.Value.ToString(),
                    AgentId: context.Agent.Id.Value.ToString(), AgentName: context.Agent.Name, BrandId: request.BrandId,
                    ModuleName: provider,
                    Model: model,
                    Cost: cost,
                    Currency: currency,
                    Timestamp: DateTimeOffset.UtcNow,
                    InputTokens: tokens.InputTokens,
                    OutputTokens: tokens.OutputTokens,
                    CacheReadTokens: tokens.CacheReadTokens,
                    CacheWriteTokens: tokens.CacheWriteTokens,
                    ReasoningTokens: tokens.ReasoningTokens,
                    Executor: context.Agent.ExecutionKind,
                    RootRunId: request.RootRunId?.Value.ToString(),
                    PricedModel: pricing?.ModelName),
                CancellationToken.None) == UsageLedgerWriteOutcome.Stored;
        }

        var message = $"Outcome review call | Model: {provider}/{model} | Input: {tokens.InputTokens} | Output: {tokens.OutputTokens}"
            + (cost is { } amount ? string.Create(CultureInfo.InvariantCulture, $" | Est. Cost: {amount:F6} {currency}") : string.Empty);
        var usageEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UsageRecorded, message, tenantId) with
        {
            Data = new LariUsageRecorded(tokens, cost, currency)
        };
        return (await PublishEventAsync(usageEvent, context, CancellationToken.None), stored);
    }
}
