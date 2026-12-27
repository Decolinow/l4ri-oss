using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// Counts tokens with <c>POST /v1/messages/count_tokens</c>. <see cref="CountTokensAsync"/> asks the endpoint and remembers the answer;
/// the synchronous methods never use the network: they take the remembered count of the longest prefix of the list and leave the rest to
/// the fallback counter, which also answers when the endpoint refuses or cannot be reached.
/// </summary>
public sealed class AnthropicTokenCounter : IAsyncTokenCounter
{
    private readonly AnthropicChatClient _client;
    private readonly ITokenCounter _fallback;
    private readonly ConcurrentDictionary<string, int> _counts;

    /// <summary>Creates a counter over the client, for <paramref name="modelId"/> or the client's default model.</summary>
    /// <param name="client">The client whose key and endpoint the counts use.</param>
    /// <param name="fallback">The local estimate used for whatever has no exact count.</param>
    /// <param name="modelId">The model whose tokenizer counts; <c>null</c> for the client's default.</param>
    public AnthropicTokenCounter(AnthropicChatClient client, ITokenCounter fallback, string? modelId = null)
        : this(client, fallback, modelId, new ConcurrentDictionary<string, int>(StringComparer.Ordinal))
    {
    }

    internal AnthropicTokenCounter(AnthropicChatClient client, ITokenCounter fallback, string? modelId, ConcurrentDictionary<string, int> counts)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(fallback);
        _client = client;
        _fallback = fallback;
        _counts = counts;
        ModelId = modelId;
    }

    // Above this the cache starts again, so a long-lived client cannot grow without bound.
    internal const int MaxCachedCounts = 4096;

    /// <inheritdoc />
    public string? ProviderName => "anthropic";

    /// <inheritdoc />
    public string? ModelId { get; }

    /// <inheritdoc />
    public int CountTokens(string text) => _fallback.CountTokens(text);

    /// <inheritdoc />
    public int CountTokens(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!_counts.IsEmpty)
        {
            var keys = PrefixKeys(messages);
            for (var length = messages.Count; length > 0; length--)
            {
                if (_counts.TryGetValue(keys[length - 1], out var known))
                {
                    return length == messages.Count ? known : known + _fallback.CountTokens(messages.Skip(length).ToArray());
                }
            }
        }

        return _fallback.CountTokens(messages);
    }

    /// <inheritdoc />
    public async ValueTask<int> CountTokensAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return _fallback.CountTokens(messages);
        }

        var key = PrefixKeys(messages)[^1];
        if (_counts.TryGetValue(key, out var known))
        {
            return known;
        }

        try
        {
            // The endpoint refuses images and documents given by URL: they leave the counted request and are estimated.
            var byUrl = messages.SelectMany(message => message.Contents).Where(content => content is UriContent).ToArray();
            var sent = byUrl.Length == 0
                ? messages
                : messages.Select(message => new ChatMessage(message.Role, message.Contents.Where(content => content is not UriContent).ToList())
                {
                    AdditionalProperties = message.AdditionalProperties
                }).Where(message => message.Contents.Count > 0).ToArray();
            var count = await _client.CountInputTokensAsync(sent, ModelId, cancellationToken);
            if (byUrl.Length > 0)
            {
                count += _fallback.CountTokens([new ChatMessage(ChatRole.User, byUrl.ToList())]);
            }
            if (_counts.Count >= MaxCachedCounts)
            {
                _counts.Clear();
            }

            _counts[key] = count;
            return count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Offline, rate limited or a request the endpoint does not count: a count is never worth failing a run for.
            return CountTokens(messages);
        }
    }

    // One key per prefix: each hashes the key before it and the next message.
    private string[] PrefixKeys(IReadOnlyList<ChatMessage> messages)
    {
        var keys = new string[messages.Count];
        var previous = ModelId ?? string.Empty;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var content = JsonSerializer.SerializeToUtf8Bytes(new
            {
                previous,
                role = message.Role.Value,
                contents = message.Contents.Select(c => c switch
                {
                    TextContent text => new object?[] { "text", text.Text },
                    FunctionCallContent call => ["call", call.CallId, call.Name, call.Arguments],
                    FunctionResultContent result => ["result", result.CallId, result.Result, result.Exception?.Message],
                    TextReasoningContent reasoning => ["thinking", reasoning.ProtectedData],
                    DataContent data => ["data", data.MediaType, Convert.ToHexString(SHA256.HashData(data.Data.Span))],
                    UriContent uri => ["uri", uri.MediaType, uri.Uri.ToString()],
                    _ => [c.GetType().Name],
                }),
            });
            keys[i] = previous = Convert.ToHexString(SHA256.HashData(content));
        }

        return keys;
    }
}
