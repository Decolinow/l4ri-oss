using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime.Documents;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Models;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

/// <summary>Model-specific request shaping: reasoning, sampling, tool choice, caching, messages, tier. No network.</summary>
public sealed class BedrockRequestShapingTests
{
    private const string Opus55 = "us.anthropic.claude-opus-5-5";
    private const string Sonnet55 = "us.anthropic.claude-sonnet-5-5";

    [Fact]
    public void Sonnet56CannotTurnThinkingOffNotEvenBetweenTools()
    {
        var profile = BedrockModelRules.For("global.anthropic.claude-sonnet-5-6");

        Assert.Equal(BedrockThinkingOff.Impossible, profile.ThinkingOff);
        Assert.True(profile.ForcedToolChoiceRejected);
        Assert.Equal(512, profile.MinimumCacheableTokens);
    }
    private const string Sonnet46 = "us.anthropic.claude-sonnet-4-6";
    private const string Sonnet45 = "us.anthropic.claude-sonnet-4-5-20250929-v1:0";
    private const string Haiku45 = "us.anthropic.claude-haiku-4-5-20251001-v1:0";

    private static async Task<(ConverseRequest Request, ChatResponse Response)> SendAsync(
        BedrockOptions options, IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null)
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime.Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken _) =>
            {
                captured = request;
                return new ConverseResponse
                {
                    Output = new ConverseOutput { Message = new Message { Role = ConversationRole.Assistant, Content = [new ContentBlock { Text = "ok" }] } },
                    StopReason = new StopReason("end_turn")
                };
            });
        using var chat = new BedrockChatClient(options, runtimeClient: runtime.Object);
        var response = await chat.GetResponseAsync(messages, chatOptions, TestContext.Current.CancellationToken);
        return (captured!, response);
    }

    [Fact]
    public async Task ServiceTier_TheResolvedTierOfTheResponseIsReportedAsANote()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime.Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseResponse
            {
                Output = new ConverseOutput { Message = new Message { Role = ConversationRole.Assistant, Content = [new ContentBlock { Text = "ok" }] } },
                StopReason = new StopReason("end_turn"),
                ServiceTier = new ServiceTier { Type = new ServiceTierType("flex") }
            });
        using var chat = new BedrockChatClient(For(Sonnet46), runtimeClient: runtime.Object);

        var response = await chat.GetResponseAsync(Hello(), null, TestContext.Current.CancellationToken);

        Assert.Equal("flex", Lari.AI.Core.Billing.Domain.PricingServiceTiers.Read(response.AdditionalProperties));
    }

    private static BedrockOptions For(string modelId) => new() { Region = "us-east-1", ModelId = modelId };

    private static ChatMessage[] Hello() => [new ChatMessage(ChatRole.System, "Be brief."), new ChatMessage(ChatRole.User, "Hello")];

    private static ChatOptions Reasoning(ReasoningEffort? effort, ReasoningOutput? output = null, int? maxTokens = null) => new()
    {
        MaxOutputTokens = maxTokens,
        Reasoning = new ReasoningOptions { Effort = effort, Output = output }
    };

    private static Dictionary<string, Document> Additional(ConverseRequest request) => request.AdditionalModelRequestFields.AsDictionary();

    // ---- Model rules ----

    [Theory]
    [InlineData("us.anthropic.claude-sonnet-5-5", "claude", BedrockThinkingStyle.Adaptive)]
    [InlineData("global.anthropic.claude-opus-4-8", "claude", BedrockThinkingStyle.Adaptive)]
    [InlineData("anthropic.claude-opus-4-7", "claude", BedrockThinkingStyle.Adaptive)]
    [InlineData("eu.anthropic.claude-sonnet-4-6", "claude", BedrockThinkingStyle.BudgetOrAdaptive)]
    [InlineData("anthropic.claude-opus-4-6-v1", "claude", BedrockThinkingStyle.BudgetOrAdaptive)]
    [InlineData("anthropic.claude-sonnet-4-5-20250929-v1:0", "claude", BedrockThinkingStyle.Budget)]
    [InlineData("anthropic.claude-sonnet-4-20250514-v1:0", "claude", BedrockThinkingStyle.Budget)]
    [InlineData("anthropic.claude-opus-4-1-20250805-v1:0", "claude", BedrockThinkingStyle.Budget)]
    [InlineData("anthropic.claude-3-7-sonnet-20250219-v1:0", "claude", BedrockThinkingStyle.Budget)]
    [InlineData("arn:aws:bedrock:us-east-1::foundation-model/anthropic.claude-sonnet-5", "claude", BedrockThinkingStyle.Adaptive)]
    [InlineData("amazon.nova-pro-v1:0", "nova", BedrockThinkingStyle.None)]
    [InlineData("meta.llama3-1-70b-instruct-v1:0", "other", BedrockThinkingStyle.None)]
    [InlineData("arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc123", "other", BedrockThinkingStyle.None)]
    public void ModelRules_ReadTheThinkingStyleFromTheIdWithoutItsProfilePrefix(string id, string kind, BedrockThinkingStyle expected)
    {
        var profile = BedrockModelRules.For(id);

        Assert.Equal(kind == "claude", profile.IsClaude);
        Assert.Equal(kind == "nova", profile.IsNova);
        Assert.Equal(expected, profile.ThinkingStyle);
    }

    [Theory]
    [InlineData("anthropic.claude-opus-5-5", 512)]
    [InlineData("anthropic.claude-sonnet-5", 1024)]
    [InlineData("anthropic.claude-opus-4-8", 1024)]
    [InlineData("anthropic.claude-sonnet-4-6", 1024)]
    [InlineData("anthropic.claude-opus-4-7", 4096)]
    [InlineData("anthropic.claude-haiku-4-5-20251001-v1:0", 4096)]
    public void ModelRules_CarryBedrocksOwnCacheMinimums(string id, int minimum)
        => Assert.Equal(minimum, BedrockModelRules.For(id).MinimumCacheableTokens);

    // ---- Reasoning ----

    [Fact]
    public async Task Reasoning_OnAnAdaptiveModel_SendsAdaptiveThinkingAndNativeEffort_NeverABudget()
    {
        var (request, _) = await SendAsync(For(Opus55), Hello(), Reasoning(ReasoningEffort.ExtraHigh, ReasoningOutput.Summary));

        var thinking = Additional(request)["thinking"].AsDictionary();
        Assert.Equal("adaptive", thinking["type"].AsString());
        Assert.Equal("summarized", thinking["display"].AsString());
        Assert.False(thinking.ContainsKey("budget_tokens"));
        Assert.Equal("xhigh", request.OutputConfig.Effort);
    }

    [Fact]
    public async Task Reasoning_ExtraHighOnSonnet46_FallsBackToMaxBecauseThatModelHasNoXhigh()
    {
        var (request, response) = await SendAsync(For(Sonnet46), Hello(), Reasoning(ReasoningEffort.ExtraHigh));

        Assert.Equal("max", request.OutputConfig.Effort);
        Assert.Equal("xhigh->max", response.AdditionalProperties!["lari.bedrock.effort_adjusted"]);
    }

    [Fact]
    public async Task Reasoning_ReasoningOutputNone_AsksForOmittedThinkingText()
    {
        var (request, _) = await SendAsync(For(Sonnet55), Hello(), Reasoning(ReasoningEffort.Low, ReasoningOutput.None));

        Assert.Equal("omitted", Additional(request)["thinking"].AsDictionary()["display"].AsString());
    }

    [Fact]
    public async Task Reasoning_OnABudgetModel_SendsEnabledThinkingAndRaisesMaxTokensAboveTheBudget()
    {
        var (request, response) = await SendAsync(For(Sonnet45), Hello(), Reasoning(ReasoningEffort.High));

        var thinking = Additional(request)["thinking"].AsDictionary();
        Assert.Equal("enabled", thinking["type"].AsString());
        Assert.Equal(16384, thinking["budget_tokens"].AsInt());
        Assert.Equal(16384 + 4096, request.InferenceConfig.MaxTokens);
        Assert.True(response.AdditionalProperties!.ContainsKey("lari.bedrock.max_tokens_raised"));
        Assert.Null(request.OutputConfig);
    }

    [Fact]
    public async Task Reasoning_BudgetAtOrAboveMaxTokens_IsLoweredBelowIt()
    {
        var (request, _) = await SendAsync(For(Sonnet45), Hello(), Reasoning(ReasoningEffort.High, maxTokens: 8000));

        Assert.Equal(7999, Additional(request)["thinking"].AsDictionary()["budget_tokens"].AsInt());
        Assert.Equal(8000, request.InferenceConfig.MaxTokens);
    }

    [Fact]
    public async Task Reasoning_MaxTokensBelowTheMinimumBudget_SkipsThinkingInsteadOfSendingAnInvalidRequest()
    {
        var (request, response) = await SendAsync(For(Sonnet45), Hello(), Reasoning(ReasoningEffort.High, maxTokens: 900));

        Assert.False(request.AdditionalModelRequestFields.IsDictionary() && Additional(request).ContainsKey("thinking"));
        Assert.True(response.AdditionalProperties!.ContainsKey("lari.bedrock.thinking_skipped"));
    }

    [Fact]
    public async Task Reasoning_InterleavedThinkingOnABudgetModel_AddsTheBetaValue()
    {
        var options = For(Sonnet45);
        options.InterleavedThinking = true;

        var (request, _) = await SendAsync(options, Hello(), Reasoning(ReasoningEffort.Medium));

        Assert.Equal([BedrockRequestShaper.InterleavedBeta], Additional(request)["anthropic_beta"].AsList().Select(item => item.AsString()));
    }

    [Fact]
    public async Task Reasoning_OnAModelOfAnotherVendor_SendsNoThinkingField()
    {
        var (request, _) = await SendAsync(For("amazon.nova-pro-v1:0"), Hello(), Reasoning(ReasoningEffort.High));

        Assert.False(request.AdditionalModelRequestFields.IsDictionary());
        Assert.Null(request.OutputConfig);
    }

    [Theory]
    [InlineData(Sonnet46, "disabled")]
    [InlineData("us.anthropic.claude-haiku-5-5", "disabled")]
    [InlineData(Sonnet55, "between_tools")]
    public async Task Reasoning_NoneTurnsThinkingOffInTheWayTheModelAccepts(string model, string type)
    {
        var (request, _) = await SendAsync(For(model), Hello(), Reasoning(ReasoningEffort.None));

        Assert.Equal(type, Additional(request)["thinking"].AsDictionary()["type"].AsString());
    }

    [Fact]
    public async Task Reasoning_NoneOnAModelThatCannotTurnThinkingOff_SendsNothingAndSaysSo()
    {
        var (request, response) = await SendAsync(For(Opus55), Hello(), Reasoning(ReasoningEffort.None));

        Assert.False(request.AdditionalModelRequestFields.IsDictionary());
        Assert.Equal(true, response.AdditionalProperties!["lari.bedrock.thinking_disabled_unsupported"]);
    }

    [Fact]
    public async Task Reasoning_DefaultEffort_IsSentOnlyWhenTheAgentSetsNoReasoningAndTheModelListsIt()
    {
        var options = For(Opus55);
        options.DefaultEffort = "xhigh";
        var (request, _) = await SendAsync(options, Hello());
        Assert.Equal("xhigh", request.OutputConfig.Effort);

        options = For(Sonnet45);
        options.DefaultEffort = "xhigh";
        var (older, _) = await SendAsync(options, Hello());
        Assert.Null(older.OutputConfig);
    }

    [Fact]
    public async Task Reasoning_ForcedStyleForAnOpaqueProfileArn_UsesAdaptiveThinking()
    {
        var options = For("arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc123");
        options.ReasoningStyle = "Adaptive";

        var (request, _) = await SendAsync(options, Hello(), Reasoning(ReasoningEffort.Medium));

        Assert.Equal("adaptive", Additional(request)["thinking"].AsDictionary()["type"].AsString());
        Assert.Equal("medium", request.OutputConfig.Effort);
    }

    // ---- Sampling and tool choice with thinking ----

    [Fact]
    public async Task Sampling_IsDroppedWhileThinkingIsOn_IncludingTopK()
    {
        var chat = Reasoning(ReasoningEffort.Low);
        chat.Temperature = 0.2f;
        chat.TopP = 0.9f;
        chat.TopK = 20;
        chat.MaxOutputTokens = 2000;

        var (request, response) = await SendAsync(For(Sonnet55), Hello(), chat);

        Assert.Null(request.InferenceConfig.Temperature);
        Assert.Null(request.InferenceConfig.TopP);
        Assert.False(Additional(request).ContainsKey("top_k"));
        Assert.Equal(2000, request.InferenceConfig.MaxTokens);
        Assert.True(response.AdditionalProperties!.ContainsKey("lari.bedrock.sampling_dropped"));
    }

    [Fact]
    public async Task Sampling_ClaudeDefaultOnThinkingModel_DropsSamplingWithoutAnyReasoningSetting()
    {
        var (request, _) = await SendAsync(For(Opus55), Hello(), new ChatOptions { Temperature = 0.2f, MaxOutputTokens = 100 });

        Assert.Null(request.InferenceConfig.Temperature);
    }

    [Fact]
    public async Task Sampling_ModelsThatTakeOneOfTemperatureAndTopP_GetOnlyTemperature()
    {
        var (request, response) = await SendAsync(For(Haiku45), Hello(), new ChatOptions { Temperature = 0.3f, TopP = 0.8f });

        Assert.Equal(0.3f, request.InferenceConfig.Temperature);
        Assert.Null(request.InferenceConfig.TopP);
        Assert.True(response.AdditionalProperties!.ContainsKey("lari.bedrock.top_p_dropped"));
    }

    [Fact]
    public async Task ToolChoice_RequiredWithoutAName_IsAnyNotANamelessSpecificTool()
    {
        var chat = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "t")], ToolMode = ChatToolMode.RequireAny };

        var (request, _) = await SendAsync(For("amazon.nova-pro-v1:0"), Hello(), chat);

        Assert.NotNull(request.ToolConfig.ToolChoice.Any);
        Assert.Null(request.ToolConfig.ToolChoice.Tool);
    }

    [Fact]
    public async Task ToolChoice_ForcedWhileThinking_FailsLocallyByDefaultAndFallsBackToAutoWhenAsked()
    {
        var chat = Reasoning(ReasoningEffort.Medium);
        chat.Tools = [AIFunctionFactory.Create(() => "x", "t")];
        chat.ToolMode = ChatToolMode.RequireAny;

        var error = await Assert.ThrowsAsync<LariException>(() => SendAsync(For(Sonnet55), Hello(), chat));
        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);

        var options = For(Sonnet55);
        options.ForcedToolChoicePolicy = "Auto";
        var (request, response) = await SendAsync(options, Hello(), chat);
        Assert.Null(request.ToolConfig.ToolChoice);
        Assert.Equal("required->auto", response.AdditionalProperties!["lari.bedrock.tool_choice_downgraded"]);
    }

    [Theory]
    [InlineData("us.anthropic.claude-opus-5", false)]
    [InlineData("us.anthropic.claude-sonnet-5", false)]
    [InlineData("us.anthropic.claude-haiku-5-5", false)]
    [InlineData(Sonnet55, true)]
    [InlineData(Opus55, true)]
    [InlineData("us.anthropic.claude-fable-5-2", true)]
    [InlineData("us.anthropic.claude-mythos-5-1", true)]
    public async Task ToolChoice_WithoutAnExplicitReasoningRequest_FailsOnlyOnTheModelsThatAlwaysRejectAForcedCall(string model, bool rejected)
    {
        var chat = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "t")], ToolMode = ChatToolMode.RequireAny, MaxOutputTokens = 2000 };

        if (rejected)
        {
            await Assert.ThrowsAsync<LariException>(() => SendAsync(For(model), Hello(), chat));
        }
        else
        {
            var (request, _) = await SendAsync(For(model), Hello(), chat);
            Assert.NotNull(request.ToolConfig.ToolChoice.Any);
        }
    }

    [Fact]
    public async Task Reasoning_RawProtectedDataOfOtherAdaptersIsNotForwardedAsABedrockSignature()
    {
        var assistant = new ChatMessage(ChatRole.Assistant, [
            new TextReasoningContent("a") { ProtectedData = "anthropic-thinking:v1:abc" },
            new TextReasoningContent("b") { ProtectedData = "[{\"type\":\"reasoning.encrypted\"}]" },
            new TextReasoningContent("c") { ProtectedData = "bedrock-raw-signature" },
            new TextContent("answer")]);

        var (request, _) = await SendAsync(For(Sonnet46), [new ChatMessage(ChatRole.User, "hi"), assistant]);

        var reasoning = request.Messages[1].Content.Where(block => block.ReasoningContent is not null).ToList();
        Assert.Equal("bedrock-raw-signature", Assert.Single(reasoning).ReasoningContent.ReasoningText.Signature);
    }

    // ---- Prompt caching ----

    [Fact]
    public async Task Caching_IsOffByDefault()
    {
        var (request, _) = await SendAsync(For(Sonnet46), Hello());

        Assert.DoesNotContain(request.System, block => block.CachePoint is not null);
        Assert.DoesNotContain(request.Messages.SelectMany(m => m.Content), block => block.CachePoint is not null);
    }

    [Fact]
    public async Task Caching_PlacesCheckpointsAfterSystemToolsAndTheLastMessage()
    {
        var options = For(Sonnet46);
        options.PromptCaching = true;
        var chat = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "t")] };

        var (request, _) = await SendAsync(options, Hello(), chat);

        Assert.NotNull(request.System[^1].CachePoint);
        Assert.Null(request.System[^1].CachePoint.Ttl);
        Assert.NotNull(request.ToolConfig.Tools[^1].CachePoint);
        Assert.NotNull(request.Messages[^1].Content[^1].CachePoint);
        var checkpoints = request.System.Count(b => b.CachePoint is not null) + request.ToolConfig.Tools.Count(t => t.CachePoint is not null)
            + request.Messages.SelectMany(m => m.Content).Count(b => b.CachePoint is not null);
        Assert.Equal(3, checkpoints);
    }

    [Fact]
    public async Task Caching_OneHourTtl_IsSentOnlyToModelsThatListIt()
    {
        var options = For(Sonnet46);
        options.PromptCaching = true;
        options.CacheTtl = "1h";
        var (listed, _) = await SendAsync(options, Hello());
        Assert.Equal(CacheTTL.ONE_HOUR, listed.System[^1].CachePoint.Ttl);

        options = For(Sonnet45);
        options.PromptCaching = true;
        options.CacheTtl = "1h";
        var (older, response) = await SendAsync(options, Hello());
        Assert.Null(older.System[^1].CachePoint.Ttl);
        Assert.Equal("1h->5m", response.AdditionalProperties!["lari.bedrock.cache_ttl_downgraded"]);
    }

    [Fact]
    public async Task Caching_ForNova_SkipsToolCheckpointsAndForAModelWithoutCaching_SendsNone()
    {
        var options = For("amazon.nova-pro-v1:0");
        options.PromptCaching = true;
        var chat = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "t")] };
        var (nova, _) = await SendAsync(options, Hello(), chat);
        Assert.NotNull(nova.System[^1].CachePoint);
        Assert.DoesNotContain(nova.ToolConfig.Tools, tool => tool.CachePoint is not null);

        options = For("meta.llama3-1-70b-instruct-v1:0");
        options.PromptCaching = true;
        var (other, response) = await SendAsync(options, Hello());
        Assert.DoesNotContain(other.System, block => block.CachePoint is not null);
        Assert.True(response.AdditionalProperties!.ContainsKey("lari.bedrock.cache_unsupported"));
    }

    [Fact]
    public async Task Caching_ApplicationProfileArn_TrustsTheOperatorSwitch()
    {
        var options = For("arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc123");
        options.PromptCaching = true;

        var (request, _) = await SendAsync(options, Hello());

        Assert.NotNull(request.System[^1].CachePoint);
    }

    [Fact]
    public async Task Caching_ShortPrompt_IsFlaggedBelowTheModelMinimum()
    {
        var options = For(Sonnet46);
        options.PromptCaching = true;

        var (_, response) = await SendAsync(options, Hello());

        Assert.Equal(1024, response.AdditionalProperties!["lari.bedrock.cache_below_minimum"]);
    }

    // ---- Usage ----

    [Fact]
    public void Usage_CacheDetailsSplitTheOneHourWritesForPricing()
    {
        var usage = BedrockChatClient.MapUsage(new global::Amazon.BedrockRuntime.Model.TokenUsage
        {
            InputTokens = 10,
            OutputTokens = 5,
            TotalTokens = 215,
            CacheReadInputTokens = 100,
            CacheWriteInputTokens = 100,
            CacheDetails = [new CacheDetail { InputTokens = 60, Ttl = CacheTTL.ONE_HOUR }, new CacheDetail { InputTokens = 40, Ttl = CacheTTL.FIVE_MINUTES }]
        })!;

        Assert.Equal(100, usage.CachedInputTokenCount);
        Assert.Equal(100, usage.AdditionalCounts![BedrockChatClient.CacheWriteInputTokensCountKey]);
        Assert.Equal(60, usage.AdditionalCounts[BedrockChatClient.CacheWrite1hInputTokensCountKey]);
    }

    // ---- Response ----

    [Fact]
    public async Task Response_ReportsTheModelOfTheRequest_NotTheConfiguredDefault()
    {
        var (_, response) = await SendAsync(For("amazon.titan-text-express-v1"), Hello(), new ChatOptions { ModelId = Sonnet46 });

        Assert.Equal(Sonnet46, response.ModelId);
    }

    [Theory]
    [InlineData("end_turn", "stop")]
    [InlineData("stop_sequence", "stop")]
    [InlineData("max_tokens", "length")]
    [InlineData("model_context_window_exceeded", "length")]
    [InlineData("tool_use", "tool_calls")]
    [InlineData("guardrail_intervened", "content_filter")]
    [InlineData("content_filtered", "content_filter")]
    [InlineData("malformed_tool_use", "malformed_tool_use")]
    [InlineData("malformed_model_output", "malformed_model_output")]
    public void StopReasons_AreMappedAndUnknownOnesPassThrough(string reason, string expected)
        => Assert.Equal(expected, BedrockChatClient.MapStopReason(new StopReason(reason))!.Value.Value);

    // ---- Tier, latency, guardrail, retry, bearer ----

    [Fact]
    public async Task ServiceTierAndLatency_AreSentWhenConfigured()
    {
        var options = For(Sonnet46);
        options.ServiceTier = "priority";
        options.Latency = "optimized";

        var (request, _) = await SendAsync(options, Hello());

        Assert.Equal("priority", request.ServiceTier.Type.Value);
        Assert.Equal("optimized", request.PerformanceConfig.Latency.Value);
    }

    [Fact]
    public void ClientConfig_UsesStandardRetryAndABearerTokenWhenAnApiKeyIsSet()
    {
        var options = For(Sonnet46);
        options.ApiKey = "bedrock-api-key-value";

        var config = BedrockChatClient.BuildClientConfig<AmazonBedrockRuntimeConfig>(options, RegionEndpoint.USEast1);

        Assert.Equal(global::Amazon.Runtime.RequestRetryMode.Standard, config.RetryMode);
        Assert.NotNull(config.AWSTokenProvider);
        Assert.Equal(["httpBearerAuth"], config.AuthSchemePreference);
        Assert.IsType<global::Amazon.Runtime.AnonymousAWSCredentials>(BedrockChatClient.ResolveCredentials(options));
    }

    [Fact]
    public void Validator_RejectsAnApiKeyCombinedWithAccessKeysAndUnknownChoices()
    {
        var options = For(Sonnet46);
        options.ApiKey = "k";
        options.AccessKey = "a";
        options.SecretKey = "s";
        options.CacheTtl = "2h";
        options.ServiceTier = "turbo";
        options.AnthropicBeta = "ok-beta-1, bad beta!";

        var result = new BedrockOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("ApiKey", result.FailureMessage);
        Assert.Contains("CacheTtl", result.FailureMessage);
        Assert.Contains("ServiceTier", result.FailureMessage);
        Assert.Contains("AnthropicBeta", result.FailureMessage);
    }

    [Fact]
    public void Factory_ReadsTheModelSettingsAndRejectsABadOne()
    {
        var factory = new BedrockChatClientFactory();

        using var client = factory.CreateClient("amazon", new Dictionary<string, string>
        {
            ["Region"] = "us-east-1",
            ["ModelId"] = Sonnet46,
            ["AccessKey"] = "key",
            ["SecretKey"] = "secret",
            ["PromptCaching"] = "true",
            ["CacheTtl"] = "1h",
            ["ServiceTier"] = "flex"
        });
        Assert.NotNull(client);

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("amazon", new Dictionary<string, string>
        {
            ["Region"] = "us-east-1",
            ["ModelId"] = Sonnet46,
            ["ServiceTier"] = "turbo"
        }));
    }

    // ---- Messages ----

    [Fact]
    public async Task Messages_ParallelToolResultsAndTheFollowingTextShareOneUserTurnWithResultsFirst()
    {
        var assistant = new ChatMessage(ChatRole.Assistant, [
            new FunctionCallContent("c1", "a", new Dictionary<string, object?> { ["x"] = 1 }),
            new FunctionCallContent("c2", "b", new Dictionary<string, object?>())]);
        var messages = new[]
        {
            new ChatMessage(ChatRole.User, "go"),
            assistant,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "r1")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", "r2")]),
            new ChatMessage(ChatRole.User, "thanks")
        };

        var (request, _) = await SendAsync(For(Sonnet46), messages);

        Assert.Equal(3, request.Messages.Count);
        var last = request.Messages[2];
        Assert.Equal(ConversationRole.User, last.Role);
        Assert.Equal(["c1", "c2"], last.Content.Where(b => b.ToolResult is not null).Select(b => b.ToolResult.ToolUseId));
        Assert.Equal("thanks", last.Content[^1].Text);
        Assert.NotNull(last.Content[0].ToolResult);
    }

    [Fact]
    public void ToolResults_TextStaysTextAndOnlyAnObjectBecomesJson()
    {
        Assert.Equal("42", BedrockRequestShaper.ToResultBlock("42").Text);
        Assert.Equal("[1,2]", BedrockRequestShaper.ToResultBlock(JsonDocument.Parse("[1,2]").RootElement).Text);
        Assert.True(BedrockRequestShaper.ToResultBlock(JsonDocument.Parse("""{"a":1}""").RootElement).Json.IsDictionary());
        Assert.True(BedrockRequestShaper.ToResultBlock(new { value = 3 }).Json.IsDictionary());
        Assert.True(BedrockRequestShaper.ToResultBlock(null).Json.IsDictionary());
    }

    [Fact]
    public async Task Messages_ImagesAndDocumentsAreSentAsBlocksWithValidDocumentNames()
    {
        var png = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var pdf = new DataContent(new byte[] { 4, 5 }, "application/pdf") { Name = "Q3_report (final).pdf" };
        var message = new ChatMessage(ChatRole.User, [new TextContent("Look"), png, pdf]);

        var (request, _) = await SendAsync(For(Sonnet46), [message]);

        var blocks = request.Messages.Single().Content;
        Assert.Equal(ImageFormat.Png, blocks.Single(b => b.Image is not null).Image.Format);
        var document = blocks.Single(b => b.Document is not null).Document;
        Assert.Equal(DocumentFormat.Pdf, document.Format);
        Assert.Equal("Q3 report (final) 1", document.Name);
    }

    [Fact]
    public async Task Messages_AnHttpImageUrlIsRefusedWithAnExplanation()
    {
        var message = new ChatMessage(ChatRole.User, [new UriContent("https://example.com/a.png", "image/png")]);

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => SendAsync(For(Sonnet46), [message]));

        Assert.Contains("s3://", error.Message);
    }

    // ---- Reasoning round trip ----

    [Fact]
    public async Task Reasoning_SignedAndRedactedBlocksReturnInOrderAheadOfTheToolUse_AndUnsignedOnesAreDropped()
    {
        var protectedData = BedrockReasoningEnvelope.Pack("first", "sig-1", null)
            + BedrockReasoningEnvelope.Pack(null, null, [9, 8, 7]);
        var assistant = new ChatMessage(ChatRole.Assistant, [
            new TextContent("Let me check."),
            new TextReasoningContent("first") { ProtectedData = protectedData },
            new TextReasoningContent("from another provider"),
            new FunctionCallContent("c1", "a", new Dictionary<string, object?> { ["x"] = JsonDocument.Parse("""{"k":[1,2]}""").RootElement })]);
        var messages = new[]
        {
            new ChatMessage(ChatRole.User, "go"),
            assistant,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "r")])
        };

        var (request, _) = await SendAsync(For(Sonnet46), messages);

        var content = request.Messages[1].Content;
        Assert.Equal("sig-1", content[0].ReasoningContent.ReasoningText.Signature);
        Assert.Equal([9, 8, 7], content[1].ReasoningContent.RedactedContent.ToArray());
        Assert.Equal("Let me check.", content[2].Text);
        Assert.NotNull(content[3].ToolUse);
        Assert.Equal(4, content.Count);
        var input = content[3].ToolUse.Input.AsDictionary()["x"].AsDictionary()["k"].AsList();
        Assert.Equal(2, input.Count);
    }

    [Fact]
    public void ReasoningEnvelope_ConcatenatedBlocksParseBackInOrder_AndForeignDataIsNotMisread()
    {
        var joined = BedrockReasoningEnvelope.Pack("a;b", "s+/=", null) + BedrockReasoningEnvelope.Pack("c", null, null);

        var blocks = BedrockReasoningEnvelope.Unpack(joined);

        Assert.Equal(2, blocks.Count);
        Assert.Equal("a;b", blocks[0].Text);
        Assert.Equal("s+/=", blocks[0].Signature);
        Assert.Equal("c", blocks[1].Text);
        Assert.Empty(BedrockReasoningEnvelope.Unpack("a-raw-signature"));
        Assert.Empty(BedrockReasoningEnvelope.Unpack(null));
    }
}
