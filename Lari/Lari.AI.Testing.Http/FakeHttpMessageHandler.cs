namespace Lari.AI.Testing.Http;

/// <summary>
/// Records every request and answers it with the supplied responder. The body is read before the responder runs,
/// because the client disposes the request after the call.
/// </summary>
/// <param name="responder">Builds the response for a request.</param>
public sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    /// <summary>The requests received so far, in order.</summary>
    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        var bytes = Array.Empty<byte>();
        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (Requests)
        {
            Requests.Add(new RecordedRequest(
                request.Method, request.RequestUri, headers, System.Text.Encoding.UTF8.GetString(bytes), bytes));
        }

        return responder(request);
    }
}
