using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// Whether a distributable capability's port resolves to its in-process
/// implementation or a remote-client implementation backed by
/// <c>Lari.AI.Distribution</c>. Purely a
/// hosting/wiring concept — never appears in <c>Lari.AI.Core</c>.
/// </summary>
public enum ModulePlacement
{
    /// <summary>The capability runs in this process.</summary>
    InProcess,
    /// <summary>The capability runs remotely and is reached through a client.</summary>
    Remote,
}

/// <summary>
/// Registers a capability's port against either its in-process
/// implementation or a remote-client implementation, based on
/// <c>Modules:{capabilityName}:Placement</c>. A missing or malformed value falls
/// back to <see cref="ModulePlacement.InProcess"/> — the same
/// "malformed falls back to the default" convention used elsewhere in the
/// module system — so <c>Standalone</c> hosts that never set this key are
/// completely unaffected.
/// </summary>
public static class DistributedModuleRegistration
{
    /// <summary>Name of the module parameter that holds the placement.</summary>
    public const string PlacementParameterName = "Placement";

    /// <summary>
    /// Resolves <c>Modules:{capabilityName}:Placement</c> from
    /// <paramref name="configuration"/>. Case-insensitive; any value other
    /// than exactly "Remote" (including missing/empty/garbage) resolves to
    /// <see cref="ModulePlacement.InProcess"/>.
    /// </summary>
    public static ModulePlacement ResolvePlacement(string capabilityName, IConfiguration? configuration)
    {
        var raw = configuration?[$"Modules:{capabilityName}:{PlacementParameterName}"];
        return string.Equals(raw, nameof(ModulePlacement.Remote), StringComparison.OrdinalIgnoreCase)
            ? ModulePlacement.Remote
            : ModulePlacement.InProcess;
    }

    /// <summary>
    /// Registers <typeparamref name="TPort"/> against
    /// <typeparamref name="TLocal"/> (today's in-process behavior, unchanged)
    /// or <typeparamref name="TRemote"/> (a remote-client implementation),
    /// chosen by <see cref="ResolvePlacement"/>.
    /// </summary>
    public static IServiceCollection AddDistributedCapability<TPort, TLocal, TRemote>(
        this IServiceCollection services, string capabilityName, IConfiguration configuration)
        where TPort : class
        where TLocal : class, TPort
        where TRemote : class, TPort
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityName);
        ArgumentNullException.ThrowIfNull(configuration);

        return ResolvePlacement(capabilityName, configuration) switch
        {
            ModulePlacement.Remote => services.AddSingleton<TPort, TRemote>(),
            _ => services.AddSingleton<TPort, TLocal>(),
        };
    }
}
