namespace Lari.AI.Core.Home.Domain;

/// <summary>Who a list of granted entities belongs to: one user, or everyone with a profile. Nothing is granted by default.</summary>
public sealed record HomeGrantSubject
{
    private HomeGrantSubject(string? userId, HomeProfile? profile)
    {
        UserId = userId;
        Profile = profile;
    }

    /// <summary>The list of one user.</summary>
    public static HomeGrantSubject User(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return new HomeGrantSubject(userId, null);
    }

    /// <summary>The list of a profile.</summary>
    public static HomeGrantSubject For(HomeProfile profile) => new(null, profile);

    /// <summary>The user, for a user list.</summary>
    public string? UserId { get; }

    /// <summary>The profile, for a profile list.</summary>
    public HomeProfile? Profile { get; }
}

/// <summary>What an administrator decided about one entity, for the whole tenant.</summary>
/// <param name="EntityId">The entity.</param>
public sealed record HomeEntitySettings(string EntityId)
{
    /// <summary>A higher class than the classifier gives; a lower value has no effect.</summary>
    public HomeRiskClass? RaisedRisk { get; init; }

    /// <summary>When an administrator first saw the entity; <c>null</c> for a new one.</summary>
    public DateTimeOffset? ReviewedAt { get; init; }
}
