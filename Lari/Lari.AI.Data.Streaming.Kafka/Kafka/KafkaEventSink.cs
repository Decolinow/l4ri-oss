using Confluent.Kafka;
using Lari.AI.Core.Runs.Domain;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Data.Streaming.Kafka;

/// <summary>Settings of the <see cref="KafkaEventSink"/>: where the brokers are, which topic each event type goes to, and the optional transport security and SASL credentials. Set through the <c>configure</c> delegate of <c>AddLariKafkaEventSink</c>.</summary>
public sealed class KafkaStreamingOptions
{
    /// <summary>Comma-separated list of broker addresses (<c>host:port</c>) the producer connects to. Default <c>localhost:9092</c>. Not used when the sink is given a ready-made producer.</summary>
    public string BootstrapServers { get; set; } = "localhost:9092";
    /// <summary>Topic that receives every event whose type has no entry in <see cref="TopicMap"/>. Default <c>lari-events</c>.</summary>
    public string DefaultTopic { get; set; } = "lari-events";
    /// <summary>Topic per event type: the key is the event type name (as in <see cref="AgentRunEvent.Type"/>, case-sensitive) and the value the topic. Types not listed go to <see cref="DefaultTopic"/>. Default empty.</summary>
    public Dictionary<string, string> TopicMap { get; set; } = new(); // EventType -> Topic

    /// <summary>
    /// Transport security protocol (for example <c>SaslSsl</c>). Null keeps the
    /// client library default. Bindable from configuration by name.
    /// </summary>
    public SecurityProtocol? SecurityProtocol { get; set; }

    /// <summary>SASL mechanism (for example <c>Plain</c> or <c>ScramSha512</c>). Null keeps the client library default.</summary>
    public SaslMechanism? SaslMechanism { get; set; }

    /// <summary>SASL username, when a SASL mechanism is used.</summary>
    public string? SaslUsername { get; set; }

    /// <summary>SASL password. Treat as a secret: never log or echo it.</summary>
    public string? SaslPassword { get; set; }
}

/// <summary>
/// <see cref="ILariEventSink"/> that publishes each run event to Kafka as a JSON record. The key is the run id, so the events of one run go to one partition in order, the value is the event serialized with
/// <see cref="System.Text.Json.JsonSerializer"/>, and the headers carry the event id and the schema version. The topic is chosen by event type from <see cref="KafkaStreamingOptions.TopicMap"/>.
/// The producer built from the options is idempotent with <c>acks=all</c>. Writing waits for the broker acknowledgement and fails with the producer's exception when the broker refuses or cannot be reached.
/// </summary>
public sealed class KafkaEventSink : ILariEventSink, IDisposable
{
    /// <summary>The sink name, <c>kafka</c>, that routes in <c>StreamingOptions</c> refer to.</summary>
    public const string SinkName = "kafka";

    /// <summary>Record header carrying <see cref="AgentRunEvent.EventId"/>; consumers deduplicate by it.</summary>
    public const string EventIdHeader = "lari-event-id";

    /// <summary>Record header carrying <see cref="AgentRunEvent.SchemaVersion"/>.</summary>
    public const string SchemaVersionHeader = "lari-schema-version";

    private readonly IProducer<string, string> _producer;
    private readonly KafkaStreamingOptions _options;
    private readonly bool _ownsProducer;

    /// <inheritdoc/>
    /// <remarks>Always <see cref="SinkName"/>.</remarks>
    public string Name => SinkName;

    /// <summary>Creates the sink and builds its own producer from the options (see <see cref="CreateProducerConfig"/>); the sink owns that producer and flushes and disposes it in <see cref="Dispose"/>. The producer is created here, but connects to the brokers lazily.</summary>
    /// <param name="options">Broker, topic routing and security settings.</param>
    public KafkaEventSink(KafkaStreamingOptions options)
    {
        _options = options;
        _producer = new ProducerBuilder<string, string>(CreateProducerConfig(options)).Build();
        _ownsProducer = true;
    }

    /// <summary>
    /// Uses the supplied producer instead of building one from the options (the broker settings in
    /// <paramref name="options"/> are then not used). This is the public seam for hosts and tests that run the real
    /// sink against a fake or pre-configured producer.
    /// </summary>
    /// <param name="options">Topic routing options.</param>
    /// <param name="producer">The producer that receives every record.</param>
    /// <param name="ownsProducer">
    /// When <c>true</c>, disposing the sink flushes and disposes <paramref name="producer"/>. The default
    /// (<c>false</c>) leaves the producer to its owner: the sink never flushes or disposes it.
    /// </param>
    public KafkaEventSink(KafkaStreamingOptions options, IProducer<string, string> producer, bool ownsProducer = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(producer);
        _options = options;
        _producer = producer;
        _ownsProducer = ownsProducer;
    }

    /// <summary>
    /// Maps the streaming options, including transport security and SASL, to a producer configuration. The producer is
    /// idempotent with <c>acks=all</c>, which needs broker 0.11 or newer and, on secured clusters, an ACL allowing
    /// <c>IdempotentWrite</c>.
    /// </summary>
    internal static ProducerConfig CreateProducerConfig(KafkaStreamingOptions options)
    {
        return new ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            EnableIdempotence = true,
            Acks = Acks.All,
            SecurityProtocol = options.SecurityProtocol,
            SaslMechanism = options.SaslMechanism,
            SaslUsername = options.SaslUsername,
            SaslPassword = options.SaslPassword,
        };
    }

    /// <inheritdoc/>
    /// <remarks>The topic is the <see cref="KafkaStreamingOptions.TopicMap"/> entry of the event type name, or the default topic. Completes when the broker has acknowledged the record.</remarks>
    public async ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
    {
        var topic = _options.TopicMap.TryGetValue(@event.Type.ToString(), out var t)
            ? t
            : _options.DefaultTopic;

        var message = new Message<string, string>
        {
            Key = @event.RunId.Value.ToString(),
            Value = JsonSerializer.Serialize(@event),
            Headers = new Headers
            {
                { EventIdHeader, Encoding.UTF8.GetBytes(@event.EventId.ToString()) },
                { SchemaVersionHeader, Encoding.UTF8.GetBytes(@event.SchemaVersion.ToString(CultureInfo.InvariantCulture)) }
            }
        };

        await _producer.ProduceAsync(topic, message, ct);
    }

    /// <summary>When the sink owns its producer, flushes it for up to 10 seconds and disposes it; otherwise does nothing.</summary>
    public void Dispose()
    {
        if (!_ownsProducer)
        {
            return;
        }

        _producer.Flush(TimeSpan.FromSeconds(10));
        _producer.Dispose();
    }
}
