using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class RuntimeContextBudgetTests
{
    [Fact]
    public void RecordInputUsage_WhenTheProviderCountsMore_LowersTheRatioOfThatModelOnly()
    {
        var options = new RuntimeContextOptions { CalibrateFromUsage = true };
        var metadata = new ChatClientMetadata("p", new Uri("https://example.invalid"), "model-alpha");

        // 1,000 estimated at 4 characters per token, 2,000 counted by the provider: the text has 2 characters per token.
        options.RecordInputUsage(metadata, 4, estimatedTokens: 1_000, reportedTokens: 2_000);

        Assert.Equal(2, options.Resolve(metadata).CharactersPerToken);
        Assert.Equal(4, options.Resolve(new ChatClientMetadata("p", new Uri("https://example.invalid"), "other")).CharactersPerToken);
    }

    [Theory]
    [InlineData(true, 1_000, 500)] // the provider counts fewer: the configured ratio stays
    [InlineData(true, 100, 400)] // too small to say anything
    [InlineData(false, 1_000, 2_000)] // not turned on
    public void RecordInputUsage_KeepsTheConfiguredRatio(bool enabled, long estimated, long reported)
    {
        var options = new RuntimeContextOptions { CalibrateFromUsage = enabled };
        var metadata = new ChatClientMetadata("p", new Uri("https://example.invalid"), "model-alpha");

        options.RecordInputUsage(metadata, 4, estimated, reported);

        Assert.Equal(4, options.Resolve(metadata).CharactersPerToken);
    }

    [Fact]
    public void Resolve_UsesTheMostSpecificModelProfile()
    {
        var options = new RuntimeContextOptions
        {
            MaxInputTokens = 12_000,
            ReservedOutputTokens = 2_000,
            DefaultCharactersPerToken = 4,
            ModelProfiles = new Dictionary<string, RuntimeModelContextOptions>
            {
                ["openrouter/model-alpha"] = new()
                {
                    MaxInputTokens = 8_000,
                    ReservedOutputTokens = 1_000,
                    CharactersPerToken = 3
                }
            }
        };

        var budget = options.Resolve(new ChatClientMetadata(
            "openrouter",
            new Uri("https://example.invalid"),
            "model-alpha"));

        Assert.Equal(7_000, budget.InputTokenBudget);
        Assert.Equal(1_000, budget.ReservedOutputTokens);
        Assert.Equal(3, budget.CharactersPerToken);
    }

    [Fact]
    public void Resolve_ReturnsAConfiguredSummarizedProfile()
    {
        var options = new RuntimeContextOptions
        {
            ModelProfiles = new Dictionary<string, RuntimeModelContextOptions>
            {
                ["openrouter/model-alpha"] = new()
                {
                    Strategy = CompactionStrategy.Summarized,
                    SummarizationChatClientName = "summaries",
                    CompactionTriggerRatio = 0.6
                }
            }
        };

        var budget = options.Resolve(new ChatClientMetadata(
            "openrouter",
            new Uri("https://example.invalid"),
            "model-alpha"));

        Assert.Equal(CompactionStrategy.Summarized, budget.Strategy);
        Assert.Equal("summaries", budget.SummarizationChatClientName);
        Assert.Equal(0.6, budget.CompactionTriggerRatio);
    }

    [Fact]
    public void Compact_PreservesLatestExchangeAndBoundsTheSummary()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a helpful assistant."),
            new(ChatRole.User, new string('a', 500)),
            new(ChatRole.Assistant, new string('b', 500)),
            new(ChatRole.User, "The latest request is to identify the decision maker."),
            new(ChatRole.Assistant, "The latest answer is ready.")
        };

        var compacted = ContextBudgetManager.Compact(
            messages,
            maxTokens: 90,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 90);
        Assert.Contains(compacted, message =>
            ContextBudgetManager.MessageText(message).Contains("latest request", StringComparison.Ordinal));
        Assert.Contains(compacted, message =>
            ContextBudgetManager.MessageText(message).Contains("Earlier context was compacted", StringComparison.Ordinal));
    }

    [Fact]
    public void Compact_DoesNotChangeMessagesAlreadyWithinBudget()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "System"),
            new(ChatRole.User, "Short request")
        };

        var compacted = ContextBudgetManager.Compact(messages, 100, 4, 20);

        Assert.Equal(messages.Count, compacted.Count);
        Assert.Equal("Short request", compacted[1].Text);
    }

    [Fact]
    public void Compact_PreservesAnOversizedLatestRequestAsATruncatedMessage()
    {
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, "System"),
                new ChatMessage(ChatRole.User, new string('u', 2_000))
            ],
            maxTokens: 128,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        Assert.Contains(compacted, message => message.Role == ChatRole.User);
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 128);
        Assert.NotEmpty(compacted.Single(message => message.Role == ChatRole.User).Text);
    }

    [Fact]
    public void Compact_PreservesLatestRequestWhenSystemPromptExceedsBudget()
    {
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, new string('s', 2_000)),
                new ChatMessage(ChatRole.User, "Investigate the latest transactions")
            ],
            maxTokens: 128,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        Assert.Contains(compacted, message =>
            message.Role == ChatRole.User
            && message.Text.Contains("Investigate", StringComparison.Ordinal));
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 128);
    }

    [Fact]
    public void SelectForCompaction_KeepsFunctionCallAndToolResultTogether()
    {
        var assistantToolCall = new ChatMessage(ChatRole.Assistant, string.Empty);
        assistantToolCall.Contents.Add(new FunctionCallContent("call-1", "lookup"));
        var toolResult = new ChatMessage(ChatRole.Tool, string.Empty);
        toolResult.Contents.Add(new FunctionResultContent("call-1", new string('r', 200)));
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "System instructions"),
            new(ChatRole.User, new string('o', 500)),
            assistantToolCall,
            toolResult,
            new(ChatRole.User, "Latest request")
        };

        var selection = ContextBudgetManager.SelectForCompaction(messages, 128, 4);

        Assert.DoesNotContain(selection.Kept, message => message.Role == ChatRole.User && message.Text.Contains('o'));
        Assert.Contains(selection.Kept, message => message.Role == ChatRole.Assistant);
        Assert.Contains(selection.Kept, message => message.Role == ChatRole.Tool);
        Assert.DoesNotContain(selection.Dropped, message => message.Role == ChatRole.Assistant);
        Assert.DoesNotContain(selection.Dropped, message => message.Role == ChatRole.Tool);
    }

    [Fact]
    public void SelectForCompaction_KeepsAllToolResultsWithTheAssistantRound()
    {
        var assistantToolCall = new ChatMessage(ChatRole.Assistant, string.Empty);
        assistantToolCall.Contents.Add(new FunctionCallContent("call-1", "lookup-one"));
        assistantToolCall.Contents.Add(new FunctionCallContent("call-2", "lookup-two"));
        var firstToolResult = new ChatMessage(ChatRole.Tool, string.Empty);
        firstToolResult.Contents.Add(new FunctionResultContent("call-1", "first result"));
        var secondToolResult = new ChatMessage(ChatRole.Tool, string.Empty);
        secondToolResult.Contents.Add(new FunctionResultContent("call-2", "second result"));
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "System instructions"),
            new(ChatRole.User, new string('o', 500)),
            assistantToolCall,
            firstToolResult,
            secondToolResult,
            new(ChatRole.User, "Latest request")
        };

        var selection = ContextBudgetManager.SelectForCompaction(messages, 128, 4);

        Assert.Contains(selection.Kept, message => message.Role == ChatRole.Assistant);
        Assert.Equal(2, selection.Kept.Count(message => message.Role == ChatRole.Tool));
        Assert.DoesNotContain(selection.Dropped, message => message.Role == ChatRole.Tool);
    }

    [Fact]
    public void Compact_TrimsInjectedMemoryBeforeTheBaseSystemPrompt()
    {
        var basePrompt = "Core instructions must remain intact.";
        var memory = new ChatMessage(
            ChatRole.System,
            $"{ContextBudgetManager.MemoryContextMarker}\n{new string('m', 2_000)}\n</DURABLE_MEMORY_CONTEXT>");
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, basePrompt),
                memory,
                new ChatMessage(ChatRole.User, "Current request")
            ],
            maxTokens: 128,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        Assert.Contains(compacted, message => message.Role == ChatRole.System && message.Text == basePrompt);
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 128);
    }

    [Fact]
    public void Compact_TruncatingAToolMessage_KeepsItsFunctionResultAndCallId()
    {
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, "System"),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", new string('r', 20_000))])
            ],
            maxTokens: 512,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        var tool = compacted.Single(message => message.Role == ChatRole.Tool);
        var result = Assert.Single(tool.Contents.OfType<FunctionResultContent>());
        Assert.Equal("call-1", result.CallId);
        var text = result.Result?.ToString() ?? string.Empty;
        Assert.True(text.Length < 20_000);
        Assert.EndsWith("[context excerpt truncated]", text, StringComparison.Ordinal);
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 512);
    }

    [Fact]
    public void Compact_ThreeSixteenThousandCharacterToolResultsOnAFourThousandTokenBudget_KeepsTheRoundTruncated()
    {
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, "System"),
                new ChatMessage(ChatRole.User, "Run the three lookups."),
                new ChatMessage(
                    ChatRole.Assistant,
                    [
                        new FunctionCallContent("call-1", "Lookup"),
                        new FunctionCallContent("call-2", "Lookup"),
                        new FunctionCallContent("call-3", "Lookup")
                    ]),
                new ChatMessage(
                    ChatRole.Tool,
                    [
                        new FunctionResultContent("call-1", new string('a', 16_000)),
                        new FunctionResultContent("call-2", new string('b', 16_000)),
                        new FunctionResultContent("call-3", new string('c', 16_000))
                    ])
            ],
            maxTokens: 4_000,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        Assert.Contains(compacted, message => message.Role == ChatRole.User);
        var assistant = compacted.Single(message => message.Role == ChatRole.Assistant);
        Assert.Equal(["call-1", "call-2", "call-3"], assistant.Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToArray());
        var results = compacted.Single(message => message.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().ToList();
        Assert.Equal(["call-1", "call-2", "call-3"], results.Select(result => result.CallId).ToArray());
        Assert.All(results, result => Assert.True((result.Result?.ToString() ?? string.Empty).Length < 16_000));
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 4_000);
    }

    [Fact]
    public void Compact_TruncatingAnAssistantMessage_KeepsItsFunctionCalls()
    {
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, "System"),
                new ChatMessage(
                    ChatRole.Assistant,
                    [
                        new TextContent(new string('t', 20_000)),
                        new FunctionCallContent("call-1", "Lookup", new Dictionary<string, object?> { ["id"] = 7 })
                    ])
            ],
            maxTokens: 512,
            charactersPerToken: 4,
            maxSummaryTokens: 20);

        var assistant = compacted.Single(message => message.Role == ChatRole.Assistant);
        var call = Assert.Single(assistant.Contents.OfType<FunctionCallContent>());
        Assert.Equal("call-1", call.CallId);
        var text = Assert.Single(assistant.Contents.OfType<TextContent>()).Text;
        Assert.True(text.Length < 20_000);
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 512);
    }

    [Fact]
    public void Compact_RunTwice_KeepsExactlyOneSummary()
    {
        const int Budget = 600;
        List<ChatMessage> Overflowing(string label)
            => Enumerable.Range(1, 40)
                .Select(index => new ChatMessage(ChatRole.User, $"{label}-{index}: {new string('x', 200)}"))
                .ToList();

        var first = ContextBudgetManager.Compact(
            [new ChatMessage(ChatRole.System, "System"), .. Overflowing("first-pass")],
            Budget,
            charactersPerToken: 4,
            maxSummaryTokens: 250);
        Assert.Single(first, message => message.Text.StartsWith(ContextBudgetManager.SummaryMarker, StringComparison.Ordinal));

        var second = ContextBudgetManager.Compact(
            [.. first, .. Overflowing("second-pass")],
            Budget,
            charactersPerToken: 4,
            maxSummaryTokens: 250);

        var summary = Assert.Single(second, message => message.Text.StartsWith(ContextBudgetManager.SummaryMarker, StringComparison.Ordinal));
        Assert.Contains("first-pass", summary.Text, StringComparison.Ordinal);
        Assert.Contains("second-pass", summary.Text, StringComparison.Ordinal);
        Assert.Single(second, message => message.Role == ChatRole.System && message.Text == "System");
    }

    [Fact]
    public void Compact_TrimsAnInjectedMemoryBlockSentAsAUserMessage()
    {
        var request = "Summarize my open tasks for this week and list the blockers.";
        var memory = new ChatMessage(
            ChatRole.User,
            $"{ContextBudgetManager.MemoryContextMarker}\n{new string('m', 4_000)}\n</DURABLE_MEMORY_CONTEXT>");
        var compacted = ContextBudgetManager.Compact(
            [
                new ChatMessage(ChatRole.System, "Core instructions must remain intact."),
                memory,
                new ChatMessage(ChatRole.User, request)
            ],
            maxTokens: 256,
            charactersPerToken: 4,
            maxSummaryTokens: 40);

        // The request survives whole, the block is shortened or removed, and its untrusted text never ends up in a
        // system message (a compaction summary is one).
        Assert.Contains(compacted, message => message.Role == ChatRole.User && message.Text == request);
        Assert.Contains(compacted, message => message.Role == ChatRole.System && message.Text == "Core instructions must remain intact.");
        Assert.DoesNotContain(compacted, message => message.Role == ChatRole.System && message.Text.Contains("mmmm", StringComparison.Ordinal));
        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 256);
    }

    [Theory]
    [InlineData(8_000, 2_000)]
    [InlineData(32_000, 3_200)]
    [InlineData(200_000, 16_000)]
    [InlineData(1_000_000, 16_000)]
    public void Resolve_WithoutAReservedOutputSetting_SizesItFromTheWindow(int window, int expectedReserve)
    {
        var budget = new RuntimeContextOptions { MaxInputTokens = window }.Resolve(null);

        Assert.Equal(expectedReserve, budget.ReservedOutputTokens);
        Assert.Equal(window - expectedReserve, budget.InputTokenBudget);
    }

    [Fact]
    public void Resolve_AFixedReservedOutput_StillWinsOverTheAutomaticOne()
    {
        var budget = new RuntimeContextOptions { MaxInputTokens = 200_000, ReservedOutputTokens = 1_000 }.Resolve(null);

        Assert.Equal(1_000, budget.ReservedOutputTokens);
    }
}
