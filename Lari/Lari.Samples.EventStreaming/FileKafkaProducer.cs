using System.Text;
using System.Text.Json;
using Confluent.Kafka;

namespace Lari.Samples.EventStreaming;

/// <summary>
/// A stand-in for a Kafka producer that appends each record to a file, one JSON object per line: topic, key, headers and
/// value. The real <c>KafkaEventSink</c> publishes through it (the public producer seam of
/// <c>AddLariKafkaEventSink(producerFactory, ...)</c>), so offline the sample exercises the real sink's topic mapping,
/// key, value and headers without a broker. It never connects anywhere.
/// </summary>
public sealed class FileKafkaProducer : IProducer<string, string>
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly List<(string Topic, string Key, string Value)> _records = new();

    /// <summary>Creates the producer; the file is created empty (an existing file is replaced).</summary>
    public FileKafkaProducer(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, string.Empty);
    }

    /// <summary>The records written so far, in write order.</summary>
    public IReadOnlyList<(string Topic, string Key, string Value)> Records
    {
        get
        {
            lock (_gate)
            {
                return _records.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public Task<DeliveryResult<string, string>> ProduceAsync(
        string topic, Message<string, string> message, CancellationToken cancellationToken = default)
    {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in message.Headers ?? new Headers())
        {
            headers[header.Key] = Encoding.UTF8.GetString(header.GetValueBytes());
        }

        var line = JsonSerializer.Serialize(new { topic, key = message.Key, headers, value = message.Value });
        lock (_gate)
        {
            File.AppendAllText(_path, line + Environment.NewLine);
            _records.Add((topic, message.Key, message.Value));
        }

        return Task.FromResult(new DeliveryResult<string, string> { Topic = topic, Message = message });
    }

    /// <inheritdoc />
    public Handle Handle => throw new NotSupportedException();

    /// <inheritdoc />
    public string Name => "file-producer";

    /// <inheritdoc />
    public int AddBrokers(string brokers) => throw new NotSupportedException();

    /// <inheritdoc />
    public void SetSaslCredentials(string username, string password) => throw new NotSupportedException();

    /// <inheritdoc />
    public Task<DeliveryResult<string, string>> ProduceAsync(
        TopicPartition topicPartition, Message<string, string> message, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <inheritdoc />
    public void Produce(string topic, Message<string, string> message, Action<DeliveryReport<string, string>>? deliveryHandler = null)
        => throw new NotSupportedException();

    /// <inheritdoc />
    public void Produce(TopicPartition topicPartition, Message<string, string> message, Action<DeliveryReport<string, string>>? deliveryHandler = null)
        => throw new NotSupportedException();

    /// <inheritdoc />
    public int Poll(TimeSpan timeout) => 0;

    /// <inheritdoc />
    public int Flush(TimeSpan timeout) => 0;

    /// <inheritdoc />
    public void Flush(CancellationToken cancellationToken = default)
    {
    }

    /// <inheritdoc />
    public void InitTransactions(TimeSpan timeout) => throw new NotSupportedException();

    /// <inheritdoc />
    public void BeginTransaction() => throw new NotSupportedException();

    /// <inheritdoc />
    public void CommitTransaction(TimeSpan timeout) => throw new NotSupportedException();

    /// <inheritdoc />
    public void CommitTransaction() => throw new NotSupportedException();

    /// <inheritdoc />
    public void AbortTransaction(TimeSpan timeout) => throw new NotSupportedException();

    /// <inheritdoc />
    public void AbortTransaction() => throw new NotSupportedException();

    /// <inheritdoc />
    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout)
        => throw new NotSupportedException();

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
