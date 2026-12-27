using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class RepeatedToolCallTrackerTests
{
    [Fact]
    public void KeyOrderAndSurroundingSpacesDoNotMakeACallDifferent()
    {
        var tracker = new RepeatedToolCallTracker();

        Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("t", new Dictionary<string, object?> { ["a"] = 1, ["b"] = " x " }));
        Assert.Equal(RepeatedToolCallVerdict.Warn, tracker.Register("t", new Dictionary<string, object?> { ["b"] = "x", ["a"] = 1 }));
        Assert.Equal(RepeatedToolCallVerdict.Stop, tracker.Register("t", new Dictionary<string, object?> { ["a"] = 1, ["b"] = "x" }));
    }

    [Fact]
    public void DifferentArgumentsOrToolsStartOver_AndResetClearsTheCount()
    {
        var tracker = new RepeatedToolCallTracker();

        tracker.Register("t", null);
        Assert.Equal(RepeatedToolCallVerdict.Warn, tracker.Register("t", null));
        Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("t", new Dictionary<string, object?> { ["a"] = 1 }));
        Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("u", new Dictionary<string, object?> { ["a"] = 1 }));
        Assert.Equal(RepeatedToolCallVerdict.Warn, tracker.Register("u", new Dictionary<string, object?> { ["a"] = 1 }));
        tracker.Reset();
        Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("u", new Dictionary<string, object?> { ["a"] = 1 }));
    }

    [Fact]
    public void APollingCallIsAlwaysRun_AndBreaksTheSeriesOfTheCallBeforeIt()
    {
        var tracker = new RepeatedToolCallTracker();
        var args = () => new Dictionary<string, object?> { ["job"] = "j1" };

        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("job_status", args(), polling: true));
        }

        tracker.Register("t", null);
        Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("job_status", args(), polling: true));
        Assert.Equal(RepeatedToolCallVerdict.Run, tracker.Register("t", null));
        Assert.Equal(RepeatedToolCallVerdict.Warn, tracker.Register("t", null));
    }
}
