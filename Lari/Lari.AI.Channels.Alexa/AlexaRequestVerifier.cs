using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Alexa;

// Null in production: the system roots are used and only Amazon's API hosts are called. Tests set it through internals.
internal sealed record AlexaTestTrust(X509Certificate2 Root, string ApiHost);

internal enum AlexaRejection
{
    BodySize,
    CertificateUrl,
    CertificateChain,
    Signature,
    Malformed,
    Timestamp,
    ApplicationId,
    Replay,
    AccessToken,
}

internal sealed record AlexaVerification(
    AlexaRejection? Rejection, AlexaEnvelope? Envelope = null, AlexaGrant? Grant = null);

/// <summary>Runs the checks of a skill request in order; the first that fails refuses it.</summary>
internal sealed class AlexaRequestVerifier(
    IOptions<AlexaOptions> options,
    IHttpClientFactory httpClients,
    IAlexaAccessTokenValidator tokens,
    TimeProvider? timeProvider = null,
    AlexaTestTrust? testTrust = null,
    IModuleConfigStore? configs = null)
{
    public const string HttpClientName = "lari-alexa";
    public const string VoiceScope = "home.voice";
    public const int MaxBodyBytes = 128 * 1024;

    private const string SigningName = "echo-api.amazon.com";
    private const int MaxCachedChains = 16;
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, X509Certificate2Collection> _chains = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    public async Task<AlexaVerification> VerifyAsync(
        ReadOnlyMemory<byte> body, string? certificateUrl, string? signature, CancellationToken cancellationToken)
    {
        if (body.Length > MaxBodyBytes)
        {
            return new(AlexaRejection.BodySize);
        }

        if (NormalizeCertificateUrl(certificateUrl) is not { } url)
        {
            return new(AlexaRejection.CertificateUrl);
        }

        if (await GetTrustedChainAsync(url, cancellationToken) is not { } chain)
        {
            return new(AlexaRejection.CertificateChain);
        }

        if (!HasValidSignature(chain[0], body.Span, signature))
        {
            return new(AlexaRejection.Signature);
        }

        AlexaEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<AlexaEnvelope>(body.Span, Json);
        }
        catch (JsonException)
        {
            return new(AlexaRejection.Malformed);
        }

        if (envelope?.Request is not { Type: { Length: > 0 }, RequestId: { Length: > 0 } requestId } request
            || envelope.Context?.System is not { } system)
        {
            return new(AlexaRejection.Malformed);
        }

        var now = _clock.GetUtcNow();
        if (request.Timestamp is not { } timestamp || (timestamp - now).Duration() > TimestampTolerance)
        {
            return new(AlexaRejection.Timestamp);
        }

        var skillId = await SkillIdAsync(cancellationToken);
        if (string.IsNullOrEmpty(skillId) || !string.Equals(system.Application?.ApplicationId, skillId, StringComparison.Ordinal))
        {
            return new(AlexaRejection.ApplicationId);
        }

        if (!Remember(requestId, now))
        {
            return new(AlexaRejection.Replay);
        }

        if (string.IsNullOrEmpty(system.User?.AccessToken))
        {
            // Not a rejection: the caller answers with the card that asks to link the account.
            return new(null, envelope);
        }

        var grant = await tokens.ValidateAsync(system.User.AccessToken, cancellationToken);
        return grant is not null
            && string.Equals(grant.TenantId, options.Value.TenantId, StringComparison.Ordinal)
            && grant.Scopes.Contains(VoiceScope, StringComparer.Ordinal)
                ? new(null, envelope, grant)
                : new(AlexaRejection.AccessToken);
    }

    /// <summary>The id saved on screen for the tenant of the skill, else the one of the host configuration.</summary>
    private async ValueTask<string?> SkillIdAsync(CancellationToken cancellationToken)
    {
        var saved = configs is null
            ? null
            : await configs.GetAsync(options.Value.TenantId ?? string.Empty, "alexa", "SkillId", cancellationToken);
        return string.IsNullOrWhiteSpace(saved?.Value) ? options.Value.SkillId : saved.Value;
    }

    internal static Uri? NormalizeCertificateUrl(string? value)
    {
        // Uri lowercases the scheme and host and removes dot segments.
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps
            || url.Host != "s3.amazonaws.com"
            || url.Port != 443
            || url.UserInfo.Length > 0
            || url.Query.Length > 0)
        {
            return null;
        }

        var path = url.AbsolutePath;
        while (path.Contains("//", StringComparison.Ordinal))
        {
            path = path.Replace("//", "/", StringComparison.Ordinal);
        }

        return path.StartsWith("/echo.api/", StringComparison.Ordinal)
            ? new Uri("https://s3.amazonaws.com" + path)
            : null;
    }

    private async Task<X509Certificate2Collection?> GetTrustedChainAsync(Uri url, CancellationToken cancellationToken)
    {
        if (_chains.TryGetValue(url.AbsoluteUri, out var cached))
        {
            // Checked again on each use, so an expired certificate leaves the cache.
            if (IsTrusted(cached))
            {
                return cached;
            }

            _chains.TryRemove(url.AbsoluteUri, out _);
        }

        var chain = new X509Certificate2Collection();
        try
        {
            using var client = httpClients.CreateClient(HttpClientName);
            chain.ImportFromPem(await client.GetStringAsync(url, cancellationToken));
        }
        catch (Exception exception) when (exception is HttpRequestException or CryptographicException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }

        if (chain.Count == 0 || !IsTrusted(chain))
        {
            return null;
        }

        if (_chains.Count >= MaxCachedChains)
        {
            _chains.Clear();
        }

        _chains[url.AbsoluteUri] = chain;
        return chain;
    }

    private bool IsTrusted(X509Certificate2Collection certificates)
    {
        var signer = certificates[0];
        if (!signer.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(extension => extension.EnumerateDnsNames())
            .Contains(SigningName, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        // Build also refuses a certificate that is expired or not yet valid at this time.
        chain.ChainPolicy.VerificationTime = _clock.GetUtcNow().UtcDateTime;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        if (testTrust is not null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(testTrust.Root);
        }

        chain.ChainPolicy.ExtraStore.AddRange(certificates);
        return chain.Build(signer);
    }

    private static bool HasValidSignature(X509Certificate2 signer, ReadOnlySpan<byte> body, string? signature)
    {
        var bytes = new byte[1024];
        if (signature is null || !Convert.TryFromBase64String(signature, bytes, out var length))
        {
            return false;
        }

        using var key = signer.GetRSAPublicKey();
        return key is not null
            && key.VerifyData(body, bytes.AsSpan(0, length), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    // In memory: each replica keeps its own list, and the timestamp check bounds the rest.
    private bool Remember(string requestId, DateTimeOffset now)
    {
        foreach (var entry in _seen)
        {
            if (entry.Value <= now)
            {
                _seen.TryRemove(entry);
            }
        }

        return _seen.TryAdd(requestId, now + ReplayWindow);
    }
}
