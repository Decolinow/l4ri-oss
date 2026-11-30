namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Who a generation call (image, speech, video, avatar) made in the current execution belongs to. A tool that calls a
/// generation client through the tenant-aware providers reaches a client that records its cost; the client reads the
/// user, session, run and agent from the ambient <see cref="GenerationUsageScope"/> that the tool invoker opened.
/// </summary>
/// <param name="TenantId">The tenant the operation runs for. A scope of another tenant than the client's is ignored.</param>
/// <param name="AgentId">The agent of the run; when it is unknown the recorder resolves it from <paramref name="RunId"/>.</param>
public sealed record GenerationUsageContext(
    string TenantId,
    string? UserId = null,
    string? SessionId = null,
    string? RunId = null,
    string? AgentId = null);

/// <summary>Ambient attribution of generation calls; flows with the async execution context and never leaks to the caller.</summary>
public static class GenerationUsageScope
{
    private static readonly AsyncLocal<GenerationUsageContext?> CurrentValue = new();

    /// <summary>The attribution of the operation in progress, or <c>null</c> outside any scope.</summary>
    public static GenerationUsageContext? Current => CurrentValue.Value;

    /// <summary>Opens a scope; disposing it restores the previous attribution.</summary>
    public static IDisposable Begin(GenerationUsageContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = CurrentValue.Value;
        CurrentValue.Value = context;
        return new Restore(previous);
    }

    private sealed class Restore(GenerationUsageContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentValue.Value = previous;
        }
    }
}
