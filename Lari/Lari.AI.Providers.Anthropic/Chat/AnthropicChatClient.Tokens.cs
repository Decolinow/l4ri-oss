using System.Collections.Concurrent;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Anthropic.Chat;

public sealed partial class AnthropicChatClient
{
    // The fields of a message request that count_tokens accepts and that change the count.
    private static readonly string[] CountedFields = ["model", "messages", "system", "tools", "tool_choice", "thinking", "output_config"];

    private readonly ConcurrentDictionary<string, int> _tokenCounts = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ITokenCounter CreateCounter(string? modelId, ITokenCounter fallback)
        => new AnthropicTokenCounter(this, fallback, modelId, _tokenCounts);

    /// <summary>The input tokens of the messages, as <c>count_tokens</c> reports them.</summary>
    internal async Task<int> CountInputTokensAsync(IReadOnlyList<ChatMessage> messages, string? modelId, CancellationToken cancellationToken)
    {
        var request = BuildRequest(messages, new ChatOptions
        {
            ModelId = modelId,
            // A count writes no cache.
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatRequestOptions.PromptCaching] = false },
        });
        var body = request.Body.Where(field => CountedFields.Contains(field.Key)).ToDictionary(field => field.Key, field => field.Value);
        using var response = await SendAsync(HttpMethod.Post, "v1/messages/count_tokens", body, new RetryState(request.Notes), cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return json.RootElement.GetProperty("input_tokens").GetInt32();
    }
}
