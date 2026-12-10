using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.VoiceStudio.Speech;

/// <summary>
/// Builds a VoiceStudio speech client from the tenant's module parameters. The base URL is checked against the
/// operator's <see cref="VoiceStudioHostPolicy"/> before a client exists, so a rejected address never carries the key.
/// </summary>
public sealed class VoiceStudioSpeechSynthesisClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<VoiceStudioHostPolicy>? hostPolicy = null) : ISpeechSynthesisClientFactory
{
    /// <inheritdoc />
    public string ModuleName => VoiceStudioMediaServiceExtensions.ModuleName;

    /// <inheritdoc />
    /// <remarks>
    /// Throws an <see cref="ArgumentException"/> when the BaseUrl is not accepted by the host policy, and a <see cref="LariException"/> of
    /// category <see cref="LariErrorCategory.InvalidRequest"/> when the output format is not supported or a limit is not positive.
    /// </remarks>
    public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = VoiceStudioConfigReader.Build(config, hostPolicy?.Value);
        return new VoiceStudioSpeechSynthesisClient(
            options,
            new VoiceStudioHttpTransport(options, httpClientFactory.CreateClient(VoiceStudioMediaServiceExtensions.HttpClientName)));
    }
}
