using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Lari.AI.Testing.AlexaSimulator.Tests;

/// <summary>
/// The checks of the skill endpoint, written plainly, to prove that each scenario is wrong in exactly the way it says.
/// </summary>
internal sealed class ReferenceVerifier(
    AlexaSimulatorOptions options,
    X509Certificate2 trustedRoot,
    HttpClient amazon,
    TimeProvider timeProvider)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public async Task<AlexaCheck> VerifyAsync(AlexaSimulatedRequest request, CancellationToken cancellationToken)
    {
        if (request.Body.Length > AlexaScenarios.MaxBodyBytes)
        {
            return AlexaCheck.BodySize;
        }

        if (!Uri.TryCreate(request.SignatureCertChainUrl, UriKind.Absolute, out var url)
            || url.Scheme != "https"
            || url.Host != "s3.amazonaws.com"
            || url.Port != 443
            || !url.AbsolutePath.StartsWith("/echo.api/", StringComparison.Ordinal))
        {
            return AlexaCheck.CertificateUrl;
        }

        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(await amazon.GetStringAsync(url, cancellationToken));
        var signer = certificates[0];
        var named = signer.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(extension => extension.EnumerateDnsNames())
            .Contains(AlexaTestCertificates.AlexaDnsName);
        if (!named || !ChainsTo(certificates, trustedRoot, timeProvider.GetUtcNow()))
        {
            return AlexaCheck.CertificateChain;
        }

        var signature = new byte[512];
        using var key = signer.GetRSAPublicKey()!;
        if (request.Signature256 is null
            || !Convert.TryFromBase64String(request.Signature256, signature, out var length)
            || !key.VerifyData(
                request.Body.Span, signature.AsSpan(0, length), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            return AlexaCheck.Signature;
        }

        using var body = JsonDocument.Parse(request.Body);
        var content = body.RootElement.GetProperty("request");
        var system = body.RootElement.GetProperty("context").GetProperty("System");
        if ((content.GetProperty("timestamp").GetDateTimeOffset() - timeProvider.GetUtcNow()).Duration()
            > TimeSpan.FromSeconds(150))
        {
            return AlexaCheck.Timestamp;
        }

        if (system.GetProperty("application").GetProperty("applicationId").GetString() != options.SkillId)
        {
            return AlexaCheck.ApplicationId;
        }

        if (!_seen.Add(content.GetProperty("requestId").GetString()!))
        {
            return AlexaCheck.Replay;
        }

        return system.GetProperty("user").TryGetProperty("accessToken", out var token)
            && token.GetString() == options.AccessToken
                ? AlexaCheck.None
                : AlexaCheck.AccessToken;
    }

    /// <summary>With no root given, the trust is the one of the machine, as in production.</summary>
    public static bool ChainsTo(X509Certificate2Collection certificates, X509Certificate2? root, DateTimeOffset at)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = at.UtcDateTime;
        if (root is not null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
        }

        chain.ChainPolicy.ExtraStore.AddRange(certificates);
        return chain.Build(certificates[0]);
    }
}
