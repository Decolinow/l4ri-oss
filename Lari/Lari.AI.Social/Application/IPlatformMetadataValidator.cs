namespace Lari.AI.Social.Application;

/// <summary>
/// The metadata rules of one network. A validator examines only the keys of its own network and ignores every other
/// key, so one metadata bag can be sent to several networks. Adapter packages implement it for their network and
/// register it with <see cref="PlatformMetadataValidatorRegistration.AddPlatformMetadataValidator{TValidator}"/>.
/// </summary>
public interface IPlatformMetadataValidator
{
    /// <summary>The lower-case network id the rules belong to, for example <c>facebook</c>.</summary>
    string Network { get; }

    /// <summary>Adds one issue to <paramref name="issues"/> for every problem found in the keys of this network.</summary>
    void Validate(IReadOnlyDictionary<string, string>? metadata, ICollection<PlatformMetadataIssue> issues);
}
