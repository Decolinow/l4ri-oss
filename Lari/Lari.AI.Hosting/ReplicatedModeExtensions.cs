using Lari.AI.Core.Identity.Caching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Hosting;

/// <summary>
/// The replicated-mode switch: <c>Lari:Deployment:MultiReplica</c>. The Helm chart declares the mode (it cannot see what an existing
/// claim or secret holds) and the host enforces the prerequisites at startup (<see cref="ReplicatedModeValidator"/>).
/// </summary>
/// <param name="MultiReplica">Whether the host declares that it runs next to other replicas.</param>
public sealed record ReplicatedModeOptions(bool MultiReplica)
{
    /// <summary>The configuration key of the switch.</summary>
    public const string MultiReplicaKey = "Lari:Deployment:MultiReplica";

    /// <summary>Reads the switch (<see langword="false"/> when unset); a value that is not a boolean fails with a message naming the key.</summary>
    public static ReplicatedModeOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[MultiReplicaKey]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return new ReplicatedModeOptions(false);
        }

        return bool.TryParse(raw, out var value)
            ? new ReplicatedModeOptions(value)
            : throw new InvalidOperationException($"{MultiReplicaKey} '{raw}' is not a boolean. Allowed values: true, false.");
    }
}

/// <summary>
/// Checks, when <c>Lari:Deployment:MultiReplica</c> is on, that the host can run next to other replicas, and fails the start with one
/// message that lists every unmet prerequisite. It is a pure function of the configuration and runs while the host is being composed,
/// before any store is opened or written (a hosted service would start after the database migrations and the bootstrap).
/// </summary>
public static class ReplicatedModeValidator
{
    /// <summary>Every unmet prerequisite of the replicated mode, empty when the mode is off or everything holds.</summary>
    public static IReadOnlyList<string> FindProblems(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!ReplicatedModeOptions.FromConfiguration(configuration).MultiReplica)
        {
            return [];
        }

        var problems = new List<string>();
        var persistence = CoreApiPersistence.InMemory;
        try
        {
            persistence = CoreApiPersistenceSelection.ResolveProvider(configuration);
        }
        catch (InvalidOperationException exception)
        {
            problems.Add(exception.Message);
        }

        if (persistence == CoreApiPersistence.InMemory)
        {
            problems.Add("The persistence provider is 'memory': replicas would each hold their own state. Set Lari:Persistence:Provider to mongodb or postgresql (with ConnectionStrings:Mongo or ConnectionStrings:Postgres).");
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Redis")))
        {
            problems.Add($"{RunInfrastructureSelection.RedisKey} is not set: replicas coordinate through Redis (locks, cancellation flags, the run event bus, the event sequence counter).");
        }

        AddAccessCacheProblems(configuration, problems);

        var runs = RunInfrastructureSelection.Resolve(configuration, persistence);
        if (!runs.UsesRedisBus)
        {
            problems.Add($"{RunInfrastructureSelection.EventBusKey} resolves to '{runs.EventBus}': a run's live events would reach only the replica that runs it. Use 'redis'.");
        }

        if (!runs.UsesDistributedOrchestration)
        {
            problems.Add($"{RunInfrastructureSelection.OrchestrationKey} resolves to '{runs.Orchestration}': two replicas could execute the same run. Use 'distributed'.");
        }

        if (!runs.UsesRedisSequenceAllocator)
        {
            problems.Add($"{RunInfrastructureSelection.SequenceAllocatorKey} resolves to '{runs.SequenceAllocator}': two replicas would number the events of one run separately. Use 'redis' (or 'auto' with the Redis bus).");
        }

        // A value the host cannot parse (the other problems of the selection, a missing connection string, are named above).
        foreach (var problem in runs.Problems.Where(candidate => candidate.Contains("is not supported", StringComparison.Ordinal)))
        {
            problems.Add(problem);
        }

        if (string.Equals(configuration["Lari:Billing:Holds:Mode"]?.Trim(), "local", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("Lari:Billing:Holds:Mode is 'local': budget holds would be counted per replica. Use 'auto', 'durable' or 'redis'.");
        }

        if (string.Equals(configuration["Lari:Chat:QuotaStore"]?.Trim(), "local", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("Lari:Chat:QuotaStore is 'local': the chat input quota would be counted per replica. Use 'auto' or 'durable'.");
        }

        if (string.IsNullOrWhiteSpace(configuration["Agent:WorkspaceDirectory"]))
        {
            problems.Add("Agent:WorkspaceDirectory is not set: replicas must share the agent workspace, so it has to be an explicit path on a shared volume (the Helm chart sets it).");
        }

        return problems;
    }

    // The in-process access cache is invalidated only inside its own process: with several replicas a revoked access (a deactivated user,
    // a downgraded profile) would stay valid on the others until the entry expires. A replicated host needs the Redis-backed cache (epoch
    // invalidation across replicas) or no cache at all ('off'); it must not run in process mode, whether chosen or reached through 'auto'.
    private static void AddAccessCacheProblems(IConfiguration configuration, List<string> problems)
    {
        try
        {
            var options = configuration.GetLariAccessCacheOptions();
            var hasRedis = !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Redis"));
            // With 'auto' and no Redis the missing connection string is already reported above.
            if (options.Resolve(hasRedis) == AccessCacheMode.Process && (hasRedis || options.Mode == AccessCacheMode.Process))
            {
                problems.Add($"{AccessCacheOptions.SectionName}:Mode is 'process': the in-process access cache does not reach the other replicas, so a revoked access (a deactivated user, a downgraded profile) would stay valid on them until the entry expires. Use 'auto' or 'redis' with ConnectionStrings:Redis, or 'off'.");
            }
        }
        catch (InvalidOperationException exception)
        {
            problems.Add(exception.Message);
        }
    }

    /// <summary>Throws one <see cref="InvalidOperationException"/> that lists every unmet prerequisite; does nothing when the mode is off.</summary>
    public static void Validate(IConfiguration configuration)
    {
        var problems = FindProblems(configuration);
        if (problems.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{ReplicatedModeOptions.MultiReplicaKey} is true, but this host is not set up to run next to other replicas "
            + $"({problems.Count} problem{(problems.Count == 1 ? string.Empty : "s")}):{Environment.NewLine}- "
            + string.Join(Environment.NewLine + "- ", problems)
            + $"{Environment.NewLine}Fix the settings above, or set {ReplicatedModeOptions.MultiReplicaKey}=false and run a single replica.");
    }
}
