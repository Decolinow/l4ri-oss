using Lari.AI.Runtime.Shared.Processes;
using System.Diagnostics;
using Xunit;

namespace Lari.AI.Runtime.Tests.Shared.Processes;

public sealed class ProcessTreeJobTests
{
    private static Process StartSleeper()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
            : new ProcessStartInfo("/bin/sleep", "30");
        info.RedirectStandardOutput = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return Process.Start(info)!;
    }

    [Fact]
    public async Task OnWindows_TheJobWithUserInterfaceRestrictions_IsActiveAndKillsTheProcessWhenDisposed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // no job object elsewhere: the call returns an inert instance
        }

        using var process = StartSleeper();
        try
        {
            var job = ProcessTreeJob.Attach(process, restrictUserInterface: true);

            Assert.True(job.IsActive);
            Assert.True(job.HasUserInterfaceRestrictions);
            Assert.False(process.HasExited);

            job.Dispose();
            await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public void WithoutTheRestrictionFlag_TheJobHasNoUserInterfaceLimits()
    {
        using var process = StartSleeper();
        try
        {
            using var job = ProcessTreeJob.Attach(process);

            Assert.False(job.HasUserInterfaceRestrictions);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public void OnOtherSystems_TheJobIsInert()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartSleeper();
        try
        {
            using var job = ProcessTreeJob.Attach(process, restrictUserInterface: true);

            Assert.False(job.IsActive);
            Assert.False(job.HasUserInterfaceRestrictions);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }
}
