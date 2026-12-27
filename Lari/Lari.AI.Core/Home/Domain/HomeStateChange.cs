namespace Lari.AI.Core.Home.Domain;

/// <summary>A change the home reported.</summary>
/// <param name="EntityId">The entity that changed.</param>
/// <param name="Entity">The entity after the change; <c>null</c> when it was removed.</param>
public sealed record HomeStateChange(string EntityId, HomeEntity? Entity);
