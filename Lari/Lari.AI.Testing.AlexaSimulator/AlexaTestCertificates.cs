using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Lari.AI.Testing.AlexaSimulator;

/// <summary>A signing certificate with its private key and the PEM chain served for it.</summary>
public sealed class AlexaSigningCertificate : IDisposable
{
    private readonly RSA _key;

    internal AlexaSigningCertificate(RSA key, X509Certificate2 certificate, string chainPem)
    {
        _key = key;
        Certificate = certificate;
        ChainPem = chainPem;
    }

    /// <summary>The public certificate, without the private key.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>Signing certificate, intermediate and root, in that order.</summary>
    public string ChainPem { get; }

    /// <summary>The base64 value of the <c>Signature-256</c> header for the exact body bytes.</summary>
    public string Sign(ReadOnlySpan<byte> body)
        => Convert.ToBase64String(_key.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    /// <inheritdoc />
    public void Dispose()
    {
        _key.Dispose();
        Certificate.Dispose();
    }
}

/// <summary>
/// A certificate chain made in memory for one test run. Its root is self-signed, lives only in this object and is never
/// written to a certificate store, so a verifier that uses the system trust rejects it. A test accepts it only by
/// giving <see cref="Root"/> to the verifier as its trusted root.
/// </summary>
public sealed class AlexaTestCertificates : IDisposable
{
    /// <summary>The name Amazon puts in the signing certificate.</summary>
    public const string AlexaDnsName = "echo-api.amazon.com";

    private readonly RSA _rootKey = RSA.Create(2048);
    private readonly RSA _intermediateKey = RSA.Create(2048);
    private readonly X509Certificate2 _rootWithKey;
    private readonly X509Certificate2 _intermediate;
    private readonly X509Certificate2 _intermediateWithKey;

    public AlexaTestCertificates(TimeProvider? timeProvider = null)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var run = Guid.NewGuid().ToString("N");

        var rootRequest = Request($"CN=Lari Alexa Simulator TEST ONLY Root {run}", _rootKey);
        AddAuthorityExtensions(rootRequest);
        _rootWithKey = rootRequest.CreateSelfSigned(now.AddYears(-10), now.AddYears(10));
        Root = X509CertificateLoader.LoadCertificate(_rootWithKey.RawData);

        var intermediateRequest = Request($"CN=Lari Alexa Simulator TEST ONLY Intermediate {run}", _intermediateKey);
        AddAuthorityExtensions(intermediateRequest);
        intermediateRequest.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_rootWithKey, true, false));
        _intermediate = intermediateRequest.Create(_rootWithKey, now.AddYears(-5), now.AddYears(5), SerialNumber());
        _intermediateWithKey = _intermediate.CopyWithPrivateKey(_intermediateKey);

        Valid = Issue(AlexaDnsName, now.AddDays(-1), now.AddDays(30));
        Expired = Issue(AlexaDnsName, now.AddDays(-30), now.AddDays(-1));
        WrongSubjectAlternativeName = Issue("echo-api.example.test", now.AddDays(-1), now.AddDays(30));
    }

    /// <summary>The test root, without the private key.</summary>
    public X509Certificate2 Root { get; }

    public AlexaSigningCertificate Valid { get; }

    public AlexaSigningCertificate Expired { get; }

    public AlexaSigningCertificate WrongSubjectAlternativeName { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        Valid.Dispose();
        Expired.Dispose();
        WrongSubjectAlternativeName.Dispose();
        Root.Dispose();
        _rootWithKey.Dispose();
        _intermediate.Dispose();
        _intermediateWithKey.Dispose();
        _rootKey.Dispose();
        _intermediateKey.Dispose();
    }

    private AlexaSigningCertificate Issue(string dnsName, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var key = RSA.Create(2048);
        var request = Request($"CN={dnsName}", key);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(dnsName);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_intermediateWithKey, true, false));
        var certificate = request.Create(_intermediateWithKey, notBefore, notAfter, SerialNumber());
        var chain = string.Join(
            "\n",
            certificate.ExportCertificatePem(),
            _intermediate.ExportCertificatePem(),
            Root.ExportCertificatePem());
        return new AlexaSigningCertificate(key, certificate, chain);
    }

    private static CertificateRequest Request(string subject, RSA key)
        => new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    private static void AddAuthorityExtensions(CertificateRequest request)
    {
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
    }

    private static byte[] SerialNumber()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        serial[0] |= 0x01;
        return serial;
    }
}
