using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Distribution.Grpc.Configuration;

/// <summary>Where tenant-claim nonces are remembered (<c>Modules:distribution-grpc:ClaimReplayStore</c>).</summary>
public enum ClaimReplayStoreMode
{
    /// <summary>Per process (default): a replica or restart starts empty.</summary>
    Memory,

    /// <summary>
    /// A shared <see cref="IClaimReplayStore"/> registered by the host (for example
    /// <c>AddLariRedis</c>). Required to be something other than
    /// <see cref="InMemoryClaimReplayStore"/>; an outage rejects claims (fail closed).
    /// </summary>
    Shared,
}

/// <summary>
/// Startup check for <see cref="ClaimReplayStoreMode.Shared"/>: a shared
/// <see cref="IClaimReplayStore"/> other than the in-memory one must be registered.
/// </summary>
internal sealed class DistributionTransportOptionsValidator(IServiceProvider services)
    : IValidateOptions<DistributionTransportOptions>
{
    public ValidateOptionsResult Validate(string? name, DistributionTransportOptions options)
        => SharedStoreProblem(options, services) is { } problem
            ? ValidateOptionsResult.Fail(problem)
            : ValidateOptionsResult.Success;

    internal static string? SharedStoreProblem(DistributionTransportOptions options, IServiceProvider services)
    {
        if (options.ClaimReplayStore != ClaimReplayStoreMode.Shared)
        {
            return null;
        }

        var store = services.GetService<IClaimReplayStore>();
        return store is null or InMemoryClaimReplayStore
            ? "Modules:distribution-grpc:ClaimReplayStore is 'shared' but no shared IClaimReplayStore is registered. " +
              "Register one (for example AddLariRedis, which registers RedisClaimReplayStore) or set it to 'memory'."
            : null;
    }
}
