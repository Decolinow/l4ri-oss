namespace Lari.Samples.Common;

/// <summary>Whether a sample runs against deterministic fakes or against real providers.</summary>
public enum SampleRunMode
{
    /// <summary>No key, no network, no container. The default.</summary>
    Offline,

    /// <summary>Real providers, chosen by the sample's own environment variables. Costs money; needs confirmation.</summary>
    Real
}

/// <summary>
/// The run mode of a sample, read from <c>LARI_SAMPLE_MODE</c> (<c>offline</c> by default, or <c>real</c>) and
/// <c>LARI_SAMPLE_CONFIRM_COST</c> (<c>1</c> or <c>true</c> confirms the first paid call). A sample never reads a key
/// from here; real-mode keys come from variables the sample's README names, entered with the secure prompt pattern of
/// <c>docs/operations/live-provider-tests.md</c>.
/// </summary>
public sealed record SampleMode(SampleRunMode Mode, bool CostConfirmed)
{
    /// <summary>Name of the mode variable.</summary>
    public const string ModeVariable = "LARI_SAMPLE_MODE";

    /// <summary>Name of the cost confirmation variable.</summary>
    public const string ConfirmCostVariable = "LARI_SAMPLE_CONFIRM_COST";

    /// <summary>True when the sample runs against real providers.</summary>
    public bool IsReal => Mode == SampleRunMode.Real;

    /// <summary>The offline mode with nothing confirmed.</summary>
    public static SampleMode Offline { get; } = new(SampleRunMode.Offline, false);

    /// <summary>
    /// Parses the two values. A null or blank mode is offline; <c>offline</c> and <c>real</c> are accepted case
    /// insensitively; any other value throws <see cref="ArgumentException"/> instead of silently going offline.
    /// </summary>
    public static SampleMode Parse(string? mode, string? confirmCost)
    {
        var runMode = string.IsNullOrWhiteSpace(mode) ? SampleRunMode.Offline
            : mode.Trim().ToLowerInvariant() switch
            {
                "offline" => SampleRunMode.Offline,
                "real" => SampleRunMode.Real,
                _ => throw new ArgumentException(
                    $"{ModeVariable} must be 'offline' or 'real', not '{mode}'.", nameof(mode))
            };
        var confirmed = confirmCost?.Trim().ToLowerInvariant() is "1" or "true";
        return new SampleMode(runMode, confirmed);
    }

    /// <summary>Reads the mode from the environment. Pass <paramref name="read"/> to substitute the lookup in a test.</summary>
    public static SampleMode FromEnvironment(Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        return Parse(read(ModeVariable), read(ConfirmCostVariable));
    }

    /// <summary>
    /// Call before the first paid request. Offline always returns true. Real mode prints the cost and data-handling
    /// warning to <paramref name="output"/> and returns true only when the cost was confirmed.
    /// </summary>
    public bool TryConfirmCost(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!IsReal)
        {
            return true;
        }

        output.WriteLine("Real mode: this run calls paid providers and sends the sample's content to them.");
        if (CostConfirmed)
        {
            return true;
        }

        output.WriteLine($"Set {ConfirmCostVariable}=1 to confirm the cost and run.");
        return false;
    }
}
