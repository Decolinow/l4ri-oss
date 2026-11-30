namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>
/// The vector write of a saved memory could not be made now and is worth retrying later: a used-up budget (<see cref="BudgetBlocked"/>),
/// an unreachable vector store (<see cref="StoreUnavailable"/>) or an embedding provider error (<see cref="ProviderError"/>). The
/// memory service keeps the memory in the full-text tier and queues a vector job instead of failing the save. The message never
/// carries memory text or a provider message; the cause is the inner exception, for the log.
/// </summary>
public sealed class MemoryVectorWriteDeferredException : Exception
{
    /// <summary>Reason: a budget is used up.</summary>
    public const string BudgetBlocked = "budget_blocked";
    /// <summary>Reason: the vector store cannot be reached.</summary>
    public const string StoreUnavailable = "store_unavailable";
    /// <summary>Reason: the embedding provider returned an error.</summary>
    public const string ProviderError = "provider_error";

    /// <summary>Creates the exception with the reason; the cause is the inner exception.</summary>
    public MemoryVectorWriteDeferredException(string reason, Exception? innerException = null)
        : base($"The vector write was deferred: {reason}.", innerException)
    {
        Reason = reason;
    }

    /// <summary>One of <see cref="BudgetBlocked"/>, <see cref="StoreUnavailable"/> and <see cref="ProviderError"/>.</summary>
    public string Reason { get; }
}

/// <summary>The vector store refused or failed a write (the wrapper keeps the store's own exception as the inner one).</summary>
internal sealed class MemoryVectorStoreWriteException(Exception inner)
    : Exception("The vector store could not write the memory.", inner);
