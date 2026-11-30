namespace Lari.AI.Social.TikTok.Domain;

/// <summary>What the creator account allows, as answered by the creator-info query.</summary>
/// <param name="PrivacyLevelOptions">The privacy levels the creator may use for a post.</param>
/// <param name="MaxVideoPostDurationSeconds">The longest video the creator may post, when reported.</param>
/// <param name="CommentDisabled">The creator turned comments off.</param>
/// <param name="DuetDisabled">Duets are not available for this creator.</param>
/// <param name="StitchDisabled">Stitches are not available for this creator.</param>
public sealed record TikTokCreatorInfo(
    IReadOnlyList<string> PrivacyLevelOptions,
    int? MaxVideoPostDurationSeconds,
    bool CommentDisabled,
    bool DuetDisabled,
    bool StitchDisabled);
