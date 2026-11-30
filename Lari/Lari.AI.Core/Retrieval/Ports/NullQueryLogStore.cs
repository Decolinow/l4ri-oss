using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// No-op <see cref="IQueryLogStore"/> used when no graph storage is
/// registered. Same graceful-degradation shape as
/// <see cref="NullGraphDocumentStore"/>: the runtime can depend on
/// <c>IQueryLogStore</c> unconditionally.
/// </summary>
public sealed class NullQueryLogStore : IQueryLogStore
{
    /// <summary>Always <c>null</c>.</summary>
    public ModuleCategory? RequiredCategory => null;

    /// <summary>Does nothing.</summary>
    public Task RecordSearchAsync(QueryLogEntry entry, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
