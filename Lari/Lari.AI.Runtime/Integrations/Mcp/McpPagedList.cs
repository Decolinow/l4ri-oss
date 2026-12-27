using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// Reads every page of an MCP list request (<c>tools/list</c>, <c>resources/list</c>): while the server answers with a
/// <c>nextCursor</c> the next page is requested, so tools and resources after the first page are not lost.
/// </summary>
internal static class McpPagedList
{
    /// <summary>The default most pages one list request reads; it only stops a server that never ends its cursor chain.</summary>
    public const int DefaultMaxPages = 100;

    /// <summary>
    /// Reads the pages and returns the items of all of them. <paramref name="onBoundReached"/> is called with the page count when
    /// the server still had a next page after <paramref name="maxPages"/> pages.
    /// </summary>
    public static async Task<IReadOnlyList<T>> ReadAllAsync<T>(
        Func<JsonObject, Task<JsonNode?>> send,
        Func<JsonNode?, IReadOnlyList<T>> parse,
        int maxPages,
        Action<int>? onBoundReached)
    {
        var items = new List<T>();
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var limit = maxPages > 0 ? maxPages : DefaultMaxPages;
        for (var page = 1; ; page++)
        {
            var request = new JsonObject();
            if (cursor is not null)
            {
                request["cursor"] = cursor;
            }

            var result = await send(request).ConfigureAwait(false);
            items.AddRange(parse(result));
            var next = (result?["nextCursor"] as JsonValue)?.TryGetValue<string>(out var value) == true ? value : null;
            if (string.IsNullOrEmpty(next) || !seen.Add(next))
            {
                return items;
            }

            if (page >= limit)
            {
                onBoundReached?.Invoke(page);
                return items;
            }

            cursor = next;
        }
    }
}
