using Lari.AI.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>
/// <c>Lari:Deployment:MultiReplica</c>: the host refuses to start next to other replicas unless everything replicas share is
/// configured, and says so in one message that lists every unmet prerequisite.
/// </summary>
public sealed class ReplicatedModeValidatorTests
{
    private const string Mongo = "mongodb://lari:pw@mongo.invalid/?authSource=admin";
    private const string Redis = "redis.invalid:6379,abortConnect=false";

    private static Dictionary<string, string?> Replicated() => new()
    {
        ["Lari:Deployment:MultiReplica"] = "true",
        ["Lari:Persistence:Provider"] = "mongodb",
        ["ConnectionStrings:Mongo"] = Mongo,
        ["ConnectionStrings:Redis"] = Redis,
        ["Agent:WorkspaceDirectory"] = "/var/lib/lari/workspace"
    };

    private static IConfiguration Config(IDictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    [Fact]
    public void ModeOff_NeedsNothing()
    {
        Assert.Empty(ReplicatedModeValidator.FindProblems(Config(new Dictionary<string, string?>())));
        Assert.Empty(ReplicatedModeValidator.FindProblems(Config(new Dictionary<string, string?> { ["Lari:Deployment:MultiReplica"] = "false" })));
        ReplicatedModeValidator.Validate(Config(new Dictionary<string, string?>()));
    }

    [Fact]
    public void ModeOnWithEverythingConfigured_Starts()
    {
        var configuration = Config(Replicated());

        Assert.Empty(ReplicatedModeValidator.FindProblems(configuration));
        ReplicatedModeValidator.Validate(configuration);
    }

    [Fact]
    public void ModeOnWithPostgresql_Starts()
    {
        var settings = Replicated();
        settings["Lari:Persistence:Provider"] = "postgresql";
        settings["ConnectionStrings:Postgres"] = "Host=postgres.invalid;Database=lari;Username=lari;Password=pw";

        Assert.Empty(ReplicatedModeValidator.FindProblems(Config(settings)));
    }

    [Fact]
    public void ModeOnWithExplicitRedisSettings_Starts()
    {
        var settings = Replicated();
        settings["Lari:Runs:EventBus"] = "redis";
        settings["Lari:Runs:Orchestration"] = "distributed";
        settings["Lari:Runs:SequenceAllocator"] = "redis";
        settings["Lari:Billing:Holds:Mode"] = "durable";
        settings["Lari:Chat:QuotaStore"] = "durable";

        Assert.Empty(ReplicatedModeValidator.FindProblems(Config(settings)));
    }

    public static TheoryData<string, string, string> UnmetPrerequisites() => new()
    {
        { "provider", "Lari:Persistence:Provider=memory", "persistence provider is 'memory'" },
        { "redis", "ConnectionStrings:Redis=", "ConnectionStrings:Redis is not set" },
        { "bus", "Lari:Runs:EventBus=memory", "Lari:Runs:EventBus resolves to 'memory'" },
        { "orchestration", "Lari:Runs:Orchestration=single-node", "Lari:Runs:Orchestration resolves to 'single-node'" },
        { "allocator", "Lari:Runs:SequenceAllocator=local", "Lari:Runs:SequenceAllocator resolves to 'local'" },
        { "holds", "Lari:Billing:Holds:Mode=local", "Lari:Billing:Holds:Mode is 'local'" },
        { "quota", "Lari:Chat:QuotaStore=local", "Lari:Chat:QuotaStore is 'local'" },
        { "workspace", "Agent:WorkspaceDirectory=", "Agent:WorkspaceDirectory is not set" },
        { "unknown bus value", "Lari:Runs:EventBus=kafka", "Lari:Runs:EventBus 'kafka' is not supported" }
    };

    [Theory]
    [MemberData(nameof(UnmetPrerequisites))]
    public void OneUnmetPrerequisite_FailsTheStartNamingIt(string _, string change, string expected)
    {
        var settings = Replicated();
        var parts = change.Split('=', 2);
        settings[parts[0]] = parts[1];
        var configuration = Config(settings);

        var problems = ReplicatedModeValidator.FindProblems(configuration);

        Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
        var error = Assert.Throws<InvalidOperationException>(() => ReplicatedModeValidator.Validate(configuration));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.Contains("Lari:Deployment:MultiReplica", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryUnmetPrerequisite_IsListedInOneMessage()
    {
        var configuration = Config(new Dictionary<string, string?>
        {
            ["Lari:Deployment:MultiReplica"] = "true",
            ["Lari:Persistence:Provider"] = "memory",
            ["Lari:Runs:EventBus"] = "memory",
            ["Lari:Runs:Orchestration"] = "single-node",
            ["Lari:Runs:SequenceAllocator"] = "local",
            ["Lari:Billing:Holds:Mode"] = "local",
            ["Lari:Chat:QuotaStore"] = "local"
        });

        var error = Assert.Throws<InvalidOperationException>(() => ReplicatedModeValidator.Validate(configuration));

        foreach (var expected in new[]
        {
            "persistence provider is 'memory'",
            "ConnectionStrings:Redis is not set",
            "Lari:Runs:EventBus resolves to 'memory'",
            "Lari:Runs:Orchestration resolves to 'single-node'",
            "Lari:Runs:SequenceAllocator resolves to 'local'",
            "Lari:Billing:Holds:Mode is 'local'",
            "Lari:Chat:QuotaStore is 'local'",
            "Agent:WorkspaceDirectory is not set"
        })
        {
            Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        }

        Assert.Contains("(8 problems)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiReplicaThatIsNotABoolean_FailsNamingTheKey()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ReplicatedModeValidator.FindProblems(Config(new Dictionary<string, string?> { ["Lari:Deployment:MultiReplica"] = "yes" })));

        Assert.Contains("Lari:Deployment:MultiReplica", error.Message, StringComparison.Ordinal);
    }

    // ---- the access cache must reach the other replicas (security review L7) ----

    [Fact]
    public void AnExplicitProcessAccessCache_IsRefusedWithAMessageThatNamesTheFix()
    {
        var settings = Replicated();
        settings["Lari:Access:Cache:Mode"] = "process";

        var problems = ReplicatedModeValidator.FindProblems(Config(settings));

        var problem = Assert.Single(problems);
        Assert.Contains("Lari:Access:Cache:Mode is 'process'", problem, StringComparison.Ordinal);
        Assert.Contains("Redis", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("redis")]
    [InlineData("off")]
    public void TheRedisBackedOrDisabledAccessCache_IsAccepted(string mode)
    {
        var settings = Replicated();
        settings["Lari:Access:Cache:Mode"] = mode;

        Assert.Empty(ReplicatedModeValidator.FindProblems(Config(settings)));
    }

    [Fact]
    public void AutoWithoutRedis_ReportsTheMissingRedisOnlyOnce()
    {
        var settings = Replicated();
        settings.Remove("ConnectionStrings:Redis");

        var problems = ReplicatedModeValidator.FindProblems(Config(settings));

        Assert.DoesNotContain(problems, problem => problem.Contains("Lari:Access:Cache:Mode", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("ConnectionStrings:Redis is not set", StringComparison.Ordinal));
    }

    [Fact]
    public void ASingleInstanceKeepsTheProcessAccessCache()
    {
        var settings = new Dictionary<string, string?> { ["Lari:Access:Cache:Mode"] = "process" };

        Assert.Empty(ReplicatedModeValidator.FindProblems(Config(settings)));
    }

    [Theory]
    [InlineData(null, false, CoreApiPersistence.InMemory, true)]
    [InlineData(null, false, CoreApiPersistence.PostgreSql, true)]
    [InlineData(null, true, CoreApiPersistence.Mongo, true)]
    [InlineData(null, true, CoreApiPersistence.PostgreSql, true)]
    [InlineData(null, true, CoreApiPersistence.InMemory, false)]
    [InlineData("auto", true, CoreApiPersistence.InMemory, false)]
    [InlineData("true", true, CoreApiPersistence.PostgreSql, true)]
    [InlineData("false", false, CoreApiPersistence.Mongo, false)]
    public void UserMediaStore_IsOnExceptForAReplicatedHostWithoutADurableIndex(string? setting, bool replicated, CoreApiPersistence provider, bool expected)
    {
        var settings = new Dictionary<string, string?> { ["Lari:Deployment:MultiReplica"] = replicated ? "true" : "false" };
        if (setting is not null)
        {
            settings["Lari:UserMedia:Enabled"] = setting;
        }

        Assert.Equal(expected, UserMediaHostSelection.IsEnabled(Config(settings), provider));
    }

    [Fact]
    public void UserMediaStore_RefusesAValueItDoesNotKnow()
    {
        var error = Assert.Throws<InvalidOperationException>(() => UserMediaHostSelection.IsEnabled(
            Config(new Dictionary<string, string?> { ["Lari:UserMedia:Enabled"] = "maybe" }), CoreApiPersistence.Mongo));

        Assert.Contains("Lari:UserMedia:Enabled", error.Message, StringComparison.Ordinal);
    }
}
