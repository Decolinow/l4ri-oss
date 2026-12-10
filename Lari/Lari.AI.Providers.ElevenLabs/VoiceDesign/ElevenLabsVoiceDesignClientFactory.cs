using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Speech;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ElevenLabs.VoiceDesign;

/// <summary>Builds the ElevenLabs voice design client from the tenant's module parameters.</summary>
public sealed class ElevenLabsVoiceDesignClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<ElevenLabsHostPolicy>? hostPolicy = null) : IVoiceDesignClientFactory
{
    /// <inheritdoc />
    public string ModuleName => ElevenLabsMediaServiceExtensions.ModuleName;

    /// <inheritdoc />
    /// <remarks>
    /// Builds the options like the speech factory does, so it throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> for a missing <c>ApiKey</c>
    /// and an <see cref="ArgumentException"/> for a BaseUrl that is not an https URL on an allowed host.
    /// </remarks>
    public IVoiceDesignClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new ElevenLabsVoiceDesignClient(
            ElevenLabsSpeechSynthesisClientFactory.BuildOptions(config, hostPolicy?.Value),
            httpClientFactory.CreateClient(ElevenLabsMediaServiceExtensions.HttpClientName));
}
