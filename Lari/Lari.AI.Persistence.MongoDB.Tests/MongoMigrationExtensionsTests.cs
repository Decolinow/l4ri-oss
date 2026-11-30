using Lari.AI.Persistence.MongoDB.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary><see cref="MongoMigrationExtensions.RunLariApiMongoMigrationsAsync"/>: the host-callable migration runner.</summary>
public sealed class MongoMigrationExtensionsTests
{
    private sealed class RecordingMigration(List<string> log, string name, Exception? failure = null) : IMongoCollectionMigration
    {
        public Task MigrateAsync(CancellationToken cancellationToken)
        {
            log.Add(name);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private static ServiceProvider Build(params IMongoCollectionMigration[] migrations)
    {
        var services = new ServiceCollection();
        foreach (var migration in migrations)
        {
            services.AddSingleton(migration);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task EveryRegisteredMigration_RunsInRegistrationOrder()
    {
        var log = new List<string>();
        using var provider = Build(new RecordingMigration(log, "first"), new RecordingMigration(log, "second"));

        await provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["first", "second"], log);
    }

    [Fact]
    public async Task WithoutMigrations_NothingHappens()
    {
        using var provider = Build();

        await provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ARunningTwice_IsHarmlessBecauseTheMigrationsAreIdempotent()
    {
        var log = new List<string>();
        using var provider = Build(new RecordingMigration(log, "only"));

        await provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken);
        await provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["only", "only"], log);
    }

    [Fact]
    public async Task ATimeout_BecomesAStartFailureThatNamesTheKeyAndOnlyTheExceptionType()
    {
        var log = new List<string>();
        using var provider = Build(new RecordingMigration(log, "slow", new TimeoutException("mongodb://user:secret@host:27017 timed out")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken));

        Assert.Contains("ConnectionStrings:Mongo", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(TimeoutException), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMongoException_StopsTheRunAndHidesTheDriverMessage()
    {
        var log = new List<string>();
        using var provider = Build(
            new RecordingMigration(log, "bad", new MongoConfigurationException("mongodb://user:secret@host bad option")),
            new RecordingMigration(log, "after"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken));

        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.Equal(["bad"], log);
    }

    [Fact]
    public async Task AnExceptionThatIsNotAMongoFailure_PassesThroughUnchanged()
    {
        var log = new List<string>();
        using var provider = Build(new RecordingMigration(log, "bug", new FormatException("a bug")));

        await Assert.ThrowsAsync<FormatException>(() => provider.RunLariApiMongoMigrationsAsync(TestContext.Current.CancellationToken));
    }
}
