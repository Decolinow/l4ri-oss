using System.Text.Json;
using Lari.AI.Runtime.Memory.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// A <c>search_memory</c> or <c>save_memory</c> result in the stored history quotes the memory. Once that memory is deleted the result must
/// not reach the model again (RG-MEM-04).
/// </summary>
public sealed class MemoryToolResultTombstoneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<ChatMessage> Conversation(string tool, object? result)
        =>
        [
            new(ChatRole.User, "What bank do I use?"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", tool, new Dictionary<string, object?> { ["query"] = "bank" })]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", result)]),
            new(ChatRole.Assistant, "You use Example Bank.")
        ];

    private static string SearchResult(params string[] ids)
        => JsonSerializer.Serialize(new
        {
            found = true,
            memories = ids.Select(id => new { memoryId = id, content = $"The user's bank is Example Bank ({id})" })
        });

    private static ValueTask<bool> Recallable(string memoryId, ISet<string> deleted)
        => ValueTask.FromResult(!deleted.Contains(memoryId));

    [Fact]
    public async Task AResultThatQuotesADeletedMemory_IsReplacedByAPlaceholder_AndTheRestOfTheTurnIsKept()
    {
        var messages = Conversation("search_memory", SearchResult("m-1", "m-2"));
        var deleted = new HashSet<string> { "m-2" };

        var replaced = await MemoryToolResultTombstone.ApplyAsync(messages, id => Recallable(id, deleted), Ct);

        Assert.Equal(1, replaced);
        var result = Assert.Single(messages[2].Contents.OfType<FunctionResultContent>());
        Assert.Equal("call-1", result.CallId);
        Assert.Equal(MemoryToolResultTombstone.Placeholder, result.Result);
        Assert.DoesNotContain("Example Bank", result.Result?.ToString());
        Assert.Equal("What bank do I use?", messages[0].Text);
    }

    [Theory]
    [InlineData("agent-b", true)]
    [InlineData(null, true)]
    [InlineData("agent-a", false)]
    public void AResultThatQuotesAPrivateMemory_ReachesItsAgentOnly(string? reader, bool hidden)
    {
        var original = JsonSerializer.Serialize(new
        {
            found = true,
            memories = new[] { new { memoryId = "m-1", content = "Example Bank", agentScope = "agent-a" } }
        });
        var messages = Conversation("search_memory", original);

        var replaced = MemoryToolResultTombstone.HideOtherAgents(messages, reader);

        Assert.Equal(hidden ? 1 : 0, replaced);
        Assert.Equal(
            hidden ? MemoryToolResultTombstone.OtherAgentPlaceholder : original,
            Assert.Single(messages[2].Contents.OfType<FunctionResultContent>()).Result);
    }

    [Fact]
    public async Task AResultWhoseMemoriesAllExist_IsLeftAsItWas()
    {
        var original = SearchResult("m-1");
        var messages = Conversation("search_memory", original);

        var replaced = await MemoryToolResultTombstone.ApplyAsync(messages, id => Recallable(id, new HashSet<string>()), Ct);

        Assert.Equal(0, replaced);
        Assert.Equal(original, Assert.Single(messages[2].Contents.OfType<FunctionResultContent>()).Result);
    }

    [Fact]
    public async Task ASaveMemoryResultAndAJsonElementResult_AreCovered()
    {
        var saved = JsonSerializer.SerializeToElement(new { saved = true, memoryId = "m-9", content = "Secret fact" });
        var messages = Conversation("save_memory", saved);

        var replaced = await MemoryToolResultTombstone.ApplyAsync(messages, id => Recallable(id, new HashSet<string> { "m-9" }), Ct);

        Assert.Equal(1, replaced);
        Assert.Equal(MemoryToolResultTombstone.Placeholder, Assert.Single(messages[2].Contents.OfType<FunctionResultContent>()).Result);
    }

    [Fact]
    public async Task TheResultOfAnotherTool_IsNeverTouched_EvenWhenItHasAMemoryIdField()
    {
        var other = SearchResult("m-1");
        var messages = Conversation("search_knowledge_base", other);

        var replaced = await MemoryToolResultTombstone.ApplyAsync(messages, id => Recallable(id, new HashSet<string> { "m-1" }), Ct);

        Assert.Equal(0, replaced);
        Assert.Equal(other, Assert.Single(messages[2].Contents.OfType<FunctionResultContent>()).Result);
    }

    [Fact]
    public async Task AResultThatIsNotJson_OrNamesNoMemory_IsKept_AndTheLookupIsMadeOncePerMemory()
    {
        var calls = new List<string>();
        var messages = Conversation("search_memory", "No relevant durable memory was found for this user.");
        messages.AddRange(Conversation("search_memory", SearchResult("m-1")));
        messages.AddRange(Conversation("search_memory", SearchResult("m-1")));

        var replaced = await MemoryToolResultTombstone.ApplyAsync(
            messages,
            id =>
            {
                calls.Add(id);
                return ValueTask.FromResult(true);
            },
            Ct);

        Assert.Equal(0, replaced);
        Assert.Equal(["m-1"], calls);
    }
}
