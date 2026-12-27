using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Conversations.Domain;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Everything an external agent backend needs to execute one attempt of a run.
/// </summary>
/// <param name="Agent">The agent being run.</param>
/// <param name="Request">The request that started the run.</param>
/// <param name="RunId">Identifier of the run.</param>
/// <param name="Limits">Runtime limits that apply to the run.</param>
public sealed record AgentExecutionContext(
    AgentDefinition Agent,
    AgentRunRequest Request,
    AgentRunId RunId,
    RuntimeLimits Limits)
{
    /// <summary>Authorized conversation history available to an external backend.</summary>
    public IReadOnlyList<ChatMessageRecord> History { get; init; } = Array.Empty<ChatMessageRecord>();

    /// <summary>True when the conversation has messages older than <see cref="History"/> that were not loaded.</summary>
    public bool HistoryHasOlderMessages { get; init; }

    /// <summary>
    /// Receives the token usage an external backend observes during the attempt, including usage of
    /// attempts that later fail. The runtime reads it to settle budget and the usage ledger.
    /// </summary>
    public AgentExecutionUsage? Usage { get; init; }

    /// <summary>Host-mediated tool access for external backends; <c>null</c> when the agent has no eligible tools.</summary>
    public IAgentToolGateway? ToolGateway { get; init; }
}

/// <summary>
/// A pause a CLI attempt asked for: the approval record that has to be decided, the typed operation and a short summary of it.
/// For a delegation pause (<see cref="ChildRunId"/> set) the attempt waits for a delegated child run that itself waits for
/// approval; <see cref="DelegationCallId"/> is the bridge call that started it and <see cref="ApprovalId"/> is empty.
/// </summary>
public sealed record CliPauseRequest(Guid ApprovalId, string ToolName, string Summary)
{
    /// <summary>
    /// Run id of the delegated child run the pause waits for; <c>null</c> for an ordinary approval pause.
    /// </summary>
    public AgentRunId? ChildRunId { get; init; }

    /// <summary>
    /// Id of the delegation tool call that started the child run; <c>null</c> for an ordinary approval pause.
    /// </summary>
    public string? DelegationCallId { get; init; }
}

/// <summary>Thread-safe accumulator of the token usage reported by one execution attempt.</summary>
public sealed class AgentExecutionUsage
{
    private readonly object _gate = new();
    private Lari.AI.Core.Billing.Domain.TokenUsage? _total;
    private (string Provider, string Model)? _route;
    private string? _finishReason;

    private int? _limit;

    /// <summary>A cap on the attempt's total tokens that the backend enforces as usage is reported.</summary>
    public int? Limit
    {
        get { lock (_gate) return _limit; }
    }

    /// <summary>
    /// Sets the cap on the attempt's total tokens (<see cref="Limit"/>). A value that is not positive removes the cap.
    /// </summary>
    public void SetLimit(int? limit)
    {
        lock (_gate) _limit = limit is > 0 ? limit : null;
    }

    private bool _limitReached;
    private decimal _spentUsd;
    private Action? _onLimitReached;
    private bool _gatewayMetered;
    private bool _estimated;

    /// <summary>True once the reported usage passed <see cref="Limit"/>, or the metering gateway refused a call for lack of allowance.</summary>
    public bool LimitExceeded
    {
        get
        {
            lock (_gate)
            {
                return _limitReached
                    || _limit is { } cap && _total is { } total && total.TotalProcessedTokens > cap
                    || _headroomUsd is { } usdCap && _spentUsd > usdCap;
            }
        }
    }

    /// <summary>The cost, in USD, the metering gateway has added so far from the usage each response reported. Zero when no gateway meters the attempt.</summary>
    public decimal SpentUsd
    {
        get { lock (_gate) return _spentUsd; }
    }

    /// <summary>
    /// USD left under <see cref="HeadroomUsd"/> after the cost the gateway added so far, or <c>null</c> when the attempt has no USD allowance.
    /// The metering gateway admits a call only when its priced bound fits in what this reports.
    /// </summary>
    public decimal? RemainingUsd
    {
        get { lock (_gate) return _headroomUsd is { } cap ? cap - _spentUsd : null; }
    }

    /// <summary>Adds the cost of a settled call (the gateway prices the usage each response reports).</summary>
    public void ReportCost(decimal usd)
    {
        if (usd <= 0m) return;
        lock (_gate) _spentUsd += usd;
    }

    /// <summary>
    /// True when the attempt's model traffic goes through the metering gateway, which then is the only source of usage:
    /// what the CLI itself reports is not added again.
    /// </summary>
    public bool GatewayMetered
    {
        get { lock (_gate) return _gatewayMetered; }
    }

    /// <summary>
    /// Marks the attempt as metered by the host gateway: cost is added through <see cref="ReportCost"/> rather than estimated from reported tokens.
    /// </summary>
    public void SetGatewayMetered()
    {
        lock (_gate) _gatewayMetered = true;
    }

    /// <summary>
    /// True when part of the reported usage is an estimate: the metering gateway could not read the usage of a response and
    /// booked the bound the call was admitted under instead. The ledger row of the attempt is then marked estimated.
    /// </summary>
    public bool Estimated
    {
        get { lock (_gate) return _estimated; }
    }

    /// <summary>Marks the reported usage as an estimate rather than provider-reported counts.</summary>
    public void MarkEstimated()
    {
        lock (_gate) _estimated = true;
    }

    /// <summary>Tokens left under <see cref="Limit"/> after the usage reported so far, or <c>null</c> when the attempt has no cap.</summary>
    public long? Remaining
    {
        get { lock (_gate) return _limit is { } cap ? cap - (_total?.TotalProcessedTokens ?? 0) : null; }
    }

    /// <summary>Records that the attempt must end because its allowance is used up, and tells the backend to stop the process.</summary>
    public void MarkLimitReached()
    {
        Action? handler;
        lock (_gate)
        {
            _limitReached = true;
            handler = _onLimitReached;
        }

        handler?.Invoke();
    }

    /// <summary>Registers what runs when the allowance is used up (at once when it already is).</summary>
    public void OnLimitReached(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        bool already;
        lock (_gate)
        {
            _onLimitReached = handler;
            already = _limitReached;
        }

        if (already) handler();
    }

    private CliPauseRequest? _pause;
    private Action? _onPause;

    /// <summary>The approval the attempt stopped for, or <c>null</c>. The first request of an attempt wins.</summary>
    public CliPauseRequest? Pause
    {
        get { lock (_gate) return _pause; }
    }

    /// <summary>
    /// Asks the backend to end the attempt because an operation needs a person's approval. The attempt ends and the run
    /// resumes with a new attempt after the decision.
    /// </summary>
    public void RequestPause(Guid approvalId, string toolName, string summary)
    {
        Action? handler;
        lock (_gate)
        {
            if (_pause is not null) return;
            _pause = new CliPauseRequest(approvalId, toolName, summary);
            handler = _onPause;
        }

        handler?.Invoke();
    }

    /// <summary>Ends the attempt because the delegated child run <paramref name="childRunId"/> waits for an approval; the run waits for the child.</summary>
    public void RequestDelegationPause(string callId, AgentRunId childRunId, string agentName)
    {
        Action? handler;
        lock (_gate)
        {
            if (_pause is not null) return;
            _pause = new CliPauseRequest(Guid.Empty, "delegate_to_agent", $"wait for the delegated agent '{agentName}'")
            {
                ChildRunId = childRunId,
                DelegationCallId = callId
            };
            handler = _onPause;
        }

        handler?.Invoke();
    }

    /// <summary>Registers what runs when a pause is requested (at once when one already was).</summary>
    public void OnPause(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        bool already;
        lock (_gate)
        {
            _onPause = handler;
            already = _pause is not null;
        }

        if (already) handler();
    }

    private long? _headroomTokens;
    private decimal? _headroomUsd;

    /// <summary>Lowest remaining token budget when the runtime derived one for this attempt (profile option CapFromBudget); otherwise <c>null</c>.</summary>
    public long? HeadroomTokens
    {
        get { lock (_gate) return _headroomTokens; }
    }

    /// <summary>Lowest remaining USD budget when the runtime derived one for this attempt; otherwise <c>null</c>.</summary>
    public decimal? HeadroomUsd
    {
        get { lock (_gate) return _headroomUsd; }
    }

    /// <summary>
    /// Sets the remaining token and USD budget the runtime derived for the attempt; <c>null</c> means no such budget.
    /// </summary>
    public void SetHeadroom(long? tokens, decimal? usd)
    {
        lock (_gate)
        {
            _headroomTokens = tokens;
            _headroomUsd = usd;
        }
    }

    private int _delegationLimit;

    /// <summary>Delegations the attempt may start through its bridge; 0 when the selected route does not allow delegation.</summary>
    public int DelegationLimit
    {
        get { lock (_gate) return _delegationLimit; }
    }

    /// <summary>Sets <see cref="DelegationLimit"/>. Negative values are stored as 0.</summary>
    public void SetDelegationLimit(int limit)
    {
        lock (_gate) _delegationLimit = Math.Max(0, limit);
    }

    /// <summary>Adds <paramref name="usage"/> to the running total.</summary>
    public void Report(Lari.AI.Core.Billing.Domain.TokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        lock (_gate) _total = _total is null ? usage : _total + usage;
    }

    /// <summary>The provider and model the attempt actually ran against, set by the backend that resolved the route.</summary>
    public (string Provider, string Model)? Route
    {
        get { lock (_gate) return _route; }
    }

    /// <summary>Records the provider and model the attempt ran against. Both must be non-blank.</summary>
    public void SetRoute(string provider, string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        lock (_gate) _route = (provider, model);
    }

    private IReadOnlyList<AttemptFile> _stagedAttachments = [];

    /// <summary>The attachments the backend copied into the attempt's workspace. Empty when there were none.</summary>
    public IReadOnlyList<AttemptFile> StagedAttachments
    {
        get { lock (_gate) return _stagedAttachments.ToArray(); }
    }

    /// <summary>Records the attachments copied into the attempt's workspace; replaces the previous list.</summary>
    public void SetStagedAttachments(IReadOnlyList<AttemptFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        lock (_gate) _stagedAttachments = files.ToArray();
    }

    private IReadOnlyList<AttemptFile> _producedArtifacts = [];
    private IReadOnlyList<SkippedAttemptFile> _skippedArtifacts = [];

    /// <summary>The files the attempt produced and the backend stored as artifacts (only a successful attempt has any).</summary>
    public IReadOnlyList<AttemptFile> ProducedArtifacts
    {
        get { lock (_gate) return _producedArtifacts.ToArray(); }
    }

    /// <summary>The files in the artifacts directory that were not stored, each with the reason.</summary>
    public IReadOnlyList<SkippedAttemptFile> SkippedArtifacts
    {
        get { lock (_gate) return _skippedArtifacts.ToArray(); }
    }

    /// <summary>
    /// Why the model stopped its answer, in the chat vocabulary: <c>length</c> when the answer was cut at the output or context
    /// limit; <c>null</c> when the backend does not know. Set by the backend once the attempt has ended.
    /// </summary>
    public string? FinishReason
    {
        get { lock (_gate) return _finishReason; }
    }

    /// <summary>Records why the model stopped its answer.</summary>
    public void SetFinishReason(string? finishReason)
    {
        lock (_gate) _finishReason = finishReason;
    }

    /// <summary>
    /// Records the artifacts the attempt produced and the files that were skipped; replaces the previous lists.
    /// </summary>
    public void SetProducedArtifacts(IReadOnlyList<AttemptFile> produced, IReadOnlyList<SkippedAttemptFile> skipped)
    {
        ArgumentNullException.ThrowIfNull(produced);
        ArgumentNullException.ThrowIfNull(skipped);
        lock (_gate)
        {
            _producedArtifacts = produced.ToArray();
            _skippedArtifacts = skipped.ToArray();
        }
    }

    /// <summary>The accumulated usage, or <c>null</c> when the backend reported none.</summary>
    public Lari.AI.Core.Billing.Domain.TokenUsage? Total
    {
        get { lock (_gate) return _total; }
    }
}

/// <summary>
/// The tools an external backend may call back into the host while one attempt runs. The host resolves
/// current exposure, authorization, limits and idempotency; the backend only forwards the call.
/// </summary>
public interface IAgentToolGateway
{
    /// <summary>The tools eligible for this attempt right now. Never includes tools that need approval.</summary>
    ValueTask<IReadOnlyList<Lari.AI.Core.Tools.Domain.ToolDescriptor>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Calls one tool. Denials, invalid input and tool failures come back as an error outcome.</summary>
    ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken);
}

/// <summary>
/// Result of one tool call made through an <see cref="IAgentToolGateway"/>.
/// </summary>
/// <param name="CallId">Identifier of the call.</param>
/// <param name="ToolName">Name of the tool that was called.</param>
/// <param name="Text">Result text, or the error message when <c>IsError</c> is set.</param>
/// <param name="IsError">Whether the call failed or was denied.</param>
public sealed record AgentToolCallOutcome(string CallId, string ToolName, string Text, bool IsError);
