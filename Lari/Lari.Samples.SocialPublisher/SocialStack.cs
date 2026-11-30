using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.Samples.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Lari.Samples.SocialPublisher;

/// <summary>The networks of the sample and the id each adapter answers to.</summary>
public static class Networks
{
    /// <summary>Facebook Page (module <c>meta</c>).</summary>
    public const string Facebook = "facebook";

    /// <summary>X (module <c>x</c>).</summary>
    public const string X = "x";

    /// <summary>LinkedIn (module <c>linkedin</c>).</summary>
    public const string LinkedIn = "linkedin";

    /// <summary>YouTube (module <c>youtube</c>).</summary>
    public const string YouTube = "youtube";

    /// <summary>TikTok (module <c>tiktok</c>).</summary>
    public const string TikTok = "tiktok";

    /// <summary>All five, in the order the sample prints them.</summary>
    public static readonly string[] All = [Facebook, X, LinkedIn, YouTube, TikTok];
}

/// <summary>Everything that decides where the adapters send their requests and with which credentials.</summary>
public sealed class SocialStackOptions
{
    /// <summary>The address every adapter's <c>ApiBaseUrl</c> points at (the fake upstream offline).</summary>
    public required Uri? BaseAddress { get; init; }

    /// <summary>The simulated clock (registered as <see cref="TimeProvider"/> so adapters that read it see it).</summary>
    public required TimeProvider Clock { get; init; }

    /// <summary>The tenant that owns the stored media and the accounts.</summary>
    public string TenantId { get; init; } = SampleHostDefaults.TenantId;

    /// <summary>Folder of the local storage (media) of this run.</summary>
    public required string StorageRoot { get; init; }

    /// <summary>The adapters to register; default all five.</summary>
    public IReadOnlyCollection<string> Networks { get; init; } = SocialPublisher.Networks.All;

    /// <summary>Whether to register an <see cref="ISocialAccountCredentialResolver"/>, which turns account routing on for every adapter.</summary>
    public bool AccountRouting { get; init; } = true;

    /// <summary>Whether to register the agent runtime (the campaign planner needs it).</summary>
    public bool WithAgentRuntime { get; init; } = true;

    /// <summary>The model of the planner agent.</summary>
    public Microsoft.Extensions.AI.IChatClient? ChatClient { get; init; }

    /// <summary>Per-request timeout of the adapters in seconds (1 to 3600).</summary>
    public int RequestTimeoutSeconds { get; init; } = 2;

    /// <summary>Credentials of the host account, by network. Random synthetic values offline; never printed.</summary>
    public required SocialCredentials Credentials { get; init; }

    /// <summary>Accepts the certificate of an https fake upstream (offline only). Null for a real endpoint.</summary>
    public Func<System.Security.Cryptography.X509Certificates.X509Certificate?, bool>? TrustCertificate { get; init; }
}

/// <summary>The host-level credentials of each network and the ids that go with them.</summary>
public sealed record SocialCredentials(
    string FacebookToken,
    string FacebookPageId,
    string XBearer,
    string LinkedInToken,
    string LinkedInAuthorUrn,
    string YouTubeToken,
    string TikTokToken,
    string TikTokOpenId)
{
    /// <summary>Random synthetic credentials for an offline run.</summary>
    public static SocialCredentials Random() => new(
        Secret("fb"), "100000000000001", Secret("x"), Secret("li"), "urn:li:organization:0000001",
        Secret("yt"), Secret("tt"), "synthetic-open-id");

    /// <summary>Every secret value, for the check that none is printed or logged.</summary>
    public IReadOnlyList<string> Secrets => [FacebookToken, XBearer, LinkedInToken, YouTubeToken, TikTokToken];

    private static string Secret(string prefix)
        => $"synthetic-{prefix}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}";
}

/// <summary>
/// The sample's <see cref="ISocialAccountCredentialResolver"/>: a table of tenant, network and account id to a token. A
/// real host reads its own credential store here (and refreshes tokens, which the adapters never do).
/// </summary>
public sealed class SampleCredentialResolver : ISocialAccountCredentialResolver
{
    private readonly Dictionary<(string Tenant, string Network, string Account), SocialAccountCredential> _accounts = [];

    /// <summary>Adds an authorized account.</summary>
    public SampleCredentialResolver Add(string tenant, string network, string accountId, string token, string externalAccountId)
    {
        _accounts[(tenant, network, accountId)] = new SocialAccountCredential(
            new SocialAccountReference(accountId, network, externalAccountId, IsAuthorized: true), token);
        return this;
    }

    /// <inheritdoc />
    public Task<SocialAccountCredential?> ResolveAsync(
        string tenantId, string network, string accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(_accounts.TryGetValue((tenantId, network, accountId), out var credential) ? credential : null);
}

/// <summary>
/// Records a short fingerprint (a prefix of the SHA-256) of the bearer value of every outgoing request, so the sample can
/// prove which credential a request used without printing or storing a token.
/// </summary>
public sealed class CredentialFingerprints
{
    private readonly ConcurrentQueue<(string Path, string Fingerprint)> _seen = new();

    /// <summary>The requests seen, in order: path and fingerprint (empty when no bearer header was sent).</summary>
    public IReadOnlyCollection<(string Path, string Fingerprint)> Seen => _seen.ToArray();

    /// <summary>The fingerprint of a token, in the same form.</summary>
    public static string Of(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..8].ToLowerInvariant();

    internal void Record(string path, string? bearer) => _seen.Enqueue((path, bearer is null ? string.Empty : Of(bearer)));

    internal sealed class Handler(CredentialFingerprints sink) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = request.Headers.Authorization;
            sink.Record(request.RequestUri?.AbsolutePath ?? string.Empty, header?.Scheme == "Bearer" ? header.Parameter : null);
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>Composition of the adapters, shared by the offline run and the tests.</summary>
public static class SocialStack
{
    /// <summary>Registers the selected adapters, local storage, the credential resolver and the sample host.</summary>
    public static IServiceCollection AddSocialStack(
        this IServiceCollection services, SocialStackOptions options, CredentialFingerprints fingerprints, SampleCredentialResolver? resolver = null)
    {
        var sample = new SampleOptions { TimeProvider = options.Clock, ChatClient = options.ChatClient };
        var apiBase = options.BaseAddress?.ToString().TrimEnd('/');
        var timeout = options.RequestTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var creds = options.Credentials;
        var values = sample.Configuration;
        values["Modules:storage:local:RootPath"] = options.StorageRoot;
        if (apiBase is not null) { values["Modules:meta:ApiBaseUrl"] = apiBase; }
        values["Modules:meta:AccessToken"] = creds.FacebookToken;
        values["Modules:meta:PageId"] = creds.FacebookPageId;
        values["Modules:meta:RequestTimeoutSeconds"] = timeout;
        if (apiBase is not null) { values["Modules:x:ApiBaseUrl"] = apiBase; }
        values["Modules:x:BearerToken"] = creds.XBearer;
        values["Modules:x:RequestTimeoutSeconds"] = timeout;
        if (apiBase is not null) { values["Modules:linkedin:ApiBaseUrl"] = apiBase; }
        values["Modules:linkedin:AccessToken"] = creds.LinkedInToken;
        values["Modules:linkedin:AuthorUrn"] = creds.LinkedInAuthorUrn;
        values["Modules:linkedin:RequestTimeoutSeconds"] = timeout;
        // Non-public defaults: a YouTube upload is private and a TikTok post goes to the creator's inbox as a draft.
        if (apiBase is not null) { values["Modules:youtube:ApiBaseUrl"] = apiBase; }
        values["Modules:youtube:AccessToken"] = creds.YouTubeToken;
        values["Modules:youtube:PrivacyStatus"] = "private";
        values["Modules:youtube:RequestTimeoutSeconds"] = timeout;
        if (apiBase is not null) { values["Modules:tiktok:ApiBaseUrl"] = apiBase; }
        values["Modules:tiktok:AccessToken"] = creds.TikTokToken;
        values["Modules:tiktok:OpenId"] = creds.TikTokOpenId;
        values["Modules:tiktok:DefaultMode"] = "inbox";
        values["Modules:tiktok:RequestTimeoutSeconds"] = timeout;

        services.AddLariSampleHost(sample);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        services.AddLariStorageLocal(configuration);
        if (options.AccountRouting)
        {
            services.AddSingleton<ISocialAccountCredentialResolver>(resolver ?? new SampleCredentialResolver());
        }

        foreach (var network in options.Networks)
        {
            switch (network)
            {
                case Networks.Facebook: services.AddMeta(configuration); break;
                case Networks.X: services.AddX(configuration); break;
                case Networks.LinkedIn: services.AddLinkedIn(configuration); break;
                case Networks.YouTube: services.AddYouTube(configuration); break;
                case Networks.TikTok: services.AddTikTok(configuration); break;
                default: throw new ArgumentException($"Unknown network '{network}'.", nameof(options));
            }
        }

        services.AddSingleton(fingerprints);
        // Adapters read the clock they are given; the sample's clock is the only one.
        services.AddSingleton(options.Clock);
        services.ConfigureAll<HttpClientFactoryOptions>(factory =>
            factory.HttpMessageHandlerBuilderActions.Add(builder =>
            {
                if (options.TrustCertificate is { } trust)
                {
                    builder.PrimaryHandler = new SocketsHttpHandler
                    {
                        AllowAutoRedirect = false,
                        SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                        {
                            RemoteCertificateValidationCallback = (_, certificate, _, _) => trust(certificate)
                        }
                    };
                }

                builder.AdditionalHandlers.Add(new CredentialFingerprints.Handler(fingerprints));
            }));
        return services;
    }

    /// <summary>Stores a video file the user named in the tenant's <c>social-media</c> storage and returns its key.</summary>
    public static async Task<string> PutFileAsync(IServiceProvider provider, string tenantId, string key, string path, CancellationToken cancellationToken)
    {
        var storage = await provider.GetRequiredService<IStorageUsageResolver>()
            .ResolveAsync(StorageUsages.SocialMedia, tenantId, cancellationToken);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        await storage.PutAsync(new StoredObject(key, bytes, "video/mp4", bytes.Length, Path.GetFileName(path)), cancellationToken);
        return key;
    }

    /// <summary>Stores a synthetic video in the tenant's <c>social-media</c> storage and returns its key.</summary>
    public static async Task<string> PutSyntheticVideoAsync(IServiceProvider provider, string tenantId, string key, CancellationToken cancellationToken)
    {
        var storage = await provider.GetRequiredService<IStorageUsageResolver>()
            .ResolveAsync(StorageUsages.SocialMedia, tenantId, cancellationToken);
        var bytes = FakeMedia.MinimalMp4();
        await storage.PutAsync(new StoredObject(key, bytes, "video/mp4", bytes.Length, "launch.mp4"), cancellationToken);
        return key;
    }
}
