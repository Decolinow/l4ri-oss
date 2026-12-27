namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The counters one root run shares with every run in its delegation tree: tool calls, model iterations, calls of paid tools
/// and cost in USD. The root run and each delegated child add to the same instance, so <see cref="RuntimeLimits.MaxRootToolCalls"/>,
/// <see cref="RuntimeLimits.MaxRootIterations"/>, <see cref="RuntimeLimits.MaxPaidToolCallsPerRun"/> and
/// <see cref="RuntimeLimits.MaxRunCostUsd"/> hold for the tree, not for one agent. Safe to share between concurrent runs.
/// </summary>
public sealed class RootRunBudget
{
    private readonly Lock _gate = new();
    private int _toolCalls;
    private int _iterations;
    private int _paidToolCalls;
    private decimal _costUsd;
    private int _userQuestions;

    /// <summary>Tool calls made so far by the tree.</summary>
    public int ToolCalls { get { lock (_gate) { return _toolCalls; } } }

    /// <summary>Model iterations used so far by the tree.</summary>
    public int Iterations { get { lock (_gate) { return _iterations; } } }

    /// <summary>Calls of paid tools made so far by the tree.</summary>
    public int PaidToolCalls { get { lock (_gate) { return _paidToolCalls; } } }

    /// <summary>Cost in USD recorded so far by the tree (model usage and the cost tools reported).</summary>
    public decimal CostUsd { get { lock (_gate) { return _costUsd; } } }

    /// <summary>Times the tree asked the user a question.</summary>
    public int UserQuestions { get { lock (_gate) { return _userQuestions; } } }

    /// <summary>Counts one question to the user and returns the new total.</summary>
    public int AddUserQuestion() { lock (_gate) { return ++_userQuestions; } }

    /// <summary>Counts one tool call and returns the new total.</summary>
    public int AddToolCall() { lock (_gate) { return ++_toolCalls; } }

    /// <summary>Takes back one tool call that did not run (a refused call does not use the budget) and returns the new total.</summary>
    public int RemoveToolCall() { lock (_gate) { return _toolCalls = Math.Max(0, _toolCalls - 1); } }

    /// <summary>Counts one model iteration and returns the new total.</summary>
    public int AddIteration() { lock (_gate) { return ++_iterations; } }

    /// <summary>Counts one call of a paid tool and returns the new total.</summary>
    public int AddPaidToolCall() { lock (_gate) { return ++_paidToolCalls; } }

    /// <summary>The counters as they are now, for a checkpoint.</summary>
    public RootRunBudgetSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new RootRunBudgetSnapshot(_toolCalls, _iterations, _paidToolCalls, _costUsd) { UserQuestions = _userQuestions };
        }
    }

    /// <summary>Raises each counter to at least the value in <paramref name="snapshot"/> (a continuation never counts less than the pause did).</summary>
    public void RestoreAtLeast(RootRunBudgetSnapshot snapshot)
    {
        lock (_gate)
        {
            _toolCalls = Math.Max(_toolCalls, snapshot.ToolCalls);
            _iterations = Math.Max(_iterations, snapshot.Iterations);
            _paidToolCalls = Math.Max(_paidToolCalls, snapshot.PaidToolCalls);
            _costUsd = Math.Max(_costUsd, snapshot.CostUsd);
            _userQuestions = Math.Max(_userQuestions, snapshot.UserQuestions);
        }
    }

    /// <summary>Adds <paramref name="usd"/> (ignored when not positive) and returns the new total.</summary>
    public decimal AddCost(decimal usd) { lock (_gate) { if (usd > 0m) _costUsd += usd; return _costUsd; } }
}
