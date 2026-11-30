using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.MongoDB.Runs;
using Microsoft.Extensions.AI;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class MongoCoreStoreBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private MongoRunStore _runStore = null!;
    private MongoChatSessionStore _sessionStore = null!;
    private MongoChatStore _messageStore = null!;
    private AgentRun _run = null!;
    private readonly Guid _sessionId = Guid.NewGuid();
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartMongoAsync();
        var db = _fixture.GetMongoDatabase();

        _runStore = new MongoRunStore(db);
        _sessionStore = new MongoChatSessionStore(db);
        _messageStore = new MongoChatStore(db);
        await _runStore.MigrateAsync(default);
        await _sessionStore.MigrateAsync(default);
        await _messageStore.MigrateAsync(default);

        var agent = AgentDefinitions.CreateDefault("test-agent", "test");
        _run = new AgentRun(
            AgentRunId.Create(), agent.Id, agent.VersionId,
            AgentRunState.Created, "input", "tenant-1", DateTimeOffset.UtcNow);
    }

    [Benchmark(Baseline = true)]
    public async Task RunStore_Create()
        => await _runStore.CreateAsync(_run, default);

    [Benchmark]
    public async Task RunStore_Get()
        => await _runStore.GetAsync(_run.Id, string.Empty, default);

    [Benchmark]
    public async Task SessionStore_Upsert()
    {
        var session = new ChatSession(
            _sessionId, "tenant-1", DateTimeOffset.UtcNow, "user-1");
        await _sessionStore.UpsertAsync(session);
    }

    [Benchmark]
    public async Task MessageStore_Add()
    {
        var msg = new ChatMessageRecord(
            Guid.NewGuid(), _sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            Content = "hello"
        };
        await _messageStore.AddAsync(msg, default);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _fixture.DisposeAsync();
    }
}
