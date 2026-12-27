using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Core.Evaluation.Ports;

/// <summary>The result of starting a run.</summary>
public sealed record EvalRunStart(int Status, string? RunId, string? SessionId, string? Error);

/// <summary>
/// Drives the agent runtime from the outside, the way a client does, so an evaluation exercises the same authorization, rate limits and
/// conversation rules a user meets.
/// </summary>
public interface IEvalRunDriver
{
    /// <summary>Starts a run of the default orchestrator.</summary>
    Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken);

    /// <summary>Replays the events of a run.</summary>
    Task<IReadOnlyList<EvalEvent>> GetEventsAsync(string runId, CancellationToken cancellationToken);

    /// <summary>Answers a pending question; returns the HTTP status.</summary>
    Task<int> AnswerAsync(string runId, string toolCallId, IReadOnlyList<IReadOnlyList<string>> selected, CancellationToken cancellationToken);

    /// <summary>Dismisses a pending question; returns the HTTP status.</summary>
    Task<int> DismissAsync(string runId, string toolCallId, CancellationToken cancellationToken);

    /// <summary>Reads the stored history of a conversation.</summary>
    Task<EvalHistory> GetHistoryAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Lists the tenant's agents.</summary>
    Task<IReadOnlyList<EvalAgentInfo>> ListAgentsAsync(CancellationToken cancellationToken);

    /// <summary>Creates the throw-away specialist that asks questions; returns its id, or <c>null</c> when it could not be created.</summary>
    Task<string?> CreateFixtureAgentAsync(string name, string systemPrompt, string modelId, CancellationToken cancellationToken);

    /// <summary>Deletes an agent the evaluation created.</summary>
    Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken);
}

/// <summary>Reads an answer against a rubric. Used for the checks that no event can decide.</summary>
public interface IEvalJudge
{
    /// <summary>Returns the verdict, or <c>null</c> when no judge is available, so the check stays for a person to read.</summary>
    Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken);
}

/// <summary>Makes the judge of one tenant, so the tenant's own model provider is used and billed.</summary>
public interface IEvalJudgeFactory
{
    /// <summary>Creates the judge for the tenant.</summary>
    IEvalJudge Create(string tenantId);
}

/// <summary>Keeps evaluation runs, ratings of answers and the cases promoted from them.</summary>
public interface IEvalStore
{
    /// <summary>Saves a run, replacing the one with the same id.</summary>
    Task SaveRunAsync(EvalRunRecord run, CancellationToken cancellationToken);

    /// <summary>The newest runs of the tenant.</summary>
    Task<IReadOnlyList<EvalRunRecord>> ListRunsAsync(string tenantId, int limit, CancellationToken cancellationToken);

    /// <summary>Finds a run of the tenant.</summary>
    Task<EvalRunRecord?> GetRunAsync(string tenantId, string id, CancellationToken cancellationToken);

    /// <summary>Marks every run still <c>Running</c> as interrupted; used when the host starts. Returns how many it changed.</summary>
    Task<int> InterruptRunningAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Saves a rating; a person's earlier rating of the same message is replaced and keeps its id.</summary>
    Task<EvalFeedback> UpsertFeedbackAsync(EvalFeedback feedback, CancellationToken cancellationToken);

    /// <summary>Finds a rating of the tenant.</summary>
    Task<EvalFeedback?> GetFeedbackAsync(string tenantId, string id, CancellationToken cancellationToken);

    /// <summary>The newest ratings of the tenant since the date.</summary>
    Task<IReadOnlyList<EvalFeedback>> ListFeedbackAsync(string tenantId, DateTimeOffset since, int limit, CancellationToken cancellationToken);

    /// <summary>Links a rating to the case promoted from it.</summary>
    Task LinkCandidateAsync(string tenantId, string feedbackId, string candidateId, CancellationToken cancellationToken);

    /// <summary>Saves a promoted case.</summary>
    Task SaveCandidateAsync(EvalCandidate candidate, CancellationToken cancellationToken);

    /// <summary>The promoted cases of the tenant.</summary>
    Task<IReadOnlyList<EvalCandidate>> ListCandidatesAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Deletes a promoted case; returns whether it existed.</summary>
    Task<bool> DeleteCandidateAsync(string tenantId, string id, CancellationToken cancellationToken);
}

/// <summary>A throw-away copy of the agent under test; disposing it deletes the copy.</summary>
public interface IEvalVariant : IAsyncDisposable
{
    /// <summary>A driver whose runs go to the copy.</summary>
    IEvalRunDriver Driver { get; }
}

/// <summary>Makes the copies of the agent an eval sweep runs, one per cell, so the stored agent is never edited.</summary>
public interface IEvalVariantProvider
{
    /// <summary>Creates the copy with the model, effort and prompt of the cell.</summary>
    Task<IEvalVariant> CreateAsync(EvalMatrixCell cell, CancellationToken cancellationToken);
}
