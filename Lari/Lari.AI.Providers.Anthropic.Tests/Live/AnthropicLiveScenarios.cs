using System.Globalization;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests.Live;

/// <summary>
/// The scenarios of the live suite, written against a <see cref="LiveRun"/> so the same code runs live and
/// in the dry run over the fake upstream. Every call goes through the cost guard of the run.
/// </summary>
internal static class AnthropicLiveScenarios
{
    private const string Prompt = "Reply with the single word: ok";

    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static string Model(LiveRun run) => run.Model ?? throw new InvalidOperationException($"{LiveVariables.Model} is not set.");

    private static string Properties(ChatResponse response)
        => response.AdditionalProperties is null
            ? "none"
            : string.Join(",", response.AdditionalProperties.Where(p => p.Key.StartsWith("lari.anthropic.", StringComparison.Ordinal))
                .Select(p => $"{p.Key["lari.anthropic.".Length..]}={p.Value}"));

    private static string Ids(LiveClient client) => string.Join("|", client.Counter.RequestIds);

    private static string Flags(IReadOnlyDictionary<string, bool>? flags)
        => flags is null || flags.Count == 0 ? "none" : string.Join(",", flags.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}={f.Value}"));

    private static UsageDetails FinalUsage(IEnumerable<ChatResponseUpdate> updates)
    {
        var finals = updates.SelectMany(u => u.Contents.OfType<UsageContent>())
            .Where(u => u.AdditionalProperties?.ContainsKey("lari.usage.partial") != true).ToList();
        Assert.True(finals.Count == 1, $"Expected exactly one final UsageContent, got {finals.Count}.");
        return finals[0].Details;
    }

    // 1. ListsModels (free)
    public static Task ListsModels(LiveRun run) => run.RunAsync("1 ListsModels", async s =>
    {
        var model = Model(run);
        using var client = run.CreateClient(model, configure: o => o.IncludeDeprecatedModels = true);
        var models = await client.Client.ListModelsAsync(s.Token);

        Assert.NotEmpty(models);
        var configured = models.FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase));
        Assert.True(configured is not null, $"The model list does not include the configured model {model}.");
        Assert.False(string.IsNullOrWhiteSpace(configured.Name), "The configured model has an empty display name.");
        Assert.True(configured.ContextLength > 0, "The configured model has no positive context length (max_input_tokens).");
        Assert.NotNull(configured.SupportedParameters);
        Assert.Contains("max_tokens", configured.SupportedParameters);
        Assert.True(configured.Capabilities is { Count: > 0 },
            "The configured model has no capability flags: record the real capabilities shape of GET /v1/models as a fixture.");

        var seen = new[] { "claude-haiku-5-5", "claude-opus-5-5", "claude-sonnet-5-5", "claude-fable-5-2" }
            .Select(id => $"{id}={(models.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) ? "seen" : "absent")}");
        s.Note($"models={models.Count}; {string.Join(", ", seen)}");
        s.Note($"deprecated_entries={models.Count(m => string.Equals(m.Lifecycle, "deprecated", StringComparison.OrdinalIgnoreCase))}");
        s.Note($"lifecycle({model})={configured.Lifecycle ?? "unreported"}; context={configured.ContextLength}");
        s.Note($"flags({model})={Flags(configured.Capabilities)}; parameters={string.Join("+", configured.SupportedParameters)}");
        s.Note($"request_ids={Ids(client)}");
        if (configured.Capabilities!.TryGetValue("thinking.enabled", out var manual)) run.Facts["manual_thinking_reported"] = manual ? 1 : 0;
    });

    // 2. AnswersAShortPrompt (completion with usage)
    public static Task AnswersAShortPrompt(LiveRun run) => run.RunAsync("2 AnswersAShortPrompt", async s =>
    {
        var model = Model(run);
        using var client = run.CreateClient(model);
        var response = await s.CompleteAsync(client, [User(Prompt)], LiveScenario.Options());

        Assert.False(string.IsNullOrWhiteSpace(response.Text), "The completion has no text (a thinking model can spend max_tokens before answering).");
        var usage = response.Usage;
        Assert.NotNull(usage);
        Assert.True(usage.InputTokenCount > 0, "Input tokens are not positive.");
        Assert.True(usage.OutputTokenCount > 0, "Output tokens are not positive.");
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(model, response.ModelId);
        Assert.True(response.ResponseId?.StartsWith("msg_", StringComparison.Ordinal) == true, "The response id does not start with msg_.");
        Assert.True(await run.Cost.IsPricedAsync(response.ModelId!), $"{response.ModelId} has no price in AnthropicPricingProvider.");

        run.Facts["completion.input"] = usage.InputTokenCount ?? 0;
        run.Facts["completion.output"] = usage.OutputTokenCount ?? 0;
        s.Note($"finish={response.FinishReason}; in={usage.InputTokenCount}; out={usage.OutputTokenCount}; thinking={usage.ReasoningTokenCount?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");
        s.Note($"id_prefix={response.ResponseId![..4]}; {Properties(response)}; request_ids={Ids(client)}");
    });

    // 3. StreamsAShortAnswer
    public static Task StreamsAShortAnswer(LiveRun run) => run.RunAsync("3 StreamsAShortAnswer", async s =>
    {
        using var client = run.CreateClient(Model(run));
        var updates = await s.StreamAsync(client, [User(Prompt)], LiveScenario.Options());

        var text = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text));
        Assert.False(string.IsNullOrWhiteSpace(text), "The stream produced no text.");
        var lastTextIndex = updates.FindLastIndex(u => u.Contents.OfType<TextContent>().Any());
        var usageIndex = updates.FindLastIndex(u => u.Contents.OfType<UsageContent>().Any(c => c.AdditionalProperties?.ContainsKey("lari.usage.partial") != true));
        var usage = FinalUsage(updates);
        Assert.True(usageIndex > lastTextIndex, "The final usage did not arrive after the last text.");
        Assert.True(usage.InputTokenCount > 0 && usage.OutputTokenCount > 0, "Streamed usage is not positive.");
        Assert.True(updates.Any(u => u.FinishReason == ChatFinishReason.Stop), "The stream did not finish with Stop.");
        Assert.DoesNotContain(updates, u => u.FinishReason == ChatFinishReason.Length);

        if (run.Facts.TryGetValue("completion.input", out var inputBefore) && inputBefore > 0)
            Assert.InRange(usage.InputTokenCount!.Value, Math.Max(1, inputBefore / 10), inputBefore * 10 + 10);
        Assert.InRange(usage.OutputTokenCount!.Value, 1, 1024);

        var sealedBlocks = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Count(r => !string.IsNullOrEmpty(r.ProtectedData));
        var thoughtChars = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Sum(r => r.Text.Length);
        s.Note($"text_chars={text.Length}; updates={updates.Count}; in={usage.InputTokenCount}; out={usage.OutputTokenCount}");
        s.Note($"sealed_thinking_blocks={sealedBlocks}; thinking_text_chars={thoughtChars} (0 with a sealed block means the default display omitted)");
    });

    // 4. CallsATool (tool round trip, automatic choice)
    public static Task CallsATool(LiveRun run) => run.RunAsync("4 CallsATool", async s =>
    {
        using var client = run.CreateClient(Model(run));
        var (first, second) = await ToolRoundTripAsync(s, client, ChatToolMode.Auto);

        var thinkingBlocks = first.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Count(r => !string.IsNullOrEmpty(r.ProtectedData));
        s.Note($"first_finish={first.FinishReason}; second_finish={second.FinishReason}; answer_chars={second.Text.Length}; replayed_thinking_blocks={thinkingBlocks}");
        s.Note($"request_ids={Ids(client)}");
    });

    private static async Task<(ChatResponse First, ChatResponse Second)> ToolRoundTripAsync(LiveScenario s, LiveClient client, ChatToolMode mode)
    {
        var tool = AIFunctionFactory.Create(() => "2026-01-01T00:00:00Z", "get_time", "Returns the current UTC time.");
        var options = LiveScenario.Options();
        options.Tools = [tool];
        options.ToolMode = mode;
        var messages = new List<ChatMessage> { User("Call get_time. Do not answer without it.") };

        var first = await s.CompleteAsync(client, messages, options);
        var calls = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        Assert.True(calls.Count == 1, $"Expected one tool call, got {calls.Count}.");
        Assert.Equal("get_time", calls[0].Name);
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);

        // The replay carries the assistant turn exactly as returned, thinking blocks included.
        messages.AddRange(first.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(calls[0].CallId, "2026-01-01T00:00:00Z")]));
        // The follow-up uses automatic choice: a forced mode would demand a second tool call instead of the answer.
        options.ToolMode = ChatToolMode.Auto;
        var second = await s.CompleteAsync(client, messages, options);
        Assert.False(string.IsNullOrWhiteSpace(second.Text), "The answer after the tool result has no text.");
        Assert.Equal(ChatFinishReason.Stop, second.FinishReason);
        return (first, second);
    }

    // 4b. Forced tool choice follows the model (step modelb)
    public static Task ForcedToolChoiceFollowsTheModel(LiveRun run) => run.RunAsync("4b ForcedToolChoiceFollowsTheModel", async s =>
    {
        var modelB = run.ModelB ?? throw new InvalidOperationException($"{LiveVariables.ModelB} is not set.");
        using var client = run.CreateClient(modelB);
        var restricted = AnthropicModelRules.For(modelB).ForcedToolChoice == false;
        if (restricted)
        {
            var tool = AIFunctionFactory.Create(() => "now", "get_time", "Returns the current UTC time.");
            var options = LiveScenario.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.RequireAny;
            var error = await Assert.ThrowsAsync<LariException>(() => s.CompleteAsync(client, [User("Call get_time.")], options));
            Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
            Assert.Equal("forced_tool_choice_unsupported", error.Data["anthropic.error_code"]);
            Assert.Equal(0, client.Counter.Count);
            s.Note($"{modelB}: restricted; rejected locally with forced_tool_choice_unsupported; requests_sent=0");
            s.Note("record-only, not asserted: whether the real API still answers 400 for forced choice on this model (not probed, to avoid sending a request the adapter blocks)");
        }
        else
        {
            var (first, _) = await ToolRoundTripAsync(s, client, ChatToolMode.RequireAny);
            s.Note($"{modelB}: forced choice accepted; first_finish={first.FinishReason}");
        }
    });

    // 5. ReportsCacheUsage and the one-hour variant
    public static Task ReportsCacheUsage(LiveRun run) => CachePairAsync(run, "5 ReportsCacheUsage", AnthropicCacheTtl.FiveMinutes);

    public static Task ReportsOneHourCacheUsage(LiveRun run) => CachePairAsync(run, "5b ReportsOneHourCacheUsage", AnthropicCacheTtl.OneHour);

    private static Task CachePairAsync(LiveRun run, string name, AnthropicCacheTtl ttl) => run.RunAsync(name, async s =>
    {
        var model = Model(run);
        var oneHour = ttl == AnthropicCacheTtl.OneHour;
        using var client = run.CreateClient(model, configure: o =>
        {
            o.PromptCaching = true;
            o.CacheTtl = ttl;
        });
        var options = LiveScenario.Options();

        // A fresh nonce per attempt keeps an earlier run's cache entry (5 minute or 1 hour life) from turning the first call into a read.
        ChatResponse? created = null;
        List<ChatMessage>? conversation = null;
        foreach (var approximateTokens in new[] { 1400, 4200 })
        {
            conversation = [new ChatMessage(ChatRole.System, SystemPrompt(approximateTokens)), User(Prompt)];
            created = await s.CompleteAsync(client, conversation, options);
            if (Write(created) > 0) { s.Note($"cache_prompt_tokens~{approximateTokens}"); break; }
            s.Note($"deviation: no cache write at ~{approximateTokens} prompt tokens (below the model minimum or caching not applied)");
        }

        var createdUsage = created!.Usage!;
        Assert.True(Write(created) > 0,
            "Both calls reported no cache write: the prompt stayed below the model minimum or the API did not cache it.");
        Assert.True((createdUsage.CachedInputTokenCount ?? 0) == 0, "The first call already read from the cache.");
        var split = createdUsage.AdditionalCounts!;
        var key = oneHour ? "cache_write_1h_input_tokens" : "cache_write_5m_input_tokens";
        Assert.True(split.TryGetValue(key, out var splitWrite), $"The usage has no {key}.");
        Assert.Equal(Write(created), splitWrite);

        var read = await s.CompleteAsync(client, conversation!, options);
        Assert.True((read.Usage!.CachedInputTokenCount ?? 0) > 0, "The second identical call did not read from the cache.");
        Assert.Equal(0, Write(read));

        var createCost = await run.Cost.CostOfAsync(model, createdUsage);
        var readCost = await run.Cost.CostOfAsync(model, read.Usage!);
        s.Note($"ttl={(oneHour ? "1h" : "5m")}; call1 write={Write(created)} read={createdUsage.CachedInputTokenCount} in={createdUsage.InputTokenCount} out={createdUsage.OutputTokenCount}");
        s.Note($"call2 write={Write(read)} read={read.Usage.CachedInputTokenCount} in={read.Usage.InputTokenCount} out={read.Usage.OutputTokenCount}");
        s.Note($"lari_cost call1={createCost.ToString("F6", CultureInfo.InvariantCulture)} call2={readCost.ToString("F6", CultureInfo.InvariantCulture)} USD (compare with the Console usage page)");
        s.Note($"routing: {Properties(created)}");

        if (!oneHour)
        {
            var shortCall = await s.CompleteAsync(client, [new ChatMessage(ChatRole.System, "Be brief."), User(Prompt)], options);
            Assert.True(shortCall.AdditionalProperties?.ContainsKey("lari.anthropic.cache_inactive") == true,
                "A deliberately short prompt did not set lari.anthropic.cache_inactive.");
            s.Note("short prompt flagged lari.anthropic.cache_inactive");
        }

        s.Note($"request_ids={Ids(client)}");
    });

    private static long Write(ChatResponse response) => response.Usage?.AdditionalCounts?.GetValueOrDefault("cache_write_input_tokens") ?? 0;

    private static string SystemPrompt(int approximateTokens)
    {
        var text = new StringBuilder($"Run {Guid.NewGuid():N}. You are a terse assistant. The reference notes below are irrelevant to the question.\n");
        for (var i = 1; text.Length < approximateTokens * 4; i++)
            text.Append($"Note {i}: the quick brown fox jumps over the lazy dog near river bend {i * 7919 % 1000} while the clock shows {i % 24}:{i % 60:D2}.\n");
        return text.ToString();
    }

    // 6. StreamsAndReplaysThinking
    public static Task StreamsAndReplaysThinking(LiveRun run) => run.RunAsync("6 StreamsAndReplaysThinking", async s =>
    {
        var model = Model(run);
        using var client = run.CreateClient(model);
        var options = LiveScenario.Options(2048, ReasoningOutput.Summary);
        var messages = new List<ChatMessage> { User("What is 17*23? Think step by step.") };

        var updates = await s.StreamAsync(client, messages, options);
        var usage = FinalUsage(updates);
        var contents = updates.SelectMany(u => u.Contents).ToList();
        var sealedBlocks = contents.OfType<TextReasoningContent>().Where(r => !string.IsNullOrEmpty(r.ProtectedData)).ToList();
        var thoughts = contents.OfType<TextReasoningContent>().Sum(r => r.Text.Length);
        var answer = string.Concat(contents.OfType<TextContent>().Select(t => t.Text));
        Assert.True(usage.ReasoningTokenCount > 0, "No thinking tokens were reported (output_tokens_details.thinking_tokens).");
        Assert.True(thoughts > 0, "No summarized reasoning text arrived.");
        Assert.NotEmpty(sealedBlocks);
        Assert.True(updates.Any(u => u.FinishReason == ChatFinishReason.Stop), "The thinking stream did not finish with Stop.");
        Assert.False(string.IsNullOrWhiteSpace(answer), "The thinking stream produced no answer text.");

        // Replay the assistant turn unmodified in a second request; a modified thinking block is a 400.
        List<AIContent> assistant = [.. sealedBlocks, new TextContent(answer)];
        messages.Add(new ChatMessage(ChatRole.Assistant, assistant));
        messages.Add(User("Now multiply that result by 2. Reply with the number only."));
        var followUp = await s.CompleteAsync(client, messages, options);
        Assert.False(string.IsNullOrWhiteSpace(followUp.Text), "The replayed conversation produced no text.");
        Assert.Equal(ChatFinishReason.Stop, followUp.FinishReason);

        // Claude 5 rejects a manual budget; the adapter must refuse it locally, with no request.
        var rules = AnthropicModelRules.For(model);
        if (rules.ThinkingEnabled == false)
        {
            using var manual = run.CreateClient(model, configure: o => o.ThinkingBudgetTokens = 2048);
            var error = await Assert.ThrowsAsync<LariException>(() => s.CompleteAsync(manual, [User(Prompt)], LiveScenario.Options(4096)));
            Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
            Assert.Equal("thinking_budget_unsupported", error.Data["anthropic.error_code"]);
            Assert.Equal(0, manual.Counter.Count);
            s.Note("manual budget 2048 rejected locally with thinking_budget_unsupported; requests_sent=0");
        }
        else s.Note($"manual budget check skipped: the rule table does not mark {model} as rejecting it");

        s.Note($"thinking_tokens={usage.ReasoningTokenCount}; summarized_chars={thoughts}; sealed_blocks={sealedBlocks.Count}; out={usage.OutputTokenCount}; replay=ok");
        s.Note($"model_list_manual_thinking={(run.Facts.TryGetValue("manual_thinking_reported", out var reported) ? (reported == 1 ? "supported" : "unsupported") : "not recorded (run the models step in the same run)")}");
        s.Note($"request_ids={Ids(client)}");
    }, timeFactor: 2);

    // 7. RejectsAnUnknownModel (free)
    public static Task RejectsAnUnknownModel(LiveRun run) => run.RunAsync("7 RejectsAnUnknownModel", async s =>
    {
        // Retries are on for this client on purpose: a 404 must not be retried, so exactly one request is expected.
        using var client = run.CreateClient("claude-does-not-exist", configure: o => o.MaxRetries = 2);
        var error = await Assert.ThrowsAsync<LariException>(() => client.Client.GetResponseAsync([User(Prompt)], LiveScenario.Options(1024), s.Token));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal("model_not_found", error.Data["anthropic.error_code"]);
        Assert.Equal(404, error.Data["anthropic.http_status"]);
        Assert.False(string.IsNullOrWhiteSpace(error.Data["anthropic.request_id"]?.ToString()), "The error has no request id.");
        if (error.Data["anthropic.error_message"] is string providerText && providerText.Length > 0)
            Assert.DoesNotContain(providerText, error.Message);
        Assert.Equal(1, client.Counter.Count);
        s.Note($"category={error.Category}; error_type={error.Data["anthropic.error_type"]}; request_id={error.Data["anthropic.request_id"]}; requests_sent={client.Counter.Count}");
    });

    // 8. RejectsABadKey (free)
    public static Task RejectsABadKey(LiveRun run) => run.RunAsync("8 RejectsABadKey", async s =>
    {
        using var client = run.CreateClient(Model(run), apiKey: LiveRun.BadKey, configure: o => o.MaxRetries = 2);
        var error = await Assert.ThrowsAsync<LariException>(() => client.Client.GetResponseAsync([User(Prompt)], LiveScenario.Options(1024), s.Token));

        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
        Assert.DoesNotContain(LiveRun.BadKey, error.Message);
        Assert.Equal(1, client.Counter.Count);
        s.Note($"category={error.Category}; request_id={error.Data["anthropic.request_id"]}; requests_sent={client.Counter.Count}");
    });
}
