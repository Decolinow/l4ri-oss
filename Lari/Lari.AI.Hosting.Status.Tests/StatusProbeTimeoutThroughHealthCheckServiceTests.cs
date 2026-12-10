using Lari.AI.Hosting.Status;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Hosting.Status.Tests;

/// <summary>
/// A status probe that hangs, run through the real <see cref="HealthCheckService"/>: the framework registration timeout can fire before the probe's own
/// timeout (the real registrations use the same 3 s for both), cancelling the token the probe was given. The report must still carry an Unhealthy entry
/// with a fixed text, and the framework must not log "threw an unhandled exception" for it.
/// </summary>
public sealed class StatusProbeTimeoutThroughHealthCheckServiceTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);

    [Fact]
    public async Task AHangingProbeWhoseRegistrationTimeoutFiresFirstIsReportedUnhealthyAndNotLoggedAsUnhandled()
    {
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            "loki",
            _ => new RedisStatusHealthCheck(_ => new TaskCompletionSource<TimeSpan>().Task, TimeSpan.FromSeconds(5)),
            HealthStatus.Unhealthy,
            ["status"],
            Short));
        await using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestContext.Current.CancellationToken);

        var entry = Assert.Single(report.Entries).Value;
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Contains("in time", entry.Description);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(logs.Messages, message => message.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ACallerCancellationIsNotLoggedAsAnUnhandledProbeException()
    {
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            "loki",
            _ => new RedisStatusHealthCheck(_ => new TaskCompletionSource<TimeSpan>().Task, TimeSpan.FromSeconds(30)),
            HealthStatus.Unhealthy,
            ["status"],
            TimeSpan.FromSeconds(30)));
        await using var provider = services.BuildServiceProvider();
        using var cancelled = new CancellationTokenSource(Short);

        try
        {
            await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(cancelled.Token);
        }
        catch (OperationCanceledException)
        {
        }

        Assert.DoesNotContain(logs.Messages, message => message.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }
}
