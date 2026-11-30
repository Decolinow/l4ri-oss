using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UserHashCollection
{
    public const string Name = "User hash (process-wide key)";
}

/// <summary><see cref="UserHash"/>, the run log scope and the run lines that carry it.</summary>
[Collection(UserHashCollection.Name)]
public sealed class UserHashTests
{
    private const string Key = "0123456789abcdef0123456789abcdef-test-key";

    [Fact]
    public void TheHashIsTheFirstEightBytesOfTheKeyedMacInSixteenLowerCaseHexCharacters()
    {
        var expected = Convert.ToHexString(
            System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Key),
                System.Text.Encoding.UTF8.GetBytes("tenant-a\u001fuser-1")),
            0,
            8).ToLowerInvariant();

        var hash = UserHash.Compute("tenant-a", "user-1", Key);

        Assert.Equal(expected, hash);
        Assert.Equal(16, hash!.Length);
        Assert.Matches("^[0-9a-f]{16}$", hash);
    }

    [Fact]
    public void TheSameUserInTwoTenantsHasTwoHashes_AndTheKeyChangesTheValue()
    {
        Assert.NotEqual(UserHash.Compute("tenant-a", "user-1", Key), UserHash.Compute("tenant-b", "user-1", Key));
        Assert.NotEqual(UserHash.Compute("tenant-a", "user-1", Key), UserHash.Compute("tenant-a", "user-1", Key + "x"));
        Assert.Equal(UserHash.Compute("tenant-a", "user-1", Key), UserHash.Compute("tenant-a", " user-1 ", Key));
    }

    [Fact]
    public void WithoutAKeyThereIsNoHash_NeverAPlainHashOfTheId()
    {
        UserHash.UseKey(null);

        Assert.False(UserHash.HasKey);
        Assert.Null(UserHash.Compute("tenant-a", "user-1"));
    }

    [Fact]
    public void WithoutAUserThereIsNoHash()
    {
        Assert.Null(UserHash.Compute("tenant-a", null, Key));
        Assert.Null(UserHash.Compute("tenant-a", " ", Key));
    }

    [Fact]
    public void TheInstalledKeyIsUsedAndAShortKeyIsRefusedWithoutPrintingIt()
    {
        UserHash.UseKey(Key);
        try
        {
            Assert.Equal(UserHash.Compute("t", "u", Key), UserHash.Compute("t", "u"));
            var error = Assert.Throws<InvalidOperationException>(() => UserHash.UseKey("too-short-secret"));
            Assert.DoesNotContain("too-short-secret", error.Message);
            Assert.Contains("Lari:Observability:UserHashKey", error.Message);
        }
        finally
        {
            UserHash.UseKey(null);
        }
    }

    [Fact]
    public void TheOptionsRefuseAShortKey()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ModelCallTelemetryOptions { UserHashKey = "short" }.Validate());

        Assert.Contains("Lari:Observability:UserHashKey", error.Message);
        new ModelCallTelemetryOptions { UserHashKey = Key }.Validate();
        new ModelCallTelemetryOptions().Validate();
    }

    [Fact]
    public async Task TheStartupCheckWarnsOnceWithoutAKeyAndStaysQuietWithOne()
    {
        var token = TestContext.Current.CancellationToken;
        var without = new CapturingLogger<UserHashKeyStartupCheck>();
        UserHash.UseKey(null);
        await new UserHashKeyStartupCheck(without).StartAsync(token);

        var warning = Assert.Single(without.Lines);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("Lari:Observability:UserHashKey is not set: log lines carry no user_hash", warning.Message);

        UserHash.UseKey(Key);
        try
        {
            var with = new CapturingLogger<UserHashKeyStartupCheck>();
            await new UserHashKeyStartupCheck(with).StartAsync(token);
            Assert.Empty(with.Lines);
        }
        finally
        {
            UserHash.UseKey(null);
        }
    }

    internal sealed record Line(LogLevel Level, string Message, IReadOnlyDictionary<string, object> Scope);

    /// <summary>Captures every line with the merged scope that was current when it was written (the innermost value of a key wins, as in Serilog).</summary>
    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        private static readonly AsyncLocal<ScopeNode?> Current = new();
        private readonly List<Line> _lines = [];

        public IReadOnlyList<Line> Lines
        {
            get
            {
                lock (_lines) return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            var previous = Current.Value;
            Current.Value = new ScopeNode(previous, state);
            return new Pop(previous);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var merged = new Dictionary<string, object>();
            for (var node = Current.Value; node is not null; node = node.Parent)
            {
                if (node.State is IEnumerable<KeyValuePair<string, object>> pairs)
                {
                    foreach (var (key, value) in pairs) merged.TryAdd(key, value);
                }
            }

            lock (_lines) _lines.Add(new Line(logLevel, formatter(state, exception), merged));
        }

        private sealed record ScopeNode(ScopeNode? Parent, object? State);

        private sealed class Pop(ScopeNode? previous) : IDisposable
        {
            public void Dispose() => Current.Value = previous;
        }
    }
}

/// <summary>The scope survives every <c>yield</c> of the iterator, and runs (children included) write it on every line.</summary>
[Collection(UserHashCollection.Name)]
public sealed class RunLogScopeTests
{
    private const string Key = "0123456789abcdef0123456789abcdef-test-key";

    [Fact]
    public async Task EveryStepOfAnIteratorWithYieldRunsInsideTheScope_IncludingAfterAnAwait()
    {
        var logger = new UserHashTests.CapturingLogger<RunLogScopeTests>();
        var state = RunLogScope.CreateState(Guid.NewGuid(), "session-1", "tenant-a", "user-1", Guid.NewGuid());

        async IAsyncEnumerable<int> Source()
        {
            logger.LogInformation("first step");
            yield return 1;
            await Task.Delay(5);
            logger.LogInformation("after a tool round");
            yield return 2;
            await Task.Yield();
            logger.LogInformation("last step");
        }

        var values = new List<int>();
        await foreach (var value in RunLogScope.Wrap(logger, state, Source()))
        {
            values.Add(value);
            // The consumer's own code runs outside the scope.
            logger.LogInformation("consumer {Value}", value);
        }

        Assert.Equal([1, 2], values);
        foreach (var line in logger.Lines.Where(l => !l.Message.StartsWith("consumer", StringComparison.Ordinal)))
        {
            Assert.Equal(state[RunLogScope.RunIdKey], line.Scope[RunLogScope.RunIdKey]);
            Assert.Equal("session-1", line.Scope[RunLogScope.SessionIdKey]);
        }

        Assert.Equal(3, logger.Lines.Count(l => l.Scope.ContainsKey(RunLogScope.RunIdKey)));
        Assert.All(logger.Lines.Where(l => l.Message.StartsWith("consumer", StringComparison.Ordinal)), l => Assert.Empty(l.Scope));
    }

    [Fact]
    public void TheStateHoldsTheHashAndNeverTheRawUserId_AndLeavesOutWhatIsMissing()
    {
        UserHash.UseKey(Key);
        try
        {
            var state = RunLogScope.CreateState(Guid.NewGuid(), "session-1", "tenant-a", "user-secret-1", null);

            Assert.Equal(UserHash.Compute("tenant-a", "user-secret-1"), state[RunLogScope.UserHashKey]);
            Assert.DoesNotContain(state.Values, value => value.ToString()!.Contains("user-secret-1", StringComparison.Ordinal));
            Assert.False(state.ContainsKey(RunLogScope.AgentIdKey));

            var bare = RunLogScope.CreateState(Guid.NewGuid(), null, "tenant-a", "", null);
            Assert.Equal([RunLogScope.RunIdKey], bare.Keys.ToArray());
        }
        finally
        {
            UserHash.UseKey(null);
        }
    }

    [Fact]
    public void WithoutAKeyTheStateHasNoUserHash()
    {
        UserHash.UseKey(null);

        var state = RunLogScope.CreateState(Guid.NewGuid(), "s", "tenant-a", "user-1", null);

        Assert.False(state.ContainsKey(RunLogScope.UserHashKey));
    }

    [Fact]
    public void ANullLoggerReturnsTheSourceUnchanged()
    {
        var source = AsyncEnumerable.Empty<int>();

        Assert.Same(source, RunLogScope.Wrap(null, RunLogScope.CreateState(Guid.NewGuid(), null, null, null, null), source));
    }

    [Fact]
    public async Task EveryLineOfARunAndOfItsChildRunCarriesSessionIdAndUserHash_AndNoRawUserId()
    {
        UserHash.UseKey(Key);
        try
        {
            const string tenant = "tenant-a";
            const string user = "user-raw-4711";
            var session = Guid.CreateVersion7().ToString();
            var child = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
            var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", delegationTargets: [child.Id]);
            var registry = new InMemoryAgentRegistry();
            registry.Register(parent);
            registry.Register(child);

            var call = new FunctionCallContent("call_1", "delegate_to_specialist", new Dictionary<string, object?> { ["task"] = "Do it." });
            var first = new ChatMessage(ChatRole.Assistant, (string?)null);
            first.Contents.Add(call);
            var chat = new Mock<IChatClient>();
            chat.SetupSequence(c => c.GetStreamingResponseAsync(
                    It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(Stream(new ChatResponse(first) { FinishReason = ChatFinishReason.ToolCalls }))
                .Returns(Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "child answer"))))
                .Returns(Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "parent answer"))));
            var logger = new UserHashTests.CapturingLogger<InMemoryAgentRuntime>();
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(chat.Object),
                logger: logger);

            var events = await runtime.RunAsync(
                new AgentRunRequest(parent.Id, "Please handle this.") { TenantId = tenant, UserId = user, SessionId = session },
                TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

            var parentRun = events[0].RunId.Value;
            var childRun = events.Single(e => e.Type == AgentRunEventType.RunStarted && e.RunId.Value != parentRun).RunId.Value;
            var expectedHash = UserHash.Compute(tenant, user);
            var lines = logger.Lines;

            Assert.NotEmpty(lines);
            Assert.All(lines, line =>
            {
                Assert.Equal(session, line.Scope[RunLogScope.SessionIdKey]);
                Assert.Equal(expectedHash, line.Scope[RunLogScope.UserHashKey]);
                Assert.DoesNotContain(user, line.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(line.Scope.Values, value => value.ToString()!.Contains(user, StringComparison.Ordinal));
            });
            Assert.Contains(lines, l => (string)l.Scope[RunLogScope.RunIdKey] == parentRun.ToString());
            Assert.Contains(lines, l => (string)l.Scope[RunLogScope.RunIdKey] == childRun.ToString());
        }
        finally
        {
            UserHash.UseKey(null);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }
}
