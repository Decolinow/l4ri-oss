using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>The default <see cref="ILariExecutionIdentityAccessor"/>.</summary>
public sealed class DefaultExecutionIdentityAccessor : ILariExecutionIdentityAccessor
{
    /// <inheritdoc />
    public string CurrentTenantId => "default-tenant";
    /// <inheritdoc />
    public string CurrentUserId => "default-user";
}
