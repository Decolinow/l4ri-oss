using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.DependencyInjection;

public sealed class MongoTlsSettingsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("lari-mongo-tls-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void WithoutACaFile_TheConnectionStringDecidesTls()
    {
        var plain = MongoTlsSettings.CreateClientSettings("mongodb://u:p@mongo:27017/lari", null);
        Assert.False(plain.UseTls);
        Assert.Null(plain.SslSettings?.ServerCertificateValidationCallback);

        var tls = MongoTlsSettings.CreateClientSettings("mongodb://u:p@mongo:27017/lari?tls=true", " ");
        Assert.True(tls.UseTls);
    }

    [Fact]
    public void WithACaFile_TlsIsRequiredAndOnlyThatCaIsTrusted()
    {
        var (ca, caKey) = CreateCa("Test CA");
        var path = WritePem("ca.pem", ca);

        var settings = MongoTlsSettings.CreateClientSettings("mongodb://u:p@mongo:27017/lari", path);

        Assert.True(settings.UseTls);
        var callback = settings.SslSettings!.ServerCertificateValidationCallback!;
        using var good = Issue(ca, caKey, "mongo");
        Assert.True(callback(this, good, null, SslPolicyErrors.RemoteCertificateChainErrors));

        var (otherCa, otherKey) = CreateCa("Other CA");
        using var foreign = Issue(otherCa, otherKey, "mongo");
        Assert.False(callback(this, foreign, null, SslPolicyErrors.RemoteCertificateChainErrors));

        using var selfSigned = CreateCa("mongo").Certificate;
        Assert.False(callback(this, selfSigned, null, SslPolicyErrors.None));
    }

    [Fact]
    public void AHostNameMismatchOrNoCertificate_IsRefusedEvenFromTheTrustedCa()
    {
        var (ca, caKey) = CreateCa("Test CA");
        var roots = new X509Certificate2Collection(ca);
        using var good = Issue(ca, caKey, "mongo");

        Assert.False(MongoTlsSettings.ValidateServerCertificate(roots, good, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(MongoTlsSettings.ValidateServerCertificate(roots, null, SslPolicyErrors.None));
        Assert.False(MongoTlsSettings.ValidateServerCertificate(roots, good, SslPolicyErrors.RemoteCertificateNotAvailable));
        Assert.True(MongoTlsSettings.ValidateServerCertificate(roots, good, SslPolicyErrors.None));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("not-pem")]
    [InlineData("empty")]
    public void AMissingOrBrokenCaFile_FailsWithAClearMessageThatNamesNoPath(string kind)
    {
        var path = Path.Combine(_directory, "secret-location", "ca.pem");
        if (kind != "missing")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, kind == "not-pem" ? "-----BEGIN CERTIFICATE-----\nnot base64 !!\n-----END CERTIFICATE-----\n" : "");
        }

        var error = Assert.Throws<InvalidOperationException>(
            () => MongoTlsSettings.CreateClientSettings("mongodb://u:p@mongo:27017/lari", path));

        Assert.Contains("Lari:Persistence:Mongo:TlsCaFile", error.Message);
        Assert.DoesNotContain("secret-location", error.Message);
        Assert.DoesNotContain("p@mongo", error.Message);
    }

    private string WritePem(string name, X509Certificate2 certificate)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, certificate.ExportCertificatePem());
        return path;
    }

    private static (X509Certificate2 Certificate, RSA Key) CreateCa(string name)
    {
        var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (certificate, key);
    }

    private static X509Certificate2 Issue(X509Certificate2 ca, RSA caKey, string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        var serial = RandomNumberGenerator.GetBytes(8);
        using var issued = request.Create(ca.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), serial);
        return X509CertificateLoader.LoadCertificate(issued.Export(X509ContentType.Cert));
    }
}
