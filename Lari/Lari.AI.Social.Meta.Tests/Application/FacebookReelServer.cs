using System.Net;
using Lari.AI.Testing.Http;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// A scripted fake of the Facebook Reel endpoints: <c>video_reels</c> start and finish, the upload host and the
/// <c>status</c> read. Each route answers from a queue (the last entry repeats), so a test describes the whole exchange
/// without any network.
/// </summary>
internal sealed class FacebookReelServer
{
    public const string VideoId = "video-777";

    public Queue<HttpResponseMessage> Start { get; } = new();

    public Queue<HttpResponseMessage> Upload { get; } = new();

    public Queue<HttpResponseMessage> Status { get; } = new();

    public Queue<HttpResponseMessage> Finish { get; } = new();

    public List<string> Calls { get; } = [];

    public FacebookReelServer()
    {
        Start.Enqueue(Json($$"""{"video_id":"{{VideoId}}","upload_url":"https://rupload.facebook.com/video-upload/v27.0/{{VideoId}}"}"""));
        Upload.Enqueue(Json("""{"success":true}"""));
        Status.Enqueue(Json("""{"status":{"video_status":"upload_complete"}}"""));
        Finish.Enqueue(Json("""{"success":true}"""));
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => HttpResponses.Json(status, body);

    public static HttpResponseMessage StatusOf(string videoStatus)
        => Json($$$"""{"status":{"video_status":"{{{videoStatus}}}"}}""");

    public HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (uri.Host == "rupload.facebook.com" || uri.Host.EndsWith("example.com", StringComparison.Ordinal))
        {
            Calls.Add($"UPLOAD {uri.Host}{uri.AbsolutePath}");
            return Next(Upload);
        }

        if (request.Method == HttpMethod.Get)
        {
            Calls.Add($"STATUS {uri.AbsolutePath}{uri.Query}");
            return Next(Status);
        }

        var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (body.Contains("\"upload_phase\":\"start\"", StringComparison.Ordinal))
        {
            Calls.Add("START");
            return Next(Start);
        }

        Calls.Add("FINISH");
        return Next(Finish);
    }

    private static HttpResponseMessage Next(Queue<HttpResponseMessage> queue)
    {
        var response = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
        // A repeated response must be readable again, so a copy is handed out.
        var copy = new HttpResponseMessage(response.StatusCode);
        var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        copy.Content = new StringContent(text, System.Text.Encoding.UTF8, "application/json");
        return copy;
    }
}
