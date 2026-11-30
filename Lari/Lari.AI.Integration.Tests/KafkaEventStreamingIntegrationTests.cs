using System.Collections.Concurrent;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Data.Streaming;
using Lari.AI.Data.Streaming.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.Kafka;
using Xunit;

namespace Lari.AI.Integration.Tests;

public sealed class KafkaEventStreamingIntegrationTests : IClassFixture<KafkaBrokerFixture>
{
    private readonly KafkaBrokerFixture _broker;

    public KafkaEventStreamingIntegrationTests(KafkaBrokerFixture broker)
    {
        _broker = broker;
    }

    [Fact]
    public async Task HostedObserver_PublishesDefaultAndMappedTopics_ThenStopsCleanly()
    {
        if (_broker.BootstrapServers is null)
        {
            Assert.Skip(_broker.UnavailableReason ?? "A Kafka broker is not available for this integration test.");
        }

        var bootstrapServers = _broker.BootstrapServers!;
        var suffix = Guid.NewGuid().ToString("N");
        var defaultTopic = $"lari-events-default-{suffix}";
        var mappedTopic = $"lari-events-failed-{suffix}";
        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = bootstrapServers
        }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification { Name = defaultTopic, NumPartitions = 1, ReplicationFactor = 1 },
            new TopicSpecification { Name = mappedTopic, NumPartitions = 1, ReplicationFactor = 1 }
        ],
        new CreateTopicsOptions { OperationTimeout = TimeSpan.FromSeconds(10) });

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = $"lari-integration-{suffix}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        }).Build();
        consumer.Subscribe([defaultTopic, mappedTopic]);

        var store = new RecordingRunEventStore();
        var services = new ServiceCollection();
        services.AddSingleton<IAgentRunEventStore>(store);
        services.AddLariInMemoryRunEventBus();
        services.AddLariPersistentRunEventHistoryStreaming();
        services.AddLariKafkaEventSink(options =>
        {
            options.BootstrapServers = bootstrapServers;
            options.DefaultTopic = defaultTopic;
            options.TopicMap[nameof(AgentRunEventType.RunFailed)] = mappedTopic;
        });

        await using var provider = services.BuildServiceProvider();
        var hostedService = Assert.Single(provider.GetServices<IHostedService>());
        await hostedService.StartAsync(TestContext.Current.CancellationToken);

        var runId = AgentRunId.Create();
        var expected = new[]
        {
            CreateEvent(AgentRunEventType.RunStarted, "default-topic-event", runId, sequence: 1),
            CreateEvent(AgentRunEventType.RunFailed, "mapped-topic-event", runId, sequence: 2)
        };
        var eventBus = provider.GetRequiredService<IRunEventBus>();
        foreach (var runEvent in expected)
        {
            await eventBus.PublishAsync(runEvent, TestContext.Current.CancellationToken);
        }

        var received = new Dictionary<string, ConsumeResult<string, string>>(StringComparer.Ordinal);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (received.Count < expected.Length && DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result is not null)
            {
                received[result.Topic] = result;
            }
        }

        Assert.Equal(expected.Length, received.Count);
        Assert.Equal(expected[0].RunId.Value.ToString(), received[defaultTopic].Message.Key);
        Assert.Equal(expected[1].RunId.Value.ToString(), received[mappedTopic].Message.Key);
        AssertEventPayload(received[defaultTopic].Message.Value, expected[0]);
        AssertEventPayload(received[mappedTopic].Message.Value, expected[1]);
        AssertEventHeaders(received[defaultTopic].Message, expected[0]);
        AssertEventHeaders(received[mappedTopic].Message, expected[1]);
        Assert.Equal(expected.Select(runEvent => runEvent.EventId).Order().ToArray(),
            store.Events.Select(runEvent => runEvent.EventId).Order().ToArray());

        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        await eventBus.PublishAsync(
            CreateEvent(AgentRunEventType.OutputDeltaProduced, "after-stop-event", runId, sequence: 3),
            TestContext.Current.CancellationToken);
        Assert.Null(consumer.Consume(TimeSpan.FromSeconds(1)));
    }

    private static AgentRunEvent CreateEvent(
        AgentRunEventType type,
        string message,
        AgentRunId runId,
        long sequence)
        => new(type, message, DateTimeOffset.UtcNow)
        {
            RunId = runId,
            TenantId = "tenant-kafka-test",
            Sequence = sequence
        };

    private static void AssertEventHeaders(Message<string, string> message, AgentRunEvent expected)
    {
        Assert.Equal(expected.EventId.ToString(),
            System.Text.Encoding.UTF8.GetString(message.Headers.GetLastBytes(KafkaEventSink.EventIdHeader)));
        Assert.Equal(expected.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            System.Text.Encoding.UTF8.GetString(message.Headers.GetLastBytes(KafkaEventSink.SchemaVersionHeader)));
    }

    private static void AssertEventPayload(string value, AgentRunEvent expected)
    {
        using var payload = JsonDocument.Parse(value);
        Assert.Equal((int)expected.Type,
            payload.RootElement.GetProperty(nameof(AgentRunEvent.Type)).GetInt32());
        Assert.Equal(expected.Message,
            payload.RootElement.GetProperty(nameof(AgentRunEvent.Message)).GetString());
        Assert.Equal(expected.Sequence,
            payload.RootElement.GetProperty(nameof(AgentRunEvent.Sequence)).GetInt64());
    }

    private sealed class RecordingRunEventStore : IAgentRunEventStore
    {
        public ConcurrentQueue<AgentRunEvent> Events { get; } = new();

        public ValueTask AppendAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Events.Enqueue(runEvent);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
            AgentRunId rootRunId,
            long afterSequence = 0,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);

        public ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
            string sessionId,
            int limit = 5_000,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);
    }
}

public sealed class KafkaBrokerFixture : IAsyncLifetime
{
    private const string KafkaImage = "confluentinc/cp-kafka:7.5.12";
    private KafkaContainer? _container;

    public string? BootstrapServers { get; private set; }

    public string? UnavailableReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var mode = Environment.GetEnvironmentVariable("LARI_TEST_KAFKA_MODE")?.Trim().ToLowerInvariant() ?? "auto";
        if (mode is not ("auto" or "external" or "testcontainers"))
        {
            throw new InvalidOperationException(
                "LARI_TEST_KAFKA_MODE must be 'auto', 'external', or 'testcontainers'.");
        }

        var externalBootstrapServers = Environment.GetEnvironmentVariable("LARI_TEST_KAFKA_BOOTSTRAP_SERVERS");
        if (mode != "testcontainers" && !string.IsNullOrWhiteSpace(externalBootstrapServers))
        {
            if (IsReachable(externalBootstrapServers))
            {
                BootstrapServers = externalBootstrapServers;
                return;
            }

            if (mode == "external")
            {
                UnavailableReason = "The configured external Kafka broker is not reachable.";
                return;
            }
        }
        else if (mode == "external")
        {
            UnavailableReason = "Set LARI_TEST_KAFKA_BOOTSTRAP_SERVERS to use external mode.";
            return;
        }

        try
        {
            _container = new KafkaBuilder(KafkaImage).WithKRaft().Build();
            await _container.StartAsync();
            BootstrapServers = _container.GetBootstrapAddress();
        }
        catch (Exception exception) when (mode == "auto")
        {
            if (_container is not null)
            {
                await _container.DisposeAsync();
                _container = null;
            }

            UnavailableReason = $"A disposable Kafka broker could not be started: {exception.GetType().Name}.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private static bool IsReachable(string bootstrapServers)
    {
        try
        {
            using var admin = new AdminClientBuilder(new AdminClientConfig
            {
                BootstrapServers = bootstrapServers
            }).Build();
            return admin.GetMetadata(TimeSpan.FromSeconds(3)).Brokers.Count > 0;
        }
        catch (KafkaException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
