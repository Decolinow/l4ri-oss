using System.Diagnostics.Metrics;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class UnreportedUsageSignalTests
{
    private sealed class WarningCounter : ILogger
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings++;
        }
    }

    [Fact]
    public void EveryCallIsCountedAndEachModelIsLoggedOnce()
    {
        var counted = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "lari.model.usage_unreported") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (tags.ToArray().Any(tag => tag.Key == "model" && Equals(tag.Value, "silent-model-under-test"))) counted += (int)value;
        });
        listener.Start();
        var logger = new WarningCounter();

        UnreportedUsageSignal.Record(logger, "p", "silent-model-under-test");
        UnreportedUsageSignal.Record(logger, "p", "silent-model-under-test");
        UnreportedUsageSignal.Record(logger, "p", "other-silent-model-under-test");

        Assert.Equal(2, counted);
        Assert.Equal(2, logger.Warnings);
    }
}
