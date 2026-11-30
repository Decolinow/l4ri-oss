using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Lari.AI.Storage.Application;

/// <summary>
/// Hosted service that refuses to start the host when a storage provider it uses holds data the configured layout
/// would hide (see <see cref="StorageLayoutVerifier"/>). It checks the providers named by
/// <c>Modules:storage:DefaultProvider</c> (default <c>storage-local</c>) and <c>Modules:storage:Bindings:*</c>;
/// any other provider is checked lazily at its first resolve.
/// </summary>
public sealed class StorageLayoutGuard(
    IConfiguration configuration,
    IStorageProviderRegistry registry,
    StorageLayoutVerifier verifier) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            configuration["Modules:storage:DefaultProvider"]?.Trim() is { Length: > 0 } configured
                ? configured
                : StorageUsageResolver.DefaultProviderName,
        };

        foreach (var binding in configuration.GetSection("Modules:storage:Bindings").GetChildren())
        {
            if (binding.Value?.Trim() is { Length: > 0 } name)
            {
                names.Add(name);
            }
        }

        foreach (var name in names)
        {
            if (registry.TryGet(name) is not null)
            {
                await verifier.EnsureAsync(name, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
