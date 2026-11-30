using System.Text;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// A scripted stdio MCP server for tests, written as a temporary PowerShell (Windows) or shell (elsewhere) script. It
/// answers every request that carries an <c>id</c> with the same canned <c>result</c>, so a test controls what the client
/// reads without a real server.
/// </summary>
internal sealed class FakeMcpServer : IDisposable
{
    private readonly string _directory;

    private FakeMcpServer(string directory, string command, string arguments)
    {
        _directory = directory;
        Command = command;
        Arguments = arguments;
    }

    public string Command { get; }

    public string Arguments { get; }

    /// <summary>Answers every request with <paramref name="resultJson"/> as its result.</summary>
    public static FakeMcpServer Responding(string resultJson = "{}")
        => Create(
            powerShell: $$"""
                while (($line = [Console]::In.ReadLine()) -ne $null) {
                  if ($line -match '"id":(\d+)') {
                    [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":' + $matches[1] + ',"result":{{resultJson}}}')
                    [Console]::Out.Flush()
                  }
                }
                """,
            shell: $$"""
                while IFS= read -r line; do
                  id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p')
                  if [ -n "$id" ]; then printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" '{{resultJson}}'; fi
                done
                """);

    /// <summary>Answers <c>initialize</c>, then stops reading its input and never answers again.</summary>
    public static FakeMcpServer AnsweringInitializeThenSleeping()
        => Create(
            powerShell: """
                $line = [Console]::In.ReadLine()
                if ($line -match '"id":(\d+)') {
                  [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":' + $matches[1] + ',"result":{}}')
                  [Console]::Out.Flush()
                }
                Start-Sleep -Seconds 120
                """,
            shell: """
                IFS= read -r line
                id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p')
                printf '{"jsonrpc":"2.0","id":%s,"result":{}}\n' "$id"
                sleep 120
                """);

    /// <summary>
    /// Answers <c>initialize</c>, then waits for the <c>tools/call</c> request and writes <paramref name="characters"/>
    /// characters with no line break.
    /// </summary>
    public static FakeMcpServer AnsweringInitializeThenWritingALongLine(int characters)
        => CreateWithCount(characters,
            powerShell: """
                $line = [Console]::In.ReadLine()
                if ($line -match '"id":(\d+)') {
                  [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":' + $matches[1] + ',"result":{}}')
                  [Console]::Out.Flush()
                }
                # The long line follows the tool call, not the handshake: a client that is still sending its initialized
                # notification must not find the server already misbehaving.
                while (($call = [Console]::In.ReadLine()) -ne $null -and $call -notmatch 'tools/call') { }
                $chunk = 'a' * 65536
                for ($i = 0; $i -lt CHARACTERS / 65536; $i++) { [Console]::Out.Write($chunk) }
                [Console]::Out.Flush()
                Start-Sleep -Seconds 120
                """,
            shell: """
                IFS= read -r line
                id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p')
                printf '{"jsonrpc":"2.0","id":%s,"result":{}}\n' "$id"
                while IFS= read -r call; do case "$call" in *tools/call*) break ;; esac; done
                head -c CHARACTERS /dev/zero | tr '\0' a
                sleep 120
                """);

    private static FakeMcpServer CreateWithCount(int characters, string powerShell, string shell)
    {
        var count = characters.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Create(powerShell.Replace("CHARACTERS", count), shell.Replace("CHARACTERS", count));
    }

    private static FakeMcpServer Create(string powerShell, string shell)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lari-fake-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(directory, "server.ps1");
            File.WriteAllText(script, powerShell, new UTF8Encoding(false));
            return new FakeMcpServer(
                directory,
                "powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"");
        }

        var shellScript = Path.Combine(directory, "server.sh");
        File.WriteAllText(shellScript, shell.Replace("\r\n", "\n"), new UTF8Encoding(false));
        return new FakeMcpServer(directory, "/bin/sh", $"\"{shellScript}\"");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // The server may still hold the script open; the temporary directory is cleaned by the system later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
