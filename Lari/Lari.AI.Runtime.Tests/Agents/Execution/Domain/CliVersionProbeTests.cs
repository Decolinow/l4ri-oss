using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliVersionProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-version-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task ReadsTheFirstVersionNumberAFakeCliPrints()
    {
        var (executable, arguments) = FakeCli.Script("'tool 2.3.1 (build 4.5.6)'", "echo 'tool 2.3.1 (build 4.5.6)'");

        var version = await CliVersionProbe.ReadAsync(
            executable, arguments, FakeCli.Environment(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(new Version(2, 3, 1), version);
    }

    [Fact]
    public async Task NoVersionNumberOrAFailingCliYieldsNull()
    {
        var token = TestContext.Current.CancellationToken;
        var (plain, plainArguments) = FakeCli.Script("'no number here'", "echo 'no number here'");
        var (failing, failingArguments) = FakeCli.Script("'tool 1.2.3'; exit 1", "echo 'tool 1.2.3'; exit 1");

        Assert.Null(await CliVersionProbe.ReadAsync(plain, plainArguments, FakeCli.Environment(), TimeSpan.FromSeconds(10), token));
        Assert.Null(await CliVersionProbe.ReadAsync(failing, failingArguments, FakeCli.Environment(), TimeSpan.FromSeconds(10), token));
    }

    [Fact]
    public async Task ATimeoutYieldsNull()
    {
        var (executable, arguments) = FakeCli.Script("Start-Sleep -Seconds 30", "sleep 30");

        Assert.Null(await CliVersionProbe.ReadAsync(
            executable, arguments, FakeCli.Environment(), TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken));
    }

    /// <summary>A stand-in CLI that prints a version for any arguments.</summary>
    private string VersionedCli(string version)
    {
        Directory.CreateDirectory(_root);
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(_root, "fake-cli.cmd");
            File.WriteAllText(path, "@echo off\r\necho fake " + version + "\r\n");
            return path;
        }
        var script = Path.Combine(_root, "fake-cli");
        File.WriteAllText(script, "#!/bin/sh\necho fake " + version + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private CliAgentOptions OptionsFor(string executable, string? minimum) => new()
    {
        Enabled = true,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = executable, MinimumVersion = minimum,
                Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "k", Models = ["m"] }]
            }
        ]
    };

    [Fact]
    public async Task AProfileBelowItsMinimumVersionStopsTheStartup()
    {
        var check = new CliStartupCheck(OptionsFor(VersionedCli("1.2.3"), "9.0.0"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("9.0.0", failure.Message);
        Assert.Contains("1.2.3", failure.Message);
    }

    [Fact]
    public async Task ProfilesAtOrAboveTheirMinimumOrWithoutOneStart()
    {
        var token = TestContext.Current.CancellationToken;
        var executable = VersionedCli("2.3.1");

        await new CliStartupCheck(OptionsFor(executable, "2.3.1")).StartAsync(token);
        await new CliStartupCheck(OptionsFor(executable, null)).StartAsync(token);
    }

    [Fact]
    public void AnUnreadableMinimumVersionIsRejectedByValidation()
    {
        var options = OptionsFor(VersionedCli("1.0.0"), "latest");

        var failure = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("MinimumVersion", failure.Message);
    }
}
