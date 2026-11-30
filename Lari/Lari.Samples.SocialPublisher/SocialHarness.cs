using System.Text.RegularExpressions;
using Lari.AI.Social.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.SocialPublisher;

/// <summary>Finds what the fake upstream created and the ledger does not know, standing in for a person who looks at the account.</summary>
public sealed partial class FakeUpstreamLocator(FakeSocialUpstream upstream) : IPostLocator
{
    /// <inheritdoc />
    public Task<IReadOnlyList<string>> FindUnknownAsync(string network, IReadOnlySet<string> knownIds, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> found = upstream.Effects
            .Where(id => Matches(network, id) && !knownIds.Contains(id))
            .ToArray();
        return Task.FromResult(found);
    }

    private static bool Matches(string network, string id) => network switch
    {
        Networks.Facebook => FacebookId().IsMatch(id),
        Networks.X => XId().IsMatch(id),
        Networks.LinkedIn => id.StartsWith("urn:li:share:", StringComparison.Ordinal),
        Networks.YouTube => id.StartsWith("fakevid", StringComparison.Ordinal),
        Networks.TikTok => id.StartsWith("v_pub_file", StringComparison.Ordinal),
        _ => false
    };

    [GeneratedRegex(@"^\d+_\d{4}$")]
    private static partial Regex FacebookId();

    [GeneratedRegex(@"^\d{19}$")]
    private static partial Regex XId();
}

/// <summary>
/// The offline composition: the five adapters, local storage and the sample host, all pointed at an <c>https</c> fake
/// upstream on loopback, with a manual clock and two accounts for X. Nothing here can reach a real network.
/// </summary>
public sealed class SocialHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private SocialHarness(
        FakeSocialUpstream upstream,
        ManualTimeProvider clock,
        ServiceProvider provider,
        SocialCredentials credentials,
        SampleCredentialResolver resolver,
        CredentialFingerprints fingerprints,
        string workFolder)
    {
        Upstream = upstream;
        Clock = clock;
        _provider = provider;
        Credentials = credentials;
        Resolver = resolver;
        Fingerprints = fingerprints;
        WorkFolder = workFolder;
    }

    /// <summary>The tokens of the two X accounts. Random per run; never printed.</summary>
    public (string Red, string Blue) AccountTokens { get; private init; }

    /// <summary>The fake upstream (https, loopback).</summary>
    public FakeSocialUpstream Upstream { get; }

    /// <summary>The simulated clock.</summary>
    public ManualTimeProvider Clock { get; }

    /// <summary>The services of the host.</summary>
    public IServiceProvider Services => _provider;

    /// <summary>The host credentials of this run.</summary>
    public SocialCredentials Credentials { get; }

    /// <summary>The account table.</summary>
    public SampleCredentialResolver Resolver { get; }

    /// <summary>Fingerprints of the credentials the requests carried.</summary>
    public CredentialFingerprints Fingerprints { get; }

    /// <summary>A folder under the temp directory for this run's storage and ledger.</summary>
    public string WorkFolder { get; }

    /// <summary>Every secret of this run, for the check that none is printed.</summary>
    public IReadOnlyList<string> Secrets => [.. Credentials.Secrets, AccountTokens.Red, AccountTokens.Blue];

    /// <summary>Starts the https upstream and builds the host.</summary>
    public static async Task<SocialHarness> StartAsync(Campaign campaign, CancellationToken cancellationToken)
    {
        var upstream = await FakeSocialUpstream.StartHttpsAsync(cancellationToken);

        // None of the five platforms is documented to deduplicate by an idempotency header, so the fake does not either.
        foreach (var platform in Enum.GetValues<FakeSocialPlatform>())
        {
            upstream.HonourIdempotency(platform, false);
        }

        var clock = new ManualTimeProvider();
        var credentials = SocialCredentials.Random();
        var red = $"synthetic-acct-red-{Guid.NewGuid():N}";
        var blue = $"synthetic-acct-blue-{Guid.NewGuid():N}";
        var resolver = new SampleCredentialResolver()
            .Add(SampleHostDefaults.TenantId, Networks.X, "acct-red", red, "x-red")
            .Add(SampleHostDefaults.TenantId, Networks.X, "acct-blue", blue, "x-blue");
        var fingerprints = new CredentialFingerprints();
        var work = Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N"));
        var services = new ServiceCollection();
        services.AddSocialStack(
            new SocialStackOptions
            {
                BaseAddress = upstream.BaseAddress,
                Clock = clock,
                StorageRoot = Path.Combine(work, "storage"),
                Credentials = credentials,
                ChatClient = CampaignPlanner.ScriptFor(campaign, clock.GetUtcNow()),
                RequestTimeoutSeconds = 1,
                TrustCertificate = upstream.IsTrustedCertificate
            },
            fingerprints,
            resolver);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "storage-local", "meta", "x", "linkedin", "youtube", "tiktok");
        await SocialStack.PutSyntheticVideoAsync(provider, SampleHostDefaults.TenantId, "videos/launch.mp4", cancellationToken);
        return new SocialHarness(upstream, clock, provider, credentials, resolver, fingerprints, work)
        {
            AccountTokens = (red, blue)
        };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await Upstream.DisposeAsync();
    }
}
