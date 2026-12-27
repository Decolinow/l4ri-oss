using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the generic integration-management defaults supplied by Runtime.</summary>
public static class CoreIntegrationManagementServiceExtensions
{
    /// <summary>
    /// Registers the default integration management service and MCP command allowlist.
    /// Hosts may provide their own service or allowlist before calling this method.
    /// </summary>
    public static IServiceCollection AddLariCoreIntegrationManagementServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var allowedCommands = configuration
            .GetSection("Integrations:Mcp:AllowedCommands")
            .Get<string[]>() ?? [];

        services.TryAddSingleton(new McpCommandAllowlist(allowedCommands));
        services.TryAddSingleton<Lari.AI.Runtime.Integrations.IntegrationSecrets>();
        services.TryAddSingleton<Lari.AI.Runtime.Integrations.IntegrationCredentialMigrator>();
        services.AddLariMcpRemoteClientFactory();
        services.TryAddSingleton<IIntegrationManagementService, DefaultIntegrationManagementService>();

        return services;
    }

    /// <summary>
    /// Registers the factory of remote MCP clients (<c>http</c> and <c>sse</c>) with the operator policy read from
    /// <c>Lari:Runtime:Mcp</c> in host configuration. With no <c>AllowedHosts</c> every remote server is refused.
    /// </summary>
    internal static IServiceCollection AddLariMcpRemoteClientFactory(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => McpRemoteOptions.Read(provider.GetService<IConfiguration>()));
        // The OAuth sign-in (Lari:Runtime:Mcp:OAuth, off by default). The default store is in memory (single node); the MongoDB and
        // PostgreSQL integration catalog registrations replace it.
        services.TryAddSingleton<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore, Lari.AI.Runtime.Integrations.Infrastructure.InMemory.InMemoryMcpOAuthStore>();
        services.TryAddSingleton(provider => new McpOAuthHttpClient(provider.GetRequiredService<McpRemoteOptions>()));
        services.TryAddSingleton<McpOAuthTokenClient>();
        services.TryAddSingleton(provider => new McpOAuthAuditor(provider.GetService<Lari.AI.Core.Identity.Ports.ISecurityAuditStore>()));
        services.TryAddSingleton(provider => new McpOAuthTokenService(
            provider.GetRequiredService<McpRemoteOptions>().OAuth,
            provider.GetRequiredService<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore>(),
            provider.GetService<Lari.AI.Runtime.Integrations.IntegrationSecrets>() ?? new Lari.AI.Runtime.Integrations.IntegrationSecrets(),
            provider.GetRequiredService<McpOAuthTokenClient>(),
            provider.GetRequiredService<McpOAuthAuditor>(),
            provider.GetService<Lari.AI.Core.Shared.Concurrency.IDistributedLockService>(),
            provider.GetService<McpSessionPool>()));
        services.TryAddSingleton(provider => new McpRemoteClientFactory(
            provider.GetRequiredService<McpRemoteOptions>(),
            provider.GetService<Lari.AI.Runtime.Integrations.IntegrationSecrets>(),
            http: null,
            oauth: provider.GetRequiredService<McpOAuthTokenService>(),
            logger: provider.GetService<Microsoft.Extensions.Logging.ILogger<McpRemoteClientFactory>>()));
        services.TryAddSingleton(provider => new McpOAuthDiscoveryService(
            provider.GetRequiredService<McpRemoteClientFactory>(), provider.GetRequiredService<McpOAuthHttpClient>()));
        services.TryAddSingleton(provider => new McpOAuthFlowService(
            provider.GetRequiredService<McpRemoteClientFactory>(),
            provider.GetRequiredService<McpOAuthDiscoveryService>(),
            provider.GetRequiredService<McpOAuthHttpClient>(),
            provider.GetRequiredService<McpOAuthTokenClient>(),
            provider.GetRequiredService<McpOAuthTokenService>(),
            provider.GetRequiredService<Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore>(),
            provider.GetRequiredService<Lari.AI.Core.Integrations.Ports.IIntegrationCatalogStore>(),
            provider.GetService<Lari.AI.Runtime.Integrations.IntegrationSecrets>() ?? new Lari.AI.Runtime.Integrations.IntegrationSecrets(),
            provider.GetRequiredService<McpOAuthAuditor>(),
            provider.GetService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>(),
            provider.GetService<Lari.AI.Core.Shared.Concurrency.IDistributedLockService>(),
            provider.GetService<McpSessionPool>(),
            provider.GetService<Lari.AI.Core.Identity.Ports.ITenantStore>(),
            provider.GetService<TimeProvider>()));
        return services;
    }
}
