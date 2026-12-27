using System.Collections.Concurrent;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;

namespace Lari.AI.Runtime.Evaluation.Infrastructure;

/// <summary>The default evaluation store: everything is lost when the host restarts.</summary>
public sealed class InMemoryEvalStore : IEvalStore
{
    private readonly ConcurrentDictionary<string, EvalRunRecord> _runs = new();
    private readonly ConcurrentDictionary<string, EvalFeedback> _feedback = new();
    private readonly ConcurrentDictionary<string, EvalCandidate> _candidates = new();

    /// <inheritdoc />
    public Task SaveRunAsync(EvalRunRecord run, CancellationToken cancellationToken)
    {
        _runs[run.Id] = run;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalRunRecord>> ListRunsAsync(string tenantId, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvalRunRecord>>(_runs.Values.Where(r => r.TenantId == tenantId).OrderByDescending(r => r.StartedAt).Take(limit).ToList());

    /// <inheritdoc />
    public Task<EvalRunRecord?> GetRunAsync(string tenantId, string id, CancellationToken cancellationToken)
        => Task.FromResult(_runs.TryGetValue(id, out var run) && run.TenantId == tenantId ? run : null);

    /// <inheritdoc />
    public Task<int> InterruptRunningAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changed = 0;
        foreach (var run in _runs.Values.Where(r => r.State == nameof(EvalJobState.Running)))
        {
            _runs[run.Id] = run with { State = EvalRunStates.Interrupted, EndedAt = now };
            changed++;
        }

        return Task.FromResult(changed);
    }

    /// <inheritdoc />
    public Task<EvalFeedback> UpsertFeedbackAsync(EvalFeedback feedback, CancellationToken cancellationToken)
    {
        var earlier = _feedback.Values.FirstOrDefault(f => f.TenantId == feedback.TenantId && f.UserId == feedback.UserId && f.MessageId == feedback.MessageId);
        var saved = earlier is null ? feedback : feedback with { Id = earlier.Id, CandidateId = earlier.CandidateId };
        _feedback[saved.Id] = saved;
        return Task.FromResult(saved);
    }

    /// <inheritdoc />
    public Task<EvalFeedback?> GetFeedbackAsync(string tenantId, string id, CancellationToken cancellationToken)
        => Task.FromResult(_feedback.TryGetValue(id, out var f) && f.TenantId == tenantId ? f : null);

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalFeedback>> ListFeedbackAsync(string tenantId, DateTimeOffset since, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvalFeedback>>(_feedback.Values.Where(f => f.TenantId == tenantId && f.CreatedAt >= since)
            .OrderByDescending(f => f.CreatedAt).Take(limit).ToList());

    /// <inheritdoc />
    public Task LinkCandidateAsync(string tenantId, string feedbackId, string candidateId, CancellationToken cancellationToken)
    {
        if (_feedback.TryGetValue(feedbackId, out var f) && f.TenantId == tenantId)
        {
            _feedback[feedbackId] = f with { CandidateId = candidateId };
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SaveCandidateAsync(EvalCandidate candidate, CancellationToken cancellationToken)
    {
        _candidates[candidate.Id] = candidate;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalCandidate>> ListCandidatesAsync(string tenantId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvalCandidate>>(_candidates.Values.Where(c => c.TenantId == tenantId).OrderBy(c => c.CreatedAt).ToList());

    /// <inheritdoc />
    public Task<bool> DeleteCandidateAsync(string tenantId, string id, CancellationToken cancellationToken)
        => Task.FromResult(_candidates.TryGetValue(id, out var c) && c.TenantId == tenantId && _candidates.TryRemove(id, out _));
}

/// <summary>Judge used when no model provider is configured: every check that needs reading stays open.</summary>
public sealed class NoEvalJudge : IEvalJudge
{
    /// <inheritdoc />
    public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
        => Task.FromResult<EvalVerdict?>(null);
}
