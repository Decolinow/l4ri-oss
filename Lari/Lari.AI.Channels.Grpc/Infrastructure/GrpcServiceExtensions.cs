using Grpc.AspNetCore.Server;
using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Core.Modules.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composition root for the gRPC channel adapter. Registers the module
/// descriptor, host configuration, endpoint registry, tenant resolver, the
/// default execution endpoint, the gRPC server services, and the endpoint
/// mapping — self-registration from the package's own extension, per the
/// module conventions in the module contract.
/// </summary>
public static class GrpcServiceExtensions
{
    /// <summary>
    /// Registers the gRPC channel: options (from <c>Modules:grpc:*</c> with <c>GRPC_*</c> environment fallbacks), the service-token tenant resolver, the endpoint registry,
    /// the default <c>ExecuteAgent</c> endpoint and executor, the application service, the gRPC server services and the module descriptor.
    /// </summary>
    /// <remarks>
    /// The tenant resolver is built immediately, so an enabled channel without valid service tokens makes this call throw <see cref="InvalidOperationException"/> and stops the host from starting.
    /// The channel's message size limits are applied to the gRPC server options.
    /// </remarks>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Host configuration read for the channel options.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddGrpcChannel(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddGrpcChannelModule();

        // Authentication is fail-closed: the tenant resolver is built here, at
        // composition time, so an enabled channel without valid service tokens
        // stops the host from starting instead of running unauthenticated.
        var startupOptions = new GrpcChannelOptions();
        BindHostConfig(startupOptions, configuration);
        var tenantResolver = new ServiceTokenTenantResolver(startupOptions);

        services.AddOptions<GrpcChannelOptions>()
            .Configure<IConfiguration>(BindHostConfig);

        services.AddGrpc();

        // Apply the channel's size limits at the gRPC transport level, so MaxReceiveMessageSize/MaxSendMessageSize are enforced by
        // the server, not only against the serialized payload string.
        services.AddOptions<GrpcServiceOptions>()
            .Configure<GrpcChannelOptions>((grpcOptions, channelOptions) =>
            {
                grpcOptions.MaxReceiveMessageSize = channelOptions.MaxReceiveMessageSize;
                grpcOptions.MaxSendMessageSize = channelOptions.MaxSendMessageSize;
            });

        services.AddSingleton<GrpcChannelOptions>(provider =>
            provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value);

        services.AddSingleton<IGrpcEndpointRegistry, GrpcEndpointRegistry>();
        services.AddSingleton<IGrpcTenantResolver>(tenantResolver);
        services.AddSingleton<IGrpcRuntimeExecutor, DefaultGrpcRuntimeExecutor>();
        services.AddSingleton<IGrpcAgentExecutionEndpoint, ExecuteAgentEndpoint>();
        services.AddSingleton<GrpcChannelApplicationService>();

        return services;
    }

    /// <summary>
    /// Maps the gRPC channel service (Execute, ExecuteStream, ListEndpoints,
    /// GetEndpointMetadata) when <see cref="GrpcChannelOptions.Enabled"/> is
    /// true. The enablement setting is owned here rather than duplicated
    /// in the host.
    /// </summary>
    public static IEndpointRouteBuilder MapGrpcChannel(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<GrpcChannelOptions>();
        if (options.Enabled)
        {
            endpoints.MapGrpcService<GrpcChannelService>();
        }

        return endpoints;
    }

    private static void BindHostConfig(GrpcChannelOptions options, IConfiguration config)
    {
        if (ReadHostConfig(config, "Enabled", "GRPC_ENABLED") is { } enabled
            && bool.TryParse(enabled, out var enabledValue))
        {
            options.Enabled = enabledValue;
        }

        if (ReadHostConfig(config, "ServerName", "GRPC_SERVER_NAME") is { } serverName)
        {
            options.ServerName = serverName;
        }

        if (ReadHostConfig(config, "MaxReceiveMessageSize", "GRPC_MAX_RECEIVE_MESSAGE_SIZE") is { } receive
            && int.TryParse(receive, out var receiveValue)
            && receiveValue > 0)
        {
            options.MaxReceiveMessageSize = receiveValue;
        }

        if (ReadHostConfig(config, "MaxSendMessageSize", "GRPC_MAX_SEND_MESSAGE_SIZE") is { } send
            && int.TryParse(send, out var sendValue)
            && sendValue > 0)
        {
            options.MaxSendMessageSize = sendValue;
        }

        if (ReadHostConfig(config, "EnableStreaming", "GRPC_ENABLE_STREAMING") is { } streaming
            && bool.TryParse(streaming, out var streamingValue))
        {
            options.EnableStreaming = streamingValue;
        }

        options.ServiceTokens = ReadServiceTokens(config);
    }

    // Modules:grpc:ServiceTokens:<n>:{TenantId,TokenHash,Token}. Environment
    // variables map to this shape as Modules__grpc__ServiceTokens__0__TokenHash.
    private static List<GrpcServiceTokenOptions> ReadServiceTokens(IConfiguration config)
    {
        var tokens = new List<GrpcServiceTokenOptions>();

        foreach (var entry in config.GetSection("Modules:grpc:ServiceTokens").GetChildren())
        {
            tokens.Add(new GrpcServiceTokenOptions
            {
                TenantId = entry["TenantId"] ?? string.Empty,
                TokenHash = entry["TokenHash"],
                Token = entry["Token"],
            });
        }

        return tokens;
    }

    private static IServiceCollection AddGrpcChannelModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "grpc", ModuleCategory.Channels, "gRPC Channel")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Enabled", "Enabled", "Whether the gRPC channel is enabled; requires ServiceTokens", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("ServerName", "Server Name", "Server identity label; stored in the options but not reported to clients yet", IsRequired: false, IsSecret: false, DefaultValue: "lari-grpc"),
                new ModuleParameterDefinition("MaxReceiveMessageSize", "Max Receive Message Size", "Maximum inbound payload size in bytes", IsRequired: false, IsSecret: false, DefaultValue: "4194304") { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                new ModuleParameterDefinition("MaxSendMessageSize", "Max Send Message Size", "Maximum outbound payload size in bytes", IsRequired: false, IsSecret: false, DefaultValue: "4194304") { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                new ModuleParameterDefinition("EnableStreaming", "Enable Streaming", "Whether server streaming execution is allowed", IsRequired: false, IsSecret: false, DefaultValue: "true") { Type = ModuleParameterType.Bool }
            ]
        });

        return services;
    }

    private static string? ReadHostConfig(
        IConfiguration configuration,
        string parameterName,
        string environmentKey)
    {
        var value = configuration[$"Modules:grpc:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return configuration[environmentKey];
    }
}
