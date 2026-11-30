using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;

namespace Lari.Samples.CliWorkspace;

/// <summary>
/// Wraps the library's <see cref="DefaultCliExecutionPlanFactory"/> with the two things the example needs and the library
/// does not do: it seeds the attempt's private workspace (which the library creates empty for every attempt) from a folder of
/// synthetic files, and it hands the fake CLI <c>DOTNET_ROOT</c>, because the plan's environment is deliberately minimal and
/// the fake CLI is a .NET application host. It also counts the plans it created, so the example can show that a refused run
/// never reached the point where a process would have been planned.
/// </summary>
public sealed class WorkspacePlanFactory(ICliExecutionPlanFactory inner, string seedDirectory) : ICliExecutionPlanFactory
{
    private int _plans;

    /// <summary>How many attempts were planned (an attempt refused before the process starts is not planned).</summary>
    public int PlansCreated => Volatile.Read(ref _plans);

    /// <inheritdoc />
    public async ValueTask<CliExecutionPlan> CreateAsync(
        AgentExecutionContext context, CliExecutionSelection selection, CancellationToken cancellationToken)
    {
        var plan = await inner.CreateAsync(context, selection, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _plans);
        CopyTree(seedDirectory, plan.WorkingDirectory);
        var environment = new Dictionary<string, string>(plan.Environment, StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_ROOT"] = DotnetRoot(),
        };
        return plan with { Environment = environment };
    }

    /// <summary>The folder that holds <c>shared/Microsoft.NETCore.App</c> for the runtime this process runs on.</summary>
    internal static string DotnetRoot() =>
        Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    private static void CopyTree(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
        }
    }
}
