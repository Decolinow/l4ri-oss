using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliSessionTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly ManualClock _clock = new();
    private readonly InMemoryCliSessionStore _store;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-sess-" + Guid.NewGuid().ToString("N"));

    public CliSessionTests() => _store = new InMemoryCliSessionStore(_clock);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private ValueTask<CliSessionLease> Acquire(int history, string profileRev = "1", string connectionRev = "1", string model = "m", string session = "s1") =>
        _store.AcquireAsync("t", session, "p", profileRev, "c", connectionRev, model, history, Ttl, Lease, CancellationToken.None);

    [Fact]
    public async Task TheFirstAttemptStartsAPersistentSessionAndTheNextOneResumesIt()
    {
        var first = await Acquire(0);
        Assert.True(first.Persistent);
        Assert.False(first.Resuming);
        await _store.CommitAsync(first.Record.Id, "ext-1", 2, Ttl, CancellationToken.None);

        var second = await Acquire(2);
        Assert.True(second.Resuming);
        Assert.Equal("ext-1", second.Record.ExternalId);
        Assert.Equal(first.Record.Id, second.Record.Id);
    }

    [Fact]
    public async Task TwoConcurrentResumesCannotBothHoldTheSession()
    {
        var first = await Acquire(0);
        await _store.CommitAsync(first.Record.Id, "ext-1", 2, Ttl, CancellationToken.None);

        var winner = await Acquire(2);
        var loser = await Acquire(2);
        Assert.True(winner.Resuming);
        Assert.False(loser.Resuming);
        Assert.False(loser.Persistent);

        // Once the winner commits, the next turn resumes again; a crashed holder is freed when its lease runs out.
        await _store.CommitAsync(winner.Record.Id, "ext-1", 4, Ttl, CancellationToken.None);
        Assert.True((await Acquire(4)).Resuming);
        _clock.Advance(Lease + TimeSpan.FromSeconds(1));
        Assert.True((await Acquire(4)).Persistent);
    }

    [Theory]
    [InlineData("history", 0)]
    [InlineData("history", 3)]
    [InlineData("profile", 2)]
    [InlineData("connection", 2)]
    [InlineData("model", 2)]
    [InlineData("expiry", 2)]
    public async Task AnyDivergenceFallsBackToAFreshSessionAndSupersedesTheOldOne(string change, int history)
    {
        var first = await Acquire(0);
        await _store.CommitAsync(first.Record.Id, "ext-1", 2, Ttl, CancellationToken.None);
        if (change == "expiry") _clock.Advance(Ttl + TimeSpan.FromSeconds(1));

        var next = await Acquire(history,
            profileRev: change == "profile" ? "2" : "1", connectionRev: change == "connection" ? "2" : "1",
            model: change == "model" ? "other" : "m");

        Assert.False(next.Resuming);
        Assert.True(next.Persistent);
        Assert.NotEqual(first.Record.Id, next.Record.Id);
        Assert.Equal([first.Record.Id], next.Superseded);
    }

    [Fact]
    public async Task SessionsAreIsolatedByTenantAndKeyAndCanBeDeleted()
    {
        var a = await Acquire(0);
        await _store.CommitAsync(a.Record.Id, "ext-a", 2, Ttl, CancellationToken.None);
        var other = await _store.AcquireAsync("other-tenant", "s1", "p", "1", "c", "1", "m", 2, Ttl, Lease, CancellationToken.None);
        Assert.False(other.Resuming);
        Assert.False((await Acquire(2, session: "s2")).Resuming);

        Assert.Equal([a.Record.Id], await _store.DeleteSessionAsync("t", "s1", CancellationToken.None));
        Assert.False((await Acquire(2)).Resuming);
        Assert.Empty(await _store.DeleteSessionAsync("t", "missing", CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredIdleSessionsAreRemovedButHeldOnesAreNot()
    {
        var idle = await Acquire(0, session: "idle");
        await _store.CommitAsync(idle.Record.Id, "e", 2, TimeSpan.FromMinutes(1), CancellationToken.None);
        var held = await Acquire(0, session: "held");
        _clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal([idle.Record.Id], await _store.RemoveExpiredAsync(CancellationToken.None));
        Assert.Contains(held.Record.Id, await _store.DiscardAsync(held.Record.Id, CancellationToken.None));
    }

    private CliAgentOptions Options(bool resume, string? key = null) => new()
    {
        Enabled = true, WorkspaceRoot = _root, SessionEncryptionKey = key,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode,
                Executable = OperatingSystem.IsWindows() ? @"C:\tools\claude.exe" : "/usr/bin/claude",
                Resume = new CliResumeOptions { Enabled = resume, TtlMinutes = 30 },
                Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "k", Models = ["m"] }]
            }
        ]
    };

    private static AgentExecutionContext Context(string? session, params string[] history) => ContextFor(session, "the new turn", history);

    private static AgentExecutionContext ContextFor(string? session, string input, params string[] history) => new(
        AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m" },
        new AgentRunRequest(AgentId.Create(), input) { TenantId = "t", SessionId = session }, AgentRunId.Create(), RuntimeLimits.Default)
    {
        History = history.Select((text, index) => Message(index, index % 2 == 0 ? ChatRole.User : ChatRole.Assistant, text)).ToArray()
    };

    // A message keeps the same id wherever it appears, as a stored message does.
    private static ChatMessageRecord Message(int index, ChatRole role, string text) => new(
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(index + ":" + text))), Guid.NewGuid(), role, DateTimeOffset.UtcNow)
    { Content = text };

    [Fact]
    public async Task ThirtyTurnsKeepResumingPastTheHistoryWindow()
    {
        var options = Options(resume: true);
        var all = new List<ChatMessageRecord>();
        for (var turn = 0; turn < 30; turn++)
        {
            var input = "q" + turn;
            var window = all.Skip(Math.Max(0, all.Count - 50)).ToArray();
            var context = ContextFor("s1", input) with { History = window };

            var plan = await Plan(options, context);

            Assert.Equal(turn > 0, plan.Resumed);
            await plan.Completed!("ext-1", true);
            await plan.Cleanup!();
            all.Add(Message(all.Count, ChatRole.User, input));
            all.Add(Message(all.Count, ChatRole.Assistant, "a" + turn));
        }
    }

    private static readonly AsyncLocal<bool> Measuring = new();

    [Fact]
    public async Task ResumeOutcomesAreCounted()
    {
        Measuring.Value = true;
        var seen = new List<Dictionary<string, object?>>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.cli.resume") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!Measuring.Value) return;
            var copy = new Dictionary<string, object?>();
            foreach (var tag in tags) copy[tag.Key] = tag.Value;
            lock (seen) seen.Add(copy);
        });
        listener.Start();
        var options = Options(resume: true);

        var first = await Plan(options, Context("s1"));
        await first.Completed!("ext", true);
        await first.Cleanup!();
        var second = await Plan(options, Context("s1", "the new turn", "a"));
        await second.Completed!("ext", true);
        await second.Cleanup!();
        var third = await Plan(options, Context("s1", "other", "a"));
        await third.Cleanup!();

        Dictionary<string, object?>[] outcomes;
        lock (seen) outcomes = seen.ToArray();
        Assert.Equal(["started", "resumed", "refused"], outcomes.Select(tags => (string)tags["outcome"]!));
        Assert.All(outcomes, tags =>
        {
            Assert.Equal(AgentExecutionKinds.ClaudeCode, tags["kind"]);
            Assert.Equal(["kind", "outcome"], tags.Keys.OrderBy(key => key, StringComparer.Ordinal));
        });
    }

    [Fact]
    public async Task ReplacingTheLastExchangeIsNotResumed()
    {
        var options = Options(resume: true);
        var first = await Plan(options, ContextFor("s1", "q0"));
        await first.Completed!("ext-1", true);
        await first.Cleanup!();
        var old = Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));

        // Same length as the session saw, but the user message was edited.
        var next = await Plan(options, ContextFor("s1", "q1", "edited", "a0"));

        Assert.False(next.Resumed);
        Assert.False(Directory.Exists(old));
        await next.Cleanup!();
    }

    private async Task<CliExecutionPlan> Plan(CliAgentOptions options, AgentExecutionContext context) =>
        await new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, null, _store))
            .ResolveAsync(context, CancellationToken.None);

    [Fact]
    public async Task ResumeIsOffByDefaultAndKeepsTheOneShotShape()
    {
        var plan = await Plan(Options(resume: false), Context("s1"));
        Assert.Contains("--no-session-persistence", plan.Arguments);
        Assert.False(plan.Resumed);
        Assert.Null(plan.Completed);
        await plan.Cleanup!();
        Assert.Empty(Directory.EnumerateDirectories(_root));
    }

    [Fact]
    public async Task AResumedAttemptSendsOnlyTheNewTurnAndKeepsItsSessionDirectory()
    {
        var options = Options(resume: true);

        var first = await Plan(options, Context("s1"));
        Assert.DoesNotContain("--no-session-persistence", first.Arguments);
        Assert.DoesNotContain("--resume", first.Arguments);
        await first.Completed!("claude-session-1", true);
        await first.Cleanup!();
        var kept = Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));

        var second = await Plan(options, Context("s1", "the new turn", "the first answer"));
        var arguments = second.Arguments.ToList();
        Assert.Equal("claude-session-1", arguments[arguments.IndexOf("--resume") + 1]);
        Assert.True(second.Resumed);
        Assert.Equal(kept, Path.GetDirectoryName(second.WorkingDirectory));
        Assert.Contains("the new turn", second.Prompt);
        Assert.DoesNotContain("the first question", second.Prompt);
        await second.Completed!("claude-session-1", true);
        await second.Cleanup!();
        Assert.True(Directory.Exists(kept));
    }

    [Fact]
    public async Task SessionsRoot_IsUsedWhenSet_AndTheAttemptRootStaysPerPod()
    {
        var shared = Path.Combine(Path.GetTempPath(), "lari-sess-shared-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = Options(resume: true);
            options.SessionsRoot = shared;
            Assert.Equal(shared, CliSessionVault.SessionsRoot(options));

            var first = await Plan(options, Context("s1"));
            await first.Completed!("claude-session-1", true);
            await first.Cleanup!();

            var kept = Assert.Single(Directory.EnumerateDirectories(shared));
            Assert.False(Directory.Exists(Path.Combine(_root, "sessions")));
            var second = await Plan(options, Context("s1", "the new turn", "the first answer"));
            Assert.True(second.Resumed);
            Assert.Equal(kept, Path.GetDirectoryName(second.WorkingDirectory));
            await second.Cleanup!();

            // A conversation that is deleted removes its session from the shared root.
            await new CliSessionCleanup(_store, options).ForgetAsync("t", "s1", CancellationToken.None);
            Assert.False(Directory.Exists(kept));
        }
        finally
        {
            try { Directory.Delete(shared, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void SessionsRoot_DefaultsToTheSessionsFolderUnderTheWorkspaceRoot()
    {
        var options = Options(resume: true);

        Assert.Equal(Path.Combine(_root, "sessions"), CliSessionVault.SessionsRoot(options));
        var id = Guid.NewGuid();
        Assert.Equal(Path.Combine(_root, "sessions", id.ToString("N")), CliSessionVault.SessionDirectory(options, id));
    }

    [Fact]
    public async Task AResumedSessionDirectoryIsTouchedByEveryAttempt()
    {
        var options = Options(resume: true);
        var first = await Plan(options, Context("s1"));
        await first.Completed!("claude-session-1", true);
        await first.Cleanup!();
        var kept = Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));
        Directory.SetLastWriteTimeUtc(kept, DateTime.UtcNow.AddHours(-5));

        var second = await Plan(options, Context("s1", "the new turn", "the first answer"));

        Assert.True(second.Resumed);
        Assert.True(DateTime.UtcNow - Directory.GetLastWriteTimeUtc(kept) < TimeSpan.FromMinutes(5));
        await second.Cleanup!();
    }

    [Fact]
    public async Task ADivergentTranscriptReplaysTheHistoryInsteadOfResumingAndDropsTheOldDirectory()
    {
        var options = Options(resume: true);
        var first = await Plan(options, Context("s1"));
        await first.Completed!("ext", true);
        await first.Cleanup!();
        var old = Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));

        // Three messages cannot be the continuation of a session that saw two.
        var next = await Plan(options, Context("s1", "q", "a", "edited"));
        Assert.DoesNotContain("--resume", next.Arguments);
        Assert.False(next.Resumed);
        Assert.Contains("q", next.Prompt);
        Assert.False(Directory.Exists(old));
        await next.Cleanup!();
    }

    [Fact]
    public async Task DeletingTheConversationRemovesTheExternalSessionAndItsDirectory()
    {
        var options = Options(resume: true);
        var id = Guid.NewGuid().ToString();
        var plan = await Plan(options, Context(id.ToUpperInvariant()));
        await plan.Completed!("ext", true);
        await plan.Cleanup!();
        var directory = Assert.Single(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));

        // The id is matched whatever its casing, so the conversation's own spelling finds the record.
        await new CliSessionCleanup(_store, options).ForgetAsync("t", id, CancellationToken.None);

        Assert.False(Directory.Exists(directory));
        Assert.DoesNotContain("--resume", (await Plan(options, Context(id, "the new turn", "a"))).Arguments);
    }

    [Fact]
    public async Task AFailedAttemptRemovesItsSessionSoItIsNeverResumed()
    {
        var options = Options(resume: true);
        var plan = await Plan(options, Context("s1"));
        await plan.Completed!("ext", false);
        await plan.Cleanup!();
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_root, "sessions")));
        Assert.DoesNotContain("--resume", (await Plan(options, Context("s1", "the new turn", "a"))).Arguments);
    }

    [Fact]
    public async Task AnAttemptWithoutALariSessionNeverPersists()
    {
        var plan = await Plan(Options(resume: true), Context(null));
        Assert.Contains("--no-session-persistence", plan.Arguments);
        await plan.Cleanup!();
        Assert.False(Directory.Exists(Path.Combine(_root, "sessions")));
    }

private static string NewKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task AnEncryptedSessionLeavesNoPlaintextBetweenAttemptsAndIsRestoredOnResume()
    {
        var options = Options(resume: true, NewKey());
        var first = await Plan(options, Context("s1"));
        await File.WriteAllTextAsync(Path.Combine(first.WorkingDirectory, "..", "home", "transcript.jsonl"), "secret transcript", TestContext.Current.CancellationToken);
        await first.Completed!("ext-1", true);
        await first.Cleanup!();

        var sessions = Path.Combine(_root, "sessions");
        Assert.Empty(Directory.EnumerateDirectories(sessions));
        var sealedFile = Assert.Single(Directory.EnumerateFiles(sessions));
        Assert.EndsWith(".sealed", sealedFile);
        Assert.DoesNotContain("secret transcript", await File.ReadAllTextAsync(sealedFile, TestContext.Current.CancellationToken));

        var second = await Plan(options, Context("s1", "the new turn", "a"));
        Assert.True(second.Resumed);
        Assert.Equal("secret transcript",
            await File.ReadAllTextAsync(Path.Combine(second.WorkingDirectory, "..", "home", "transcript.jsonl"), TestContext.Current.CancellationToken));
        await second.Completed!("ext-1", true);
        await second.Cleanup!();
        Assert.Empty(Directory.EnumerateDirectories(sessions));
    }

    [Fact]
    public async Task ATamperedOrForeignSealedSessionIsNotResumed()
    {
        var options = Options(resume: true, NewKey());
        var first = await Plan(options, Context("s1"));
        await first.Completed!("ext-1", true);
        await first.Cleanup!();
        var sealedFile = Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "sessions")));
        var bytes = await File.ReadAllBytesAsync(sealedFile, TestContext.Current.CancellationToken);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(sealedFile, bytes, TestContext.Current.CancellationToken);

        var second = await Plan(options, Context("s1", "the new turn", "a"));

        Assert.False(second.Resumed);
        Assert.DoesNotContain("--resume", second.Arguments);
        Assert.False(File.Exists(sealedFile));
        await second.Cleanup!();
    }

    [Fact]
    public async Task ASealedSessionIsRemovedWithItsConversation()
    {
        var options = Options(resume: true, NewKey());
        var id = Guid.NewGuid().ToString();
        var plan = await Plan(options, Context(id));
        await plan.Completed!("ext", true);
        await plan.Cleanup!();
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "sessions")));

        await new CliSessionCleanup(_store, options).ForgetAsync("t", id, CancellationToken.None);

        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "sessions")));
    }

    [Fact]
    public void ASessionKeyMustBeA256BitBase64Value()
    {
        var options = Options(resume: true, "not-a-key");
        Assert.Throws<InvalidOperationException>(options.Validate);
        options.SessionEncryptionKey = NewKey();
        options.Validate();
    }

    [Fact]
    public void OpenCodeCannotEnableResume()
    {
        var options = new CliAgentOptions
        {
            Enabled = true,
            Profiles = [new CliProfileOptions { Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.OpenCode, Enabled = false, Resume = new CliResumeOptions { Enabled = true } }]
        };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public async Task TwoRunsInOneSessionSeeTheHistoryGrowByTwoSoTheCursorMatches()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var chat = new InMemoryChatStore();
        var sessionId = Guid.CreateVersion7();
        await chat.UpsertAsync(new ChatSession(sessionId, "t", DateTimeOffset.UtcNow, "u"), token);
        var backend = new CountingBackend();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: chat, messageStore: chat,
            runStore: new InMemoryRunStore(), executionBackends: [backend]);

        for (var turn = 0; turn < 3; turn++)
            await runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t", UserId = "u", SessionId = sessionId.ToString() }, token)
                .ToListAsync(cancellationToken: token);

        Assert.Equal([0, 2, 4], backend.Counts);
    }

    private sealed class CountingBackend : IAgentExecutionBackend
    {
        public List<int> Counts { get; } = [];
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Counts.Add(context.History.Count);
            yield return "ok";
            await Task.CompletedTask;
        }
    }
}
