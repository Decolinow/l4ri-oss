namespace Lari.AI.Testing.Http;

/// <summary>One request seen by <see cref="FakeHttpMessageHandler"/>, captured before the client disposes it.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Uri">The request URI.</param>
/// <param name="Headers">Request and content headers, case-insensitive, values joined with a comma.</param>
/// <param name="Body">The body decoded as text, empty when there was none.</param>
/// <param name="BodyBytes">The raw body, empty when there was none.</param>
public sealed record RecordedRequest(
    HttpMethod Method,
    Uri? Uri,
    IReadOnlyDictionary<string, string> Headers,
    string Body,
    byte[] BodyBytes)
{
    /// <summary>Returns the value of a header, or null when the request did not carry it.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}
