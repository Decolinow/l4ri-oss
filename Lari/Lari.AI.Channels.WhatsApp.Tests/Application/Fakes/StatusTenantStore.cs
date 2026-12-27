using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;

/// <summary>A tenant catalog whose every tenant has the current <see cref="Status"/>.</summary>
public sealed class StatusTenantStore(TenantStatus status) : ITenantStore
{
    public TenantStatus Status { get; set; } = status;

    public ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<Tenant?>(new Tenant(tenantId, tenantId, Status, false, TestFixtures.Now, TestFixtures.Now));

    public ValueTask<IReadOnlyList<Tenant>> ListAsync(bool includeDeleted = false, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public ValueTask<Tenant> CreateAsync(Tenant tenant, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public ValueTask<Tenant> UpdateAsync(Tenant tenant, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public ValueTask<bool> SoftDeleteAsync(string tenantId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
