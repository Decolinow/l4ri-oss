using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Http;
using Lari.AI.Providers.VoiceStudio.Speech;
using Lari.AI.Providers.VoiceStudio.VoiceCloning;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.VoiceStudio.Tests;

internal static class Support
{
    public static byte[] Audio { get; } = [1, 2, 3, 4];

    public static VoiceStudioHttpTransport Transport(VoiceStudioOptions options, HttpMessageHandler handler)
        => new(options, new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });

    public static VoiceStudioSpeechSynthesisClient Speech(
        HttpMessageHandler handler, Action<VoiceStudioOptions>? configure = null)
    {
        var options = new VoiceStudioOptions();
        configure?.Invoke(options);
        return new VoiceStudioSpeechSynthesisClient(options, Transport(options, handler));
    }

    public static VoiceStudioVoiceCloningClient Cloning(
        HttpMessageHandler handler, Action<VoiceStudioOptions>? configure = null)
    {
        var options = new VoiceStudioOptions();
        configure?.Invoke(options);
        return new VoiceStudioVoiceCloningClient(options, Transport(options, handler));
    }

    public static FakeHttpMessageHandler AudioHandler()
        => new(_ => HttpResponses.Bytes(Audio, "audio/mpeg"));

    public static FakeHttpMessageHandler JsonHandler(string body)
        => new(_ => HttpResponses.Json(System.Net.HttpStatusCode.OK, body));

    /// <summary>Content whose length is not declared, so the client must count the streamed bytes.</summary>
    public sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>A handler that never answers until the request is cancelled.</summary>
    public sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    public sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw exception;
    }
}
