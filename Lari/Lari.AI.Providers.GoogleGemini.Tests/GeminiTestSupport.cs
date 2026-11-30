using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.GoogleGemini.Tests;

internal static class GeminiTestSupport
{
    /// <summary>A made-up key. It is long enough for prefix redaction to apply.</summary>
    public const string ApiKey = "AIzaSyTESTKEY0123456789abcdef";

    public const string ApiHost = "generativelanguage.googleapis.com";
    public const string InteractionsPath = "/v1beta/interactions";

    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    public static GeminiOptions Options(Action<GeminiOptions>? configure = null)
    {
        var options = new GeminiOptions { ApiKey = ApiKey, RetryBaseDelaySeconds = 0, PollIntervalSeconds = 0, MaxPollAttempts = 5 };
        configure?.Invoke(options);
        return options;
    }

    public static GeminiImageClient ImageClient(FakeHttpMessageHandler handler, GeminiOptions? options = null)
        => new(options ?? Options(), new HttpClient(handler));

    public static GeminiVideoClient VideoClient(FakeHttpMessageHandler handler, GeminiOptions? options = null)
        => new(options ?? Options(), new HttpClient(handler));

    public static HttpResponseMessage Fixture(HttpStatusCode status, string name)
        => HttpResponses.Json(status, FixtureFile.ReadText(name));

    public static HttpResponseMessage Ok(string name) => Fixture(HttpStatusCode.OK, name);

    /// <summary>Answers each request with the next scripted response; the last one repeats. The request is passed to the script.</summary>
    public static FakeHttpMessageHandler Script(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
    {
        var index = 0;
        return new FakeHttpMessageHandler(request =>
        {
            var current = responses[Math.Min(Interlocked.Increment(ref index) - 1, responses.Length - 1)];
            return current(request);
        });
    }

    public static Func<HttpRequestMessage, HttpResponseMessage> Respond(HttpStatusCode status, string fixture)
        => _ => Fixture(status, fixture);

    public static Func<HttpRequestMessage, HttpResponseMessage> RespondOk(string fixture) => Respond(HttpStatusCode.OK, fixture);

    public static JsonDocument Body(RecordedRequest request) => JsonDocument.Parse(request.Body);

    public static byte[] Mp4(bool audio, bool video = true, uint timescale = 1000, uint duration = 8000)
    {
        var tracks = new List<byte[]>();
        if (video)
        {
            tracks.Add(Box("trak", Box("mdia", Hdlr("vide"))));
        }

        if (audio)
        {
            tracks.Add(Box("trak", Box("mdia", Hdlr("soun"))));
        }

        var mvhd = new List<byte>();
        mvhd.AddRange(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        mvhd.AddRange(BigEndian(timescale));
        mvhd.AddRange(BigEndian(duration));
        mvhd.AddRange(new byte[80]);
        var moov = Box("moov", [.. Box("mvhd", [.. mvhd]), .. tracks.SelectMany(t => t)]);
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom").Concat(new byte[4]).Concat(Encoding.ASCII.GetBytes("isom")).ToArray());
        return [.. ftyp, .. moov, .. Box("mdat", new byte[16])];
    }

    private static byte[] Hdlr(string handler)
        => Box("hdlr", [.. new byte[8], .. Encoding.ASCII.GetBytes(handler), .. new byte[12], 0]);

    private static byte[] Box(string type, byte[] payload)
        => [.. BigEndian((uint)(payload.Length + 8)), .. Encoding.ASCII.GetBytes(type), .. payload];

    private static byte[] BigEndian(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    public static HttpResponseMessage Mp4Response(bool audio = true, uint duration = 8000)
        => HttpResponses.Bytes(Mp4(audio, duration: duration), "video/mp4");
}
