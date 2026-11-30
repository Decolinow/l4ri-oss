using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.DependencyInjection;

/// <summary>
/// Client settings of the MongoDB persistence with an optional private CA. The .NET driver does not read the
/// <c>tlsCAFile</c> connection-string option, so a server certificate signed by a local CA (the community Compose
/// install and the Helm chart generate one) is trusted through <see cref="SslSettings.ServerCertificateValidationCallback"/>:
/// the chain must end in the configured CA and the host name must match the certificate. The system trust store is not
/// consulted for such a connection, so a certificate from any other CA is refused.
/// </summary>
public static class MongoTlsSettings
{
    /// <summary>
    /// Builds the client settings for <paramref name="connectionString"/>. With a <paramref name="tlsCaFile"/> (a PEM file
    /// holding one or more CA certificates) TLS is switched on and only certificates issued by that CA are accepted.
    /// A missing, unreadable or certificate-less file raises an <see cref="InvalidOperationException"/> that names the
    /// configuration key and not the path or the connection string.
    /// </summary>
    public static MongoClientSettings CreateClientSettings(string connectionString, string? tlsCaFile)
    {
        var settings = MongoClientSettings.FromConnectionString(connectionString);
        if (string.IsNullOrWhiteSpace(tlsCaFile))
        {
            return settings;
        }

        var roots = LoadCaCertificates(tlsCaFile.Trim());
        settings.UseTls = true;
        settings.SslSettings ??= new SslSettings();
        settings.SslSettings.ServerCertificateValidationCallback =
            (_, certificate, _, errors) => ValidateServerCertificate(roots, certificate, errors);
        return settings;
    }

    /// <summary>Loads the CA certificates of a PEM file (<c>Lari:Persistence:Mongo:TlsCaFile</c>).</summary>
    public static X509Certificate2Collection LoadCaCertificates(string path)
    {
        var roots = new X509Certificate2Collection();
        try
        {
            roots.ImportFromPemFile(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            throw new InvalidOperationException(
                "Lari:Persistence:Mongo:TlsCaFile is missing, unreadable or not a PEM certificate file; MongoDB TLS cannot be set up.");
        }

        if (roots.Count == 0)
        {
            throw new InvalidOperationException(
                "Lari:Persistence:Mongo:TlsCaFile holds no certificate; MongoDB TLS cannot be set up.");
        }

        return roots;
    }

    /// <summary>
    /// The validation the callback applies: no host-name mismatch and no missing certificate, and a chain that builds to
    /// one of <paramref name="roots"/> (custom root trust, no revocation check: a local CA publishes none).
    /// </summary>
    public static bool ValidateServerCertificate(
        X509Certificate2Collection roots,
        X509Certificate? certificate,
        SslPolicyErrors errors)
    {
        if (certificate is null
            || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
        {
            return false;
        }

        using var leaf = new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
