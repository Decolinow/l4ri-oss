using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Replays recorded CLI output (one folder per CLI and version under <c>Fixtures</c>) through the runner, so an upstream change in
/// the event stream shows up as a failing replay and not in production.
/// </summary>
[Collection("CliProcesses")]
public sealed class CliRecordedFixtureTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Agents", "Execution", "Domain", "Fixtures");

    public static IEnumerable<TheoryDataRow<string>> Streams() =>
        Directory.Exists(Root)
            ? Directory.EnumerateFiles(Root, "*.jsonl", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/')).Order(StringComparer.Ordinal)
                .Select(relative => new TheoryDataRow<string>(relative) { TestDisplayName = relative })
            : [];

    [Fact]
    public void AtLeastNineStreamsAreRecordedAndEachHasItsExpectation()
    {
        var streams = Streams().Select(row => row.Data).ToList();

        Assert.True(streams.Count >= 9, $"Only {streams.Count} streams found under {Root}.");
        Assert.All(streams, relative => Assert.True(File.Exists(Path.Combine(Root, Path.ChangeExtension(relative, null) + ".expected.json")), relative));
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task EveryRecordedStreamReplaysToItsExpectedResult(string relative)
    {
        var kind = relative.Split('/')[0];
        var stream = Path.Combine(Root, relative);
        using var expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, Path.ChangeExtension(relative, null) + ".expected.json")));
        var (executable, arguments) = FakeCli.File(stream);
        long input = 0, output = 0;

        Task<CliExecutionResult> Run() => new CliExecutionRunner(new CliProcessSupervisor()).RunAsync(kind, executable, arguments,
            Path.GetTempPath(), FakeCli.Environment(), "prompt", (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(20),
            TestContext.Current.CancellationToken, usage => { input += usage.InputTokens; output += usage.OutputTokens; });

        var code = expected.RootElement.GetProperty("errorCode");
        if (code.ValueKind == JsonValueKind.Null)
        {
            var result = await Run();
            Assert.Equal(expected.RootElement.GetProperty("output").GetString(), result.Output);
            Assert.Equal(expected.RootElement.GetProperty("sessionIdPresent").GetBoolean(), !string.IsNullOrEmpty(result.SessionId));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<LariException>(Run);
            Assert.Contains($"({code.GetString()})", failure.Message);
        }
        Assert.Equal(expected.RootElement.GetProperty("inputTokens").GetInt64(), input);
        Assert.Equal(expected.RootElement.GetProperty("outputTokens").GetInt64(), output);
    }
}
