using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Voice;

/// <summary>Tenant/module gate and configuration resolver for streaming transcription adapters.</summary>
public sealed class TenantStreamingTranscriptionClientProvider(
    IModuleEnablementStore enablementStore,
    IEnumerable<IStreamingTranscriptionClientFactory> factories,
    IModuleConfigStore? configStore = null,
    ISecretEncryptionService? encryptionService = null,
    IModuleRegistry? moduleRegistry = null,
    IConfiguration? configuration = null) : IStreamingTranscriptionClientProvider
{
    /// <inheritdoc />
    public async ValueTask<IStreamingTranscriptionClient?> GetClientAsync(
        string module, string tenantId, CancellationToken cancellationToken = default)
    {
        var moduleName = module.ToLowerInvariant();
        var factory = factories.FirstOrDefault(item => item.ModuleName.Equals(moduleName, StringComparison.OrdinalIgnoreCase));
        if (factory is null)
            return null;

        if (!(await enablementStore.GetAsync(tenantId, moduleName, cancellationToken).ConfigureAwait(false)).IsEnabled)
            throw new ModuleNotEnabledException(moduleName);

        var descriptor = moduleRegistry?.ListRegistered()
            .FirstOrDefault(item => item.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase));
        var config = await ModuleParameterResolver.ResolveAsync(
            descriptor, tenantId, moduleName, configStore, configuration, encryptionService, cancellationToken).ConfigureAwait(false);

        return config.Count == 0
            ? null
            : ModuleConfigurationGuard.Create(descriptor, moduleName, config, () => factory.CreateClient(moduleName, config));
    }
}
