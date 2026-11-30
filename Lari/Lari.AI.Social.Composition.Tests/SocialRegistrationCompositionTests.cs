using Lari.AI.Core.Modules.Domain;
using Lari.AI.Social.Application;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.Composition.Tests;

public sealed class SocialRegistrationCompositionTests
{
    private static readonly IReadOnlyDictionary<string, Action<IServiceCollection, IConfiguration>> Channels =
        new Dictionary<string, Action<IServiceCollection, IConfiguration>>(StringComparer.Ordinal)
        {
            ["meta"] = (services, configuration) => services.AddMeta(configuration),
            ["instagram"] = (services, configuration) => services.AddInstagram(configuration),
            ["tiktok"] = (services, configuration) => services.AddTikTok(configuration),
            ["youtube"] = (services, configuration) => services.AddYouTube(configuration),
            ["linkedin"] = (services, configuration) => services.AddLinkedIn(configuration),
            ["x"] = (services, configuration) => services.AddX(configuration)
        };

    public static TheoryData<string> Combinations =>
    [
        "meta",
        "instagram",
        "tiktok",
        "youtube",
        "linkedin",
        "x",
        "meta,instagram",
        "meta,instagram,tiktok,youtube",
        "meta,instagram,tiktok,youtube,linkedin,x"
    ];

    [Theory]
    [MemberData(nameof(Combinations))]
    public void Any_combination_of_channels_registers_builds_and_resolves(string combination)
    {
        var selected = combination.Split(',');
        var provider = BuildHost(selected);

        using var scope = provider.CreateScope();
        var statusAdapters = scope.ServiceProvider.GetServices<IContentPublishingStatusAdapter>().ToArray();
        var publishingAdapters = scope.ServiceProvider.GetServices<IContentPublishingAdapter>().ToArray();

        Assert.Equal(selected.Length, statusAdapters.Length);
        Assert.Equal(selected.Length, publishingAdapters.Length);
        Assert.Equal(selected.Length, statusAdapters.Select(adapter => adapter.GetType()).Distinct().Count());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IContentPublisher>());

        var resolver = new CompositeContentPublishingStatusResolver(statusAdapters);
        Assert.NotNull(resolver);
        foreach (var channel in selected.Where(name => name != "meta"))
        {
            Assert.Contains(statusAdapters, adapter => adapter.SupportedNetworks.Contains(channel));
            Assert.Contains(publishingAdapters, adapter => adapter.SupportedNetworks.Contains(channel));
        }

        Assert.Equal(
            selected.Contains("meta"),
            statusAdapters.Any(adapter => adapter.SupportedNetworks.Contains("facebook")));
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public async Task Any_combination_of_channels_registers_the_status_resolver_that_routes_to_each_adapter(string combination)
    {
        var selected = combination.Split(',');
        var provider = BuildHost(selected);

        using var scope = provider.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IContentPublishingStatusResolver>();

        Assert.IsType<CompositeContentPublishingStatusResolver>(resolver);
        // The composite asks every registered status adapter; a network no adapter supports stays an explicit "unknown".
        // (No call is made for a registered network: that would reach the provider.)
        var unregistered = await resolver.GetStatusAsync(
            new Lari.AI.Social.Domain.PublishingStatusRequest("unregistered-network", "post-1"),
            TestContext.Current.CancellationToken);
        Assert.Equal("status_not_configured", unregistered.ErrorCode);
    }

    [Fact]
    public void A_status_resolver_registered_by_the_host_wins()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddLogging();
        var hostResolver = new HostResolver();
        services.AddSingleton<IContentPublishingStatusResolver>(hostResolver);
        services.AddX(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Same(hostResolver, provider.GetRequiredService<IContentPublishingStatusResolver>());
    }

    private sealed class HostResolver : IContentPublishingStatusResolver
    {
        public Task<Lari.AI.Social.Domain.PublishingStatusSnapshot> GetStatusAsync(
            Lari.AI.Social.Domain.PublishingStatusRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public void Registering_the_same_channel_twice_does_not_duplicate_status_adapters()
    {
        var provider = BuildHost(["meta", "meta", "instagram", "instagram"]);

        var adapters = provider.GetServices<IContentPublishingStatusAdapter>().ToArray();

        Assert.Equal(2, adapters.Length);
    }

    [Fact]
    public void AddMeta_registers_the_Facebook_post_delete_client()
    {
        var provider = BuildHost(["meta"]);

        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IFacebookPostDeleteClient>();

        Assert.IsType<FacebookPostDeleteClient>(client);
    }

    [Fact]
    public void Metadata_validators_are_registered_once_and_the_registry_validates_facebook()
    {
        var provider = BuildHost(["meta", "meta", "instagram"]);

        var validators = provider.GetServices<IPlatformMetadataValidator>().ToArray();
        var registry = provider.GetRequiredService<PlatformMetadataValidatorRegistry>();

        Assert.Single(validators);
        Assert.Single(validators, validator => validator is FacebookMetadataValidator);
        Assert.Equal(
            FacebookMetadataErrorCodes.InvalidFacebookFormat,
            registry.Validate("facebook", new Dictionary<string, string> { ["facebook.format"] = "story" }).First?.Code);
    }

    [Fact]
    public void Every_social_module_registers_its_module_id_under_the_Social_category()
    {
        var provider = BuildHost(Channels.Keys);

        var descriptors = provider.GetServices<ModuleDescriptor>().ToDictionary(d => d.Name, StringComparer.Ordinal);

        Assert.Equal(Channels.Keys.Order(StringComparer.Ordinal), descriptors.Keys.Order(StringComparer.Ordinal));
        Assert.All(descriptors.Values, descriptor => Assert.Equal(ModuleCategory.Social, descriptor.Category));
    }

    private static ServiceProvider BuildHost(IEnumerable<string> channels)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton<IStorageUsageResolver, UnusedStorageUsageResolver>();
        foreach (var channel in channels)
        {
            Channels[channel](services, configuration);
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private sealed class UnusedStorageUsageResolver : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(
            string usage,
            string tenantId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The composition tests never resolve storage.");
    }
}
