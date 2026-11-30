namespace Lari.AI.Core.Identity.Ports;

/// <summary>Gives access to the identity under which the current work runs.</summary>
public interface ILariExecutionIdentityAccessor
{
    /// <summary>The tenant of the current work.</summary>
    string CurrentTenantId { get; }
    /// <summary>The user of the current work.</summary>
    string CurrentUserId { get; }
}
