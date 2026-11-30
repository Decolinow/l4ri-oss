using System.Runtime.CompilerServices;
using Xunit;

namespace Lari.AI.Observability.Contract.Tests;

/// <summary>
/// Decides whether the Docker-backed contract category and the live category may run. Both are off by default so the
/// default suite needs neither Docker nor a network. The environment is injected so the decision is itself testable.
/// </summary>
public static class ObsGate
{
    public const string ContractVariable = "LARI_OBS_CONTRACT";
    public const string LiveVariable = "LARI_OBS_LIVE";
    public const string LokiUrlVariable = "LARI_LOKI_URL";
    public const string TempoUrlVariable = "LARI_TEMPO_URL";
    public const string LokiTenantVariable = "LARI_LOKI_TENANT";

    public const string ContractCategory = "Contract";
    public const string LiveCategory = "Live";

    /// <summary>Why the contract category must be skipped, or null when it may run.</summary>
    public static string? ContractSkipReason(Func<string, string?> environment) =>
        environment(ContractVariable) == "1"
            ? null
            : $"Contract category is off; set {ContractVariable}=1 (Docker required) to run it.";

    /// <summary>Why the live category must be skipped, or null when it may run.</summary>
    public static string? LiveSkipReason(Func<string, string?> environment) =>
        environment(LiveVariable) == "1"
            ? null
            : $"Live category is off; set {LiveVariable}=1 with {LokiUrlVariable} and {TempoUrlVariable} to run it.";

    internal static string? FromEnvironment(string name) => Environment.GetEnvironmentVariable(name);

    internal static string ContractSkip => ContractSkipReason(FromEnvironment) ?? string.Empty;
}

/// <summary>A fact that needs Docker and the <c>LARI_OBS_CONTRACT=1</c> switch; skipped otherwise.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ContractFactAttribute : FactAttribute
{
    public ContractFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = ObsGate.ContractSkipReason(ObsGate.FromEnvironment);
    }
}

/// <summary>A fact against real, operator-provided Loki and Tempo endpoints; skipped unless <c>LARI_OBS_LIVE=1</c>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = ObsGate.LiveSkipReason(ObsGate.FromEnvironment);
    }
}
