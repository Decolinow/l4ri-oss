using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>
/// Opens the <see cref="GenerationUsageScope"/> of a tool call (tenant, user, session and run of its
/// <see cref="ToolInvocationContext"/>) around the tool, so a generation client the tool resolves from a tenant-aware provider
/// records its cost against the person, session and run that asked for it. It adds nothing else to the call.
/// </summary>
public sealed class GenerationScopedToolInvoker(IToolInvoker inner) : IToolInvoker
{
    /// <inheritdoc />
    public async ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var scope = GenerationUsageScope.Begin(new GenerationUsageContext(
            context.TenantId,
            string.IsNullOrWhiteSpace(context.UserId) ? null : context.UserId,
            string.IsNullOrWhiteSpace(context.SessionId) ? null : context.SessionId,
            context.RunId.Value == Guid.Empty ? null : context.RunId.Value.ToString()));
        // Embeddings and supporting model calls (retrieval, memory) that the tool makes are billed to the same person, session and run.
        using var modelScope = ModelCallUsageScope.BeginForTool(context);
        return await inner.InvokeAsync(context, cancellationToken).ConfigureAwait(false);
    }
}
