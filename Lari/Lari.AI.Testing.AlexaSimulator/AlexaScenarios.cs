using System.Text;

namespace Lari.AI.Testing.AlexaSimulator;

/// <summary>The valid requests and each invalid variation the endpoint has to tell apart.</summary>
public static class AlexaScenarios
{
    /// <summary>The largest body the endpoint takes.</summary>
    public const int MaxBodyBytes = 128 * 1024;

    /// <summary>The URL under which the stub serves the chain of the expired certificate.</summary>
    public const string ExpiredCertificateUrl = "https://s3.amazonaws.com/echo.api/sim-cert-expired.pem";

    /// <summary>The URL under which the stub serves the chain of the certificate with the wrong name.</summary>
    public const string WrongNameCertificateUrl = "https://s3.amazonaws.com/echo.api/sim-cert-wrong-san.pem";

    /// <summary>The URL under which the stub serves a chain that ends in another root.</summary>
    public const string UntrustedCertificateUrl = "https://s3.amazonaws.com/echo.api/sim-cert-untrusted.pem";

    /// <summary>Chain URLs that are accepted after normalization.</summary>
    public static IReadOnlyList<string> AcceptedCertificateUrls { get; } =
    [
        "https://s3.amazonaws.com/echo.api/sim-cert.pem",
        "https://s3.amazonaws.com:443/echo.api/sim-cert.pem",
        "https://s3.amazonaws.com/echo.api/../echo.api/sim-cert.pem",
    ];

    /// <summary>Chain URLs that must be refused before any download.</summary>
    public static IReadOnlyList<(string Name, string Url)> RejectedCertificateUrls { get; } =
    [
        ("scheme", "http://s3.amazonaws.com/echo.api/sim-cert.pem"),
        ("host", "https://notamazon.example.test/echo.api/sim-cert.pem"),
        ("host suffix", "https://s3.amazonaws.com.example.test/echo.api/sim-cert.pem"),
        ("path", "https://s3.amazonaws.com/invalid.path/sim-cert.pem"),
        ("path case", "https://s3.amazonaws.com/EcHo.aPi/sim-cert.pem"),
        ("path traversal", "https://s3.amazonaws.com/echo.api/../other/sim-cert.pem"),
        ("port", "https://s3.amazonaws.com:563/echo.api/sim-cert.pem"),
    ];

    /// <summary>
    /// Every scenario, freshly built, so the timestamps are current. <paramref name="untrusted"/> is a second chain
    /// whose root the verifier does not trust; pass the same one to <see cref="AlexaAmazonStub"/>.
    /// </summary>
    public static IReadOnlyList<AlexaScenario> All(AlexaRequestSimulator simulator, AlexaTestCertificates untrusted)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(untrusted);
        var options = simulator.Options;
        var certificates = simulator.Certificates;
        var scenarios = new List<AlexaScenario>();

        void Accept(string name, AlexaSimulatedRequest request)
            => scenarios.Add(new AlexaScenario(name, [request], AlexaExpectedOutcome.Accepted));

        void Reject(string name, AlexaCheck check, params AlexaSimulatedRequest[] requests)
            => scenarios.Add(new AlexaScenario(name, requests, AlexaExpectedOutcome.Rejected, check));

        AlexaSimulatedRequest Signed() => simulator.Create(simulator.Launch());

        AlexaSimulatedRequest Changed(Func<AlexaRequestSpec, AlexaRequestSpec> change)
            => simulator.Create(change(simulator.Launch()));

        AlexaSimulatedRequest SignedBy(AlexaSigningCertificate certificate, string url)
            => simulator.Create(simulator.Launch(), certificate, url);

        Accept("valid launch", Signed());
        Accept("valid ask", simulator.Create(simulator.Ask("apaga a luz da sala")));
        Accept("valid timestamp 149 s old", Changed(spec => spec with { TimestampOffset = TimeSpan.FromSeconds(-149) }));
        Accept("valid timestamp 149 s ahead", Changed(spec => spec with { TimestampOffset = TimeSpan.FromSeconds(149) }));
        foreach (var url in AcceptedCertificateUrls.Skip(1))
        {
            Accept($"valid certificate url {url}", SignedBy(certificates.Valid, url));
        }

        Reject("body too large", AlexaCheck.BodySize, Changed(spec => spec with { Padding = MaxBodyBytes }));

        Reject("certificate url missing", AlexaCheck.CertificateUrl, Signed() with { SignatureCertChainUrl = null });
        foreach (var (name, url) in RejectedCertificateUrls)
        {
            Reject($"certificate url with wrong {name}", AlexaCheck.CertificateUrl, SignedBy(certificates.Valid, url));
        }

        Reject("certificate expired", AlexaCheck.CertificateChain,
            SignedBy(certificates.Expired, ExpiredCertificateUrl));
        Reject("certificate with wrong subject alternative name", AlexaCheck.CertificateChain,
            SignedBy(certificates.WrongSubjectAlternativeName, WrongNameCertificateUrl));
        Reject("certificate from an untrusted root", AlexaCheck.CertificateChain,
            SignedBy(untrusted.Valid, UntrustedCertificateUrl));

        Reject("signature missing", AlexaCheck.Signature, Signed() with { Signature256 = null });
        Reject("signature not base64", AlexaCheck.Signature, Signed() with { Signature256 = "not base64 !" });
        Reject("signature from another key", AlexaCheck.Signature,
            SignedBy(untrusted.Valid, options.CertificateUrl.OriginalString));
        Reject("body changed after signing", AlexaCheck.Signature, Tamper(Signed(), options.Locale));

        Reject("timestamp 151 s old", AlexaCheck.Timestamp,
            Changed(spec => spec with { TimestampOffset = TimeSpan.FromSeconds(-151) }));
        Reject("timestamp 151 s ahead", AlexaCheck.Timestamp,
            Changed(spec => spec with { TimestampOffset = TimeSpan.FromSeconds(151) }));

        Reject("application id of another skill", AlexaCheck.ApplicationId,
            Changed(spec => spec with { ApplicationId = options.OtherSkillId }));

        var repeated = Signed();
        Reject("request id repeated", AlexaCheck.Replay, repeated, repeated);

        Reject("access token revoked", AlexaCheck.AccessToken,
            Changed(spec => spec with { AccessToken = options.RevokedAccessToken }));
        Reject("access token without the voice scope", AlexaCheck.AccessToken,
            Changed(spec => spec with { AccessToken = options.WrongScopeAccessToken }));
        scenarios.Add(new AlexaScenario(
            "access token missing",
            [Changed(spec => spec with { AccessToken = null })],
            AlexaExpectedOutcome.LinkAccountRequired,
            AlexaCheck.AccessToken));

        return scenarios;
    }

    // Same length and still valid JSON, so only the signature check can notice.
    private static AlexaSimulatedRequest Tamper(AlexaSimulatedRequest request, string locale)
    {
        var body = Encoding.UTF8.GetString(request.Body.Span);
        var changed = body.Replace($"\"locale\":\"{locale}\"", "\"locale\":\"xx-XX\"", StringComparison.Ordinal);
        if (changed == body)
        {
            throw new InvalidOperationException("The request body has no locale to change.");
        }

        return request with { Body = Encoding.UTF8.GetBytes(changed) };
    }
}
