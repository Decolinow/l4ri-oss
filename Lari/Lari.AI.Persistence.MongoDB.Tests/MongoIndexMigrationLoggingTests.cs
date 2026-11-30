using Lari.AI.Persistence.MongoDB.Migrations;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>L-7 of the quality audit: one Information summary instead of one line per migration.</summary>
public sealed class MongoIndexMigrationLoggingTests
{
    private sealed class Migration : IMongoCollectionMigration
    {
        public Task MigrateAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Capture : ILogger<MongoIndexMigrationService>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task ManyMigrations_LogOneInformationSummaryAndDebugLinesForTheRest()
    {
        var logger = new Capture();
        var service = new MongoIndexMigrationService(Enumerable.Range(0, 12).Select(static _ => (IMongoCollectionMigration)new Migration()), logger);

        await service.StartAsync(TestContext.Current.CancellationToken);

        var information = Assert.Single(logger.Lines, static l => l.Level == LogLevel.Information);
        Assert.StartsWith("Ran 12 Mongo collection migrations in ", information.Message, StringComparison.Ordinal);
        Assert.Equal(12, logger.Lines.Count(static l => l.Level == LogLevel.Debug));
    }

    [Fact]
    public async Task NoMigrations_StillLogTheSummary()
    {
        var logger = new Capture();

        await new MongoIndexMigrationService([], logger).StartAsync(TestContext.Current.CancellationToken);

        Assert.Single(logger.Lines, static l => l.Level == LogLevel.Information && l.Message.StartsWith("Ran 0 ", StringComparison.Ordinal));
    }
}
