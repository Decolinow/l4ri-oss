using System.Runtime.CompilerServices;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests.Load;

/// <summary>
/// The long load runs are off by default. They need <c>LARI_OBS_LOAD=1</c>; the default suite only runs the short
/// deterministic variant. <c>LARI_OBS_LOAD_SECONDS</c> sets the length of each scenario (default 10),
/// <c>LARI_OBS_LOAD_REPORT</c> names a file that receives one line per scenario.
/// </summary>
internal static class LoadGate
{
    public const string EnableVariable = "LARI_OBS_LOAD";
    public const string SecondsVariable = "LARI_OBS_LOAD_SECONDS";
    public const string ReportVariable = "LARI_OBS_LOAD_REPORT";
    public const string Category = "Load";

    public static bool Enabled => Environment.GetEnvironmentVariable(EnableVariable) == "1";

    public static int Seconds =>
        int.TryParse(Environment.GetEnvironmentVariable(SecondsVariable), out var seconds) && seconds > 0 ? seconds : 10;
}

/// <summary>A fact that is skipped unless the load category was switched on with <c>LARI_OBS_LOAD=1</c>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LoadFactAttribute : FactAttribute
{
    public LoadFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!LoadGate.Enabled) Skip = $"Load category is off; set {LoadGate.EnableVariable}=1 to run it.";
    }
}
