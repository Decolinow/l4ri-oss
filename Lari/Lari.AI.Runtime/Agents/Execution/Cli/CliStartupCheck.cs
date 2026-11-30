using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// At host start, asks each enabled profile's CLI for its version, logs it, and refuses to start when a profile requires a
/// minimum version the installed CLI does not reach. No credential is passed to the probe.
/// </summary>
public sealed class CliStartupCheck(CliAgentOptions options, ILogger<CliStartupCheck>? logger = null) : IHostedService
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Logs the configuration warnings and the version of each enabled CLI. Throws, so the host does not start, when a profile's <c>MinimumVersion</c> is not a version or the installed CLI is older than it or does not report its version.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "PATH", "SystemRoot" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) environment[name] = value;

        foreach (var warning in options.Warnings()) logger?.LogWarning("CLI configuration: {Warning}", warning);

        foreach (var profile in options.Profiles.Where(profile => profile.Enabled))
        {
            var version = await CliVersionProbe.ReadAsync(profile.Executable!, ["--version"], environment, ProbeTimeout, cancellationToken);
            logger?.LogInformation("CLI profile {Profile} ({Kind}) version {Version}", profile.Id, profile.ExecutionKind, version?.ToString() ?? "unknown");
            if (string.IsNullOrWhiteSpace(profile.MinimumVersion)) continue;
            if (!Version.TryParse(profile.MinimumVersion, out var minimum))
                throw new InvalidOperationException($"{CliAgentOptions.SectionName}:Profiles:{profile.Id}: MinimumVersion '{profile.MinimumVersion}' is not a version.");
            if (version is null || version < minimum)
                throw new InvalidOperationException(
                    $"{CliAgentOptions.SectionName}:Profiles:{profile.Id}: the installed CLI reports version {version?.ToString() ?? "unknown"}, below the required minimum {minimum}.");
        }
    }

    /// <summary>Does nothing.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
