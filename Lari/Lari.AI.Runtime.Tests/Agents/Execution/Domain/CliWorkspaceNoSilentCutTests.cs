using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliWorkspaceNoSilentCutTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "lari-ws-cut-" + Guid.NewGuid().ToString("N"));

    public CliWorkspaceNoSilentCutTests() => Directory.CreateDirectory(_workspace);

    public void Dispose() { try { Directory.Delete(_workspace, true); } catch (IOException) { } }

    [Fact]
    public async Task ListDir_SaysHowManyEntriesWereLeftOut()
    {
        for (var i = 0; i < 25; i++) File.WriteAllText(Path.Combine(_workspace, $"f{i:00}.txt"), "x");
        var gateway = new CliWorkspaceToolGateway(
            new CliAllowedWorkspaceGateway(), _workspace, new CliWorkspaceOptions { Enabled = true, MaxListEntries = 10 }, null, "t", "u", "s", "p\n1");

        var outcome = await gateway.CallAsync("workspace_list_dir", "{}", CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Contains("15 more entries not listed (25 in total", outcome.Text, StringComparison.Ordinal);
        Assert.Contains("f09.txt", outcome.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("f10.txt", outcome.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void BoundedOutput_KeepsTheHeadAndTheTailAndMarksTheMiddle()
    {
        var output = new CliWorkspaceToolGateway.BoundedOutput(100);
        var text = "HEAD" + new string('-', 1_000) + "TAIL-ERROR";
        foreach (var chunk in text.Chunk(7)) output.Append(chunk, chunk.Length);

        var result = output.ToString();

        Assert.StartsWith("HEAD", result, StringComparison.Ordinal);
        Assert.EndsWith("TAIL-ERROR", result, StringComparison.Ordinal);
        Assert.Contains("characters omitted from the middle", result, StringComparison.Ordinal);
        Assert.Contains($"{text.Length} in total", result, StringComparison.Ordinal);
    }

    [Fact]
    public void BoundedOutput_WithinTheLimitIsReturnedWhole()
    {
        var output = new CliWorkspaceToolGateway.BoundedOutput(100);
        var text = new string('a', 60) + new string('b', 30);
        output.Append(text.ToCharArray(), text.Length);
        Assert.Equal(text, output.ToString());
    }
}
