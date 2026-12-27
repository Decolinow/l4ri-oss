using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Transport;
using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests.Chat;

public sealed class OpenRouterChatClientTests
{
    [Fact]
    public async Task ListModelsAsync_UsesConfiguredBaseUrlAndMapsModels()
    {
        Uri? requestUri = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            requestUri = request.RequestUri;
            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "data": [
                    {
                      "id": "openai/gpt-4o-mini",
                      "name": "GPT-4o mini",
                      "description": "A compact model",
                      "context_length": 128000,
                      "pricing": { "prompt": "0.000001", "completion": "0.000002" },
                      "supported_parameters": ["temperature"]
                    }
                  ]
                }
                """));
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions
            {
                ApiKey = "test-key",
                BaseUrl = "https://router.example.test/api/v1"
            },
            httpClient);

        var models = await client.ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal("https://router.example.test/api/v1/models", requestUri?.ToString());
        var model = Assert.Single(models);
        Assert.Equal("openai/gpt-4o-mini", model.Id);
        Assert.Equal(["temperature"], model.SupportedParameters);
    }

    [Fact]
    public async Task GetResponseAsync_UsesChatCompletionsEndpointAndConfiguredModel()
    {
        Uri? requestUri = null;
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestUri = request.RequestUri;
            requestBody = await request.Content!.ReadAsStringAsync(
                TestContext.Current.CancellationToken);

            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "openrouter/free",
                  "choices": [
                    {
                      "index": 0,
                      "message": { "role": "assistant", "content": "OlÃ¡" },
                      "finish_reason": "stop"
                    }
                  ]
                }
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions
            {
                ApiKey = "test-key",
                Model = "openrouter/free"
            },
            httpClient);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            new ChatOptions
            {
                Temperature = 0.4f,
                TopP = 0.9f,
                TopK = 40,
                MaxOutputTokens = 512
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new Uri("https://openrouter.ai/api/v1/chat/completions"),
            requestUri);
        Assert.Equal("OlÃ¡", response.Text);
        using var json = JsonDocument.Parse(requestBody!);
        Assert.Equal(
            "openrouter/free",
            json.RootElement.GetProperty("model").GetString());
        Assert.Equal(0.4, json.RootElement.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(0.9, json.RootElement.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(40, json.RootElement.GetProperty("top_k").GetInt32());
        Assert.Equal(512, json.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task GetResponseAsync_SendsFunctionsAndEnablesAutomaticToolChoice()
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(
                TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "openrouter/free",
                  "choices": [{ "index": 0, "message": { "role": "assistant", "content": "Delegating" }, "finish_reason": "stop" }]
                }
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Delegate this task")],
            new ChatOptions
            {
                Tools =
                [
                    new StaticSchemaFunction(
                        "delegate_to_support_assistant",
                        "Delegate a task to the support assistant.",
                        JsonDocument.Parse("""{"type":"object","properties":{"task":{"type":"string"}},"required":["task"]}""").RootElement)
                ]
            },
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        Assert.Equal("auto", json.RootElement.GetProperty("tool_choice").GetString());
        var function = json.RootElement.GetProperty("tools")[0].GetProperty("function");
        Assert.Equal("delegate_to_support_assistant", function.GetProperty("name").GetString());
        Assert.Equal("task", function.GetProperty("parameters").GetProperty("required")[0].GetString());
    }

    [Theory]
    [InlineData("default", "auto", "")]
    [InlineData("none", "none", "")]
    [InlineData("required-any", "required", "")]
    [InlineData("required-specific", "function", "delegate_to_support_assistant")]
    public async Task GetResponseAsync_MapsToolModeToOpenRouterToolChoice(
        string mode,
        string expectedChoice,
        string requiredFunctionName)
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(
                TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {"id":"response-1","model":"openrouter/free","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Use a tool")],
            new ChatOptions
            {
                Tools = [new StaticSchemaFunction(
                    "delegate_to_support_assistant",
                    "Delegates a task.",
                    JsonDocument.Parse("{\"type\":\"object\"}").RootElement)],
                ToolMode = mode switch
                {
                    "none" => new NoneChatToolMode(),
                    "required-any" => new RequiredChatToolMode(null),
                    "required-specific" => new RequiredChatToolMode(requiredFunctionName),
                    _ => null
                }
            },
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        var choice = json.RootElement.GetProperty("tool_choice");
        if (expectedChoice == "function")
        {
            Assert.Equal("function", choice.GetProperty("type").GetString());
            Assert.Equal(requiredFunctionName, choice.GetProperty("function").GetProperty("name").GetString());
        }
        else
        {
            Assert.Equal(expectedChoice, choice.GetString());
        }
    }

    [Fact]
    public async Task GetResponseAsync_WhenModelDoesNotExist_ReportsModelAndProviderDetail()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            JsonResponse(
                HttpStatusCode.NotFound,
                """
                {
                  "error": {
                    "message": "No endpoints found for the requested model.",
                    "code": 404
                  }
                }
                """)));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions
            {
                ApiKey = "test-key",
                Model = "removed/model"
            },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.InvalidRequest, exception.Category);
        Assert.Contains("removed/model", exception.Message);
        Assert.Contains("No endpoints found", exception.Message);
    }

    [Fact]
    public async Task GetResponseAsync_WhenTheErrorMessageIsHuge_TheExceptionTextIsBounded()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            JsonResponse(
                HttpStatusCode.BadRequest,
                "{\"error\":{\"message\":\"" + new string('x', 200_000) + "\"}}")));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(exception.Message.Length < 2_500, $"Message length was {exception.Message.Length}.");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ParsesMultiChunkSseResponse()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Ol\"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\\u00e1\"}}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var text = string.Concat(
            updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("Olá", text);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenRateLimitedOnce_RetriesAndReturnsTheStream()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Recovered\"}}]}\n\n" +
            "data: [DONE]\n\n";
        var requestCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                var limited = JsonResponse(
                    HttpStatusCode.TooManyRequests,
                    """{"error":{"message":"provider is busy"}}""");
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(limited);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal(2, requestCount);
        Assert.Equal("Recovered", string.Concat(
            updates.SelectMany(update => update.Contents.OfType<TextContent>().Select(text => text.Text))));
    }

    [Fact]
    public async Task GetResponseAsync_WhenRateLimitPersists_RetriesOnlyTwiceThenReportsRateLimit()
    {
        var requestCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref requestCount);
            var limited = JsonResponse(
                HttpStatusCode.TooManyRequests,
                """{"error":{"message":"provider is busy"}}""");
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(limited);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(3, requestCount);
        Assert.Equal(LariErrorCategory.RateLimited, exception.Category);
        Assert.Contains("provider is busy", exception.Message);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_YieldsFirstDeltaBeforeResponseBodyCompletes()
    {
        const string firstChunk =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"first\"}}]}\n\n";
        const string remainingChunks =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\" second\"}}]}\n\n" +
            "data: [DONE]\n\n";
        using var content = new GatedSseContent(firstChunk, remainingChunks);
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        await using var enumerator = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken).GetAsyncEnumerator(
                TestContext.Current.CancellationToken);
        var moveNext = enumerator.MoveNextAsync().AsTask();

        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var completed = await Task.WhenAny(
                moveNext,
                Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
            Assert.Same(moveNext, completed);
            Assert.True(await moveNext);
            var firstUpdate = enumerator.Current;
            Assert.Equal(
                "first",
                string.Concat(firstUpdate.Contents.OfType<TextContent>().Select(t => t.Text)));
        }
        finally
        {
            content.Release();
            try
            {
                await moveNext.WaitAsync(
                    TimeSpan.FromSeconds(2),
                    TestContext.Current.CancellationToken);
            }
            catch
            {
                // Preserve the original assertion if a deliberately gated test stream fails.
            }
        }
    }

    [Fact]
    public async Task GetStreamingResponseAsync_MapsReasoningDeltasToTextReasoningContent()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"Weighing \"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"options.\",\"reasoning_details\":[{\"type\":\"reasoning.text\",\"text\":\"Weighing options.\"}]}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"The answer.\"}}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var reasoningChunks = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).ToList();
        Assert.Equal("Weighing options.", string.Concat(reasoningChunks.Select(r => r.Text)));
        var withDetails = Assert.Single(reasoningChunks, r => r.ProtectedData is not null);
        using var details = JsonDocument.Parse(withDetails.ProtectedData!);
        Assert.Equal("reasoning.text", details.RootElement[0].GetProperty("type").GetString());

        var answerText = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("The answer.", answerText);
    }

    [Fact]
    public async Task GetResponseAsync_WhenReasoningIsRequested_SendsReasoningEffortInRequestBody()
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "openrouter/free",
                  "choices": [{ "index": 0, "message": { "role": "assistant", "content": "Oi" }, "finish_reason": "stop" }]
                }
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium } },
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        var reasoning = json.RootElement.GetProperty("reasoning");
        Assert.Equal("medium", reasoning.GetProperty("effort").GetString());
        Assert.True(reasoning.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task GetResponseAsync_RoundTripsAPriorTextReasoningContentBackInTheRequest()
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "openrouter/free",
                  "choices": [{ "index": 0, "message": { "role": "assistant", "content": "Oi" }, "finish_reason": "stop" }]
                }
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var priorAssistantMessage = new ChatMessage(ChatRole.Assistant, "Earlier answer.");
        priorAssistantMessage.Contents.Add(new TextReasoningContent("Earlier thought.")
        {
            ProtectedData = """[{"type":"reasoning.encrypted","data":"opaque-blob"}]"""
        });

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello"), priorAssistantMessage],
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        var assistantMessage = json.RootElement.GetProperty("messages")[1];
        Assert.Equal("Earlier thought.", assistantMessage.GetProperty("reasoning").GetString());
        Assert.Equal(
            "opaque-blob",
            assistantMessage.GetProperty("reasoning_details")[0].GetProperty("data").GetString());
    }

    [Fact]
    public async Task MaxLengthLimitingStream_ThrowsOnceMaxBytesExceeded()
    {
        var payload = Encoding.UTF8.GetBytes(new string('a', 1_000));
        using var inner = new MemoryStream(payload);
        await using var limited = new MaxLengthLimitingStream(inner, maxBytes: 100);
        var buffer = new byte[64];

        await Assert.ThrowsAsync<LariException>(async () =>
        {
            int read;
            while ((read = await limited.ReadAsync(
                    buffer,
                    TestContext.Current.CancellationToken)) > 0)
            {
            }
        });
    }

    [Fact]
    public async Task MaxLengthLimitingStream_AllowsReadingUpToTheLimit()
    {
        var payload = Encoding.UTF8.GetBytes(new string('a', 50));
        using var inner = new MemoryStream(payload);
        await using var limited = new MaxLengthLimitingStream(inner, maxBytes: 100);
        using var reader = new StreamReader(limited, Encoding.UTF8);

        var content = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);

        Assert.Equal(50, content.Length);
    }

    [Fact]
    public async Task GetResponseAsync_MapsCachedInputTokensIntoUsage()
    {
        // OpenRouter's prompt_tokens_details.cached_tokens
        // must surface on UsageDetails.CachedInputTokenCount so budget/cost pricing
        // does not diverge between billing and analytics.
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "openrouter/free",
                  "choices": [
                    {
                      "index": 0,
                      "message": { "role": "assistant", "content": "Oi" },
                      "finish_reason": "stop"
                    }
                  ],
                  "usage": {
                    "prompt_tokens": 1200,
                    "completion_tokens": 80,
                    "total_tokens": 1280,
                    "prompt_tokens_details": { "cached_tokens": 1000 }
                  }
                }
                """)));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        // prompt_tokens includes cached tokens; InputTokenCount must be the uncached remainder
        // so the cost calculator does not bill the 1000 cached tokens twice.
        Assert.Equal(200, response.Usage?.InputTokenCount);
        Assert.Equal(80, response.Usage?.OutputTokenCount);
        Assert.Equal(1000, response.Usage?.CachedInputTokenCount);
    }

    [Fact]
    public async Task GetResponseAsync_MapsCacheWriteAndReasoningTokensIntoUsage()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "openrouter/free",
                  "choices": [ { "index": 0, "message": { "role": "assistant", "content": "Oi" }, "finish_reason": "stop" } ],
                  "usage": {
                    "prompt_tokens": 1200,
                    "completion_tokens": 80,
                    "total_tokens": 1280,
                    "prompt_tokens_details": { "cached_tokens": 700, "cache_write_tokens": 300 },
                    "completion_tokens_details": { "reasoning_tokens": 30 },
                    "cost": 0.000123456
                  }
                }
                """)));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(200, response.Usage?.InputTokenCount);
        Assert.Equal(700, response.Usage?.CachedInputTokenCount);
        Assert.Equal(300, response.Usage?.AdditionalCounts?["cache_write_input_tokens"]);
        Assert.Equal(80, response.Usage?.OutputTokenCount);
        Assert.Equal(30, response.Usage?.ReasoningTokenCount);
        Assert.Equal(123456, response.Usage?.AdditionalCounts?["reported_cost_usd_nanos"]);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenProviderSendsMidStreamErrorObject_ThrowsTypedError()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Ol\"}}]}\n\n" +
            "data: {\"error\":{\"code\":500,\"message\":\"Upstream provider failed mid-stream\"}}\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ProviderError, exception.Category);
        Assert.Contains("Upstream provider failed mid-stream", exception.Message);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenCancelledMidBody_ThrowsOperationCanceledException()
    {
        const string firstChunk =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"first\"}}]}\n\n";
        using var content = new GatedSseContent(firstChunk, string.Empty);
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await using var enumerator = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        content.Release();
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenBodyEndsWithoutDoneMarker_ThrowsIncompleteStreamError()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Partial\"}}]}\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ProviderError, exception.Category);
        Assert.Contains("[DONE]", exception.Message);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenChunkIsMalformed_ThrowsInsteadOfSkipping()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Ok\"}}]}\n\n" +
            "data: {not-json\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ProviderError, exception.Category);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenStreamCompletesWithFinishReasonAndDone_ReportsStopReason()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal(ChatFinishReason.Stop, updates.Last().FinishReason);
        Assert.Equal("Done", string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text))));
    }

    private static HttpResponseMessage JsonResponse(
        HttpStatusCode statusCode,
        string body) =>
        new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    [Theory]
    [InlineData(400, """{"error":{"code":400,"message":"This endpoint's maximum context length is 131072 tokens. However, you requested about 140000 tokens. Please reduce the length of either one."}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(400, """{"error":{"code":400,"message":"Provider returned error","metadata":{"error_type":"context_length_exceeded"}}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(400, """{"error":{"code":400,"message":"Provider returned error","metadata":{"raw":"{\"error\":{\"code\":\"context_length_exceeded\"}}","provider_name":"OpenAI"}}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(413, """{"error":{"code":413,"message":"Payload too large"}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(400, """{"error":{"code":400,"message":"Token limit exceeded for this key","metadata":{"error_type":"token_limit_exceeded"}}}""", LariErrorCategory.InvalidRequest)]
    [InlineData(400, """{"error":{"code":400,"message":"max_tokens exceeds the token limit of the model","metadata":{"error_type":"max_tokens_exceeded"}}}""", LariErrorCategory.InvalidRequest)]
    [InlineData(429, """{"error":{"code":429,"message":"Rate limit exceeded","metadata":{"error_type":"rate_limit_exceeded"}}}""", LariErrorCategory.RateLimited)]
    public async Task GetStreamingResponseAsync_ClassifiesContextOverflowAnswers(int status, string body, LariErrorCategory expected)
    {
        // Retry-After zero keeps the 429 case from waiting between its attempts.
        var handler = new StubHttpMessageHandler(_ =>
        {
            var response = JsonResponse((HttpStatusCode)status, body);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        });
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://openrouter.test/api/v1/") };
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")], cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(expected, error.Category);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_AMidStreamContextOverflowIsAContextLimitFailure()
    {
        const string sse =
            "data: {\"id\":\"gen-1\",\"model\":\"openrouter/free\",\"error\":{\"code\":400,\"message\":\"Provider returned error\",\"metadata\":{\"error_type\":\"context_length_exceeded\"}},\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":\"error\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") }));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://openrouter.test/api/v1/") };
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            httpClient);

        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")], cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ContextLimitExceeded, error.Category);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responseFactory)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responseFactory(request);
    }

    private sealed class GatedSseContent(string firstChunk, string remainingChunks) : HttpContent
    {
        private readonly byte[] _firstChunk = Encoding.UTF8.GetBytes(firstChunk);
        private readonly byte[] _remainingChunks = Encoding.UTF8.GetBytes(remainingChunks);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_firstChunk);
            await _release.Task;
            await stream.WriteAsync(_remainingChunks);
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new GatedSseStream(_firstChunk, _remainingChunks, _release.Task));

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class GatedSseStream(
        byte[] firstChunk,
        byte[] remainingChunks,
        Task releaseTask) : Stream
    {
        private readonly byte[] _firstChunk = firstChunk;
        private readonly byte[] _remainingChunks = remainingChunks;
        private readonly Task _releaseTask = releaseTask;
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _firstChunk.Length + _remainingChunks.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position == 0)
            {
                var count = Math.Min(buffer.Length, _firstChunk.Length);
                _firstChunk.AsMemory(0, count).CopyTo(buffer);
                _position = count;
                return count;
            }

            await _releaseTask.WaitAsync(cancellationToken);
            if (_position >= _firstChunk.Length + _remainingChunks.Length)
            {
                return 0;
            }

            var remainingPosition = _position - _firstChunk.Length;
            var remainingCount = Math.Min(buffer.Length, _remainingChunks.Length - remainingPosition);
            _remainingChunks.AsMemory(remainingPosition, remainingCount).CopyTo(buffer);
            _position += remainingCount;
            return remainingCount;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StaticSchemaFunction : AIFunction
    {
        private readonly JsonElement _schema;

        public StaticSchemaFunction(string name, string description, JsonElement schema)
        {
            Name = name;
            Description = description;
            _schema = schema;
        }

        public override string Name { get; }

        public override string Description { get; }

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>("ok");
    }
}
