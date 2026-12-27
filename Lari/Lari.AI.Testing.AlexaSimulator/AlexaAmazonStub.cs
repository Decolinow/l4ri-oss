using System.Collections.Concurrent;
using System.Net;

namespace Lari.AI.Testing.AlexaSimulator;

/// <summary>A progressive response the skill sent.</summary>
public sealed record AlexaDirective(string Body, string? Authorization);

/// <summary>
/// Stands in for Amazon as the message handler of the channel's HTTP client: serves the test chains and records
/// progressive responses. It never forwards a request. The chain is also served under every refused URL, so a
/// refusal can only come from the URL check.
/// </summary>
public sealed class AlexaAmazonStub : HttpMessageHandler
{
    private readonly Dictionary<string, string> _chains = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Uri> _downloads = new();
    private readonly ConcurrentQueue<AlexaDirective> _directives = new();
    private readonly Uri _directivesUrl;

    public AlexaAmazonStub(AlexaRequestSimulator simulator, AlexaTestCertificates untrusted)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(untrusted);
        var valid = simulator.Certificates.Valid.ChainPem;
        foreach (var url in AlexaScenarios.AcceptedCertificateUrls
                     .Concat(AlexaScenarios.RejectedCertificateUrls.Select(item => item.Url))
                     .Append(simulator.Options.CertificateUrl.OriginalString))
        {
            _chains[Key(new Uri(url))] = valid;
        }

        _chains[Key(new Uri(AlexaScenarios.ExpiredCertificateUrl))] = simulator.Certificates.Expired.ChainPem;
        _chains[Key(new Uri(AlexaScenarios.WrongNameCertificateUrl))] =
            simulator.Certificates.WrongSubjectAlternativeName.ChainPem;
        _chains[Key(new Uri(AlexaScenarios.UntrustedCertificateUrl))] = untrusted.Valid.ChainPem;
        _directivesUrl = new Uri(simulator.Options.ApiEndpoint, "/v1/directives");
    }

    /// <summary>The chain URLs asked for, in order.</summary>
    public IReadOnlyCollection<Uri> Downloads => _downloads.ToArray();

    public IReadOnlyCollection<AlexaDirective> Directives => _directives.ToArray();

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var url = request.RequestUri ?? throw new InvalidOperationException("The request has no URL.");
        if (request.Method == HttpMethod.Get && _chains.TryGetValue(Key(url), out var chain))
        {
            _downloads.Enqueue(url);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(chain) };
        }

        if (request.Method == HttpMethod.Post && url == _directivesUrl && request.Content is not null)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _directives.Enqueue(new AlexaDirective(body, request.Headers.Authorization?.ToString()));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static string Key(Uri url)
    {
        var path = url.AbsolutePath;
        while (path.Contains("//", StringComparison.Ordinal))
        {
            path = path.Replace("//", "/", StringComparison.Ordinal);
        }

        return url.GetLeftPart(UriPartial.Authority) + path;
    }
}
