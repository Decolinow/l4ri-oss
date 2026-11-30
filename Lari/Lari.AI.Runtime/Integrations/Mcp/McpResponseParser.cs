using Lari.AI.Core.Integrations.Mcp;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>Maps the <c>result</c> of an MCP answer to the client types. Shared by the remote clients.</summary>
internal static class McpResponseParser
{
    public static IReadOnlyList<McpTool> Tools(JsonNode? result)
    {
        var list = new List<McpTool>();
        if (result?["tools"] is JsonArray tools)
        {
            foreach (var tool in tools)
            {
                if (tool?["name"] is null)
                {
                    continue;
                }

                list.Add(new McpTool(
                    tool["name"]!.ToString(),
                    tool["description"]?.ToString(),
                    tool["inputSchema"]?.DeepClone()));
            }
        }

        return list;
    }

    public static McpToolCallResult ToolCall(JsonNode? result)
    {
        // Only a JSON true counts as an error; anything else (absent, a string, a number) is a success.
        var isError = result?["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        return new McpToolCallResult(result?["content"]?.DeepClone(), isError, result?["structuredContent"]?.DeepClone());
    }

    public static IReadOnlyList<McpResource> Resources(JsonNode? result)
    {
        var list = new List<McpResource>();
        if (result?["resources"] is JsonArray resources)
        {
            foreach (var resource in resources)
            {
                if (resource?["uri"] is null)
                {
                    continue;
                }

                list.Add(new McpResource(
                    resource["uri"]!.ToString(),
                    resource["name"]?.ToString() ?? resource["uri"]!.ToString(),
                    resource["description"]?.ToString(),
                    resource["mimeType"]?.ToString()));
            }
        }

        return list;
    }
}
