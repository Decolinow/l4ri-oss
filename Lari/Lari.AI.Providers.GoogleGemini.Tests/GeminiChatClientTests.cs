// The tests run against in-memory fake handlers that never block, so a cancellation token adds nothing.
#pragma warning disable xUnit1051
using System.Net;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Embeddings;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiChatTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiChatClientTests
{
    private const string Usage = "{\"promptTokenCount\":100,\"cachedContentTokenCount\":40,\"candidatesTokenCount\":20,\"thoughtsTokenCount\":15,\"totalTokenCount\":135}";

    [Fact]
    public async Task SendsTheKeyOnlyAsAHeaderAndShapesTheRequest()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"hi\"}")));
        var client = NewChat(handler);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "Be brief."), User("hello"), new ChatMessage(ChatRole.Assistant, "yo"), User("again")],
            new ChatOptions { Temperature = 0.2f, TopP = 0.9f, TopK = 20, MaxOutputTokens = 64, StopSequences = ["END"], Seed = 7 });

        var request = Request(handler);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(GeneratePath, request.Uri!.AbsolutePath);
        Assert.Equal(GeminiTestSupport.ApiHost, request.Uri.Host);
        Assert.Equal(GeminiTestSupport.ApiKey, request.Header("x-goog-api-key"));
        Assert.Empty(request.Uri.Query);
        Assert.DoesNotContain(GeminiTestSupport.ApiKey, request.Uri.ToString());
        Assert.DoesNotContain(GeminiTestSupport.ApiKey, request.Body);
        var body = Body(handler);
        Assert.Equal("Be brief.", body.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        var contents = body.GetProperty("contents");
        Assert.Equal(["user", "model", "user"], contents.EnumerateArray().Select(c => c.GetProperty("role").GetString()));
        var config = body.GetProperty("generationConfig");
        Assert.Equal(64, config.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal(20, config.GetProperty("topK").GetInt32());
        Assert.Equal("END", config.GetProperty("stopSequences")[0].GetString());
        Assert.Equal(7, config.GetProperty("seed").GetInt32());
        Assert.False(body.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task ParsesTextUsageFinishReasonAndThoughtSummaries()
    {
        var parts = "{\"text\":\"thinking about it\",\"thought\":true},{\"text\":\"Hello\"},{\"text\":\" there\"}";
        var handler = GeminiTestSupport.Script(_ => Json(Answer(parts, usage: Usage)));
        var client = NewChat(handler);

        var response = await client.GetResponseAsync([User("hi")], new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Summary }
        });

        Assert.Equal("Hello there", response.Text);
        Assert.Equal("thinking about it", response.Messages[0].Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal("resp-1", response.ResponseId);
        // The id the caller asked for (the price lookup is exact); the served version is a note.
        Assert.Equal(Model, response.ModelId);
        Assert.Equal(Model + "-001", response.AdditionalProperties!["lari.gemini.model_version"]);
        Assert.True(Lari.AI.Core.Billing.Catalog.PricingCatalog.Embedded.GetModelPricing("google-gemini", response.ModelId!) is { } price && price.PricePer1MInput > 0);
        // Prompt 100 includes 40 cached; output is the candidates plus the 15 thinking tokens.
        Assert.Equal(60, response.Usage!.InputTokenCount);
        Assert.Equal(40, response.Usage.CachedInputTokenCount);
        Assert.Equal(35, response.Usage.OutputTokenCount);
        Assert.Equal(15, response.Usage.ReasoningTokenCount);
        Assert.Equal(135, response.Usage.TotalTokenCount);
        var thinking = Body(handler).GetProperty("generationConfig").GetProperty("thinkingConfig");
        Assert.True(thinking.GetProperty("includeThoughts").GetBoolean());
        Assert.Equal("LOW", thinking.GetProperty("thinkingLevel").GetString());
    }

    [Fact]
    public void ReportsTheProviderForBilling()
    {
        var client = NewChat(GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"x\"}"))));

        var metadata = (ChatClientMetadata)client.GetService(typeof(ChatClientMetadata))!;

        Assert.Equal("google-gemini", metadata.ProviderName);
        Assert.Equal(Model, metadata.DefaultModelId);
    }

    [Fact]
    public async Task ParsesAnSseStreamWithTextThinkingUsageAndFinishReason()
    {
        var handler = GeminiTestSupport.Script(_ => Sse(
            Answer("{\"text\":\"plan\",\"thought\":true}", finish: "FINISH_REASON_UNSPECIFIED"),
            Answer("{\"text\":\"Hel\"}", finish: "FINISH_REASON_UNSPECIFIED"),
            Answer("{\"text\":\"lo\"}", usage: Usage)));
        var client = NewChat(handler);

        var updates = await Collect(client.GetStreamingResponseAsync([User("hi")], new ChatOptions { Reasoning = new ReasoningOptions { Output = ReasoningOutput.Summary } }));

        var request = Request(handler);
        Assert.Equal(StreamPath, request.Uri!.AbsolutePath);
        Assert.Equal("alt=sse", request.Uri.Query.TrimStart('?'));
        Assert.DoesNotContain(GeminiTestSupport.ApiKey, request.Uri.ToString());
        Assert.Equal("Hello", string.Concat(updates.Select(u => u.Text)));
        Assert.Equal("plan", string.Concat(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.Text)));
        Assert.Equal(ChatFinishReason.Stop, updates.Last(u => u.FinishReason is not null).FinishReason);
        var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;
        Assert.Equal(60, usage.InputTokenCount);
        Assert.Equal(35, usage.OutputTokenCount);
        Assert.Equal(Model, updates[0].ModelId);
        // The wire modelVersion is "<model>-001"; every update, usage included, carries the requested id for the exact price lookup.
        Assert.All(updates, u => Assert.Equal(Model, u.ModelId));
    }

    [Fact]
    public async Task AStreamThatEndsWithoutAFinishReasonIsNotedAsTruncated()
    {
        var handler = GeminiTestSupport.Script(_ => Sse(Answer("{\"text\":\"cut o\"}", finish: "FINISH_REASON_UNSPECIFIED")));

        var updates = await Collect(NewChat(handler).GetStreamingResponseAsync([User("x")]));

        Assert.Equal("cut o", string.Concat(updates.Select(u => u.Text)));
        Assert.Contains(updates, u => u.AdditionalProperties?.ContainsKey("lari.gemini.stream_truncated") == true);
    }

    [Fact]
    public async Task ASseErrorEventBecomesAMappedFailure()
    {
        var handler = GeminiTestSupport.Script(_ => Sse(
            Answer("{\"text\":\"partial\"}", finish: "FINISH_REASON_UNSPECIFIED"),
            "{\"error\":{\"code\":503,\"message\":\"The model is overloaded.\",\"status\":\"UNAVAILABLE\"}}"));
        var client = NewChat(handler);

        var failure = await Assert.ThrowsAsync<LariException>(() => Collect(client.GetStreamingResponseAsync([User("hi")])));

        Assert.Equal(LariErrorCategory.ModelUnavailable, failure.Category);
        Assert.True(failure.IsRetryable);
    }

    [Fact]
    public async Task AStreamThatBreaksStillReportsTheUsageItHadReceived_MarkedPartial()
    {
        var handler = GeminiTestSupport.Script(_ => Sse(
            Answer("{\"text\":\"partial\"}", finish: "FINISH_REASON_UNSPECIFIED", usage: Usage),
            "{\"error\":{\"code\":503,\"message\":\"The model is overloaded.\",\"status\":\"UNAVAILABLE\"}}"));
        var updates = new List<ChatResponseUpdate>();

        await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var update in NewChat(handler).GetStreamingResponseAsync([User("hi")], cancellationToken: TestContext.Current.CancellationToken))
            {
                updates.Add(update);
            }
        });

        var reported = Assert.Single(updates, u => u.Contents.OfType<UsageContent>().Any());
        Assert.True(reported.AdditionalProperties!.ContainsKey("lari.usage.partial"));
        Assert.Equal(60, reported.Contents.OfType<UsageContent>().Single().Details.InputTokenCount);
    }

    [Fact]
    public async Task ParallelToolCallsAndThoughtSignaturesRoundTripAcrossTurns()
    {
        var calls = "{\"functionCall\":{\"name\":\"get_weather\",\"args\":{\"city\":\"Paris\"},\"id\":\"srv-1\"},\"thoughtSignature\":\"SIG-A\"},"
            + "{\"functionCall\":{\"name\":\"get_weather\",\"args\":{\"city\":\"Rome\"},\"id\":\"srv-2\"}}";
        var handler = GeminiTestSupport.Script(
            _ => Json(Answer(calls, usage: Usage)),
            _ => Json(Answer("{\"text\":\"Both are sunny.\"}")));
        var client = NewChat(handler);
        var weather = AIFunctionFactory.Create((string city) => "sunny", "get_weather", "Weather of a city.");
        var options = new ChatOptions { Tools = [weather], ToolMode = ChatToolMode.Auto };
        var messages = new List<ChatMessage> { User("Weather in Paris and Rome?") };

        var first = await client.GetResponseAsync(messages, options);

        var requested = first.Messages[0].Contents.OfType<FunctionCallContent>().ToList();
        Assert.Equal(["srv-1", "srv-2"], requested.Select(c => c.CallId));
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        var envelope = first.Messages[0].Contents.OfType<TextReasoningContent>().Single();
        Assert.False(string.IsNullOrEmpty(envelope.ProtectedData));
        Assert.DoesNotContain("SIG-A", envelope.Text);

        // The runtime keeps the assistant message and answers each call in its own tool message.
        messages.AddRange(first.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("srv-1", "sunny")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("srv-2", "rainy")]));
        var second = await client.GetResponseAsync(messages, options);

        Assert.Equal("Both are sunny.", second.Text);
        var first0 = Body(handler);
        var declaration = first0.GetProperty("tools")[0].GetProperty("functionDeclarations")[0];
        Assert.Equal("get_weather", declaration.GetProperty("name").GetString());
        Assert.Equal("object", declaration.GetProperty("parametersJsonSchema").GetProperty("type").GetString());
        var turns = Body(handler, 1).GetProperty("contents").EnumerateArray().ToList();
        Assert.Equal(["user", "model", "user"], turns.Select(t => t.GetProperty("role").GetString()));
        var modelParts = turns[1].GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(2, modelParts.Count);
        Assert.Equal("SIG-A", modelParts[0].GetProperty("thoughtSignature").GetString());
        Assert.False(modelParts[1].TryGetProperty("thoughtSignature", out _));
        Assert.Equal("srv-1", modelParts[0].GetProperty("functionCall").GetProperty("id").GetString());
        var answers = turns[2].GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("functionResponse")).ToList();
        Assert.Equal(2, answers.Count);
        Assert.Equal(["srv-1", "srv-2"], answers.Select(a => a.GetProperty("id").GetString()));
        Assert.Equal("get_weather", answers[0].GetProperty("name").GetString());
        Assert.Equal("sunny", answers[0].GetProperty("response").GetProperty("result").GetString());
    }

    [Fact]
    public async Task SignaturesSurviveTheRuntimeConcatenatingStreamedEnvelopes()
    {
        var handler = GeminiTestSupport.Script(
            _ => Sse(
                Answer("{\"functionCall\":{\"name\":\"get_time\",\"args\":{}},\"thoughtSignature\":\"SIG-STREAM\"}", finish: "STOP")),
            _ => Json(Answer("{\"text\":\"12:00\"}")));
        var client = NewChat(handler);
        var tool = AIFunctionFactory.Create(() => "12:00", "get_time", "Time.");
        var options = new ChatOptions { Tools = [tool] };

        var updates = await Collect(client.GetStreamingResponseAsync([User("time?")], options));
        var call = updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();
        var blobs = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.ProtectedData).ToList();

        // The runtime joins every blob of a streamed answer and rebuilds the assistant message from it.
        var assistant = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("") { ProtectedData = string.Concat(blobs) }, call]);
        await client.GetResponseAsync(
            [User("time?"), assistant, new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "12:00")])], options);

        var parts = Body(handler, 1).GetProperty("contents")[1].GetProperty("parts");
        Assert.Equal("SIG-STREAM", parts[0].GetProperty("thoughtSignature").GetString());
        // The call had a made-up id, so none is sent back.
        Assert.False(parts[0].GetProperty("functionCall").TryGetProperty("id", out _));
    }

    [Theory]
    [InlineData("gemini-3.5-flash-lite", true)]
    [InlineData("gemini-4-carbon", true)]
    [InlineData("gemini-2.5-flash", false)]
    public async Task HistoryWithoutASignatureGetsTheDocumentedValidatorSkipOnlyWhereRequired(string model, bool expected)
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"ok\"}")));
        var client = NewChat(handler, o => o.ChatModel = model);
        var tool = AIFunctionFactory.Create(() => "x", "t", "t");
        ChatMessage[] history =
        [
            User("go"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "t", new Dictionary<string, object?>()), new FunctionCallContent("c2", "t", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "a"), new FunctionResultContent("c2", "b")])
        ];

        await client.GetResponseAsync(history, new ChatOptions { Tools = [tool] });

        var parts = Body(handler).GetProperty("contents")[1].GetProperty("parts");
        Assert.Equal(expected, parts[0].TryGetProperty("thoughtSignature", out var signature));
        if (expected)
        {
            Assert.Equal("skip_thought_signature_validator", signature.GetString());
        }

        Assert.False(parts[1].TryGetProperty("thoughtSignature", out _));
    }

    [Fact]
    public async Task RequiredToolModeAndNoneMapToTheFunctionCallingConfig()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"ok\"}")));
        var client = NewChat(handler);
        var tool = AIFunctionFactory.Create(() => "x", "pick", "Pick.");

        await client.GetResponseAsync([User("a")], new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.RequireSpecific("pick") });
        await client.GetResponseAsync([User("a")], new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.None });

        var any = Body(handler, 0).GetProperty("toolConfig").GetProperty("functionCallingConfig");
        Assert.Equal("ANY", any.GetProperty("mode").GetString());
        Assert.Equal("pick", any.GetProperty("allowedFunctionNames")[0].GetString());
        Assert.Equal("NONE", Body(handler, 1).GetProperty("toolConfig").GetProperty("functionCallingConfig").GetProperty("mode").GetString());
    }

    [Fact]
    public async Task StructuredOutputSendsTheMimeTypeAndTheJsonSchema()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"{\\\"n\\\":1}\"}")));
        var client = NewChat(handler);
        using var schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"n\":{\"type\":\"integer\"}},\"required\":[\"n\"]}");

        var response = await client.GetResponseAsync(
            [User("one")], new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), "num") });

        var config = Body(handler).GetProperty("generationConfig");
        Assert.Equal("application/json", config.GetProperty("responseMimeType").GetString());
        Assert.Equal("integer", config.GetProperty("responseJsonSchema").GetProperty("properties").GetProperty("n").GetProperty("type").GetString());
        Assert.Equal("{\"n\":1}", response.Text);
    }

    [Fact]
    public async Task StructuredOutputDropsTheStringBoundsButKeepsTheRest()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"{}\"}")));
        var client = NewChat(handler);
        using var schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"s\":{\"type\":\"string\",\"minLength\":2,\"maxLength\":9},\"n\":{\"type\":\"integer\",\"minimum\":1}},\"additionalProperties\":false}");

        await client.GetResponseAsync(
            [User("one")], new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), "x") });

        var sent = Body(handler).GetProperty("generationConfig").GetProperty("responseJsonSchema");
        var s = sent.GetProperty("properties").GetProperty("s");
        Assert.False(s.TryGetProperty("minLength", out _));
        Assert.False(s.TryGetProperty("maxLength", out _));
        Assert.Equal(1, sent.GetProperty("properties").GetProperty("n").GetProperty("minimum").GetInt32());
        Assert.False(sent.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public async Task PlainJsonSendsOnlyTheMimeType()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"{}\"}")));

        await NewChat(handler).GetResponseAsync([User("x")], new ChatOptions { ResponseFormat = ChatResponseFormat.Json });

        var config = Body(handler).GetProperty("generationConfig");
        Assert.Equal("application/json", config.GetProperty("responseMimeType").GetString());
        Assert.False(config.TryGetProperty("responseJsonSchema", out _));
    }

    [Theory]
    [InlineData("gemini-3.5-flash-lite", ReasoningEffort.None, "thinkingLevel", "MINIMAL", null)]
    [InlineData("gemini-4-carbon", ReasoningEffort.None, "thinkingLevel", "LOW", "minimal->low")]
    [InlineData("gemini-4-hydrogen", ReasoningEffort.ExtraHigh, "thinkingLevel", "XHIGH", null)]
    [InlineData("gemini-3.8-flash", ReasoningEffort.ExtraHigh, "thinkingLevel", "HIGH", "xhigh->high")]
    [InlineData("gemini-3-pro-preview", ReasoningEffort.Medium, "thinkingLevel", "HIGH", "medium->high")]
    [InlineData("gemini-2.5-flash", ReasoningEffort.Medium, "thinkingBudget", "8192", null)]
    [InlineData("gemini-2.5-flash", ReasoningEffort.None, "thinkingBudget", "0", null)]
    public async Task ThinkingEffortIsMappedPerModelFamilyAndClamped(string model, ReasoningEffort effort, string field, string expected, string? note)
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"ok\"}")));
        var client = NewChat(handler, o => o.ChatModel = model);

        var response = await client.GetResponseAsync([User("x")], new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } });

        var thinking = Body(handler).GetProperty("generationConfig").GetProperty("thinkingConfig");
        Assert.Equal(expected, thinking.GetProperty(field).ValueKind == JsonValueKind.String ? thinking.GetProperty(field).GetString() : thinking.GetProperty(field).GetRawText());
        Assert.False(thinking.TryGetProperty("includeThoughts", out _));
        Assert.Equal(note, response.AdditionalProperties?.GetValueOrDefault("lari.gemini.thinking_adjusted") as string);
    }

    [Fact]
    public async Task NoThinkingConfigIsSentWithoutReasoningSettings()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"ok\"}")));

        await NewChat(handler).GetResponseAsync([User("x")], new ChatOptions { Temperature = 0.1f });

        Assert.False(Body(handler).GetProperty("generationConfig").TryGetProperty("thinkingConfig", out _));
    }

    [Fact]
    public async Task SendsImagesAudioAndPdfsAsInlineData()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"ok\"}")));
        var message = new ChatMessage(ChatRole.User,
        [
            new TextContent("what is this"),
            new DataContent(GeminiTestSupport.Png, "image/png"),
            new DataContent(new byte[] { 1, 2, 3 }, "application/pdf"),
            new DataContent(new byte[] { 4, 5 }, "audio/mp3")
        ]);

        await NewChat(handler).GetResponseAsync([message]);

        var parts = Body(handler).GetProperty("contents")[0].GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(4, parts.Count);
        Assert.Equal("image/png", parts[1].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(GeminiTestSupport.Png), parts[1].GetProperty("inlineData").GetProperty("data").GetString());
        Assert.Equal("application/pdf", parts[2].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal("audio/mp3", parts[3].GetProperty("inlineData").GetProperty("mimeType").GetString());
    }

    [Fact]
    public async Task APromptBlockWithoutCandidatesIsAContentFilterFinish()
    {
        var handler = GeminiTestSupport.Script(_ => Json("{\"promptFeedback\":{\"blockReason\":\"PROHIBITED_CONTENT\"},\"usageMetadata\":{\"promptTokenCount\":5,\"totalTokenCount\":5}}"));

        var response = await NewChat(handler).GetResponseAsync([User("x")]);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        Assert.Equal("PROHIBITED_CONTENT", response.AdditionalProperties!["lari.gemini.block_reason"]);
        Assert.Empty(response.Text);
    }

    [Theory]
    [InlineData("SAFETY")]
    [InlineData("RECITATION")]
    [InlineData("BLOCKLIST")]
    [InlineData("SPII")]
    [InlineData("PROHIBITED_CONTENT")]
    public async Task SafetyFinishReasonsAreContentFilter(string reason)
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"cut\"}", finish: reason)));

        var response = await NewChat(handler).GetResponseAsync([User("x")]);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
    }

    [Theory]
    [InlineData("MAX_TOKENS", "length")]
    [InlineData("MALFORMED_FUNCTION_CALL", "malformed_function_call")]
    [InlineData("MISSING_THOUGHT_SIGNATURE", "missing_thought_signature")]
    public async Task OtherFinishReasonsKeepTheirMeaningAndNeverBecomeToolCalls(string reason, string expected)
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"x\"}", finish: reason)));

        var response = await NewChat(handler).GetResponseAsync([User("x")]);

        Assert.Equal(expected, response.FinishReason!.Value.Value.ToLowerInvariant());
        Assert.NotEqual(ChatFinishReason.ToolCalls, response.FinishReason);
    }

    [Fact]
    public async Task AnHttpSafetyRefusalIsAnInvalidRequestWithTheSafetyCode()
    {
        var handler = GeminiTestSupport.Script(GeminiTestSupport.Respond(HttpStatusCode.BadRequest, "error-400-safety.json"));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.Equal(LariErrorCategory.InvalidRequest, failure.Category);
        Assert.Equal("safety_blocked", failure.Data[GeminiChatErrors.CodeKey]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, LariErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, LariErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, LariErrorCategory.ModelUnavailable)]
    [InlineData(HttpStatusCode.BadRequest, LariErrorCategory.InvalidRequest)]
    public async Task HttpFailuresMapToTheFrameworkCategories(HttpStatusCode status, LariErrorCategory expected)
    {
        var handler = GeminiTestSupport.Script(_ => Json("{\"error\":{\"code\":1,\"message\":\"bad thing\",\"status\":\"X\"}}", status));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.Equal(expected, failure.Category);
    }

    [Fact]
    public async Task AnUnknownModelIsNamedAndNotRetryable()
    {
        var handler = GeminiTestSupport.Script(_ => Json(
            "{\"error\":{\"code\":404,\"message\":\"models/gemini-does-not-exist is not found for API version v1beta.\",\"status\":\"NOT_FOUND\"}}",
            HttpStatusCode.NotFound));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.Contains("gemini-does-not-exist", failure.Message, StringComparison.Ordinal);
        Assert.False(failure.IsRetryable);
    }

    [Fact]
    public async Task AContextOverflowIsAContextLimitFailure()
    {
        var handler = GeminiTestSupport.Script(_ => Json(
            "{\"error\":{\"code\":400,\"message\":\"The input token count exceeds the maximum number of tokens allowed 1048576.\",\"status\":\"INVALID_ARGUMENT\"}}",
            HttpStatusCode.BadRequest));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.Equal(LariErrorCategory.ContextLimitExceeded, failure.Category);
    }

    [Fact]
    public async Task AnOversizedContextAnsweredAsAServerErrorIsAContextLimitFailure()
    {
        var handler = GeminiTestSupport.Script(_ => Json(
            "{\"error\":{\"code\":500,\"message\":\"Your input context is too long.\",\"status\":\"INTERNAL\"}}",
            HttpStatusCode.InternalServerError));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.Equal(LariErrorCategory.ContextLimitExceeded, failure.Category);
    }

    [Fact]
    public async Task A429IsRetriedAfterTheRetryAfterHeaderAndThenSucceeds()
    {
        var handler = GeminiTestSupport.Script(
            _ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero),
            _ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable),
            _ => Json(Answer("{\"text\":\"finally\"}")));

        var response = await NewChat(handler, o => o.MaxRetries = 2).GetResponseAsync([User("x")]);

        Assert.Equal("finally", response.Text);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ARetryAfterAboveTheCeilingIsNotSleptAndIsReportedOnTheError()
    {
        var handler = GeminiTestSupport.Script(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(120)));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler, o => o.MaxRetryAfterSeconds = 60).GetResponseAsync([User("x")]));

        Assert.Equal(LariErrorCategory.RateLimited, failure.Category);
        Assert.Equal(TimeSpan.FromSeconds(120), failure.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AStreamIsRetriedOnlyBeforeItsFirstByte()
    {
        var handler = GeminiTestSupport.Script(
            _ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero),
            _ => Sse(Answer("{\"text\":\"streamed\"}")));

        var updates = await Collect(NewChat(handler).GetStreamingResponseAsync([User("x")]));

        Assert.Equal("streamed", string.Concat(updates.Select(u => u.Text)));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AnErrorMessageThatEchoesTheKeyIsRedacted()
    {
        var handler = GeminiTestSupport.Script(_ => Json(
            $"{{\"error\":{{\"code\":400,\"message\":\"API key {GeminiTestSupport.ApiKey} is not valid\",\"status\":\"INVALID_ARGUMENT\"}}}}",
            HttpStatusCode.BadRequest));

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.DoesNotContain(GeminiTestSupport.ApiKey, failure.Message);
        Assert.DoesNotContain(GeminiTestSupport.ApiKey[..8], failure.Message);
        Assert.Equal(LariErrorCategory.Unauthorized, failure.Category);
    }

    [Fact]
    public async Task CancellationIsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        var handler = GeminiTestSupport.Script(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewChat(handler).GetResponseAsync([User("x")], cancellationToken: cts.Token));
    }

    [Fact]
    public async Task ARedirectIsRefusedAndNotFollowed()
    {
        var handler = GeminiTestSupport.Script(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });

        var failure = await Assert.ThrowsAsync<LariException>(() => NewChat(handler).GetResponseAsync([User("x")]));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
        Assert.Equal("redirect_refused", failure.Data[GeminiChatErrors.CodeKey]);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnknownFieldsAndMissingPartsAreTolerated()
    {
        var handler = GeminiTestSupport.Script(_ => Json(
            "{\"candidates\":[{\"content\":{\"parts\":[{\"executableCode\":{\"code\":\"1\"}},{\"text\":\"ok\",\"newFlag\":true}]},\"groundingMetadata\":{\"a\":1}}],\"brandNew\":[1,2]}"));

        var response = await NewChat(handler).GetResponseAsync([User("x")]);

        Assert.Equal("ok", response.Text);
        Assert.Null(response.FinishReason);
        Assert.Null(response.Usage);
    }

    [Fact]
    public async Task AModelIdOptionOverridesTheDefaultAndABadOneIsRefusedBeforeARequest()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Answer("{\"text\":\"ok\"}")));
        var client = NewChat(handler);

        await client.GetResponseAsync([User("x")], new ChatOptions { ModelId = "models/gemini-3.8-flash" });
        var failure = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync([User("x")], new ChatOptions { ModelId = "a/b?key=1" }));

        Assert.Equal("/v1beta/models/gemini-3.8-flash:generateContent", Request(handler).Uri!.AbsolutePath);
        Assert.Equal(LariErrorCategory.InvalidRequest, failure.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void TheHostPolicyRefusesABaseUrlOffTheAllowedHosts()
    {
        var factory = new GeminiChatClientFactory(new TestHttpClientFactory());
        var config = new Dictionary<string, string> { ["ApiKey"] = GeminiTestSupport.ApiKey, ["BaseUrl"] = "https://evil.example.com" };

        Assert.Throws<ArgumentException>(() => factory.CreateClient("google-gemini", config));
        Assert.Throws<ArgumentException>(() => new GeminiEmbeddingGeneratorFactory(new TestHttpClientFactory()).CreateGenerator("google-gemini", config));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("google-gemini", new Dictionary<string, string> { ["ApiKey"] = "k", ["BaseUrl"] = "http://generativelanguage.googleapis.com" }));
        Assert.NotNull(factory.CreateClient("google-gemini", new Dictionary<string, string> { ["ApiKey"] = "k" }));
    }

    internal sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.OK)));
    }
}
