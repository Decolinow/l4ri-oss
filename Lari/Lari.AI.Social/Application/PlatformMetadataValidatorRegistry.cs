namespace Lari.AI.Social.Application;

/// <summary>
/// Looks up the <see cref="IPlatformMetadataValidator"/> of a network and runs it. A network without a validator is
/// valid here: its adapter keeps validating its own keys. Two validators for the same network are a configuration
/// error and fail when the registry is built, not at the first publish.
/// </summary>
public sealed class PlatformMetadataValidatorRegistry
{
    private readonly Dictionary<string, IPlatformMetadataValidator> _validators = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Indexes the validators by network (case-insensitive).</summary>
    /// <param name="validators">The registered validators.</param>
    /// <exception cref="ArgumentNullException"><paramref name="validators"/> is null.</exception>
    /// <exception cref="InvalidOperationException">A validator declares no network, or two validators declare the same network.</exception>
    public PlatformMetadataValidatorRegistry(IEnumerable<IPlatformMetadataValidator> validators)
    {
        ArgumentNullException.ThrowIfNull(validators);

        foreach (var validator in validators)
        {
            var network = validator.Network?.Trim();
            if (string.IsNullOrEmpty(network))
            {
                throw new InvalidOperationException(
                    $"The platform metadata validator '{validator.GetType().Name}' declares no network.");
            }

            if (!_validators.TryAdd(network, validator))
            {
                throw new InvalidOperationException(
                    $"More than one platform metadata validator is registered for the network '{network}'.");
            }
        }
    }

    /// <summary>
    /// Validates the metadata for <paramref name="network"/> (trimmed, compared ignoring case). An unknown network and
    /// a null metadata dictionary are valid.
    /// </summary>
    public PlatformMetadataValidation Validate(string network, IReadOnlyDictionary<string, string>? metadata)
    {
        var issues = new List<PlatformMetadataIssue>();
        if (network is not null && _validators.TryGetValue(network.Trim(), out var validator))
        {
            validator.Validate(metadata, issues);
        }

        return new PlatformMetadataValidation(issues);
    }
}
