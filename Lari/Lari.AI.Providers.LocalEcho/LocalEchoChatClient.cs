using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.LocalEcho;

/// <summary>
/// Offline chat client for trials and smoke tests of the reference API. It never opens a network connection, holds no
/// key and answers the same way for the same conversation:
/// <list type="bullet">
/// <item>A plain user message is answered with <c>Local echo: {message}</c>.</item>
/// <item>A user message that contains <c>tool:{name}</c> makes the client call that tool once (with no arguments) when
/// the run offers it, and the next turn of the run answers with <c>Local echo: tool {name} returned {result}</c>. When
/// the run does not offer the tool, the answer says so.</item>
/// </list>
/// Token usage is reported as one token per four characters, rounded up, so the run trace shows a stable figure.
/// </summary>
internal sealed partial class LocalEchoChatClient : IChatClient
{
    public const string ReplyPrefix = "Local echo: ";

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var history = messages.ToList();
        var message = new ChatMessage(ChatRole.Assistant, [.. BuildContents(history, options)]);
        return Task.FromResult(new ChatResponse(message)
        {
            ModelId = options?.ModelId,
            Usage = CountUsage(history, message),
        });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        var history = messages.ToList();
        var contents = BuildContents(history, options);

        foreach (var content in contents)
        {
            if (content is TextContent text)
            {
                // Two updates so the streamed path is exercised: the fixed prefix, then the rest.
                var split = text.Text.StartsWith(ReplyPrefix, StringComparison.Ordinal) ? ReplyPrefix.Length : 0;
                if (split > 0)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, text.Text[..split]) { ModelId = options?.ModelId };
                }

                yield return new ChatResponseUpdate(ChatRole.Assistant, text.Text[split..]) { ModelId = options?.ModelId };
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]) { ModelId = options?.ModelId };
            }
        }

        var usage = CountUsage(history, new ChatMessage(ChatRole.Assistant, [.. contents]));
        yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]) { ModelId = options?.ModelId };
    }

    /// <summary>Reports the provider and model name, so prices, analytics and the run trace name the offline provider instead of "unknown".</summary>
    private static readonly ChatClientMetadata ClientMetadata = new("local-echo", null, "local-echo-1");

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is not null
            ? null
            : serviceType == typeof(ChatClientMetadata)
                ? ClientMetadata
                : serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private static List<AIContent> BuildContents(List<ChatMessage> history, ChatOptions? options)
    {
        var last = history.LastOrDefault();
        if (last is not null && last.Role == ChatRole.Tool)
        {
            var calls = history
                .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
                .GroupBy(call => call.CallId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Name, StringComparer.Ordinal);
            var results = last.Contents.OfType<FunctionResultContent>().ToList();
            var summary = string.Join(
                "; ",
                results.Select(result =>
                    $"tool {(calls.TryGetValue(result.CallId, out var name) ? name : "call")} returned {result.Result}"));
            return [new TextContent(ReplyPrefix + (summary.Length > 0 ? summary : "tool returned no result"))];
        }

        var input = history.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty;
        var requested = ToolRequest().Match(input);
        if (requested.Success)
        {
            var toolName = requested.Groups["name"].Value;
            var offered = options?.Tools?.Any(tool => string.Equals(tool.Name, toolName, StringComparison.Ordinal)) == true;
            return offered
                ? [new FunctionCallContent($"local-echo-{toolName}", toolName, new Dictionary<string, object?>())]
                : [new TextContent($"{ReplyPrefix}tool {toolName} is not available to this agent.")];
        }

        return [new TextContent(ReplyPrefix + input)];
    }

    private static UsageDetails CountUsage(List<ChatMessage> history, ChatMessage reply)
    {
        var input = history.Sum(message => message.Text.Length);
        var output = reply.Text.Length + reply.Contents.OfType<FunctionCallContent>().Sum(call => call.Name.Length);
        var inputTokens = (input + 3) / 4;
        var outputTokens = (output + 3) / 4;
        return new UsageDetails
        {
            InputTokenCount = inputTokens,
            OutputTokenCount = outputTokens,
            TotalTokenCount = inputTokens + outputTokens,
        };
    }

    [GeneratedRegex(@"\btool:(?<name>[A-Za-z0-9_.\-]+)")]
    private static partial Regex ToolRequest();
}
