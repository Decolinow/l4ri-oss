namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Who a supporting model call (query expansion, reranking, entity extraction) is made for. The retrieval and memory
/// pipelines call their models through ports that carry no tenant, so the entry point of an operation opens a
/// <see cref="ModelCallUsageScope"/> and the usage recorder attributes every model call made inside it.
/// </summary>
public sealed record ModelCallAttribution(
    string TenantId,
    string? UserId = null,
    string? SessionId = null,
    string? RunId = null,
    string? AgentId = null,
    string? ModuleName = null,
    string? Collection = null,
    string? RootRunId = null,
    string? AgentName = null,
    string? BrandId = null);

/// <summary>Ambient attribution for supporting model calls; flows with the async execution context and never leaks to the caller.</summary>
public static class ModelCallUsageScope
{
    private static readonly AsyncLocal<ModelCallAttribution?> CurrentValue = new();

    /// <summary>The attribution of the operation in progress, or <c>null</c> outside any scope.</summary>
    public static ModelCallAttribution? Current => CurrentValue.Value;

    /// <summary>
    /// Opens a scope; disposing it restores the previous attribution. A scope opened inside another scope of the same
    /// tenant keeps who the outer one named: the user, session, run and agent that the inner attribution leaves empty are
    /// taken from the outer scope, so a request or tool call that opens the outer scope is billed for everything the
    /// retrieval and memory pipelines do below it, however many scopes they open themselves.
    /// </summary>
    public static IDisposable Begin(ModelCallAttribution attribution)
    {
        ArgumentNullException.ThrowIfNull(attribution);
        var previous = CurrentValue.Value;
        if (previous is not null && string.Equals(previous.TenantId, attribution.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            attribution = attribution with
            {
                UserId = attribution.UserId ?? previous.UserId,
                SessionId = attribution.SessionId ?? previous.SessionId,
                RunId = attribution.RunId ?? previous.RunId,
                AgentId = attribution.AgentId ?? previous.AgentId,
                // The name belongs to the agent it was resolved for: it is taken from the outer scope only when the agent is the outer one too.
                AgentName = attribution.AgentName ?? (attribution.AgentId is null || attribution.AgentId == previous.AgentId ? previous.AgentName : null),
                RootRunId = attribution.RootRunId ?? previous.RootRunId,
                BrandId = attribution.BrandId ?? previous.BrandId
            };
        }

        CurrentValue.Value = attribution;
        return new Restore(previous);
    }

    /// <summary>
    /// Opens the scope of a tool call: the tenant, user, session and run of the invocation (an empty value is no value) and,
    /// when the caller resolved it, the agent that made the call. A delegated child has no session of its own: its calls belong to
    /// the parent's session (<c>WorkspaceSessionId</c>) and to the root run of the delegation tree.
    /// </summary>
    public static IDisposable BeginForTool(Lari.AI.Core.Tools.Domain.ToolInvocationContext context, string? agentId = null, string? agentName = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Begin(new ModelCallAttribution(
            context.TenantId,
            string.IsNullOrWhiteSpace(context.UserId) ? null : context.UserId,
            !string.IsNullOrWhiteSpace(context.SessionId) ? context.SessionId
                : string.IsNullOrWhiteSpace(context.WorkspaceSessionId) ? null : context.WorkspaceSessionId,
            context.RunId.Value == Guid.Empty ? null : context.RunId.Value.ToString(),
            agentId,
            RootRunId: context.RootRunId is { } root && root.Value != Guid.Empty ? root.Value.ToString() : null,
            AgentName: agentName,
            BrandId: string.IsNullOrWhiteSpace(context.BrandId) ? null : context.BrandId));
    }

    /// <summary>
    /// The ambient attribution when it belongs to <paramref name="tenantId"/>, otherwise <c>null</c>: a user named by the
    /// scope of one tenant is never attributed to the usage of another.
    /// </summary>
    public static ModelCallAttribution? CurrentFor(string? tenantId)
        => CurrentValue.Value is { } current && string.Equals(current.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            ? current
            : null;

    private sealed class Restore(ModelCallAttribution? previous) : IDisposable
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
