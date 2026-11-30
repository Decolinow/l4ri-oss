using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Asks a CLI for its version, so the host can record it and refuse one that is older than the profile requires.</summary>
public static partial class CliVersionProbe
{
    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionNumber();

    /// <summary>
    /// Runs <paramref name="executable"/> in the temporary directory with no input and returns the first <c>x.y.z</c> in its
    /// output, or <c>null</c> when it exits with an error, does not finish in time or prints no version.
    /// </summary>
    public static async Task<Version?> ReadAsync(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var output = new System.Text.StringBuilder();
        try
        {
            var exitCode = await new CliProcessSupervisor().RunAsync(
                executable, arguments, Path.GetTempPath(), environment, string.Empty,
                (line, _) => { lock (output) output.AppendLine(line); return ValueTask.CompletedTask; },
                timeout, cancellationToken);
            if (exitCode != 0) return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidDataException)
        {
            return null;
        }
        string text;
        lock (output) text = output.ToString();
        var match = VersionNumber().Match(text);
        return match.Success && Version.TryParse(match.Value, out var version) ? version : null;
    }
}
