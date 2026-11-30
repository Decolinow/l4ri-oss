using System.Diagnostics.Metrics;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>One measurement of an instrument: its value and the tags it carried.</summary>
internal sealed record RecordedMeasurement(string Instrument, double Value, IReadOnlyDictionary<string, string> Tags);

/// <summary>
/// Collects the measurements of chosen instruments of the runtime meter (and of the instruments of any other meter named in
/// <c>meterNames</c>). The meter is process-wide, so the tests that use it run in the telemetry collection, one at a time.
/// </summary>
internal sealed class MetricRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly List<RecordedMeasurement> _measurements = [];

    public MetricRecorder(IReadOnlyCollection<string> instrumentNames, params string[] meterNames)
    {
        var meters = new HashSet<string>(meterNames.Length == 0 ? [LariDiagnostics.ServiceName] : meterNames, StringComparer.Ordinal);
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (meters.Contains(instrument.Meter.Name) && instrumentNames.Contains(instrument.Name))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.Start();
    }

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            map[tag.Key] = tag.Value?.ToString() ?? string.Empty;
        }

        lock (_measurements)
        {
            _measurements.Add(new RecordedMeasurement(instrument.Name, value, map));
        }
    }

    /// <summary>Asks the observable instruments to report now.</summary>
    public void Observe() => _listener.RecordObservableInstruments();

    public IReadOnlyList<RecordedMeasurement> Of(string instrument)
    {
        lock (_measurements)
        {
            return _measurements.Where(m => m.Instrument == instrument).ToList();
        }
    }

    /// <summary>The number added to a counter (or recorded in a histogram) with exactly this tag value.</summary>
    public int Count(string instrument, string tag, string value)
        => Of(instrument).Count(m => m.Tags.TryGetValue(tag, out var v) && v == value);

    /// <summary>
    /// Asserts the cardinality cap: every measurement of <paramref name="instrument"/> carries exactly the tag <paramref name="tag"/> and nothing
    /// else, with a value from <paramref name="vocabulary"/>.
    /// </summary>
    public void AssertWithinVocabulary(string instrument, string tag, params string[] vocabulary)
    {
        foreach (var measurement in Of(instrument))
        {
            Xunit.Assert.Equal([tag], measurement.Tags.Keys.ToArray());
            Xunit.Assert.Contains(measurement.Tags[tag], vocabulary);
        }
    }

    public void Dispose() => _listener.Dispose();
}
