using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.LiveSuites;

/// <summary>What a chat live suite hands to <see cref="ChatLiveScenarios"/>: how to build its clients and what to expect of them.</summary>
internal sealed class ChatLiveTarget
{
    /// <summary>The suite (gate, cost guard, redaction) the scenarios run in.</summary>
    public required LiveSuite Suite { get; init; }

    /// <summary>The configured chat model id.</summary>
    public required string Model { get; init; }

    /// <summary>Builds a chat client with the real credential (null) or with the bad key given.</summary>
    public required Func<string?, IChatClient> CreateChat { get; init; }

    /// <summary>Builds the embedding generator, or null when no embedding model is configured.</summary>
    public Func<IEmbeddingGenerator<string, Embedding<float>>>? CreateEmbedder { get; init; }

    /// <summary>True when an empty model list is a normal answer to record (Vertex AI lists only the project's own models, not the publisher models).</summary>
    public bool AllowEmptyModelList { get; init; }

    /// <summary>A fact about the provider's model listing to record (for example that the adapter returns a static list and makes no request).</summary>
    public string? ListsModelsNote { get; init; }

    /// <summary>An extra, free check run inside <c>ListsModels</c> (for example the pricing catalog parse); returns a note.</summary>
    public Func<CancellationToken, Task<string>>? CheckPricing { get; init; }
}

/// <summary>
/// The chat scenarios shared by the chat live suites (OpenRouter, Z.AI, Pollinations, Vertex AI, Bedrock): list models, one
/// short answer, one streamed answer, one tool round trip and one embedding; the bad-key scenario serves the API-key
/// providers, the cloud providers have their own bad-credential scenario. The same code runs live and in the dry run, so
/// the dry run exercises the real assertions.
/// </summary>
internal static class ChatLiveScenarios
{
    public const string Prompt = "Reply with the single word: ok";
    public const string BadKey = "invalid-key-not-real";

    /// <summary>Estimate of one 64-token chat call (or of the two calls of the tool round trip) with a tiny prompt; the real cost is a fraction of this at any chat price.</summary>
    public const decimal ChatEstimateUsd = 0.005m;

    /// <summary>Estimate of the two single short embeddings of the scenario.</summary>
    public const decimal EmbedEstimateUsd = 0.002m;

    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static ChatOptions Options(int maxOutputTokens) => new() { MaxOutputTokens = maxOutputTokens };

    public static Task ListsModels(ChatLiveTarget t) => LiveXunit.RunAsync(t.Suite, "1 ListsModels", 0m, async s =>
    {
        using var chat = t.CreateChat(null);
        var provider = chat as ILariModelProvider
            ?? chat.GetService(typeof(ILariModelProvider)) as ILariModelProvider
            ?? throw new InvalidOperationException("The chat client does not implement ILariModelProvider.");
        var models = await provider.ListModelsAsync(s.Token);

        if (!t.AllowEmptyModelList) Assert.NotEmpty(models);
        var configured = models.FirstOrDefault(m => string.Equals(m.Id, t.Model, StringComparison.OrdinalIgnoreCase));
        s.Note($"models={models.Count}");
        s.Note(configured is null
            ? "configured_model=not_listed (the catalog does not list it: record it, the model may still work)"
            : $"configured_model=listed; name_set={!string.IsNullOrWhiteSpace(configured.Name)}; context={configured.ContextLength?.ToString() ?? "unreported"}; "
              + $"parameters={(configured.SupportedParameters is null ? "unreported" : string.Join("+", configured.SupportedParameters))}");
        if (t.ListsModelsNote is not null) s.Note(t.ListsModelsNote);
        if (t.CheckPricing is not null) s.Note(await t.CheckPricing(s.Token));
    });

    public static Task AnswersAShortPrompt(ChatLiveTarget t) => LiveXunit.RunAsync(t.Suite, "2 AnswersAShortPrompt", ChatEstimateUsd, async s =>
    {
        using var chat = t.CreateChat(null);
        var response = await chat.GetResponseAsync([User(Prompt)], Options(64), s.Token);

        Assert.NotNull(response.Usage);
        Assert.True(response.Usage.InputTokenCount > 0, "Input tokens are not positive.");
        Assert.True(response.Usage.OutputTokenCount > 0, "Output tokens are not positive.");
        if (string.IsNullOrWhiteSpace(response.Text))
        {
            Assert.True(response.FinishReason == ChatFinishReason.Length,
                $"The completion has no text and the finish reason is {response.FinishReason?.Value ?? "unreported"}, not Length.");
            s.Note("text=empty (finish Length: a reasoning model spent the 64 tokens before answering)");
        }

        s.Note($"model={response.ModelId}; in={response.Usage.InputTokenCount}; out={response.Usage.OutputTokenCount}; finish={response.FinishReason?.Value ?? "unreported"}");
    });

    public static Task StreamsAShortAnswer(ChatLiveTarget t) => LiveXunit.RunAsync(t.Suite, "3 StreamsAShortAnswer", ChatEstimateUsd, async s =>
    {
        using var chat = t.CreateChat(null);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync([User(Prompt)], Options(64), s.Token)) updates.Add(update);

        Assert.NotEmpty(updates);
        var text = string.Concat(updates.Select(u => u.Text));
        var finish = updates.Select(u => u.FinishReason).LastOrDefault(f => f is not null);
        if (string.IsNullOrWhiteSpace(text))
        {
            Assert.True(finish == ChatFinishReason.Length, "The stream has no text and did not end with finish Length.");
        }

        var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).LastOrDefault()?.Details;
        s.Note($"updates={updates.Count}; text_chars={text.Length}; finish={finish?.Value ?? "unreported"}; "
               + $"usage_in_stream={(usage is null ? "no (record it: the adapter may not request stream usage)" : $"in={usage.InputTokenCount},out={usage.OutputTokenCount}")}");
    });

    public static Task CallsATool(ChatLiveTarget t) => LiveXunit.RunAsync(t.Suite, "4 CallsATool", ChatEstimateUsd, async s =>
    {
        using var chat = t.CreateChat(null);
        var function = AIFunctionFactory.Create(() => "12:00 UTC", "get_time", "Returns the current time.");
        var options = new ChatOptions { MaxOutputTokens = 256, Tools = [function], ToolMode = ChatToolMode.Auto };
        List<ChatMessage> messages = [User("Call get_time. Do not answer without it.")];

        var first = await chat.GetResponseAsync(messages, options, s.Token);
        var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().FirstOrDefault();
        Assert.True(call is not null, "The model did not call the tool (the model may not support tool calling).");
        Assert.Equal("get_time", call.Name);

        messages.AddRange(first.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "12:00 UTC")]));
        var second = await chat.GetResponseAsync(messages, options, s.Token);
        Assert.False(string.IsNullOrWhiteSpace(second.Text), "The replay of the tool result produced no text.");
        s.Note($"tool_call_id_set={!string.IsNullOrEmpty(call.CallId)}; first_finish={first.FinishReason?.Value ?? "unreported"}; replay_chars={second.Text.Length}");
    });

    public static Task EmbedsOneString(ChatLiveTarget t) => LiveXunit.RunAsync(t.Suite, "5 EmbedsOneString", EmbedEstimateUsd, async s =>
    {
        using var embedder = t.CreateEmbedder?.Invoke() ?? throw new InvalidOperationException("No embedding generator is configured.");
        var first = await embedder.GenerateAsync(["hello"], cancellationToken: s.Token);
        var second = await embedder.GenerateAsync(["hello"], cancellationToken: s.Token);

        Assert.Single(first);
        Assert.Single(second);
        Assert.True(first[0].Vector.Length > 0, "The vector is empty.");
        Assert.Equal(first[0].Vector.Length, second[0].Vector.Length);
        s.Note($"dimensions={first[0].Vector.Length}; model={first[0].ModelId ?? "unreported"}");
    });

    public static Task RejectsABadKey(ChatLiveTarget t) => LiveXunit.RunAsync(t.Suite, "6 RejectsABadKey", 0m, async s =>
    {
        using var chat = t.CreateChat(BadKey);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => chat.GetResponseAsync([User(Prompt)], Options(16), s.Token));

        var lari = Assert.IsType<LariException>(error);
        Assert.Equal(LariErrorCategory.Unauthorized, lari.Category);
        Assert.DoesNotContain(BadKey, lari.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(t.Suite.ApiKey, lari.Message, StringComparison.Ordinal);
        s.Note($"category={lari.Category}");
    });
}
