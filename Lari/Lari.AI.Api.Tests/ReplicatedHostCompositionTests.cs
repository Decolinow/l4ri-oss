using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The service collection of the real host (<c>Program</c>) in replicated mode, captured without connecting to anything: the Redis
/// bus, the distributed orchestrator and the Redis allocator replace the in-memory ones, and the whole graph still validates (the host
/// builds with <c>ValidateOnBuild</c>, and nothing of the Redis and distributed graph runs in the other tests).
/// </summary>
public sealed class ReplicatedHostCompositionTests
{
    private static Dictionary<string, string?> ReplicatedSettings(string workspace) => new()
    {
        ["Lari:Deployment:MultiReplica"] = "true",
        ["Lari:Persistence:Provider"] = "mongodb",
        ["ConnectionStrings:Mongo"] = "mongodb://lari:pw@mongo.invalid/?authSource=admin&serverSelectionTimeoutMS=500",
        ["ConnectionStrings:Redis"] = "redis.invalid:6379,abortConnect=false",
        ["Agent:WorkspaceDirectory"] = workspace,
        ["Lari:RateLimiting:Store"] = "redis"
    };

    [Fact]
    public void ReplicatedHost_RegistersTheRedisBusAndTheDistributedOrchestratorAndTheGraphValidates()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "l4ri-replicated-workspace-" + Guid.NewGuid().ToString("N"));
        var services = CoreApiMongoHostCompositionTests.CaptureHostServices(ReplicatedSettings(workspace));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.IsType<RedisRunEventBus>(provider.GetRequiredService<IRunEventBus>());
        Assert.IsType<RedisRunEventSequenceAllocator>(provider.GetRequiredService<IRunEventSequenceAllocator>());
        Assert.IsType<DistributedAgentRunOrchestrator>(provider.GetRequiredService<IAgentRunOrchestrator>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Extensions.Web.RateLimiting.ILariRateLimiterFactory>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is AbandonedRunRecoveryService);
    }

    [Fact]
    public void ReplicatedHostWithoutRedis_FailsTheStartBeforeAnyStoreIsOpened()
    {
        var settings = ReplicatedSettings("/var/lib/lari/workspace");
        settings["ConnectionStrings:Redis"] = null;

        // Composing the host throws before anything connects.
        var error = Assert.ThrowsAny<Exception>(() =>
        {
            using var factory = new CoreApiFactory { Settings = settings };
            using var client = factory.CreateClient();
        });

        var text = error.ToString();
        Assert.Contains("Lari:Deployment:MultiReplica", text, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings:Redis is not set", text, StringComparison.Ordinal);
    }
}
