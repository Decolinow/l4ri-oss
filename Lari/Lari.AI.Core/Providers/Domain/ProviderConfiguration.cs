namespace Lari.AI.Core.Providers.Domain;

/// <summary>
/// The configuration of a model provider.
/// </summary>
/// <param name="Name">Provider name.</param>
/// <param name="ModelDefault">Model used when a request names none.</param>
/// <param name="ApiKey">The API key; <c>null</c> when the provider needs none or the key is kept elsewhere. It is redacted by <see cref="ToString"/>.</param>
/// <param name="BaseUrl">Endpoint of the provider; <c>null</c> for the provider default.</param>
/// <param name="Metadata">Provider-specific settings; <c>null</c> for none.</param>
/// <param name="IsEnabled">Whether the provider can be used. Default <c>true</c>.</param>
public sealed record ProviderConfiguration(
    string Name,
    string ModelDefault,
    string? ApiKey = null,
    string? BaseUrl = null,
    IDictionary<string, string>? Metadata = null,
    bool IsEnabled = true)
{
    /// <summary>
    /// Prints every member except <see cref="ApiKey"/>, which is redacted so the configuration can be logged safely.
    /// </summary>
    public override string ToString() =>
        $"ProviderConfiguration {{ Name = {Name}, ModelDefault = {ModelDefault}, ApiKey = {(ApiKey is null ? "null" : "<redacted>")}, BaseUrl = {BaseUrl}, Metadata = {(Metadata is null ? "null" : $"{Metadata.Count} entries")}, IsEnabled = {IsEnabled} }}";
}
