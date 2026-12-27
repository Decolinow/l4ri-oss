using System.Threading.Channels;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Writes the audit entries of memory searches outside the turn that searched. The queue is bounded and never drops an entry: when it
/// is full, or its worker is not running, <see cref="TryEnqueue"/> answers false and the caller writes the entry itself. Stopping the
/// host writes what is still queued.
/// </summary>
public sealed class MemorySearchAuditQueue : IHostedService
{
    /// <summary>The default number of entries that can wait.</summary>
    public const int DefaultCapacity = 1_000;

    private const int WriteAttempts = 3;

    private readonly Channel<Item> _channel;
    private readonly IMemoryAuditStore? _store;
    private readonly ILogger<MemorySearchAuditQueue>? _logger;
    private readonly TimeSpan _retryDelay;
    private Task? _worker;
    private volatile bool _running;

    /// <summary>Creates the queue over the audit store.</summary>
    public MemorySearchAuditQueue(
        IMemoryAuditStore? store,
        ILogger<MemorySearchAuditQueue>? logger = null,
        int capacity = DefaultCapacity,
        TimeSpan? retryDelay = null)
    {
        _store = store;
        _logger = logger;
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(500);
        _channel = Channel.CreateBounded<Item>(new BoundedChannelOptions(Math.Max(1, capacity)) { SingleReader = true });
    }

    /// <summary>Queues an entry. False when it was not taken and the caller has to write it.</summary>
    public bool TryEnqueue(MemoryAuditEntry entry) => _running && _channel.Writer.TryWrite(new Item(entry, null));

    /// <summary>Completes when every entry queued before this call has been written.</summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_worker is not { } worker)
        {
            return;
        }

        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await _channel.Writer.WriteAsync(new Item(null, flushed), cancellationToken);
        }
        catch (ChannelClosedException)
        {
            await worker.WaitAsync(cancellationToken);
            return;
        }

        await flushed.Task.WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Without an audit store there is nothing to write to, so no entry is taken.
        if (_store is not null)
        {
            _worker ??= Task.Run(WriteQueuedAsync, CancellationToken.None);
            _running = true;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _running = false;
        _channel.Writer.TryComplete();
        if (_worker is { } worker)
        {
            await worker.WaitAsync(cancellationToken);
        }
    }

    private async Task WriteQueuedAsync()
    {
        await foreach (var item in _channel.Reader.ReadAllAsync())
        {
            if (item.Entry is { } entry)
            {
                await WriteAsync(entry);
            }

            item.Flushed?.TrySetResult();
        }
    }

    private async Task WriteAsync(MemoryAuditEntry entry)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _store!.RecordAsync(entry);
                return;
            }
            catch (Exception ex) when (attempt < WriteAttempts)
            {
                _logger?.LogDebug(ex, "Memory search audit write failed; trying again.");
                await Task.Delay(_retryDelay * attempt);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Memory search audit entry {EntryId} could not be recorded.", entry.Id);
                return;
            }
        }
    }

    private readonly record struct Item(MemoryAuditEntry? Entry, TaskCompletionSource? Flushed);
}
