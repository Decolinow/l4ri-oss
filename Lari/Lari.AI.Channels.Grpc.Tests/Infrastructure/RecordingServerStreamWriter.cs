using Grpc.Core;

namespace Lari.AI.Channels.Grpc.Tests.Infrastructure;

/// <summary>In-memory <see cref="IServerStreamWriter{T}"/> that records written messages.</summary>
public sealed class RecordingServerStreamWriter<T> : IServerStreamWriter<T>
{
    private readonly List<T> _messages = [];

    public IReadOnlyList<T> Messages => _messages;

    public WriteOptions? WriteOptions { get; set; }

    public Task WriteAsync(T message)
    {
        _messages.Add(message);
        return Task.CompletedTask;
    }
}
