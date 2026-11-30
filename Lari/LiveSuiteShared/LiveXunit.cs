using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.LiveSuites;

/// <summary>
/// The xunit side of the opt-in live suites, shared by source (linked into each test project, see the project file) so
/// every suite skips, stops and reports the same way. <see cref="LiveSuite"/> itself has no test-framework dependency.
/// </summary>
internal static class LiveXunit
{
    /// <summary>Skips the test, with a reason that never contains a secret, unless the gate lets the scenario run.</summary>
    public static LiveSuite Begin(LiveSuite suite, string step, decimal estimatedCostUsd, params string[] requiredVariableSuffixes)
    {
        var gate = suite.Gate(step, estimatedCostUsd, requiredVariableSuffixes);
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);
        suite.Sink = line => TestContext.Current.TestOutputHelper?.WriteLine(line);
        return suite;
    }

    /// <summary>Runs one scenario of the suite; a stop by the cost guard is reported as a skip.</summary>
    public static async Task RunAsync(
        LiveSuite suite, string name, decimal estimatedCostUsd, Func<LiveScenario, Task> body, double timeFactor = 1)
    {
        try
        {
            await suite.RunAsync(name, estimatedCostUsd, body, timeFactor);
        }
        catch (LiveStopException stop)
        {
            Assert.Skip(suite.Redact(stop.Message));
        }
    }
}
