using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliWorkspaceGatewayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-ws-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;
    private readonly ManualClock _clock = new();
    private readonly InMemoryCliApprovalStore _store;

    public CliWorkspaceGatewayTests()
    {
        _workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspace);
        _store = new InMemoryCliApprovalStore(_clock);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private CliWorkspaceToolGateway Gateway(CliWorkspaceOptions? options = null, ICliApprovalStore? store = null, bool noStore = false,
        string user = "u1", string session = "s1", string scope = "profile-1\n1") =>
        new(new CliAllowedWorkspaceGateway(), _workspace, options ?? new CliWorkspaceOptions { Enabled = true }, noStore ? null : store ?? _store, "t", user, session, scope);

    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static async Task<AgentToolCallOutcome> Call(CliWorkspaceToolGateway gateway, string tool, object args) =>
        await gateway.CallAsync("workspace_" + tool, Json(args), CancellationToken.None);

    private async Task Approve(Guid id) => Assert.NotNull(await _store.DecideAsync(id, "t", true, "admin", CancellationToken.None));

    private static Guid IdFrom(string text)
    {
        var start = text.IndexOf("id ", StringComparison.Ordinal) + 3;
        return Guid.Parse(text.AsSpan(start, 36));
    }

    [Fact]
    public async Task AnOperationThatNeedsApprovalPausesTheAttemptAndStoresTheRunItBelongsTo()
    {
        var usage = new AgentExecutionUsage();
        var runId = Guid.NewGuid();
        var gateway = new CliWorkspaceToolGateway(new CliAllowedWorkspaceGateway(), _workspace, new CliWorkspaceOptions { Enabled = true }, _store, "t", "u1", "s1",
            "profile-1\n1", usage, runId);
        File.WriteAllText(Path.Combine(_workspace, "a.txt"), "hello");

        // Reading needs no approval, so it does not pause.
        Assert.False((await Call(gateway, "read_file", new { path = "a.txt" })).IsError);
        Assert.Null(usage.Pause);

        var outcome = await Call(gateway, "write_file", new { path = "b.txt", content = "secret" });

        Assert.True(outcome.IsError);
        var pause = Assert.IsType<CliPauseRequest>(usage.Pause);
        Assert.Equal("workspace_write_file", pause.ToolName);
        Assert.DoesNotContain("secret", pause.Summary);
        var record = Assert.Single(await _store.ListAsync("t", "u1", CancellationToken.None));
        Assert.Equal(record.Id, pause.ApprovalId);
        Assert.Equal(runId, record.RunId);
        Assert.False(File.Exists(Path.Combine(_workspace, "b.txt")));

        // The first request of an attempt wins.
        await Call(gateway, "write_file", new { path = "c.txt", content = "other" });
        Assert.Equal(record.Id, usage.Pause!.ApprovalId);
    }

    [Fact]
    public async Task ListsTheTypedOperationsAndNoCommandToolWithoutAllowlist()
    {
        var names = (await Gateway().ListAsync(CancellationToken.None)).Select(t => t.Name).ToArray();
        Assert.Equal(["workspace_read_file", "workspace_list_dir", "workspace_write_file"], names);
    }

    [Fact]
    public async Task ReadAndListWorkWithoutApprovalAndRespectLimits()
    {
        File.WriteAllText(Path.Combine(_workspace, "a.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(_workspace, "sub"));
        var gateway = Gateway(new CliWorkspaceOptions { Enabled = true, MaxFileBytes = 10 });

        Assert.Equal("hello", (await Call(gateway, "read_file", new { path = "a.txt" })).Text);
        Assert.Equal("a.txt\nsub/", (await Call(gateway, "list_dir", new { })).Text);

        File.WriteAllText(Path.Combine(_workspace, "big.txt"), new string('x', 11));
        var big = await Call(gateway, "read_file", new { path = "big.txt" });
        Assert.True(big.IsError);
        Assert.Contains("larger", big.Text);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("sub/../../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("~/x")]
    [InlineData("")]
    public async Task PathsOutsideTheWorkspaceAreRejectedBeforeAnythingHappens(string path)
    {
        var gateway = Gateway();
        foreach (var operation in new[] { "read_file", "write_file" })
        {
            var outcome = await Call(gateway, operation, new { path, content = "x" });
            Assert.True(outcome.IsError);
            Assert.DoesNotContain("Approval required", outcome.Text);
        }
        Assert.Empty(await _store.ListAsync("t", null, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_root, "outside.txt")));
    }

    [Fact]
    public async Task LinksInsideTheWorkspaceAreRefused()
    {
        var outside = Path.Combine(_root, "secret.txt");
        File.WriteAllText(outside, "TOP-SECRET");
        try { File.CreateSymbolicLink(Path.Combine(_workspace, "link.txt"), outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not available here.");
        }
        var outcome = await Call(Gateway(), "read_file", new { path = "link.txt" });
        Assert.True(outcome.IsError);
        Assert.DoesNotContain("TOP-SECRET", outcome.Text);
    }

    [Fact]
    public async Task AWriteNeedsAnApprovalThatIsConsumedExactlyOnce()
    {
        var gateway = Gateway();
        var args = new { path = "notes/a.txt", content = "v1" };

        var first = await Call(gateway, "write_file", args);
        Assert.True(first.IsError);
        Assert.Contains("Approval required", first.Text);
        Assert.False(File.Exists(Path.Combine(_workspace, "notes", "a.txt")));
        var id = IdFrom(first.Text);

        // The same request does not create a second record while the first is pending.
        Assert.Equal(id, IdFrom((await Call(gateway, "write_file", args)).Text));
        Assert.Single(await _store.ListAsync("t", null, CancellationToken.None));

        await Approve(id);
        var done = await Call(gateway, "write_file", args);
        Assert.False(done.IsError, done.Text);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(_workspace, "notes", "a.txt")));

        // Single use: the same request again needs a new decision.
        var again = await Call(gateway, "write_file", args);
        Assert.True(again.IsError);
        Assert.NotEqual(id, IdFrom(again.Text));
    }

    [Fact]
    public async Task TheApprovalOfAWriteCarriesTheExactContentSoTheResumedAttemptCanRepeatIt()
    {
        var gateway = Gateway();
        var content = "<!DOCTYPE html>\n<h1>Brew Lab</h1>";

        var request = await Call(gateway, "write_file", new { path = "site/index.html", content });
        var record = Assert.Single(await _store.ListAsync("t", null, CancellationToken.None));

        Assert.Contains("write site/index.html (", record.Summary);
        Assert.EndsWith(content, record.Summary);
        Assert.DoesNotContain(content, request.Text);
    }

    [Fact]
    public async Task TheApprovalOfALargeWriteCarriesOnlyItsSizeNotTheContent()
    {
        var gateway = Gateway();
        var content = new string('x', CliWorkspaceToolGateway.MaxApprovalContentCharacters + 1);

        await Call(gateway, "write_file", new { path = "big.txt", content });
        var record = Assert.Single(await _store.ListAsync("t", null, CancellationToken.None));

        Assert.Equal($"write big.txt ({content.Length} bytes)", record.Summary);
    }

    [Theory]
    [InlineData("ok\n")]
    [InlineData("ok\r\n")]
    public async Task ACommandArgumentWithATrailingNewlineDoesNotMatchTheOperatorsPattern(string argument)
    {
        var gateway = Gateway(new CliWorkspaceOptions
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = "check", Executable = "/bin/echo", ArgumentPattern = "ok" }]
        });

        var outcome = await Call(gateway, "run_command", new { name = "check", args = new[] { argument } });

        Assert.True(outcome.IsError);
        Assert.Contains("argument is not allowed", outcome.Text);
        Assert.DoesNotContain("Approval required", outcome.Text);
    }

    [Theory]
    [InlineData("../outside.html")]
    [InlineData("a/../../outside.html")]
    [InlineData("/etc/passwd")]
    [InlineData("~/x.html")]
    public async Task ACommandArgumentThatClimbsOutOfTheWorkspaceIsRefusedEvenWhenThePatternAllowsIt(string argument)
    {
        var gateway = Gateway(new CliWorkspaceOptions
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = "check", Executable = "/bin/echo", ArgumentPattern = "[A-Za-z0-9_./~-]+" }]
        });

        var outcome = await Call(gateway, "run_command", new { name = "check", args = new[] { argument } });

        Assert.True(outcome.IsError);
        Assert.Contains("argument is not allowed", outcome.Text);
        Assert.DoesNotContain("Approval required", outcome.Text);
    }

    [Theory]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("c:relative.txt")]
    [InlineData(@"\\host\share\file")]
    [InlineData("//host/share/file")]
    [InlineData(@"\rooted")]
    [InlineData(@"sub\..\..\outside")]
    public async Task ACommandArgumentThatNamesAWindowsAbsoluteOrUncPathIsRefusedEvenWhenThePatternAllowsAnything(string argument)
    {
        var gateway = Gateway(new CliWorkspaceOptions
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = "check", Executable = "/bin/echo", ArgumentPattern = ".+" }]
        });

        var outcome = await Call(gateway, "run_command", new { name = "check", args = new[] { argument } });

        Assert.True(outcome.IsError);
        Assert.Contains("argument is not allowed", outcome.Text);
    }

    [Fact]
    public async Task AWriteBlockedByAFileParentReturnsAnErrorAndKeepsTheApproval()
    {
        var gateway = Gateway();
        var args = new { path = "notes/x.txt", content = "v1" };
        await Approve(IdFrom((await Call(gateway, "write_file", args)).Text));
        var blocker = Path.Combine(_workspace, "notes");
        File.WriteAllText(blocker, "not a directory");

        var blocked = await Call(gateway, "write_file", args);

        Assert.True(blocked.IsError);
        Assert.Contains("parent", blocked.Text);
        Assert.DoesNotContain(_root, blocked.Text);
        File.Delete(blocker);
        // Everything that can be checked without an effect is checked before the approval is spent.
        var done = await Call(gateway, "write_file", args);
        Assert.False(done.IsError, done.Text);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(_workspace, "notes", "x.txt")));
    }

    [Fact]
    public async Task AWriteToADirectoryPathIsRefusedBeforeTheApproval()
    {
        Directory.CreateDirectory(Path.Combine(_workspace, "taken"));
        var gateway = Gateway();

        var outcome = await Call(gateway, "write_file", new { path = "taken", content = "v1" });

        Assert.True(outcome.IsError);
        Assert.Contains("directory", outcome.Text);
        Assert.DoesNotContain("Approval required", outcome.Text);
        Assert.Empty(await _store.ListAsync("t", null, CancellationToken.None));
    }

    [Fact]
    public async Task AnIoFailureAfterConsumptionReturnsAnErrorOutcome()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.UserName == "root", "A superuser can write to a read-only file.");
        var gateway = Gateway();
        var args = new { path = "locked.txt", content = "v1" };
        var target = Path.Combine(_workspace, "locked.txt");
        await Approve(IdFrom((await Call(gateway, "write_file", args)).Text));
        File.WriteAllText(target, "old");
        File.SetAttributes(target, FileAttributes.ReadOnly);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead);
        try
        {
            var failed = await Call(gateway, "write_file", args);

            Assert.True(failed.IsError);
            Assert.Contains("file system error", failed.Text);
            Assert.DoesNotContain(_root, failed.Text);
            Assert.Equal("old", File.ReadAllText(target));
            // The effect may have partly happened, so the spent approval is not given back.
            Assert.Contains("Approval required", (await Call(gateway, "write_file", args)).Text);
        }
        finally
        {
            File.SetAttributes(target, FileAttributes.Normal);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task AnApprovalDoesNotCoverDifferentArgumentsOrOtherUsersAndSessions()
    {
        var gateway = Gateway();
        var id = IdFrom((await Call(gateway, "write_file", new { path = "a.txt", content = "v1" })).Text);
        await Approve(id);

        Assert.True((await Call(gateway, "write_file", new { path = "a.txt", content = "v2" })).IsError);
        Assert.True((await Call(gateway, "write_file", new { path = "b.txt", content = "v1" })).IsError);
        Assert.True((await Call(Gateway(user: "u2"), "write_file", new { path = "a.txt", content = "v1" })).IsError);
        Assert.True((await Call(Gateway(session: "s2"), "write_file", new { path = "a.txt", content = "v1" })).IsError);
        Assert.False(File.Exists(Path.Combine(_workspace, "a.txt")));
        Assert.False((await Call(gateway, "write_file", new { path = "a.txt", content = "v1" })).IsError);
    }

    [Fact]
    public async Task RejectionExpiryAndRevocationAllPreventTheEffect()
    {
        var gateway = Gateway();

        var rejected = IdFrom((await Call(gateway, "write_file", new { path = "r.txt", content = "x" })).Text);
        Assert.NotNull(await _store.DecideAsync(rejected, "t", false, "admin", CancellationToken.None));
        Assert.True((await Call(gateway, "write_file", new { path = "r.txt", content = "x" })).IsError);

        var expiring = IdFrom((await Call(gateway, "write_file", new { path = "e.txt", content = "x" })).Text);
        await Approve(expiring);
        _clock.Advance(TimeSpan.FromMinutes(61));
        Assert.True((await Call(gateway, "write_file", new { path = "e.txt", content = "x" })).IsError);
        Assert.False(File.Exists(Path.Combine(_workspace, "e.txt")));

        var revoked = IdFrom((await Call(gateway, "write_file", new { path = "v.txt", content = "x" })).Text);
        await Approve(revoked);
        Assert.NotNull(await _store.RevokeAsync(revoked, "t", "admin", CancellationToken.None));
        Assert.True((await Call(gateway, "write_file", new { path = "v.txt", content = "x" })).IsError);
        Assert.False(File.Exists(Path.Combine(_workspace, "v.txt")));
    }

    [Fact]
    public async Task ADecisionFromAnotherTenantIsIgnoredAndWithoutAStoreNothingRuns()
    {
        var gateway = Gateway();
        var id = IdFrom((await Call(gateway, "write_file", new { path = "a.txt", content = "x" })).Text);
        Assert.Null(await _store.DecideAsync(id, "other-tenant", true, "mallory", CancellationToken.None));
        Assert.True((await Call(gateway, "write_file", new { path = "a.txt", content = "x" })).IsError);

        var denied = await Call(Gateway(noStore: true), "write_file", new { path = "a.txt", content = "x" });
        Assert.True(denied.IsError);
        Assert.False(File.Exists(Path.Combine(_workspace, "a.txt")));
    }

    [Fact]
    public async Task AnApprovalFromOneProfileIsNotConsumedByAnother()
    {
        var args = new { path = "a.txt", content = "v1" };
        var first = Gateway(scope: "p1\n1");
        var id = IdFrom((await Call(first, "write_file", args)).Text);
        await Approve(id);

        var other = await Call(Gateway(scope: "p2\n1"), "write_file", args);

        Assert.True(other.IsError);
        Assert.Contains("Approval required", other.Text);
        Assert.NotEqual(id, IdFrom(other.Text));
        Assert.False(File.Exists(Path.Combine(_workspace, "a.txt")));
        Assert.False((await Call(first, "write_file", args)).IsError);
    }

    [Fact]
    public async Task AnApprovalFromAnotherRevisionOfTheProfileIsNotConsumed()
    {
        var args = new { path = "a.txt", content = "v1" };
        var id = IdFrom((await Call(Gateway(scope: "p1\n1"), "write_file", args)).Text);
        await Approve(id);

        var revised = await Call(Gateway(scope: "p1\n2"), "write_file", args);

        Assert.True(revised.IsError);
        Assert.Contains("Approval required", revised.Text);
    }

    [Fact]
    public async Task AnApprovalDoesNotSurviveAChangedExecutable()
    {
        static CliWorkspaceOptions WithExecutable(string executable) => new()
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = "say", Executable = executable, Arguments = ["fixed"] }]
        };
        var args = new { name = "say" };
        var id = IdFrom((await Call(Gateway(WithExecutable("/bin/echo")), "run_command", args)).Text);
        await Approve(id);

        var changed = await Call(Gateway(WithExecutable("/bin/true")), "run_command", args);

        Assert.True(changed.IsError);
        Assert.Contains("Approval required", changed.Text);
        Assert.NotEqual(id, IdFrom(changed.Text));
    }

    [Fact]
    public async Task AnApprovalDoesNotSurviveChangedFixedArguments()
    {
        static CliWorkspaceOptions WithArguments(string argument) => new()
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = "say", Executable = "/bin/echo", Arguments = [argument] }]
        };
        var args = new { name = "say" };
        await Approve(IdFrom((await Call(Gateway(WithArguments("one")), "run_command", args)).Text));

        var changed = await Call(Gateway(WithArguments("two")), "run_command", args);

        Assert.True(changed.IsError);
        Assert.Contains("Approval required", changed.Text);
    }

    [Fact]
    public async Task ApprovalRequiredOperationsNeedASession()
    {
        File.WriteAllText(Path.Combine(_workspace, "a.txt"), "hello");
        var gateway = Gateway(session: "");

        var write = await Call(gateway, "write_file", new { path = "b.txt", content = "x" });

        Assert.True(write.IsError);
        Assert.Contains("needs a chat session", write.Text);
        Assert.Empty(await _store.ListAsync("t", null, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_workspace, "b.txt")));
        Assert.Equal("hello", (await Call(gateway, "read_file", new { path = "a.txt" })).Text);
    }

    [Fact]
    public async Task AutoApprovedWritesRunWithoutASession()
    {
        var gateway = Gateway(new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [] }, session: "");

        Assert.False((await Call(gateway, "write_file", new { path = "b.txt", content = "x" })).IsError);
    }

    [Fact]
    public async Task AutoApprovedWritesRunDirectlyAndAreStillBounded()
    {
        var gateway = Gateway(new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [], MaxFileBytes = 8, MaxWrittenBytes = 12 });
        Assert.False((await Call(gateway, "write_file", new { path = "a.txt", content = "12345678" })).IsError);
        Assert.True((await Call(gateway, "write_file", new { path = "b.txt", content = "123456789" })).IsError);
        // 8 bytes written, a second 8 passes the per-attempt cap of 12.
        Assert.True((await Call(gateway, "write_file", new { path = "c.txt", content = "12345678" })).IsError);
        Assert.False(File.Exists(Path.Combine(_workspace, "c.txt")));
    }

    [Theory]
    [InlineData("ATTACHMENTS/x.txt")]
    [InlineData("Attachments/sub/x.txt")]
    public async Task WritesUnderAttachmentsAreRefusedInAnyCase(string path)
    {
        var gateway = Gateway(new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [] });

        var outcome = await Call(gateway, "write_file", new { path, content = "x" });

        Assert.True(outcome.IsError);
        Assert.Contains("Attached files are read-only.", outcome.Text);
    }

    [Theory]
    [InlineData(".claude/settings.json")]
    [InlineData("CLAUDE.md")]
    [InlineData("sub/CLAUDE.md")]
    [InlineData("AGENTS.md")]
    [InlineData("opencode.json")]
    [InlineData(".codex/config.toml")]
    [InlineData(".mcp.json")]
    [InlineData(".CLAUDE/settings.json")]
    [InlineData("deep/er/agents.MD")]
    [InlineData(".opencode/agent/x.md")]
    [InlineData(".git/hooks/pre-commit")]
    public async Task WritesToCliConfigurationPathsAreRefused(string path)
    {
        var gateway = Gateway(new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [] });

        var outcome = await Call(gateway, "write_file", new { path, content = "x" });

        Assert.True(outcome.IsError);
        Assert.Contains("reserved", outcome.Text);
        Assert.False(File.Exists(Path.Combine(_workspace, path)));
    }

    [Fact]
    public async Task AReservedPathIsRefusedBeforeAnApprovalIsRequested()
    {
        var outcome = await Call(Gateway(), "write_file", new { path = "CLAUDE.md", content = "x" });

        Assert.True(outcome.IsError);
        Assert.DoesNotContain("Approval required", outcome.Text);
        Assert.Empty(await _store.ListAsync("t", null, CancellationToken.None));
    }

    [Fact]
    public async Task OrdinaryFilesWithSimilarNamesAreStillWritable()
    {
        var gateway = Gateway(new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [] });

        Assert.False((await Call(gateway, "write_file", new { path = "docs/claude.txt", content = "x" })).IsError);
        Assert.False((await Call(gateway, "write_file", new { path = "notes/agents.txt", content = "x" })).IsError);
        Assert.False((await Call(gateway, "write_file", new { path = "opencode.json.bak", content = "x" })).IsError);
    }

    private static CliWorkspaceOptions WithCommands() => new()
    {
        Enabled = true,
        Commands =
        [
            new CliAllowedCommand { Name = "say", Executable = "/bin/echo", Arguments = ["fixed"], ArgumentPattern = "[a-z]{1,8}", MaxExtraArguments = 2 },
            new CliAllowedCommand { Name = "nap", Executable = "/bin/sleep", Arguments = ["30"] },
            new CliAllowedCommand { Name = "env", Executable = "/usr/bin/env" }
        ],
        CommandTimeoutSeconds = 1
    };

    [Fact]
    public async Task AllowlistedCommandsRunOnlyWithTheirFixedShapeAndAnApproval()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses POSIX utilities.");
        var gateway = Gateway(WithCommands());
        var tools = (await gateway.ListAsync(CancellationToken.None)).Select(t => t.Name);
        Assert.Contains("workspace_run_command", tools);

        // Validation happens before any approval is requested.
        foreach (var bad in new object[]
        {
            new { name = "rm" },
            new { name = "say", args = new[] { "UPPER" } },
            new { name = "say", args = new[] { "a; ls" } },
            new { name = "say", args = new[] { "a", "b", "c" } },
            new { name = "nap", args = new[] { "x" } }
        })
            Assert.DoesNotContain("Approval required", (await Call(gateway, "run_command", bad)).Text);
        Assert.Empty(await _store.ListAsync("t", null, CancellationToken.None));

        var request = await Call(gateway, "run_command", new { name = "say", args = new[] { "hi" } });
        Assert.Contains("Approval required", request.Text);
        await Approve(IdFrom(request.Text));
        var outcome = await Call(gateway, "run_command", new { name = "say", args = new[] { "hi" } });
        Assert.False(outcome.IsError, outcome.Text);
        Assert.Contains("exit 0", outcome.Text);
        Assert.Contains("fixed hi", outcome.Text);
    }

    [Fact]
    public async Task ACommandRunsWithAnEmptyEnvironmentAndIsStoppedAtItsTimeLimit()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses POSIX utilities.");
        Environment.SetEnvironmentVariable("LARI_TEST_SECRET", "LEAK");
        try
        {
            var options = WithCommands();
            options.ApprovalRequired = [];
            var gateway = Gateway(options);
            var env = await Call(gateway, "run_command", new { name = "env" });
            Assert.DoesNotContain("LEAK", env.Text);
            Assert.DoesNotContain("LARI_TEST_SECRET", env.Text);

            var started = DateTime.UtcNow;
            var nap = await Call(gateway, "run_command", new { name = "nap" });
            Assert.True(nap.IsError);
            Assert.Contains("time limit", nap.Text);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        }
        finally { Environment.SetEnvironmentVariable("LARI_TEST_SECRET", null); }
    }


    [Fact]
    public async Task ACommandWhoseBackgroundChildKeepsThePipesOpenIsReportedByItsExitStatus()
    {
        // The shell exits at once and leaves a child that holds the output pipes for about 20 seconds; the answer must not wait for it.
        var command = OperatingSystem.IsWindows()
            ? new CliAllowedCommand
            {
                Name = "leave", Executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = ["/c", "start /b ping -n 20 127.0.0.1"]
            }
            : new CliAllowedCommand { Name = "leave", Executable = "/bin/sh", Arguments = ["-c", "sleep 20 & exit 0"] };
        var options = new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [], Commands = [command], CommandTimeoutSeconds = 8 };
        var gateway = Gateway(options);

        var started = DateTime.UtcNow;
        var outcome = await Call(gateway, "run_command", new { name = "leave" });

        Assert.False(outcome.IsError, outcome.Text);
        Assert.StartsWith("exit 0", outcome.Text);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(6), "The call waited for the child that holds the pipes.");
    }
    [Fact]
    public async Task HostToolsPassThroughUnchanged()
    {
        var inner = new Inner();
        var gateway = new CliWorkspaceToolGateway(inner, _workspace, new CliWorkspaceOptions { Enabled = true }, _store, "t", "u", "s", "profile-1\n1");
        Assert.Contains("host_tool", (await gateway.ListAsync(CancellationToken.None)).Select(t => t.Name));
        Assert.Equal("from-host", (await gateway.CallAsync("host_tool", "{}", CancellationToken.None)).Text);
        Assert.Equal(["host_tool"], inner.Calls);
    }

    /// <summary>An inner gateway that also takes part in the run: it admits a fixed number of calls and keeps what it is told.</summary>
    private sealed class ObservingInner(int admitted) : IAgentToolGateway, ICliToolCallObserver, ICliWorkspaceAccess
    {
        public ValueTask<bool> CanUseAsync(ToolDescriptor tool, CancellationToken cancellationToken) => ValueTask.FromResult(true);
        private int _admitted = admitted;
        public List<(string CallId, string ToolName, string Summary, bool IsError)> Records { get; } = [];
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([]);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only workspace calls are expected here.");
        public bool TryAdmit() => _admitted-- > 0;
        public void Record(string callId, string toolName, string summary, bool isError) => Records.Add((callId, toolName, summary, isError));
    }

    [Fact]
    public async Task WorkspaceCallsAreAdmittedAndRecordedThroughTheObserver()
    {
        File.WriteAllText(Path.Combine(_workspace, "secret.txt"), "TOP-SECRET-CONTENT");
        var inner = new ObservingInner(admitted: 1);
        var gateway = new CliWorkspaceToolGateway(inner, _workspace, new CliWorkspaceOptions { Enabled = true }, _store, "t", "u1", "s1", "profile-1\n1");

        var first = await Call(gateway, "list_dir", new { });
        var second = await Call(gateway, "list_dir", new { });
        var read = await gateway.CallAsync("workspace_read_file", Json(new { path = "secret.txt" }), CancellationToken.None);

        Assert.False(first.IsError);
        Assert.True(second.IsError);
        Assert.Contains("tool call limit", second.Text);
        Assert.True(read.IsError);
        Assert.Equal(3, inner.Records.Count);
        Assert.Equal(("workspace_list_dir", "list .", false), (inner.Records[0].ToolName, inner.Records[0].Summary, inner.Records[0].IsError));
        Assert.Equal(first.CallId, inner.Records[0].CallId);
        Assert.True(inner.Records[1].IsError);
        Assert.Contains("tool call limit", inner.Records[1].Summary);
        Assert.All(inner.Records, record => Assert.DoesNotContain("TOP-SECRET", record.Summary));
    }

    [Fact]
    public async Task AWorkspaceCallRecordsItsSummaryAndNeverTheContent()
    {
        var inner = new ObservingInner(admitted: 10);
        var gateway = new CliWorkspaceToolGateway(inner, _workspace, new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [] }, _store, "t", "u1", "s1", "profile-1\n1");

        await gateway.CallAsync("workspace_write_file", Json(new { path = "notes.txt", content = "TOP-SECRET-CONTENT" }), CancellationToken.None);
        await gateway.CallAsync("workspace_read_file", Json(new { path = "notes.txt" }), CancellationToken.None);

        Assert.Equal(["write notes.txt (18 bytes)", "read notes.txt"], inner.Records.Select(record => record.Summary));
        Assert.All(inner.Records, record => Assert.False(record.IsError));
    }

    private sealed class Inner : IAgentToolGateway, ICliWorkspaceAccess
    {
        public ValueTask<bool> CanUseAsync(ToolDescriptor tool, CancellationToken cancellationToken) => ValueTask.FromResult(true);
        public List<string> Calls { get; } = [];
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([new ToolDescriptor("host_tool", "d", [])]);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
        {
            Calls.Add(toolName);
            return ValueTask.FromResult(new AgentToolCallOutcome("c", toolName, "from-host", false));
        }
    }

    [Fact]
    public async Task ThePlanStartsTheBridgeForWorkspaceToolsEvenWithoutHostTools()
    {
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex,
                    Executable = OperatingSystem.IsWindows() ? @"C:\tools\codex.exe" : "/usr/bin/codex",
                    Workspace = new CliWorkspaceOptions { Enabled = true },
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "k", Models = ["m"] }]
                }
            ]
        };
        options.Validate();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m" },
            new AgentRunRequest(AgentId.Create(), "hi") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default) { ToolGateway = new CliAllowedWorkspaceGateway() };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, _store));
        var plan = await resolver.ResolveAsync(context, CancellationToken.None);
        Assert.True(plan.Environment.ContainsKey("LARI_BRIDGE_TOKEN"));
        await plan.Cleanup!();
    }

    [Theory]
    [InlineData("bad name", "/bin/echo", null)]
    [InlineData("ok", "relative/echo", null)]
    [InlineData("ok", "/bin/echo", "([")]
    public void InvalidWorkspaceCommandsAreRejectedAtStartup(string name, string executable, string? pattern)
    {
        var workspace = new CliWorkspaceOptions
        {
            Enabled = true,
            Commands = [new CliAllowedCommand { Name = name, Executable = executable, ArgumentPattern = pattern }]
        };
        var options = new CliAgentOptions
        {
            Enabled = true,
            Profiles = [new CliProfileOptions { Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Enabled = false, Workspace = workspace }]
        };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }
}

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
