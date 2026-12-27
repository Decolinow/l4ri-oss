using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>
/// Sends every tool name in the form all providers accept (<c>^[a-zA-Z0-9_-]{1,64}$</c>) and gives the calls of the answer
/// their registered names back, so permissions, preflights, events and stored history keep the names such as
/// <c>home.act_low</c>.
/// </summary>
internal sealed class ProviderToolNameChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private const int MaxLength = 64;

    /// <summary>The name itself when a provider accepts it; otherwise every other character becomes <c>_</c>.</summary>
    public static string Safe(string name)
    {
        if (name.Length is > 0 and <= MaxLength && name.All(IsAllowed))
        {
            return name;
        }

        var safe = new string(name.Take(MaxLength).Select(character => IsAllowed(character) ? character : '_').ToArray());
        return safe.Length == 0 ? "tool" : safe;
    }

    private static bool IsAllowed(char character) => char.IsAsciiLetterOrDigit(character) || character is '_' or '-';

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (sent, sentOptions, registered) = Prepare(messages, options);
        var response = await base.GetResponseAsync(sent, sentOptions, cancellationToken).ConfigureAwait(false);
        if (registered.Count > 0)
        {
            foreach (var message in response.Messages)
            {
                Restore(message.Contents, registered);
            }
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (sent, sentOptions, registered) = Prepare(messages, options);
        await foreach (var update in base.GetStreamingResponseAsync(sent, sentOptions, cancellationToken).ConfigureAwait(false))
        {
            if (registered.Count > 0)
            {
                Restore(update.Contents, registered);
            }

            yield return update;
        }
    }

    // Only what has a refused name is copied; a request without one goes through as it came.
    private static (IEnumerable<ChatMessage> Messages, ChatOptions? Options, Dictionary<string, string> Registered) Prepare(
        IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var registered = new Dictionary<string, string>(StringComparer.Ordinal);
        var sentOptions = options;
        if (options?.Tools is { Count: > 0 } tools && tools.Any(tool => tool is AIFunction function && Safe(function.Name) != function.Name))
        {
            var used = new HashSet<string>(tools.Select(tool => tool.Name).Where(name => Safe(name) == name), StringComparer.Ordinal);
            var renamed = new List<AITool>(tools.Count);
            foreach (var tool in tools)
            {
                if (tool is not AIFunction function || Safe(function.Name) == function.Name)
                {
                    renamed.Add(tool);
                    continue;
                }

                var safe = Safe(function.Name);
                for (var attempt = 2; !used.Add(safe); attempt++)
                {
                    var suffix = $"_{attempt}";
                    var stem = Safe(function.Name);
                    safe = stem[..Math.Min(stem.Length, MaxLength - suffix.Length)] + suffix;
                }

                registered[safe] = function.Name;
                renamed.Add(new RenamedFunction(function, safe));
            }

            sentOptions = options.Clone();
            sentOptions.Tools = renamed;
            if (options.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } required })
            {
                sentOptions.ToolMode = ChatToolMode.RequireSpecific(SentName(required, registered));
            }
        }

        var history = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        if (!history.Any(HasRefusedCall))
        {
            return (history, sentOptions, registered);
        }

        var copies = history.Select(message =>
        {
            if (!HasRefusedCall(message))
            {
                return message;
            }

            var copy = message.Clone();
            copy.Contents = message.Contents
                .Select(content => content is FunctionCallContent call && Safe(call.Name) != call.Name
                    ? Rename(call, SentName(call.Name, registered))
                    : content)
                .ToList();
            return copy;
        }).ToList();
        return (copies, sentOptions, registered);
    }

    private static bool HasRefusedCall(ChatMessage message)
        => message.Contents.Any(content => content is FunctionCallContent call && Safe(call.Name) != call.Name);

    private static string SentName(string name, Dictionary<string, string> registered)
        => registered.FirstOrDefault(pair => pair.Value == name).Key ?? Safe(name);

    private static void Restore(IList<AIContent> contents, Dictionary<string, string> registered)
    {
        for (var index = 0; index < contents.Count; index++)
        {
            if (contents[index] is FunctionCallContent call && registered.TryGetValue(call.Name, out var name))
            {
                contents[index] = Rename(call, name);
            }
        }
    }

    private static FunctionCallContent Rename(FunctionCallContent call, string name)
        => new(call.CallId, name, call.Arguments)
        {
            AdditionalProperties = call.AdditionalProperties,
            Annotations = call.Annotations,
            Exception = call.Exception,
            RawRepresentation = call.RawRepresentation
        };

    private sealed class RenamedFunction(AIFunction inner, string name) : DelegatingAIFunction(inner)
    {
        public override string Name => name;
    }
}
