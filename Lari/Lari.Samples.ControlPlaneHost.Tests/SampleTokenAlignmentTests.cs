using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.Samples.ControlPlaneHost.Tests;

/// <summary>
/// Keeps the checked-in sample worker tokens aligned with the control plane
/// targets, so a bare <c>dotnet run</c> of each worker authenticates without
/// environment overrides.
/// </summary>
public sealed class SampleTokenAlignmentTests
{
    [Theory]
    [InlineData("Lari.Samples.MemoryModuleWorker")]
    [InlineData("Lari.Samples.RetrievalModuleWorker")]
    public void WorkerServiceToken_MatchesControlPlaneTargetToken(string workerProject)
    {
        var worker = Load(workerProject);
        var section = worker.GetSection("Modules:distribution-control-plane");
        var capability = section["Capability"];
        var targetName = section["TargetName"];
        var workerToken = section["ServiceToken"];

        Assert.False(string.IsNullOrWhiteSpace(capability));
        Assert.False(string.IsNullOrWhiteSpace(targetName));
        Assert.False(string.IsNullOrWhiteSpace(workerToken));

        var controlPlane = Load("Lari.Samples.ControlPlaneHost");
        var target = controlPlane.GetSection($"Modules:distribution-target-{capability}-{targetName}");

        Assert.True(target.Exists(), $"Control plane has no target '{capability}-{targetName}'.");
        Assert.Equal(target["ServiceToken"], workerToken);
        Assert.True(workerToken!.Length >= 32, "Sample service tokens must meet the 32 character startup floor.");
    }

    private static IConfiguration Load(string project)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Lari.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "Lari", project, "appsettings.json");
        return new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();
    }
}
