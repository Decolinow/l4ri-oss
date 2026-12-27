using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Providers.LocalSpeech.Configuration;
using Lari.AI.Providers.LocalSpeech.Speech;
using Lari.AI.Providers.LocalSpeech.Transcription;
using Lari.AI.Providers.LocalSpeech.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.LocalSpeech;

/// <summary>
/// Builds the speech, transcription and streaming transcription clients of the voice-realtime service from the tenant's
/// module parameters. The base URL is checked against the operator's <see cref="LocalSpeechHostPolicy"/> before a client
/// exists, so a refused address never receives the token.
/// </summary>
public sealed class LocalSpeechClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<LocalSpeechHostPolicy>? hostPolicy = null)
    : ISpeechSynthesisClientFactory, ITranscriptionClientFactory, IStreamingTranscriptionClientFactory
{
    /// <summary>Name of the module the factory serves.</summary>
    public string ModuleName => LocalSpeechServiceExtensions.ModuleName;

    ISpeechSynthesisClient ISpeechSynthesisClientFactory.CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var connection = Connect(config);
        return new LocalSpeechSynthesisClient(connection, Transport(connection));
    }

    ITranscriptionClient ITranscriptionClientFactory.CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var connection = Connect(config);
        return new LocalSpeechTranscriptionClient(connection, Transport(connection));
    }

    IStreamingTranscriptionClient IStreamingTranscriptionClientFactory.CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new LocalSpeechStreamingTranscriptionClient(Connect(config));

    private LocalSpeechConnection Connect(IReadOnlyDictionary<string, string> config)
        => LocalSpeechConfigReader.Build(config, hostPolicy?.Value);

    private LocalSpeechTransport Transport(LocalSpeechConnection connection)
        => new(connection, httpClientFactory.CreateClient(LocalSpeechServiceExtensions.HttpClientName));
}
