using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>Background service that creates the collections the registered modules need.</summary>
public sealed class ModuleCollectionProvisioningService : BackgroundService
{
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IModuleCollectionProvisioner _provisioner;
    private readonly ILogger<ModuleCollectionProvisioningService> _logger;

    /// <summary>Creates the service.</summary>
    public ModuleCollectionProvisioningService(
        IModuleRegistry moduleRegistry,
        IModuleCollectionProvisioner provisioner,
        ILogger<ModuleCollectionProvisioningService> logger)
    {
        _moduleRegistry = moduleRegistry;
        _provisioner = provisioner;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var modules = _moduleRegistry.ListRegistered();

        foreach (var module in modules)
        {
            if (module.Collections.Count == 0)
            {
                continue;
            }

            foreach (var collection in module.Collections)
            {
                try
                {
                    _logger.LogInformation(
                        "Provisioning collection '{CollectionName}' for module '{ModuleName}'",
                        collection.CollectionName, module.Name);

                    await _provisioner.ProvisionAsync(collection, stoppingToken);

                    _logger.LogInformation(
                        "Provisioned collection '{CollectionName}' for module '{ModuleName}'",
                        collection.CollectionName, module.Name);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Collection provisioning cancelled for '{CollectionName}' (module '{ModuleName}')",
                        collection.CollectionName, module.Name);
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Failed to provision collection '{CollectionName}' for module '{ModuleName}'",
                        collection.CollectionName, module.Name);
                }
            }
        }
    }
}
