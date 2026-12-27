using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Ports;
using Lari.AI.VectorStorage.Qdrant.Status;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Qdrant.Client;

namespace Lari.AI.VectorStorage.Qdrant.Storage;

/// <summary>Service-collection extensions that register the Qdrant vector storage module (client, <see cref="IVectorStore"/>, module descriptor, factory and storage statistics source).</summary>
public static class LariQdrantExtensions
{
    /// <summary>Registers the default Qdrant adapter from <c>ConnectionStrings:{connectionStringName}</c>.</summary>
    /// <remarks>
    /// The setting may be a host name, <c>host:port</c> (plain gRPC, no TLS) or an absolute http/https URI. The adapter owns parsing so all
    /// consumers use the same gRPC port and TLS defaults. An absent setting defaults to localhost.
    /// </remarks>
    public static IServiceCollection AddLariQdrantVectorStore(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionStringName = "Qdrant")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configurationKey = $"ConnectionStrings:{connectionStringName}";
        var endpoint = QdrantEndpointParser.Parse(
            configuration[configurationKey] ?? "localhost",
            configurationKey: configurationKey);
        return services.AddLariQdrantVectorStore(endpoint.Host, port: endpoint.Port, https: endpoint.Https);
    }

    /// <summary>
    /// Registers Qdrant as the host-wide default <see cref="IVectorStore"/>
    /// (unlike the four model-provider packages, RAG/memory code assumes a
    /// concrete <see cref="IVectorStore"/> is always resolvable, so there's
    /// always an eager registration here — see
    /// <c>TenantAwareVectorStoreResolver</c>'s <c>defaultStore</c> fallback)
    /// plus the <see cref="ModuleDescriptor"/> and
    /// <see cref="IVectorStoreFactory"/> a tenant-aware resolver needs to
    /// build a <em>different</em>, per-tenant Qdrant client from host config
    /// or <see cref="IModuleConfigStore"/>. <paramref name="host"/> defaults to
    /// <c>"localhost"</c> so a minimal call site doesn't need to know that.
    /// </summary>
    /// <remarks>
        /// <paramref name="name"/> lets a host register <em>additional</em>,
    /// independently-scaled Qdrant clusters as named modules (e.g. <c>"qdrant-rag-a"</c>).
    /// The unnamed registration is the canonical <c>"qdrant"</c> module and always
    /// wires the eager <see cref="IVectorStore"/> default; named registrations register
    /// only the descriptor + factory, so a tenant/capability bound to a named module
    /// resolves a separate cluster via <c>TenantAwareVectorStoreResolver</c>.
    /// </remarks>
    /// <remarks>
    /// <paramref name="https"/> defaults to TLS when an <paramref name="apiKey"/>
    /// is supplied. Sending the key over plain HTTP is refused (the registration
    /// throws) unless <paramref name="allowInsecureApiKey"/> is set explicitly.
    /// </remarks>
    public static IServiceCollection AddLariQdrantVectorStore(
        this IServiceCollection services,
        string host = "localhost",
        int port = 6334,
        bool? https = null,
        string? apiKey = null,
        string? name = null,
        bool allowInsecureApiKey = false)
    {
        var moduleName = string.IsNullOrWhiteSpace(name)
            ? "qdrant"
            : name.Trim().ToLowerInvariant();
        var isDefaultInstance = moduleName.Equals("qdrant", StringComparison.OrdinalIgnoreCase);

        // Resolved eagerly so an insecure key configuration fails at registration.
        var connection = QdrantConnectionPolicy.Resolve(host, port, https, apiKey, allowInsecureApiKey);

        if (isDefaultInstance)
        {
            services.AddSingleton(sp => new QdrantClient(connection.Host, connection.Port, connection.Https, connection.ApiKey));
            services.AddSingleton<IVectorStore, QdrantVectorStore>();
            // The Qdrant card of the Storage and health view reads the host-default instance only.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IStorageStatisticsSource, QdrantStorageStatisticsSource>());
        }

        services.AddSingleton(new ModuleDescriptor(
            moduleName, ModuleCategory.VectorStorage,
            isDefaultInstance ? "Qdrant" : $"Qdrant ({moduleName})")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Host", "Host", "Qdrant gRPC host.", IsRequired: false, IsSecret: false, DefaultValue: isDefaultInstance ? "localhost" : host),
                new ModuleParameterDefinition("Port", "Port", "Qdrant gRPC port.", IsRequired: false, IsSecret: false, DefaultValue: isDefaultInstance ? "6334" : port.ToString()) { Type = ModuleParameterType.Int, Min = 1, Max = 65535 },
                new ModuleParameterDefinition("Https", "Use HTTPS", "Use TLS for the gRPC connection. Defaults to true when an API key is configured.", IsRequired: false, IsSecret: false, DefaultValue: connection.Https.ToString().ToLowerInvariant()) { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("ApiKey", "API Key", "Qdrant Cloud API key, if required.", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("AllowInsecureApiKey", "Allow API key over plain HTTP", "Operator override that permits sending the API key over a non-TLS connection. Leave false.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool, IsReadOnly = true }
            ]
        });

        services.AddSingleton<IVectorStoreFactory>(_ => new QdrantVectorStoreFactory(moduleName, isDefaultInstance ? connection : null));

        return services;
    }
}
