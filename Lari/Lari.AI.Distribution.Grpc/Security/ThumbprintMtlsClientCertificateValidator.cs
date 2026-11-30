using System.Security.Cryptography.X509Certificates;
using Lari.AI.Distribution.Grpc.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Distribution.Grpc.Security;

/// <summary>
/// Default <see cref="IMtlsClientCertificateValidator"/>: accepts a client
/// certificate iff its thumbprint is in
/// <see cref="DistributionTransportOptions.AllowedClientCertificateThumbprints"/>.
/// An empty allowlist fails closed — nothing is accepted, which forces an
/// operator to configure at least one trusted certificate before enabling
/// mTLS. Thumbprint comparison is ordinal and case-insensitive.
/// </summary>
public sealed class ThumbprintMtlsClientCertificateValidator(IOptions<DistributionTransportOptions> options)
    : IMtlsClientCertificateValidator
{
    private readonly DistributionTransportOptions _options = options.Value;

    /// <inheritdoc/>
    /// <remarks>False for a <see langword="null"/> certificate or an empty allowlist.</remarks>
    public bool Validate(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return false;
        }

        var thumbprints = _options.AllowedClientCertificateThumbprints;
        if (thumbprints.Count == 0)
        {
            return false;
        }

        return thumbprints.Contains(certificate.Thumbprint, StringComparer.OrdinalIgnoreCase);
    }
}
