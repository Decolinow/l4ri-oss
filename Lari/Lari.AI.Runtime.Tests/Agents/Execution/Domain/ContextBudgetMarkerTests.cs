using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A message is treated as a compaction summary or a recalled-memory block by its kind tag, or by the exact shape the runtime
/// writes; a tool result or a person's text that only starts with the same words is neither.
/// </summary>
public sealed class ContextBudgetMarkerTests
{
    private static ChatMessage ToolResult(string text)
        => new(ChatRole.Tool, [new FunctionResultContent("call-1", text)]);

    [Fact]
    public void IsSummary_ForAToolResultThatStartsWithTheMarker_IsFalse()
        => Assert.False(ContextBudgetManager.IsSummary(ToolResult($"{ContextBudgetManager.SummaryMarker} the file says so")));

    [Fact]
    public void IsSummary_ForAUserFunctionResultThatStartsWithTheMarker_IsFalse()
        => Assert.False(ContextBudgetManager.IsSummary(
            new ChatMessage(ChatRole.User, [new FunctionResultContent("call-1", ContextBudgetManager.SummaryMarker + " x")])));

    [Fact]
    public void IsSummary_ForTheMarkerGluedToAWord_IsFalse()
        => Assert.False(ContextBudgetManager.IsSummary(new ChatMessage(ChatRole.User, ContextBudgetManager.SummaryMarker + "ly")));

    [Fact]
    public void IsSummary_ForTheTextTheRuntimeWrites_StaysTrueWithoutTheTag()
        => Assert.True(ContextBudgetManager.IsSummary(
            new ChatMessage(ChatRole.User, ContextBudgetManager.FormatCompactionSummary("body", 4, 100))));

    [Fact]
    public void IsMemoryBlock_ForAToolResultThatStartsWithTheMarker_IsFalse()
        => Assert.False(ContextBudgetManager.IsMemoryBlock(
            ToolResult($"{ContextBudgetManager.MemoryContextMarker}\nx\n</DURABLE_MEMORY_CONTEXT>")));

    [Fact]
    public void IsMemoryBlock_ForAPersonsTextThatOnlyStartsWithTheTag_IsFalse()
        => Assert.False(ContextBudgetManager.IsMemoryBlock(
            new ChatMessage(ChatRole.User, $"{ContextBudgetManager.MemoryContextMarker} is a tag I want you to explain")));

    [Fact]
    public void IsMemoryBlock_ForABlockWithItsClosingTag_IsTrue()
        => Assert.True(ContextBudgetManager.IsMemoryBlock(
            new ChatMessage(ChatRole.User, $"{ContextBudgetManager.MemoryContextMarker}\n<MEMORIES>\n</MEMORIES>\n</DURABLE_MEMORY_CONTEXT>")));

    [Fact]
    public void IsMemoryBlock_ForAMessageTaggedAsRecalledMemory_IsTrue()
        => Assert.True(ContextBudgetManager.IsMemoryBlock(
            new ChatMessage(ChatRole.User, "anything")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.message_kind"] = "recalled_memory" },
            }));
}
