namespace Lari.AI.Social.Application;

/// <summary>One problem found in the platform metadata of a publish.</summary>
/// <param name="Key">The metadata key that has the problem.</param>
/// <param name="Code">A stable machine-readable code, used as the <c>ErrorCode</c> of a failed publish.</param>
/// <param name="Message">An English description without any secret.</param>
public sealed record PlatformMetadataIssue(string Key, string Code, string Message);

/// <summary>The outcome of <see cref="PlatformMetadataValidatorRegistry.Validate"/>.</summary>
public sealed record PlatformMetadataValidation(IReadOnlyList<PlatformMetadataIssue> Issues)
{
    /// <summary>True when no issue was found.</summary>
    public bool IsValid => Issues.Count == 0;

    /// <summary>The first issue, or null when the metadata is valid.</summary>
    public PlatformMetadataIssue? First => Issues.Count == 0 ? null : Issues[0];
}
