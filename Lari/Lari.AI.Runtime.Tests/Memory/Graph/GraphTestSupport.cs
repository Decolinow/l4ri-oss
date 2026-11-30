using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

/// <summary>A chat client that returns the queued answers in order and records every call.</summary>
internal sealed class QueueChatClient : IChatClient
{
    private readonly Queue<Func<string>> _answers = new();

    public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

    /// <summary>The provider name this client reports in its metadata (null reports none).</summary>
    public string? ProviderName { get; init; }

    /// <summary>The default model this client reports in its metadata.</summary>
    public string? DefaultModel { get; init; }

    public QueueChatClient Enqueue(string answer)
    {
        _answers.Enqueue(() => answer);
        return this;
    }

    public QueueChatClient EnqueueFailure(Exception exception)
    {
        _answers.Enqueue(() => throw exception);
        return this;
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Calls.Add((messages.ToArray(), options));
        var text = _answers.Count > 0 ? _answers.Dequeue()() : "{}";
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        {
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20 }
        });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(ChatClientMetadata) && ProviderName is not null
            ? new ChatClientMetadata(ProviderName, null, DefaultModel)
            : null;

    public void Dispose()
    {
    }
}

internal sealed class FixedClientResolver(IChatClient? extraction, IChatClient? verification = null) : IMemoryGraphChatClientResolver
{
    public List<string?> Requested { get; } = [];

    public ValueTask<IChatClient?> ResolveAsync(string? clientName, string tenantId, CancellationToken cancellationToken)
    {
        Requested.Add(clientName);
        return ValueTask.FromResult(string.IsNullOrWhiteSpace(clientName) ? extraction : verification ?? extraction);
    }
}

/// <summary>A recorder that holds nothing, records every call and can refuse the next one like a used-up budget.</summary>
internal sealed class RecordingUsageRecorder : IModelCallUsageRecorder
{
    public List<EmbeddingUsagePurpose> Recorded { get; } = [];
    public List<(EmbeddingUsagePurpose Purpose, string? Provider, string? Model)> Models { get; } = [];
    public List<EmbeddingUsagePurpose> Begun { get; } = [];
    public int Disposed { get; private set; }
    public bool Block { get; set; }

    public ValueTask<IAsyncDisposable> BeginCallAsync(
        EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
    {
        Begun.Add(purpose);
        if (Block)
        {
            throw new SupportingCallBlockedException(purpose, "the budget is used up");
        }

        return ValueTask.FromResult<IAsyncDisposable>(new Hold(this));
    }

    public ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose, string? provider, string? model, UsageDetails? usage, CancellationToken cancellationToken = default)
    {
        Recorded.Add(purpose);
        Models.Add((purpose, provider, model));
        return ValueTask.CompletedTask;
    }

    private sealed class Hold(RecordingUsageRecorder owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            owner.Disposed++;
            return ValueTask.CompletedTask;
        }
    }
}
