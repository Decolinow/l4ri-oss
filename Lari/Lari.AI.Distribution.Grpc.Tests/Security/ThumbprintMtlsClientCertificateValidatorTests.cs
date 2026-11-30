using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Security;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Distribution.Grpc.Tests.Security;

public sealed class ThumbprintMtlsClientCertificateValidatorTests
{
    [Fact]
    public void Validate_AllowlistedThumbprint_ReturnsTrue()
    {
        using var certificate = TestCertificates.CreateSelfSigned("allowed-client");
        var validator = CreateValidator([certificate.Thumbprint]);

        Assert.True(validator.Validate(certificate));
    }

    [Fact]
    public void Validate_NonAllowlistedThumbprint_ReturnsFalse()
    {
        using var certificate = TestCertificates.CreateSelfSigned("allowed-client");
        using var foreign = TestCertificates.CreateSelfSigned("foreign-client");
        var validator = CreateValidator([certificate.Thumbprint]);

        Assert.False(validator.Validate(foreign));
    }

    [Fact]
    public void Validate_NullCertificate_ReturnsFalse()
    {
        using var certificate = TestCertificates.CreateSelfSigned("allowed-client");
        var validator = CreateValidator([certificate.Thumbprint]);

        Assert.False(validator.Validate(null));
    }

    [Fact]
    public void Validate_EmptyAllowlist_FailsClosed()
    {
        using var certificate = TestCertificates.CreateSelfSigned("allowed-client");
        var validator = CreateValidator([]);

        Assert.False(validator.Validate(certificate));
    }

    [Fact]
    public void Validate_ThumbprintComparison_IsCaseInsensitive()
    {
        using var certificate = TestCertificates.CreateSelfSigned("allowed-client");
        var validator = CreateValidator([certificate.Thumbprint.ToLowerInvariant()]);

        Assert.True(validator.Validate(certificate));
    }

    private static ThumbprintMtlsClientCertificateValidator CreateValidator(string[] thumbprints)
    {
        var options = Options.Create(new DistributionTransportOptions
        {
            AllowedClientCertificateThumbprints = thumbprints,
        });

        return new ThumbprintMtlsClientCertificateValidator(options);
    }
}
