using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.GoogleGemini.Tests;

internal static class GeminiChatTestSupport
{
    public const string Model = GeminiOptions.DefaultChatModel;
    public const string GeneratePath = "/v1beta/models/" + Model + ":generateContent";
    public const string StreamPath = "/v1beta/models/" + Model + ":streamGenerateContent";

    public static GeminiChatClient NewChat(FakeHttpMessageHandler handler, Action<GeminiOptions>? configure = null)
        => new(GeminiTestSupport.Options(configure), new HttpClient(handler));

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => HttpResponses.Json(status, body);

    public static HttpResponseMessage Sse(params string[] events)
    {
        var body = string.Concat(events.Select(e => "data: " + e + "\r\n\r\n"));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
        };
    }

    /// <summary>A one-candidate answer with the given parts JSON, finish reason and usage.</summary>
    public static string Answer(string partsJson, string finish = "STOP", string? usage = null, string? extra = null)
        => "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[" + partsJson + "]},\"finishReason\":\"" + finish + "\",\"index\":0}],"
            + (usage is null ? string.Empty : "\"usageMetadata\":" + usage + ",")
            + extra
            + "\"modelVersion\":\"" + Model + "-001\",\"responseId\":\"resp-1\",\"futureField\":{\"x\":1}}";

    public static ChatMessage User(string text) => new(ChatRole.User, text);

    public static JsonElement Body(FakeHttpMessageHandler handler, int index = 0)
    {
        RecordedRequest request;
        lock (handler.Requests) request = handler.Requests[index];
        return JsonDocument.Parse(request.Body).RootElement.Clone();
    }

    public static RecordedRequest Request(FakeHttpMessageHandler handler, int index = 0)
    {
        lock (handler.Requests) return handler.Requests[index];
    }

    public static async Task<List<ChatResponseUpdate>> Collect(IAsyncEnumerable<ChatResponseUpdate> updates)
    {
        var list = new List<ChatResponseUpdate>();
        await foreach (var update in updates)
        {
            list.Add(update);
        }

        return list;
    }
}
