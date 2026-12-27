using System.Net;
using System.Text;

namespace Lari.Samples.ThreadsPublishing;

/// <summary>
/// An in-process fake of the Threads publishing routes: create a container, read its status, publish it. It replaces the
/// HTTP handler of the adapter's client, so no socket is opened and nothing leaves the machine.
/// </summary>
public sealed class FakeThreadsApi : HttpMessageHandler
{
    private int _containers;
    private int _posts;

    /// <summary>The method and path of every request, in order.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Containers created.</summary>
    public int Containers => _containers;

    /// <summary>Posts that really went out.</summary>
    public int Posts => _posts;

    /// <summary>How many status reads answer <c>IN_PROGRESS</c> before <c>FINISHED</c>.</summary>
    public int PendingStatusReads { get; set; }

    /// <summary>Makes the next publish call fail with a 500.</summary>
    public bool FailNextPublish { get; set; }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add($"{request.Method} {path}");
        if (request.Method == HttpMethod.Get)
        {
            var status = PendingStatusReads-- > 0 ? "IN_PROGRESS" : "FINISHED";
            return Answer(HttpStatusCode.OK, $$"""{"status":"{{status}}"}""");
        }

        if (path.EndsWith("/threads_publish", StringComparison.Ordinal))
        {
            if (FailNextPublish)
            {
                FailNextPublish = false;
                return Answer(HttpStatusCode.InternalServerError, """{"error":{"message":"simulated"}}""");
            }

            return Answer(HttpStatusCode.OK, $$"""{"id":"{{9000 + ++_posts}}"}""");
        }

        return Answer(HttpStatusCode.OK, $$"""{"id":"{{5000 + ++_containers}}"}""");
    }

    private static Task<HttpResponseMessage> Answer(HttpStatusCode status, string json)
        => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
}
