using System.ComponentModel;
using System.Diagnostics;

namespace Lari.AI.Runtime.Shared.Processes;

/// <summary>
/// Starts a child process and absorbs the one start failure that is a race and not a fault: <c>ETXTBSY</c> ("text file
/// busy", errno 26 on Linux and macOS).
/// </summary>
/// <remarks>
/// A kernel refuses to execute a file while any process still holds it open for writing. When one thread writes an
/// executable (an installer, a launcher script) and another thread forks a child at that moment, the child inherits the
/// write handle until its own <c>exec</c> closes it, so an <c>exec</c> of the freshly written file can fail although
/// nothing is wrong. The condition ends within milliseconds, so a short bounded retry is the correct answer; every other
/// failure, and a file that stays busy, is thrown as before.
/// </remarks>
internal static class ProcessStart
{
    private const int TextFileBusy = 26;
    private const int MaxAttempts = 40;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Starts a process for <paramref name="startInfo"/>, retrying while the executable is busy.</summary>
    public static async Task<Process> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        for (var attempt = 1; ; attempt++)
        {
            var process = new Process { StartInfo = startInfo };
            try
            {
                process.Start();
                return process;
            }
            catch (Win32Exception exception) when (IsTextFileBusy(exception) && attempt < MaxAttempts)
            {
                process.Dispose();
            }
            catch
            {
                process.Dispose();
                throw;
            }

            await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool IsTextFileBusy(Win32Exception exception)
        => !OperatingSystem.IsWindows() && exception.NativeErrorCode == TextFileBusy;
}
