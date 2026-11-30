using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Hosting;

/// <summary>
/// What <c>Lari:Runs:*</c> resolves to once the defaults of the deployment mode are applied (see <see cref="Resolve"/>): the run
/// event bus, the run orchestrator and the event sequence allocator of the host.
/// </summary>
/// <param name="EventBus"><c>memory</c> or <c>redis</c>.</param>
/// <param name="Orchestration"><c>single-node</c> or <c>distributed</c>.</param>
/// <param name="SequenceAllocator"><c>local</c> or <c>redis</c>.</param>
/// <param name="Problems">Every reason this combination cannot start, each naming the keys to change; empty when it can.</param>
public sealed record RunInfrastructureSelection(
    string EventBus,
    string Orchestration,
    string SequenceAllocator,
    IReadOnlyList<string> Problems)
{
    /// <summary>Configuration key of the run event bus.</summary>
    public const string EventBusKey = "Lari:Runs:EventBus";
    /// <summary>Configuration key of the run orchestrator.</summary>
    public const string OrchestrationKey = "Lari:Runs:Orchestration";
    /// <summary>Configuration key of the event sequence allocator.</summary>
    public const string SequenceAllocatorKey = "Lari:Runs:SequenceAllocator";
    /// <summary>Configuration key of the Redis connection string.</summary>
    public const string RedisKey = "ConnectionStrings:Redis";

    /// <summary>True when the event bus is Redis.</summary>
    public bool UsesRedisBus => EventBus == "redis";
    /// <summary>True when the orchestrator takes a Redis lease per run.</summary>
    public bool UsesDistributedOrchestration => Orchestration == "distributed";
    /// <summary>True when the event sequence allocator is Redis.</summary>
    public bool UsesRedisSequenceAllocator => SequenceAllocator == "redis";

    /// <summary>
    /// Reads <c>Lari:Runs:EventBus</c> (<c>memory</c> by default, <c>redis</c> when <c>Lari:Deployment:MultiReplica</c> is on),
    /// <c>Lari:Runs:Orchestration</c> (<c>single-node</c>, <c>distributed</c> with several replicas) and
    /// <c>Lari:Runs:SequenceAllocator</c> (<c>auto</c> is <c>redis</c> when the bus is, else <c>local</c>). Every value is checked against
    /// what it needs: the Redis bus, the Redis allocator and the distributed orchestrator need <c>ConnectionStrings:Redis</c>, and the
    /// distributed orchestrator also a durable persistence provider (its fencing token lives in the run store).
    /// </summary>
    public static RunInfrastructureSelection Resolve(IConfiguration configuration, CoreApiPersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var multiReplica = ReplicatedModeOptions.FromConfiguration(configuration).MultiReplica;
        var hasRedis = !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Redis"));
        var problems = new List<string>();

        var eventBus = Choose(
            configuration, EventBusKey, ["memory", "redis"], multiReplica ? "redis" : "memory", problems);
        if (eventBus == "redis" && !hasRedis)
        {
            problems.Add($"{EventBusKey} resolves to 'redis' but {RedisKey} is not configured: set {RedisKey}, or set {EventBusKey} to 'memory' (one replica only).");
        }

        var orchestration = Choose(
            configuration, OrchestrationKey, ["single-node", "distributed"], multiReplica ? "distributed" : "single-node", problems);
        if (orchestration == "distributed")
        {
            if (!hasRedis)
            {
                problems.Add($"{OrchestrationKey} resolves to 'distributed', which takes the run lease from Redis, but {RedisKey} is not configured: set {RedisKey}, or set {OrchestrationKey} to 'single-node' (one replica only).");
            }

            if (persistence == CoreApiPersistence.InMemory)
            {
                problems.Add($"{OrchestrationKey} resolves to 'distributed', which fences runs through the run store, but the persistence provider is 'memory': configure Lari:Persistence:Provider as mongodb or postgresql, or set {OrchestrationKey} to 'single-node' (one replica only).");
            }
        }

        var allocatorValue = Choose(
            configuration, SequenceAllocatorKey, ["auto", "local", "redis"], "auto", problems);
        var allocator = allocatorValue == "auto" ? (eventBus == "redis" ? "redis" : "local") : allocatorValue;
        if (allocator == "redis" && !hasRedis)
        {
            problems.Add($"{SequenceAllocatorKey} resolves to 'redis' but {RedisKey} is not configured: set {RedisKey}, or set {SequenceAllocatorKey} to 'local' (one replica only).");
        }

        return new RunInfrastructureSelection(eventBus, orchestration, allocator, problems);
    }

    private static string Choose(
        IConfiguration configuration, string key, string[] allowed, string fallback, List<string> problems)
    {
        var raw = configuration[key]?.Trim();
        if (string.IsNullOrEmpty(raw) || string.Equals(raw, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        var value = raw.ToLowerInvariant();
        if (!allowed.Contains(value))
        {
            problems.Add($"{key} '{raw}' is not supported. Allowed values: {string.Join(", ", allowed)}{(allowed.Contains("auto") ? string.Empty : ", auto")}.");
            return fallback;
        }

        return value;
    }
}

/// <summary>Registers the run infrastructure selected by <c>Lari:Runs:*</c>.</summary>
public static class RunInfrastructureExtensions
{
    /// <summary>
    /// Registers what runs the agents of the host. By default the bus is in memory and the orchestrator is single-node (one replica, no
    /// Redis needed). With <c>Lari:Runs:EventBus=redis</c> the bus is the Redis run event bus (a stream per run and a partitioned feed
    /// that the durable event history reads), with <c>Lari:Runs:Orchestration=distributed</c> the orchestrator takes a Redis lease per run
    /// and recovers abandoned runs, and with the Redis sequence allocator every replica numbers the events of a run from one counter. With
    /// <c>Lari:Deployment:MultiReplica=true</c> all three default to the Redis variants (<see cref="ReplicatedModeValidator"/> refuses
    /// the others). The branches are exclusive on purpose: the registrations that use <c>TryAdd</c> would otherwise keep the first one.
    /// </summary>
    public static RunInfrastructureSelection AddLariApiRunInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        CoreApiPersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var selection = RunInfrastructureSelection.Resolve(configuration, persistence);
        if (selection.Problems.Count > 0)
        {
            throw new InvalidOperationException(
                "The run infrastructure of this host cannot start: " + string.Join(" ", selection.Problems));
        }

        var redis = configuration.GetConnectionString("Redis");
        void BindBusOptions(RedisEventBusOptions options) => configuration.GetSection(RedisEventBusOptions.SectionName).Bind(options);

        if (selection.UsesRedisBus)
        {
            services.AddLariRedisEventBus(redis!, BindBusOptions);
        }
        else
        {
            services.AddLariInMemoryRunEventBus();
        }

        if (selection.UsesRedisSequenceAllocator)
        {
            services.AddLariRedisSequenceAllocator(redis!, BindBusOptions);
        }

        if (selection.UsesDistributedOrchestration)
        {
            services.AddLariDistributedRunOrchestration();
        }
        else
        {
            services.AddLariSingleNodeRunOrchestrator();
        }

        return selection;
    }
}
