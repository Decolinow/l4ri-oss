using System.Text.Json.Nodes;
using Lari.AI.Runtime.Integrations.Mcp;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

public sealed class McpPagedListTests
{
    private static JsonNode Page(int first, int count, string? next)
    {
        var tools = new JsonArray();
        for (var index = first; index < first + count; index++)
        {
            tools.Add(new JsonObject { ["name"] = $"tool-{index}", ["inputSchema"] = new JsonObject() });
        }

        var page = new JsonObject { ["tools"] = tools };
        if (next is not null) page["nextCursor"] = next;
        return page;
    }

    [Fact]
    public async Task FollowsNextCursorUntilTheServerStopsAndSendsTheCursorBack()
    {
        var cursors = new List<string?>();
        var tools = await McpPagedList.ReadAllAsync(
            request =>
            {
                var cursor = request["cursor"]?.GetValue<string>();
                cursors.Add(cursor);
                return Task.FromResult<JsonNode?>(cursor switch
                {
                    null => Page(0, 2, "p2"),
                    "p2" => Page(2, 2, "p3"),
                    _ => Page(4, 1, null),
                });
            },
            McpResponseParser.Tools,
            100,
            _ => Assert.Fail("The bound must not be reached."));

        Assert.Equal(5, tools.Count);
        Assert.Equal("tool-4", tools[4].Name);
        Assert.Equal([null, "p2", "p3"], cursors);
    }

    [Fact]
    public async Task StopsAtTheBoundAndSaysSo()
    {
        var reached = 0;
        var n = 0;
        var tools = await McpPagedList.ReadAllAsync(
            _ => Task.FromResult<JsonNode?>(Page(n * 1, 1, "c" + n++)),
            McpResponseParser.Tools,
            3,
            pages => reached = pages);

        Assert.Equal(3, tools.Count);
        Assert.Equal(3, reached);
    }

    [Fact]
    public async Task AServerThatRepeatsACursorDoesNotLoopForever()
    {
        var calls = 0;
        var tools = await McpPagedList.ReadAllAsync(
            _ =>
            {
                calls++;
                return Task.FromResult<JsonNode?>(Page(calls, 1, "same"));
            },
            McpResponseParser.Tools,
            100,
            null);

        Assert.Equal(2, calls);
        Assert.Equal(2, tools.Count);
    }
}
