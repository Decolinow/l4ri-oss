using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Distribution.Grpc.Tests.DependencyInjection;

public sealed class DistributionGrpcServiceExtensionsTests
{
    private const string ValidToken = "0123456789abcdef0123456789abcdef";
    private const string Secret = "short-secret-canary";

    [Fact]
    public void AddDistributionModuleWorker_BindsAuthModeFromConfig()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
                ["Modules:distribution-control-plane:Capability"] = "retrieval",
                ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
                ["Modules:distribution-control-plane:AuthMode"] = "Mtls",
                ["Modules:distribution-control-plane:ServiceToken"] = ValidToken,
            })
            .Build();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddDistributionModuleWorker(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ModuleWorkerOptions>>().Value;

        Assert.Equal(DistributionAuthMode.Mtls, options.AuthMode);
    }

    [Fact]
    public void AddDistributionControlPlane_BindsRetryOptionsFromConfig()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:distribution-target-retrieval-cluster-a:Endpoint"] = "https://rag-worker-a:5443",
                ["Modules:distribution-target-retrieval-cluster-a:ServiceToken"] = ValidToken,
                ["Modules:distribution-target-retrieval-cluster-a:IsDefault"] = "true",
                ["Modules:distribution-grpc:MaxRetryAttempts"] = "5",
                ["Modules:distribution-grpc:RetryBaseDelayMs"] = "500",
            })
            .Build();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddDistributionControlPlane(configuration, "retrieval");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value;

        Assert.Equal(5, options.MaxRetryAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(500), options.RetryBaseDelay);
    }

    [Fact]
    public void ClaimReplayStore_DefaultsToMemoryWithFiveSecondsOfSkew()
    {
        var provider = BuildControlPlane(TargetA());

        var options = provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value;

        Assert.Equal(ClaimReplayStoreMode.Memory, options.ClaimReplayStore);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ClaimClockSkew);
        Assert.NotNull(provider.GetRequiredService<ITenantClaimSigner>());
    }

    [Fact]
    public void ClaimReplayStore_SharedWithoutASharedRegistration_FailsNamingTheMissingRegistration()
    {
        var provider = BuildControlPlane(TargetA(v => v["Modules:distribution-grpc:ClaimReplayStore"] = "shared"));

        var validation = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value);
        var signer = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<ITenantClaimSigner>());

        Assert.Contains("IClaimReplayStore", validation.Message);
        Assert.Contains("Modules:distribution-grpc:ClaimReplayStore", validation.Message);
        Assert.Contains("IClaimReplayStore", signer.Message);
    }

    [Fact]
    public void ClaimReplayStore_SharedWithTheInMemoryStoreRegistered_IsStillRejected()
    {
        var provider = BuildControlPlane(
            TargetA(v => v["Modules:distribution-grpc:ClaimReplayStore"] = "shared"),
            services => services.AddSingleton<IClaimReplayStore, InMemoryClaimReplayStore>());

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value);
    }

    [Fact]
    public async Task ClaimReplayStore_SharedWithASharedStoreRegistered_UsesItAndReadsTheSkew()
    {
        var store = new CountingStore();
        var provider = BuildControlPlane(
            TargetA(v =>
            {
                v["Modules:distribution-grpc:ClaimReplayStore"] = "Shared";
                v["Modules:distribution-grpc:ClaimClockSkewSeconds"] = "9";
            }),
            services => services.AddSingleton<IClaimReplayStore>(store));

        var options = provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value;
        var signer = provider.GetRequiredService<ITenantClaimSigner>();
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ValidToken);
        Assert.True((await signer.VerifyAsync(claim, ValidToken, TestContext.Current.CancellationToken)).IsValid);

        Assert.Equal(TimeSpan.FromSeconds(9), options.ClaimClockSkew);
        Assert.Equal(1, store.Calls);
        Assert.Equal(claim.ExpiresAt + TimeSpan.FromSeconds(9), store.LastExpiresAt);
    }

    [Theory]
    [InlineData("ClaimReplayStore", "redis")]
    [InlineData("ClaimClockSkewSeconds", "-1")]
    public void ClaimReplayStore_InvalidValues_NameTheKey(string key, string value)
    {
        var provider = BuildControlPlane(TargetA(v => v["Modules:distribution-grpc:" + key] = value));

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value);

        Assert.Contains("Modules:distribution-grpc:" + key, ex.Message);
    }

    private static ServiceProvider BuildControlPlane(
        Dictionary<string, string?> values, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        configure?.Invoke(services);
        services.AddDistributionControlPlane(configuration, "retrieval");
        return services.BuildServiceProvider();
    }

    private sealed class CountingStore : IClaimReplayStore
    {
        public int Calls { get; private set; }
        public DateTimeOffset LastExpiresAt { get; private set; }

        public ValueTask<bool> TryRegisterAsync(
            string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            Calls++;
            LastExpiresAt = expiresAt;
            return ValueTask.FromResult(true);
        }
    }

    private static Dictionary<string, string?> TargetA(Action<Dictionary<string, string?>>? tweak = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Modules:distribution-target-retrieval-cluster-a:Endpoint"] = "https://rag-worker-a:5443",
            ["Modules:distribution-target-retrieval-cluster-a:ServiceToken"] = ValidToken,
            ["Modules:distribution-target-retrieval-cluster-a:IsDefault"] = "true",
        };
        tweak?.Invoke(values);
        return values;
    }

    private static InvalidOperationException ControlPlaneFailure(
        Dictionary<string, string?> values, params string[] capabilities)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddDistributionControlPlane(configuration, capabilities));
    }

    [Fact]
    public void AddDistributionControlPlane_ValidDefaultTarget_RegistersAndResolves()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(TargetA()).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDistributionControlPlane(configuration, "retrieval");

        using var provider = services.BuildServiceProvider();
        var catalog = provider.GetRequiredService<Lari.AI.Distribution.Ports.IDistributionTargetCatalog>();

        Assert.Equal("cluster-a", catalog.GetDefault("retrieval")?.Name);
    }

    [Fact]
    public void AddDistributionControlPlane_NoTargetSection_NamesTheCapability()
    {
        var ex = ControlPlaneFailure(new Dictionary<string, string?>(), "retrieval");

        Assert.Contains("retrieval", ex.Message);
    }

    [Theory]
    [InlineData(null, "Endpoint")]
    [InlineData("", "Endpoint")]
    [InlineData("not a uri", "Endpoint")]
    [InlineData("ftp://rag-worker-a:21", "Endpoint")]
    public void AddDistributionControlPlane_BadEndpoint_NamesTheSectionKey(string? endpoint, string field)
    {
        var ex = ControlPlaneFailure(
            TargetA(v => v["Modules:distribution-target-retrieval-cluster-a:Endpoint"] = endpoint), "retrieval");

        Assert.Contains("Modules:distribution-target-retrieval-cluster-a:" + field, ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(Secret)]
    public void AddDistributionControlPlane_MissingOrShortToken_FailsWithoutTheTokenValue(string? token)
    {
        var ex = ControlPlaneFailure(
            TargetA(v => v["Modules:distribution-target-retrieval-cluster-a:ServiceToken"] = token), "retrieval");

        Assert.Contains("Modules:distribution-target-retrieval-cluster-a:ServiceToken", ex.Message);
        Assert.DoesNotContain(Secret, ex.Message);
    }

    [Fact]
    public void AddDistributionControlPlane_TokenFloorIsConfigurable()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(TargetA(v =>
        {
            v["Modules:distribution-target-retrieval-cluster-a:ServiceToken"] = "twenty-chars-token-x";
            v["Modules:distribution-grpc:MinServiceTokenLength"] = "20";
        })).Build();

        new ServiceCollection().AddDistributionControlPlane(configuration, "retrieval");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void AddDistributionControlPlane_BadCallTimeout_NamesTheSectionKey(string timeout)
    {
        var ex = ControlPlaneFailure(
            TargetA(v => v["Modules:distribution-target-retrieval-cluster-a:CallTimeoutSeconds"] = timeout), "retrieval");

        Assert.Contains("Modules:distribution-target-retrieval-cluster-a:CallTimeoutSeconds", ex.Message);
    }

    [Fact]
    public void AddDistributionControlPlane_TargetsWithoutDefault_Fails()
    {
        var ex = ControlPlaneFailure(
            TargetA(v => v["Modules:distribution-target-retrieval-cluster-a:IsDefault"] = "false"), "retrieval");

        Assert.Contains("IsDefault", ex.Message);
    }

    [Fact]
    public void AddDistributionControlPlane_TwoDefaults_Fails()
    {
        var ex = ControlPlaneFailure(
            TargetA(v =>
            {
                v["Modules:distribution-target-retrieval-cluster-b:Endpoint"] = "https://rag-worker-b:5443";
                v["Modules:distribution-target-retrieval-cluster-b:ServiceToken"] = ValidToken + "b";
                v["Modules:distribution-target-retrieval-cluster-b:IsDefault"] = "true";
            }), "retrieval");

        Assert.NotEmpty(ex.Message);
    }

    [Fact]
    public void AddDistributionControlPlane_MalformedSectionOfAnUnrequestedCapability_IsIgnored()
    {
        var values = TargetA();
        values["Modules:distribution-target-memory-cluster-a:Endpoint"] = "garbage";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        new ServiceCollection().AddDistributionControlPlane(configuration, "retrieval");
    }

    private static string WorkerFailure(Action<Dictionary<string, string?>> tweak)
    {
        var values = new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "retrieval",
            ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
            ["Modules:distribution-control-plane:ServiceToken"] = ValidToken,
        };
        tweak(values);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDistributionModuleWorker(configuration);

        using var provider = services.BuildServiceProvider();
        return Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ModuleWorkerOptions>>().Value).Message;
    }

    [Theory]
    [InlineData("Endpoint")]
    [InlineData("Capability")]
    [InlineData("TargetName")]
    [InlineData("ServiceToken")]
    public void AddDistributionModuleWorker_MissingRequiredKey_FailsValidationNamingTheKey(string key)
    {
        var message = WorkerFailure(v => v.Remove("Modules:distribution-control-plane:" + key));

        Assert.Contains("Modules:distribution-control-plane:" + key, message);
    }

    [Fact]
    public void AddDistributionModuleWorker_ShortToken_FailsWithoutTheTokenValue()
    {
        var message = WorkerFailure(v => v["Modules:distribution-control-plane:ServiceToken"] = Secret);

        Assert.Contains("Modules:distribution-control-plane:ServiceToken", message);
        Assert.DoesNotContain(Secret, message);
    }
}
