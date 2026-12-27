using Grpc.AspNetCore.Server;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Security;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the Distribution gRPC transport. Callers are
/// responsible for only naming capabilities that are actually placed
/// remotely (<c>Modules:{capability}:Placement = Remote</c>) — this
/// project never references <c>Lari.AI.Runtime</c>'s placement resolver,
/// by the same dependency-direction rule that keeps
/// <c>Lari.AI.Runtime</c> from referencing this project.
/// </summary>
public static class DistributionGrpcServiceExtensions
{
    /// <summary>
    /// Registers the pieces shared by both planes: the claim signer and
    /// both invocation/query handler registries. Idempotent
    /// (<c>TryAddSingleton</c>) so calling both
    /// <see cref="AddDistributionControlPlane"/> and
    /// <see cref="AddDistributionModuleWorker"/> in the same process (a
    /// test harness, or a future co-located topology) is safe.
    /// </summary>
    public static IServiceCollection AddDistributionCore(this IServiceCollection services)
    {
        services.TryAddSingleton<ITenantClaimSigner>(provider =>
        {
            // Default: per-process replay memory. 'shared' uses the host-registered store
            // (for example Redis) and refuses to build without one.
            var options = provider.GetService<IOptions<DistributionTransportOptions>>()?.Value
                ?? new DistributionTransportOptions();
            if (DistributionTransportOptionsValidator.SharedStoreProblem(options, provider) is { } problem)
            {
                throw new InvalidOperationException(problem);
            }

            var timeProvider = provider.GetService<TimeProvider>();
            IClaimReplayStore replayStore = options.ClaimReplayStore == ClaimReplayStoreMode.Shared
                ? provider.GetRequiredService<IClaimReplayStore>()
                : new InMemoryClaimReplayStore(timeProvider);

            return new TenantClaimSigner(
                timeProvider: timeProvider, replayStore: replayStore, clockSkew: options.ClaimClockSkew);
        });
        services.TryAddSingleton<IModuleInvocationHandlerRegistry, ModuleInvocationHandlerRegistry>();
        services.TryAddSingleton<IControlPlaneQueryHandlerRegistry, ControlPlaneQueryHandlerRegistry>();
        return services;
    }

    /// <summary>
    /// Wires the gRPC transport itself: message-size limits, the ASP.NET
    /// Core gRPC services, and the <c>distribution-grpc</c> module
    /// descriptor.
    /// </summary>
    public static IServiceCollection AddDistributionGrpcTransport(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDistributionCore();
        services.AddDistributionGrpcModuleDescriptor();

        services.AddOptions<DistributionTransportOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                if (ReadHostConfig(config, "distribution-grpc", "Enabled") is { } enabled
                    && bool.TryParse(enabled, out var enabledValue))
                {
                    options.Enabled = enabledValue;
                }

                if (ReadHostConfig(config, "distribution-grpc", "MaxReceiveMessageSize") is { } receive
                    && int.TryParse(receive, out var receiveValue) && receiveValue > 0)
                {
                    options.MaxReceiveMessageSize = receiveValue;
                }

                if (ReadHostConfig(config, "distribution-grpc", "MaxSendMessageSize") is { } send
                    && int.TryParse(send, out var sendValue) && sendValue > 0)
                {
                    options.MaxSendMessageSize = sendValue;
                }

                if (ReadHostConfig(config, "distribution-grpc", "LoadBalancing") is { } balancing)
                {
                    options.LoadBalancing = balancing.ToLowerInvariant() switch
                    {
                        "none" => DistributionLoadBalancing.None,
                        "round-robin" => DistributionLoadBalancing.RoundRobin,
                        _ => throw new InvalidOperationException("Modules:distribution-grpc:LoadBalancing must be 'none' or 'round-robin'.")
                    };
                }

                if (ReadHostConfig(config, "distribution-grpc", "RequireClientCertificate") is { } requireCert
                    && bool.TryParse(requireCert, out var requireCertValue))
                {
                    options.RequireClientCertificate = requireCertValue;
                }

                if (ReadHostConfig(config, "distribution-grpc", "AllowedClientCertificateThumbprints") is { } thumbprints)
                {
                    options.AllowedClientCertificateThumbprints = thumbprints
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToArray();
                }

                if (ReadHostConfig(config, "distribution-grpc", "TrustedProxyAddresses") is { } trustedProxies)
                {
                    options.TrustedProxyAddresses = trustedProxies
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToArray();
                }

                if (ReadHostConfig(config, "distribution-grpc", "MaxRetryAttempts") is { } maxRetries
                    && int.TryParse(maxRetries, out var maxRetriesValue) && maxRetriesValue >= 0)
                {
                    options.MaxRetryAttempts = maxRetriesValue;
                }

                options.MinServiceTokenLength = ServiceTokenPolicy.ReadFloor(config);

                if (ReadHostConfig(config, "distribution-grpc", "ClaimReplayStore") is { } replayStore)
                {
                    options.ClaimReplayStore = Enum.TryParse<ClaimReplayStoreMode>(replayStore, ignoreCase: true, out var mode)
                        ? mode
                        : throw new InvalidOperationException(
                            "Modules:distribution-grpc:ClaimReplayStore must be 'memory' or 'shared'.");
                }

                if (ReadHostConfig(config, "distribution-grpc", "ClaimClockSkewSeconds") is { } skew)
                {
                    options.ClaimClockSkew = int.TryParse(skew, out var skewSeconds) && skewSeconds >= 0
                        ? TimeSpan.FromSeconds(skewSeconds)
                        : throw new InvalidOperationException(
                            "Modules:distribution-grpc:ClaimClockSkewSeconds must be a non-negative number of seconds.");
                }

                if (ReadHostConfig(config, "distribution-grpc", "RetryBaseDelayMs") is { } retryBaseDelay
                    && int.TryParse(retryBaseDelay, out var retryBaseDelayValue) && retryBaseDelayValue >= 0)
                {
                    options.RetryBaseDelay = TimeSpan.FromMilliseconds(retryBaseDelayValue);
                }
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DistributionTransportOptions>, DistributionTransportOptionsValidator>());
        services.AddOptions<DistributionTransportOptions>().ValidateOnStart();

        services.AddGrpc();
        services.AddOptions<Grpc.AspNetCore.Server.GrpcServiceOptions>()
            .Configure<IOptions<DistributionTransportOptions>>((grpcOptions, transportOptions) =>
            {
                grpcOptions.MaxReceiveMessageSize = transportOptions.Value.MaxReceiveMessageSize;
                grpcOptions.MaxSendMessageSize = transportOptions.Value.MaxSendMessageSize;
            });

        services.AddSingleton(provider => provider.GetRequiredService<IOptions<DistributionTransportOptions>>().Value);
        services.TryAddSingleton<IMtlsClientCertificateValidator, ThumbprintMtlsClientCertificateValidator>();
        services.TryAddSingleton<MtlsChannelAuthInterceptor>();

        return services;
    }

    /// <summary>
    /// Control-plane side: dispatch client, target catalog + tenant
    /// binding store (in-memory defaults — swap for a persistent
    /// implementation via <c>services.Replace(...)</c> before calling
    /// this), and the <c>ControlPlaneQuery</c> gRPC service. Reads
    /// <c>distribution-target-{capability}-{name}</c> descriptors from
    /// configuration for every name in <paramref name="remoteCapabilities"/>
    /// and self-registers a <see cref="ModuleDescriptor"/> per target — refuses to build (throws <see cref="InvalidOperationException"/>
    /// naming the section key, never a token value) if any of those capabilities
    /// has no target, a target with a missing or non-http(s) endpoint, a missing
    /// or too short <c>ServiceToken</c> (see
    /// <see cref="DistributionTransportOptions.MinServiceTokenLength"/>), a
    /// non-positive <c>CallTimeoutSeconds</c>, or zero or more than one target
    /// marked <c>IsDefault</c>.
    /// </summary>
    public static IServiceCollection AddDistributionControlPlane(
        this IServiceCollection services, IConfiguration configuration, params string[] remoteCapabilities)
    {
        services.AddDistributionGrpcTransport(configuration);
        services.AddMtlsInterceptorFor<GrpcControlPlaneQueryServer>();
        services.TryAddSingleton<IDistributionTenantBindingStore, InMemoryDistributionTenantBindingStore>();
        services.TryAddSingleton<IModuleInvocationClient, GrpcModuleInvocationClient>();
        services.AddSingleton<GrpcControlPlaneQueryServer>();

        var catalog = new InMemoryDistributionTargetCatalog();
        foreach (var capability in remoteCapabilities)
        {
            RegisterCapabilityTargets(services, configuration, capability, catalog);
        }

        services.AddSingleton<IDistributionTargetCatalog>(catalog);

        return services;
    }

    /// <summary>
    /// Module-plane worker side: worker identity/control-plane address
    /// (<c>distribution-control-plane</c> descriptor), the query
    /// client, and the <c>ModuleInvocation</c> gRPC service.
    /// </summary>
    public static IServiceCollection AddDistributionModuleWorker(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDistributionGrpcTransport(configuration);
        services.AddMtlsInterceptorFor<GrpcModuleInvocationServer>();

        services.AddSingleton(new ModuleDescriptor(
            "distribution-control-plane", ModuleCategory.Distribution, "Distribution Control Plane")
        {
            IsCore = true,
            Parameters =
            [
                ReadOnlyParameter("Endpoint", "Control Plane Endpoint", "Address of the control plane this worker calls back into", IsRequired: true) with { Type = ModuleParameterType.Url },
                ReadOnlyParameter("Capability", "Capability", "The capability this worker serves", IsRequired: true),
                ReadOnlyParameter("TargetName", "Target Name", "This worker's own target identity in the control plane's catalog", IsRequired: true),
                ReadOnlyParameter("AuthMode", "Auth Mode", "ServiceToken or Mtls channel auth for calls into the control plane", IsRequired: false, defaultValue: "ServiceToken") with { Type = ModuleParameterType.Enum, AllowedValues = [new("ServiceToken"), new("Mtls")] },
                ReadOnlySecretParameter("ServiceToken", "Service Token", "Shared secret matching the control plane's catalog entry for this target"),
                ReadOnlyParameter("CallTimeoutSeconds", "Call Timeout (s)", "Per-call timeout", IsRequired: false, defaultValue: "30") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
            ],
        });

        services.AddOptions<ModuleWorkerOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                if (ReadHostConfig(config, "distribution-control-plane", "Endpoint") is { } endpoint
                    && Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri))
                {
                    options.ControlPlaneEndpoint = endpointUri;
                }

                if (ReadHostConfig(config, "distribution-control-plane", "Capability") is { } capability)
                {
                    options.Capability = capability;
                }

                if (ReadHostConfig(config, "distribution-control-plane", "TargetName") is { } targetName)
                {
                    options.TargetName = targetName;
                }

                if (ReadHostConfig(config, "distribution-control-plane", "AuthMode") is { } authMode
                    && Enum.TryParse<DistributionAuthMode>(authMode, ignoreCase: true, out var parsedAuthMode))
                {
                    options.AuthMode = parsedAuthMode;
                }

                if (ReadHostConfig(config, "distribution-control-plane", "ServiceToken") is { } serviceToken)
                {
                    options.ServiceToken = serviceToken;
                }

                if (ReadHostConfig(config, "distribution-control-plane", "CallTimeoutSeconds") is { } timeout
                    && int.TryParse(timeout, out var timeoutValue) && timeoutValue > 0)
                {
                    options.CallTimeout = TimeSpan.FromSeconds(timeoutValue);
                }
            });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ModuleWorkerOptions>, ModuleWorkerOptionsValidator>());
        services.AddOptions<ModuleWorkerOptions>().ValidateOnStart();

        services.AddSingleton(provider => provider.GetRequiredService<IOptions<ModuleWorkerOptions>>().Value);
        services.TryAddSingleton<IControlPlaneQueryClient, GrpcControlPlaneQueryClient>();
        services.AddSingleton<GrpcModuleInvocationServer>();

        return services;
    }

    /// <summary>
    /// Maps the <c>ControlPlaneQuery</c> service when the transport is
    /// enabled. mTLS channel auth (<see cref="MtlsChannelAuthInterceptor"/>) is attached per-service at registration time when
    /// <see cref="DistributionTransportOptions.RequireClientCertificate"/>
    /// is set.
    /// </summary>
    public static IEndpointRouteBuilder MapDistributionControlPlane(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<DistributionTransportOptions>();
        if (options.Enabled)
        {
            endpoints.MapGrpcService<GrpcControlPlaneQueryServer>();
        }

        return endpoints;
    }

    /// <summary>
    /// Maps the <c>ModuleInvocation</c> service when the transport is
    /// enabled. mTLS channel auth (<see cref="MtlsChannelAuthInterceptor"/>) is attached per-service at registration time when
    /// <see cref="DistributionTransportOptions.RequireClientCertificate"/>
    /// is set.
    /// </summary>
    public static IEndpointRouteBuilder MapDistributionModuleWorker(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<DistributionTransportOptions>();
        if (options.Enabled)
        {
            endpoints.MapGrpcService<GrpcModuleInvocationServer>();
        }

        return endpoints;
    }

    private static IServiceCollection AddMtlsInterceptorFor<TService>(this IServiceCollection services)
        where TService : class
        => services.AddOptions<GrpcServiceOptions<TService>>()
            .Configure<DistributionTransportOptions>((grpcOptions, transportOptions) =>
            {
                if (transportOptions.RequireClientCertificate)
                {
                    grpcOptions.Interceptors.Add<MtlsChannelAuthInterceptor>();
                }
            })
            .Services;

    private static IServiceCollection AddDistributionGrpcModuleDescriptor(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "distribution-grpc", ModuleCategory.Distribution, "Distribution gRPC Transport")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Enabled", "Enabled", "Whether the Distribution gRPC transport is enabled", IsRequired: false, IsSecret: false, DefaultValue: "true") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("MaxReceiveMessageSize", "Max Receive Message Size", "Maximum inbound payload size in bytes", IsRequired: false, IsSecret: false, DefaultValue: "4194304") { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                new ModuleParameterDefinition("MaxSendMessageSize", "Max Send Message Size", "Maximum outbound payload size in bytes", IsRequired: false, IsSecret: false, DefaultValue: "4194304") { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                new ModuleParameterDefinition("LoadBalancing", "Load Balancing", "How outbound calls are spread over the replicas behind an endpoint: none (one connection) or round-robin (needs a name that resolves to every replica)", IsRequired: false, IsSecret: false, DefaultValue: "none") { Type = ModuleParameterType.Enum, AllowedValues = [new("none"), new("round-robin")] },
                new ModuleParameterDefinition("RequireClientCertificate", "Require Client Certificate", "Whether inbound calls must present an mTLS client certificate", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("AllowedClientCertificateThumbprints", "Allowed Client Certificate Thumbprints", "Comma-separated thumbprints of client certificates accepted for mTLS channel auth", IsRequired: false, IsSecret: false, DefaultValue: "") { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("TrustedProxyAddresses", "Trusted Proxy Addresses", "Comma-separated IP addresses or CIDR ranges of proxies allowed to forward a verified client certificate in X-Forwarded-Client-Cert; empty rejects the header", IsRequired: false, IsSecret: false, DefaultValue: "") { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("MaxRetryAttempts", "Max Retry Attempts", "Bounded retries on transient transport failures for outbound InvokeModule calls (0 disables retry)", IsRequired: false, IsSecret: false, DefaultValue: "2") { Type = ModuleParameterType.Int, Min = 0 },
                new ModuleParameterDefinition("MinServiceTokenLength", "Min Service Token Length", "Shortest service token accepted at startup for a control-plane target or a worker", IsRequired: false, IsSecret: false, DefaultValue: "32") { Type = ModuleParameterType.Int, Min = 1 },
                new ModuleParameterDefinition("ClaimReplayStore", "Claim Replay Store", "Where tenant-claim nonces are remembered: memory (per process) or shared (a host-registered store such as Redis; an outage rejects claims)", IsRequired: false, IsSecret: false, DefaultValue: "memory") { Type = ModuleParameterType.Enum, AllowedValues = [new("memory"), new("shared")] },
                new ModuleParameterDefinition("ClaimClockSkewSeconds", "Claim Clock Skew (s)", "Seconds a claim's nonce is remembered beyond the claim's expiry", IsRequired: false, IsSecret: false, DefaultValue: "5") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                new ModuleParameterDefinition("RetryBaseDelayMs", "Retry Base Delay (ms)", "Base delay between retries, grown exponentially per attempt", IsRequired: false, IsSecret: false, DefaultValue: "200") { Type = ModuleParameterType.Int, Min = 1, Unit = "ms" },
            ],
        });

        return services;
    }

    private static void RegisterCapabilityTargets(
        IServiceCollection services,
        IConfiguration configuration,
        string capability,
        InMemoryDistributionTargetCatalog catalog)
    {
        var prefix = $"distribution-target-{capability}-";
        var targetSections = configuration.GetSection("Modules").GetChildren()
            .Where(section => section.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        var minTokenLength = ServiceTokenPolicy.ReadFloor(configuration);
        var found = false;

        foreach (var section in targetSections)
        {
            found = true;
            var key = $"Modules:{section.Key}";
            var name = section.Key[prefix.Length..];
            if (string.IsNullOrWhiteSpace(name))
                throw TargetError(key, "the target name after the capability prefix is empty");

            var endpointRaw = section["Endpoint"];
            if (string.IsNullOrWhiteSpace(endpointRaw))
                throw TargetError(key + ":Endpoint", "is required");
            if (!Uri.TryCreate(endpointRaw, UriKind.Absolute, out var endpoint)
                || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
                throw TargetError(key + ":Endpoint", "must be an absolute http or https URL");

            var authMode = Enum.TryParse<DistributionAuthMode>(section["AuthMode"], ignoreCase: true, out var parsedMode)
                ? parsedMode
                : DistributionAuthMode.ServiceToken;

            var serviceToken = section["ServiceToken"] ?? string.Empty;
            if (ServiceTokenPolicy.Check(serviceToken, minTokenLength) is { } tokenProblem)
                throw TargetError(key + ":ServiceToken", tokenProblem);

            var isDefault = bool.TryParse(section["IsDefault"], out var isDefaultValue) && isDefaultValue;

            var timeoutRaw = section["CallTimeoutSeconds"];
            var timeoutSeconds = 30;
            if (!string.IsNullOrWhiteSpace(timeoutRaw)
                && (!int.TryParse(timeoutRaw, out timeoutSeconds) || timeoutSeconds <= 0))
                throw TargetError(key + ":CallTimeoutSeconds", "must be a positive number of seconds");

            catalog.Register(new DistributionTarget(
                name, capability, endpoint, authMode, serviceToken, isDefault, TimeSpan.FromSeconds(timeoutSeconds)));

            services.AddSingleton(new ModuleDescriptor(
                section.Key, ModuleCategory.Distribution, $"Distribution Target: {section.Key}")
            {
                Parameters =
                [
                    ReadOnlyParameter("Endpoint", "Endpoint", "Worker endpoint URL", IsRequired: true) with { Type = ModuleParameterType.Url },
                    ReadOnlyParameter("AuthMode", "Auth Mode", "ServiceToken or Mtls", IsRequired: false, defaultValue: "ServiceToken") with { Type = ModuleParameterType.Enum, AllowedValues = [new("ServiceToken"), new("Mtls")] },
                    ReadOnlySecretParameter("ServiceToken", "Service Token", "Shared secret for this target"),
                    ReadOnlyParameter("IsDefault", "Is Default", "Whether this is the capability's default target", IsRequired: false, defaultValue: "false") with { Type = ModuleParameterType.Bool },
                    ReadOnlyParameter("CallTimeoutSeconds", "Call Timeout (s)", "Per-call timeout", IsRequired: false, defaultValue: "30") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                ],
            });
        }

        if (!found)
        {
            throw new InvalidOperationException(
                $"Capability '{capability}' is placed remotely but no 'Modules:{prefix}<name>' target section is configured.");
        }

        if (catalog.GetDefault(capability) is null)
        {
            throw new InvalidOperationException(
                $"Capability '{capability}' has distribution targets configured but none is marked IsDefault.");
        }
    }

    private static InvalidOperationException TargetError(string key, string problem)
        => new($"Distribution target configuration '{key}' {problem}.");

    private static ModuleParameterDefinition ReadOnlyParameter(
        string name, string displayName, string? description, bool IsRequired, string? defaultValue = null)
        => new(name, displayName, description, IsRequired, IsSecret: false, defaultValue) { IsReadOnly = true };

    private static ModuleParameterDefinition ReadOnlySecretParameter(string name, string displayName, string? description)
        => new(name, displayName, description, IsRequired: false, IsSecret: true) { IsReadOnly = true };

    private static string? ReadHostConfig(IConfiguration configuration, string moduleName, string parameterName)
    {
        var value = configuration[$"Modules:{moduleName}:{parameterName}"];
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
