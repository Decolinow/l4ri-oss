using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Data.Streaming;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Data.Streaming.Kafka.Tests;

public sealed class KafkaProducerConfigTests
{
    [Fact]
    public void CreateProducerConfig_MapsTransportSecurityAndSaslOptions()
    {
        var options = new KafkaStreamingOptions
        {
            BootstrapServers = "broker-1:9093",
            SecurityProtocol = SecurityProtocol.SaslSsl,
            SaslMechanism = SaslMechanism.ScramSha512,
            SaslUsername = "lari-producer",
            SaslPassword = "secret-value",
        };

        var config = KafkaEventSink.CreateProducerConfig(options);

        Assert.Equal("broker-1:9093", config.BootstrapServers);
        Assert.Equal(SecurityProtocol.SaslSsl, config.SecurityProtocol);
        Assert.Equal(SaslMechanism.ScramSha512, config.SaslMechanism);
        Assert.Equal("lari-producer", config.SaslUsername);
        Assert.Equal("secret-value", config.SaslPassword);
    }

    [Fact]
    public void CreateProducerConfig_EnablesTheIdempotentProducerWithAllAcks()
    {
        var config = KafkaEventSink.CreateProducerConfig(new KafkaStreamingOptions());

        Assert.True(config.EnableIdempotence);
        Assert.Equal(Acks.All, config.Acks);
    }

    [Fact]
    public async Task WriteAsync_AddsEventIdAndSchemaVersionHeaders_AndKeepsKeyAndValue()
    {
        var producer = new CapturingProducer();
        var sink = new KafkaEventSink(new KafkaStreamingOptions { DefaultTopic = "t-default" }, producer);
        var runId = AgentRunId.Create();
        var runEvent = new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow)
        {
            RunId = runId,
            TenantId = "tenant-a",
            Sequence = 7,
            SchemaVersion = 3,
        };

        await sink.WriteAsync(runEvent, TestContext.Current.CancellationToken);

        Assert.Equal("t-default", producer.Topic);
        var message = Assert.IsType<Message<string, string>>(producer.Message);
        // The key is the bare run id (the guid text), not the text of the AgentRunId record.
        Assert.Equal(runId.Value.ToString(), message.Key);
        Assert.True(Guid.TryParse(message.Key, out var keyGuid) && keyGuid == runId.Value);
        Assert.Equal(JsonSerializer.Serialize(runEvent), message.Value);
        Assert.Equal(runEvent.EventId.ToString(), Encoding.UTF8.GetString(message.Headers.GetLastBytes("lari-event-id")));
        Assert.Equal("3", Encoding.UTF8.GetString(message.Headers.GetLastBytes("lari-schema-version")));
    }

    [Fact]
    public async Task WriteAsync_UsesTheTopicMapForMappedEventTypes()
    {
        var producer = new CapturingProducer();
        var options = new KafkaStreamingOptions { DefaultTopic = "t-default" };
        options.TopicMap["RunStarted"] = "t-runs";
        var sink = new KafkaEventSink(options, producer);

        await sink.WriteAsync(
            new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow) { RunId = AgentRunId.Create() },
            TestContext.Current.CancellationToken);

        Assert.Equal("t-runs", producer.Topic);
    }

    [Fact]
    public async Task WriteAsync_PropagatesAProducerFailure()
    {
        var producer = new CapturingProducer { Failure = new InvalidOperationException("broker down") };
        var sink = new KafkaEventSink(new KafkaStreamingOptions(), producer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await sink.WriteAsync(
            new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow) { RunId = AgentRunId.Create() },
            TestContext.Current.CancellationToken));

        Assert.Equal("broker down", error.Message);
    }

    [Fact]
    public void Dispose_LeavesAnInjectedProducerToItsOwnerByDefault()
    {
        var producer = new CapturingProducer();

        new KafkaEventSink(new KafkaStreamingOptions(), producer).Dispose();

        Assert.False(producer.Flushed);
        Assert.False(producer.Disposed);
    }

    [Fact]
    public void Dispose_FlushesAndDisposesAnInjectedProducerWhenTheSinkOwnsIt()
    {
        var producer = new CapturingProducer();

        new KafkaEventSink(new KafkaStreamingOptions(), producer, ownsProducer: true).Dispose();

        Assert.True(producer.Flushed);
        Assert.True(producer.Disposed);
    }

    [Fact]
    public async Task AddLariKafkaEventSink_WithAProducerFactory_PublishesThroughTheFactoryProducer()
    {
        var producer = new CapturingProducer();
        var services = new ServiceCollection();
        services.AddLariKafkaEventSink(_ => producer, options => options.DefaultTopic = "t-di");
        await using var provider = services.BuildServiceProvider();

        var sink = provider.GetRequiredService<ILariEventSink>();
        await sink.WriteAsync(
            new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow) { RunId = AgentRunId.Create() },
            TestContext.Current.CancellationToken);

        Assert.IsType<KafkaEventSink>(sink);
        Assert.Equal("t-di", producer.Topic);
        await provider.DisposeAsync();
        Assert.False(producer.Disposed);
    }

    [Fact]
    public async Task AddLariKafkaEventSink_WithAProducerFactoryAndOwnership_DisposesTheProducerWithTheContainer()
    {
        var producer = new CapturingProducer();
        var services = new ServiceCollection();
        services.AddLariKafkaEventSink(_ => producer, ownsProducer: true);
        var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<ILariEventSink>();

        await provider.DisposeAsync();

        Assert.True(producer.Disposed);
    }

    [Fact]
    public void AddLariKafkaEventSink_WithoutAFactory_BuildsTheConfiguredProducerAsBefore()
    {
        var services = new ServiceCollection();
        services.AddLariKafkaEventSink(options => options.BootstrapServers = "broker-1:9093");
        using var provider = services.BuildServiceProvider();

        var sink = Assert.IsType<KafkaEventSink>(provider.GetRequiredService<ILariEventSink>());

        Assert.Equal("kafka", sink.Name);
        Assert.Equal("broker-1:9093", provider.GetRequiredService<KafkaStreamingOptions>().BootstrapServers);
    }

    [Fact]
    public void CreateProducerConfig_LeavesSecurityToTheClientLibraryByDefault()
    {
        var config = KafkaEventSink.CreateProducerConfig(new KafkaStreamingOptions());

        Assert.Null(config.SecurityProtocol);
        Assert.Null(config.SaslMechanism);
        Assert.Null(config.SaslUsername);
        Assert.Null(config.SaslPassword);
    }

    [Fact]
    public void Options_BindTransportSecurityAndSaslFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kafka:SecurityProtocol"] = "SaslSsl",
                ["Kafka:SaslMechanism"] = "Plain",
                ["Kafka:SaslUsername"] = "lari-producer",
                ["Kafka:SaslPassword"] = "secret-value",
            })
            .Build();
        var options = new KafkaStreamingOptions();

        configuration.GetSection("Kafka").Bind(options);

        Assert.Equal(SecurityProtocol.SaslSsl, options.SecurityProtocol);
        Assert.Equal(SaslMechanism.Plain, options.SaslMechanism);
        Assert.Equal("lari-producer", options.SaslUsername);
        Assert.Equal("secret-value", options.SaslPassword);
    }
}

file sealed class CapturingProducer : IProducer<string, string>
{
    public string? Topic { get; private set; }
    public Message<string, string>? Message { get; private set; }
    public Exception? Failure { get; init; }
    public bool Flushed { get; private set; }
    public bool Disposed { get; private set; }

    public Task<DeliveryResult<string, string>> ProduceAsync(
        string topic, Message<string, string> message, CancellationToken cancellationToken = default)
    {
        if (Failure is not null)
        {
            return Task.FromException<DeliveryResult<string, string>>(Failure);
        }

        Topic = topic;
        Message = message;
        return Task.FromResult(new DeliveryResult<string, string> { Topic = topic, Message = message });
    }

    public Handle Handle => throw new NotSupportedException();
    public string Name => "capturing";
    public int AddBrokers(string brokers) => throw new NotSupportedException();
    public void SetSaslCredentials(string username, string password) => throw new NotSupportedException();
    public Task<DeliveryResult<string, string>> ProduceAsync(
        TopicPartition topicPartition, Message<string, string> message, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public void Produce(string topic, Message<string, string> message, Action<DeliveryReport<string, string>>? deliveryHandler = null)
        => throw new NotSupportedException();
    public void Produce(TopicPartition topicPartition, Message<string, string> message, Action<DeliveryReport<string, string>>? deliveryHandler = null)
        => throw new NotSupportedException();
    public int Poll(TimeSpan timeout) => 0;
    public int Flush(TimeSpan timeout) { Flushed = true; return 0; }
    public void Flush(CancellationToken cancellationToken = default) { }
    public void InitTransactions(TimeSpan timeout) => throw new NotSupportedException();
    public void BeginTransaction() => throw new NotSupportedException();
    public void CommitTransaction(TimeSpan timeout) => throw new NotSupportedException();
    public void CommitTransaction() => throw new NotSupportedException();
    public void AbortTransaction(TimeSpan timeout) => throw new NotSupportedException();
    public void AbortTransaction() => throw new NotSupportedException();
    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout)
        => throw new NotSupportedException();
    public void Dispose() => Disposed = true;
}
