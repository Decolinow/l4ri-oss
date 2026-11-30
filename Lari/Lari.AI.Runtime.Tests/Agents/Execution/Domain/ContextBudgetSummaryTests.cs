using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A compaction summary is a user message tagged with <see cref="ChatMessageKinds.CompactionSummary"/>, never a system
/// message: the system text is part of the cached request prefix and must be identical before and after a compaction, and a
/// summary of untrusted history must not be promoted to the system role.
/// </summary>
public sealed class ContextBudgetSummaryTests
{
    private static List<ChatMessage> Overflowing(string label, int count = 40)
        => Enumerable.Range(1, count)
            .Select(index => new ChatMessage(ChatRole.User, $"{label}-{index}: {new string('x', 200)}"))
            .ToList();

    [Fact]
    public void Compact_Summary_IsAUserMessageWithTheKindAndTheSystemTextIsUntouched()
    {
        var compacted = ContextBudgetManager.Compact(
            [new ChatMessage(ChatRole.System, "System prompt"), .. Overflowing("turn")],
            maxTokens: 600,
            charactersPerToken: 4,
            maxSummaryTokens: 250);

        var summary = Assert.Single(compacted, ContextBudgetManager.IsSummary);
        Assert.Equal(ChatRole.User, summary.Role);
        Assert.Equal(ChatMessageKinds.CompactionSummary, summary.AdditionalProperties![ChatMessageKinds.MetadataKey]);
        Assert.StartsWith(ContextBudgetManager.SummaryMarker, summary.Text, StringComparison.Ordinal);
        var system = Assert.Single(compacted, message => message.Role == ChatRole.System);
        Assert.Equal("System prompt", system.Text);
        // It sits right after the system messages, before the kept history.
        Assert.Same(summary, compacted[1]);
    }

    [Fact]
    public void Compact_EarlierSummary_IsFoldedIntoTheNewOneAndKeepsItsKind()
    {
        var first = ContextBudgetManager.Compact(
            [new ChatMessage(ChatRole.System, "System"), .. Overflowing("first-pass")],
            600,
            charactersPerToken: 4,
            maxSummaryTokens: 250);
        var second = ContextBudgetManager.Compact(
            [.. first, .. Overflowing("second-pass")],
            600,
            charactersPerToken: 4,
            maxSummaryTokens: 250);

        var summary = Assert.Single(second, ContextBudgetManager.IsSummary);
        Assert.Equal(ChatRole.User, summary.Role);
        Assert.Contains("first-pass", summary.Text, StringComparison.Ordinal);
        Assert.Contains("second-pass", summary.Text, StringComparison.Ordinal);
        Assert.Single(second, message => message.Role == ChatRole.System);
    }

    [Fact]
    public void Compact_SummaryIsTrimmedBeforeTheSystemPrompt_AndTheKindSurvivesTheTrim()
    {
        var latest = new ChatMessage(ChatRole.User, "latest request " + new string('q', 800));
        var compacted = ContextBudgetManager.Compact(
            [new ChatMessage(ChatRole.System, "System prompt " + new string('s', 600)), .. Overflowing("old", 12), latest],
            maxTokens: 400,
            charactersPerToken: 4,
            maxSummaryTokens: 300);

        Assert.True(ContextBudgetManager.EstimateTokens(compacted, 4) <= 400);
        Assert.Contains(compacted, message => message.Role != ChatRole.System && message.Text.StartsWith("latest request", StringComparison.Ordinal));
        var system = Assert.Single(compacted, message => message.Role == ChatRole.System);
        var summary = compacted.SingleOrDefault(ContextBudgetManager.IsSummary);
        if (summary is not null)
        {
            // While a summary is still present the system prompt has not been cut.
            Assert.Equal("System prompt " + new string('s', 600), system.Text);
            Assert.Equal(ChatMessageKinds.CompactionSummary, summary.AdditionalProperties![ChatMessageKinds.MetadataKey]);
        }
    }

    [Fact]
    public void Compact_RecalledMemoryBlockThatDoesNotFit_IsDiscardedNotSummarised()
    {
        var memory = new ChatMessage(ChatRole.User, $"{ContextBudgetManager.MemoryContextMarker}\n{new string('m', 600)}");
        var compacted = ContextBudgetManager.Compact(
            [new ChatMessage(ChatRole.System, "System"), memory, .. Overflowing("turn")],
            maxTokens: 500,
            charactersPerToken: 4,
            maxSummaryTokens: 250);

        Assert.DoesNotContain(compacted, message => message.Text.Contains("mmmmmmmm", StringComparison.Ordinal));
        var summary = Assert.Single(compacted, ContextBudgetManager.IsSummary);
        Assert.DoesNotContain(ContextBudgetManager.MemoryContextMarker, summary.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ThinkingReplay_Reset_ClearsSignedPayloadsAndKeepsTheReadableText()
    {
        var shared = new TextReasoningContent("plan") { ProtectedData = "sig" };
        var assistant = new ChatMessage(ChatRole.Assistant, [shared, new FunctionCallContent("c1", "Lookup")]);
        var other = new ChatMessage(ChatRole.Assistant, "plain answer");

        var cleared = ThinkingReplay.Reset([assistant, other]);

        Assert.Equal(1, cleared);
        var reasoning = Assert.Single(assistant.Contents.OfType<TextReasoningContent>());
        Assert.Equal("plan", reasoning.Text);
        Assert.Null(reasoning.ProtectedData);
        Assert.Single(assistant.Contents.OfType<FunctionCallContent>());
        // The instance a stored record may hold is not changed.
        Assert.Equal("sig", shared.ProtectedData);
        Assert.Equal(0, ThinkingReplay.Reset([assistant, other]));
    }
}
