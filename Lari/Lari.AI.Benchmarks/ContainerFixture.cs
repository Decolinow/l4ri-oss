using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MongoDB.Driver;
using Qdrant.Client;
using StackExchange.Redis;
using Testcontainers.MongoDb;
using Testcontainers.Redis;

namespace Lari.AI.Benchmarks;

public sealed class ContainerFixture : IAsyncDisposable
{
    private MongoDbContainer? _mongo;
    private RedisContainer? _redis;
    private IContainer? _qdrant;
    private bool _disposed;

    public string MongoConnectionString { get; private set; } = string.Empty;
    public string RedisConnectionString { get; private set; } = string.Empty;
    public string QdrantHost { get; private set; } = "localhost";
    public int QdrantPort { get; private set; } = 6334;

    public IMongoDatabase GetMongoDatabase(string dbName = "benchmark")
    {
        Lari.AI.Persistence.MongoDB.Serialization.LariMongoSerialization.Configure();
        var client = new MongoClient(MongoConnectionString);
        return client.GetDatabase(dbName);
    }

    public IConnectionMultiplexer GetRedisMultiplexer()
        => ConnectionMultiplexer.Connect(RedisConnectionString);

    public QdrantClient GetQdrantClient()
        => new(QdrantHost, QdrantPort, https: false, apiKey: null);

    public async Task StartMongoAsync()
    {
        _mongo = new MongoDbBuilder("mongo:8.0.32")
            //.WithImage()
            .Build();
        await _mongo.StartAsync();
        MongoConnectionString = _mongo.GetConnectionString();
    }

    public async Task StartRedisAsync()
    {
        _redis = new RedisBuilder("redis:7.4")
            //.WithImage()
            .Build();
        await _redis.StartAsync();
        RedisConnectionString = _redis.GetConnectionString();
    }

    public async Task StartQdrantAsync()
    {
        _qdrant = new ContainerBuilder("qdrant/qdrant:v1.13.0")
            //.WithImage()
            .WithPortBinding(6334, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6334))
            .Build();
        await _qdrant.StartAsync();
        QdrantPort = _qdrant.GetMappedPublicPort(6334);
        QdrantHost = "localhost";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mongo is not null) await _mongo.DisposeAsync();
        if (_redis is not null) await _redis.DisposeAsync();
        if (_qdrant is not null) await _qdrant.DisposeAsync();
    }
}
