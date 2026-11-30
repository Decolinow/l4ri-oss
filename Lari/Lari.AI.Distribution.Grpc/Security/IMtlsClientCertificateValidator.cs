using System.Security.Cryptography.X509Certificates;

namespace Lari.AI.Distribution.Grpc.Security;

/// <summary>
/// Decides whether a presented client certificate is trusted for mTLS
/// channel auth. The certificate
/// comes either from the real TLS handshake
/// (<see cref="Microsoft.AspNetCore.Http.ConnectionInfo.ClientCertificate"/>)
/// or from a service-mesh forwarded <c>X-Forwarded-Client-Cert</c> header.
/// Fail-closed: a <c>null</c> certificate is never valid.
/// </summary>
public interface IMtlsClientCertificateValidator
{
    /// <summary>Tells whether the certificate is trusted.</summary>
    /// <param name="certificate">The presented certificate; <see langword="null"/> when none was presented.</param>
    /// <returns><see langword="true"/> only for a certificate the implementation trusts; <see langword="false"/> for <see langword="null"/>.</returns>
    bool Validate(X509Certificate2? certificate);
}
