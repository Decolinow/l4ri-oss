using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;

namespace Lari.Samples.Common;

/// <summary>
/// One step of a <see cref="ScriptedChatClient"/> script: what the fake model answers on one model call.
/// Create steps with <see cref="Text"/>, <see cref="ToolCall(string, IDictionary{string, object?}?, string?)"/>,
/// <see cref="ToolCalls"/> or <see cref="Reply"/> (a reaction computed from the request).
/// </summary>
public sealed class ScriptStep
{
    internal ScriptStep(string? text, IReadOnlyList<FunctionCallContent> toolCalls, Func<ScriptedRequest, ScriptStep?>? reaction)
    {
        ReplyText = text;
        ToolCallContents = toolCalls;
        Reaction = reaction;
    }

    internal string? ReplyText { get; }

    internal IReadOnlyList<FunctionCallContent> ToolCallContents { get; }

    internal Func<ScriptedRequest, ScriptStep?>? Reaction { get; }

    /// <summary>The model answers with plain assistant text (streamed as one delta).</summary>
    public static ScriptStep Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ScriptStep(text, [], null);
    }

    /// <summary>The model requests one tool call. <paramref name="callId"/> defaults to a stable <c>call-N</c> id.</summary>
    public static ScriptStep ToolCall(string toolName, IDictionary<string, object?>? arguments = null, string? callId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        return new ScriptStep(null, [new FunctionCallContent(callId ?? string.Empty, toolName, arguments)], null);
    }

    /// <summary>The model requests several tool calls in one turn.</summary>
    public static ScriptStep ToolCalls(params (string ToolName, IDictionary<string, object?>? Arguments)[] calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        return new ScriptStep(
            null,
            calls.Select(call => new FunctionCallContent(string.Empty, call.ToolName, call.Arguments)).ToList(),
            null);
    }

    /// <summary>
    /// A reactive step: the next step is computed from the request (for example from the last tool result).
    /// Returning <c>null</c> raises an <see cref="InvalidOperationException"/> naming the step, so a mismatch is loud.
    /// </summary>
    public static ScriptStep Reply(Func<ScriptedRequest, ScriptStep?> reaction)
    {
        ArgumentNullException.ThrowIfNull(reaction);
        return new ScriptStep(null, [], reaction);
    }
}

/// <summary>What the scripted model was asked on one call. Recorded in <see cref="ScriptedChatClient.Requests"/>.</summary>
public sealed class ScriptedRequest
{
    internal ScriptedRequest(int index, IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        Index = index;
        Messages = messages;
        Options = options;
        Streaming = streaming;
    }

    /// <summary>Zero-based position of the call.</summary>
    public int Index { get; }

    /// <summary>A snapshot of every message the model was sent (system, history, user and tool messages).</summary>
    public IReadOnlyList<ChatMessage> Messages { get; }

    /// <summary>The options of the call, including the tools offered.</summary>
    public ChatOptions? Options { get; }

    /// <summary>True when the call used the streaming entry point.</summary>
    public bool Streaming { get; }

    /// <summary>The text of the last user message, or empty.</summary>
    public string LastUserText => Messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;

    /// <summary>The text of the last tool result, or empty.</summary>
    public string LastToolResultText
    {
        get
        {
            var result = Messages
                .Where(m => m.Role == ChatRole.Tool)
                .SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>()
                .LastOrDefault();
            return result?.Result switch
            {
                null => string.Empty,
                string text => text,
                JsonElement element => element.ToString(),
                var other => JsonSerializer.Serialize(other)
            };
        }
    }

    /// <summary>Every message (and <c>ChatOptions.Instructions</c>) flattened to its text, one per line as <c>role: text</c>; handy for substring assertions.</summary>
    public string AllText => string.Join(
        '\n',
        Messages.Select(m => $"{m.Role.Value}: {FlattenText(m)}")
            .Concat(string.IsNullOrEmpty(Options?.Instructions) ? [] : [$"instructions: {Options!.Instructions}"]));

    /// <summary>True when <paramref name="value"/> appears anywhere in the messages (text, tool arguments or tool results).</summary>
    public bool Contains(string value)
        => AllText.Contains(value, StringComparison.Ordinal);

    private static string FlattenText(ChatMessage message)
    {
        var parts = new List<string>();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text:
                    parts.Add(text.Text);
                    break;
                case FunctionCallContent call:
                    parts.Add($"{call.Name}({JsonSerializer.Serialize(call.Arguments)})");
                    break;
                case FunctionResultContent result:
                    parts.Add(result.Result switch
                    {
                        null => string.Empty,
                        string s => s,
                        var other => JsonSerializer.Serialize(other)
                    });
                    break;
                default:
                    // Anything else (reasoning, data) is serialized so a value hidden there is not missed.
                    parts.Add(JsonSerializer.Serialize(content, content.GetType()));
                    break;
            }
        }

        return string.Join(' ', parts);
    }
}

/// <summary>
/// A deterministic <see cref="IChatClient"/> that plays a script instead of calling a model, so an example runs
/// offline with the same output every time. It implements both <c>GetResponseAsync</c> and
/// <c>GetStreamingResponseAsync</c> (the agent loop streams), records every request, and reports deterministic
/// <see cref="UsageDetails"/> so cost and budget examples produce stable numbers.
/// </summary>
/// <remarks>
/// Two things drive the answer of a call. First, persistent <em>rules</em> added with <see cref="WhenRequest"/>:
/// the first rule that returns a step wins and consumes nothing. Second, the <em>script</em>, a queue of steps added
/// with <see cref="Then"/>: each call that no rule answered consumes the next step. An exhausted script throws
/// <see cref="InvalidOperationException"/> on purpose, so a run that asks the model one time too many fails loudly.
/// <para>
/// Usage per call is <c>ceil(characters / charactersPerToken)</c> over the request text for input and over the answer
/// (text, or tool name plus JSON arguments) for output, so the numbers are stable and independent of any tokenizer.
/// </para>
/// </remarks>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly object _gate = new();
    private readonly Queue<ScriptStep> _script = new();
    private readonly List<Func<ScriptedRequest, ScriptStep?>> _rules = [];
    private readonly List<ScriptedRequest> _requests = [];
    private readonly int _charactersPerToken;
    private int _callIdCounter;

    /// <summary>Creates an empty client.</summary>
    /// <param name="modelId">The model id reported on responses and usage.</param>
    /// <param name="charactersPerToken">Characters counted as one token in the deterministic usage.</param>
    public ScriptedChatClient(string modelId = "scripted-model", int charactersPerToken = 4)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentOutOfRangeException.ThrowIfLessThan(charactersPerToken, 1);
        ModelId = modelId;
        _charactersPerToken = charactersPerToken;
    }

    /// <summary>The model id this client reports.</summary>
    public string ModelId { get; }

    /// <summary>Every request received so far, in order. Returns a snapshot.</summary>
    public IReadOnlyList<ScriptedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>The number of script steps not yet consumed.</summary>
    public int RemainingSteps
    {
        get
        {
            lock (_gate)
            {
                return _script.Count;
            }
        }
    }

    /// <summary>Appends steps to the script.</summary>
    public ScriptedChatClient Then(params ScriptStep[] steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        lock (_gate)
        {
            foreach (var step in steps)
            {
                _script.Enqueue(step);
            }
        }

        return this;
    }

    /// <summary>
    /// Adds a persistent rule evaluated on every call before the script. The first rule that returns a non-null step
    /// answers the call and the script is not consumed.
    /// </summary>
    public ScriptedChatClient WhenRequest(Func<ScriptedRequest, ScriptStep?> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_gate)
        {
            _rules.Add(rule);
        }

        return this;
    }

    /// <summary>True when no recorded request contained <paramref name="value"/> in any message.</summary>
    public bool NeverReceived(string value)
        => Requests.All(request => !request.Contains(value));

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (contents, usage) = Answer(messages, options, streaming: false);
        await Task.Yield();
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = ModelId,
            Usage = usage
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        var (contents, usage) = Answer(messages, options, streaming: true);
        yield return new ChatResponseUpdate(ChatRole.Assistant, contents) { ModelId = ModelId };
        yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]) { ModelId = ModelId };
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private (List<AIContent> Contents, UsageDetails Usage) Answer(
        IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        var snapshot = messages.ToList();
        ScriptedRequest request;
        ScriptStep step;
        lock (_gate)
        {
            request = new ScriptedRequest(_requests.Count, snapshot, options, streaming);
            _requests.Add(request);
            step = ResolveStep(request);
        }

        var contents = new List<AIContent>();
        long outputCharacters = 0;
        if (step.ReplyText is not null)
        {
            contents.Add(new TextContent(step.ReplyText));
            outputCharacters += step.ReplyText.Length;
        }

        foreach (var call in step.ToolCallContents)
        {
            var callId = string.IsNullOrEmpty(call.CallId) ? $"call-{Interlocked.Increment(ref _callIdCounter)}" : call.CallId;
            contents.Add(new FunctionCallContent(callId, call.Name, call.Arguments));
            outputCharacters += call.Name.Length + JsonSerializer.Serialize(call.Arguments).Length;
        }

        var inputCharacters = snapshot.Sum(message => message.Text?.Length ?? 0)
            + snapshot.SelectMany(message => message.Contents).OfType<FunctionCallContent>()
                .Sum(call => call.Name.Length + JsonSerializer.Serialize(call.Arguments).Length)
            + snapshot.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .Sum(result => result.Result?.ToString()?.Length ?? 0);
        var inputTokens = Tokens(inputCharacters);
        var outputTokens = Tokens(outputCharacters);
        return (contents, new UsageDetails
        {
            InputTokenCount = inputTokens,
            OutputTokenCount = outputTokens,
            TotalTokenCount = inputTokens + outputTokens
        });
    }

    private ScriptStep ResolveStep(ScriptedRequest request)
    {
        foreach (var rule in _rules)
        {
            if (rule(request) is { } ruled)
            {
                return Unwrap(ruled, request, $"rule on call {request.Index}");
            }
        }

        if (!_script.TryDequeue(out var next))
        {
            throw new InvalidOperationException(
                $"The scripted chat client was asked for call {request.Index} but its script is exhausted.");
        }

        return Unwrap(next, request, $"script step for call {request.Index}");
    }

    private static ScriptStep Unwrap(ScriptStep step, ScriptedRequest request, string origin)
    {
        var current = step;
        for (var depth = 0; current.Reaction is not null; depth++)
        {
            if (depth > 8)
            {
                throw new InvalidOperationException($"The reaction of the {origin} chains too deep.");
            }

            current = current.Reaction(request)
                ?? throw new InvalidOperationException($"The reaction of the {origin} returned no step.");
        }

        return current;
    }

    private long Tokens(long characters) => (characters + _charactersPerToken - 1) / _charactersPerToken;
}

/// <summary>
/// Exposes one chat client as an <see cref="IChatClientProvider"/> under one or more names, for hosts that resolve
/// the client by the name an agent definition carries (<c>chatClientName</c>).
/// </summary>
public sealed class ScriptedChatClientProvider : IChatClientProvider
{
    private readonly IChatClient _client;
    private readonly string[] _names;

    /// <summary>Creates a provider that answers <paramref name="names"/> (default <c>scripted</c>) with <paramref name="client"/>.</summary>
    public ScriptedChatClientProvider(IChatClient client, params string[] names)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _names = names.Length == 0 ? [SampleHostDefaults.ChatClientName] : names;
    }

    /// <inheritdoc />
    public IChatClient? GetClient(string? name = null) => _client;

    /// <inheritdoc />
    public IReadOnlyList<string> GetRegisteredClientNames() => _names;

    /// <inheritdoc />
    public ValueTask<IChatClient?> GetClientAsync(
        string? name, string? tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IChatClient?>(_client);
}
