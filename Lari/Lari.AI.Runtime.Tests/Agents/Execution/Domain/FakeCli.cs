namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A stand-in for a CLI that runs on both Windows (PowerShell) and POSIX systems (<c>/bin/sh</c>).</summary>
internal static class FakeCli
{
    /// <summary>The executable and arguments that run <paramref name="powershell"/> on Windows and <paramref name="sh"/> elsewhere.</summary>
    public static (string Executable, string[] Arguments) Script(string powershell, string sh) =>
        OperatingSystem.IsWindows()
            ? (Path.Combine(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-Command", powershell])
            : ("/bin/sh", ["-c", sh]);

    /// <summary>A fake CLI that writes each line to its standard output.</summary>
    public static (string Executable, string[] Arguments) Lines(params string[] lines)
    {
        if (lines.Any(line => line.Contains('\''))) throw new ArgumentException("A line cannot contain a single quote.", nameof(lines));
        return Script(
            string.Join("\n", lines.Select(line => $"[Console]::Out.WriteLine('{line}')")),
            // A real CLI reads its prompt first; without this the shell can exit before the prompt is written.
            "cat > /dev/null\n" + string.Join("\n", lines.Select(line => $"printf '%s\n' '{line}'")));
    }

    /// <summary>A fake CLI that writes the file at <paramref name="path"/> to its standard output, as a recorded stream.</summary>
    public static (string Executable, string[] Arguments) File(string path)
    {
        if (path.Contains("'"))
            throw new ArgumentException("A path cannot contain a single quote.", nameof(path));
        return Script($"[Console]::Out.Write([IO.File]::ReadAllText('{path}'))", $"cat > /dev/null; cat '{path}'");
    }

    /// <summary>The minimal environment the fake CLI needs to start.</summary>
    public static Dictionary<string, string> Environment() =>
        OperatingSystem.IsWindows()
            ? new() { ["SystemRoot"] = System.Environment.GetEnvironmentVariable("SystemRoot")! }
            : new() { ["PATH"] = "/usr/bin:/bin" };
}
