using System.Diagnostics.Metrics;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class LariDiagnosticsTests
{
    [Fact]
    public void RecordRunOutcome_EmitsAgentAndStatusTags()
    {
        // LariDiagnostics.RecordRunOutcome uses a single process-wide Meter, and xUnit runs test
        // classes in parallel by default — a MeterListener subscribed to this instrument sees
        // measurements from whatever other test happens to call it concurrently (e.g. runtime
        // tests that complete a real run). A unique agent name per invocation, filtered on
        // read, isolates this test's own measurement from that unrelated concurrent noise
        // without weakening the assertion.
        var agentName = $"weather-agent-{Guid.NewGuid():N}";
        var recorded = new List<(long Value, string? Agent, string? Status)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName
                && instrument.Name == "lari.agent.run_outcomes")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            string? agent = null;
            string? status = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "agent") agent = tag.Value?.ToString();
                if (tag.Key == "status") status = tag.Value?.ToString();
            }

            if (agent == agentName)
            {
                recorded.Add((measurement, agent, status));
            }
        });
        listener.Start();

        LariDiagnostics.RecordRunOutcome(agentName, "completed");

        Assert.Single(recorded);
        Assert.Equal(1, recorded[0].Value);
        Assert.Equal(agentName, recorded[0].Agent);
        Assert.Equal("completed", recorded[0].Status);
    }
}
