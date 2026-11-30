using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Lari.AI.Testing.Http;

/// <summary>Builders for canned responses.</summary>
public static class HttpResponses
{
    /// <summary>A response with a JSON body.</summary>
    public static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A 200 response with a binary body.</summary>
    public static HttpResponseMessage Bytes(byte[] content, string contentType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return response;
    }

    /// <summary>A response with no body and an optional <c>Retry-After</c> delay.</summary>
    public static HttpResponseMessage Status(HttpStatusCode status, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status);
        if (retryAfter is not null)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value);
        }

        return response;
    }
}
