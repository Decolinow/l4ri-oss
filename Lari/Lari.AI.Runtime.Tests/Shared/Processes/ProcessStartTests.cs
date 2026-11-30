using System.ComponentModel;
using System.Diagnostics;
using Lari.AI.Runtime.Shared.Processes;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Shared.Processes;

public sealed class ProcessStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-process-start-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task AStartableExecutableStartsOnTheFirstAttempt()
    {
        var (executable, arguments) = FakeCli.Script("exit 0", "exit 0");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = await ProcessStart.StartAsync(info, TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task AMissingExecutableIsThrownAndNotMistakenForABusyOne()
    {
        var info = new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "lari-no-such-" + Guid.NewGuid().ToString("N")))
        {
            UseShellExecute = false
        };

        var failure = await Assert.ThrowsAsync<Win32Exception>(() => ProcessStart.StartAsync(info, TestContext.Current.CancellationToken));

        Assert.False(ProcessStart.IsTextFileBusy(failure));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AnExecutableThatIsStillOpenForWritingIsRetriedUntilItIsReleased()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows does not refuse to execute a file that is open for writing.");
        Directory.CreateDirectory(_root);
        var script = Path.Combine(_root, "busy-cli");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexit 0\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var info = new ProcessStartInfo(script) { UseShellExecute = false };

        var writer = new FileStream(script, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        try
        {
            // The condition the helper exists for: the kernel refuses to execute a file that is open for writing.
            var refused = Assert.Throws<Win32Exception>(() =>
            {
                using var direct = new Process { StartInfo = info };
                direct.Start();
            });
            Assert.True(ProcessStart.IsTextFileBusy(refused), $"Unexpected native error {refused.NativeErrorCode}: {refused.Message}");

            // Released a moment after the first attempt, as the writer of a freshly installed CLI does.
            var release = Task.Run(async () =>
            {
                await Task.Delay(300, TestContext.Current.CancellationToken);
                await writer.DisposeAsync();
            }, TestContext.Current.CancellationToken);
            using var process = await ProcessStart.StartAsync(info, TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            await release;

            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            await writer.DisposeAsync();
        }
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AnExecutableThatStaysBusyIsEventuallyThrown()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows does not refuse to execute a file that is open for writing.");
        Directory.CreateDirectory(_root);
        var script = Path.Combine(_root, "stuck-cli");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexit 0\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var writer = new FileStream(script, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        var failure = await Assert.ThrowsAsync<Win32Exception>(() =>
            ProcessStart.StartAsync(new ProcessStartInfo(script) { UseShellExecute = false }, TestContext.Current.CancellationToken));

        Assert.True(ProcessStart.IsTextFileBusy(failure));
    }
}
