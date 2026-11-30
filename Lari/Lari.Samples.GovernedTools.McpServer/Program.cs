using System.Text.Json;
using System.Text.Json.Nodes;

// A minimal Model Context Protocol server over stdio: one JSON-RPC message per line on standard input, one reply per
// line on standard output. It answers "initialize", "tools/list" and "tools/call" and ignores notifications. It has two
// synthetic tools. Nothing here reads files, the network or the environment.
//
//   dotnet Lari.Samples.GovernedTools.McpServer.dll
var tools = new JsonArray
{
    Tool("get_warehouse_stock", "Returns the synthetic stock level of an item.", "sku"),
    Tool("reserve_stock", "Reserves units of a synthetic item (changes state).", "sku")
};

string? line;
while ((line = Console.In.ReadLine()) is not null)
{
    if (string.IsNullOrWhiteSpace(line))
    {
        continue;
    }

    JsonNode? request;
    try
    {
        request = JsonNode.Parse(line);
    }
    catch (JsonException)
    {
        continue;
    }

    var id = request?["id"];
    var method = request?["method"]?.GetValue<string>();
    if (id is null)
    {
        continue; // a notification such as notifications/initialized
    }

    JsonNode? result = method switch
    {
        "initialize" => new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "lari-sample-warehouse", ["version"] = "1.0.0" }
        },
        "tools/list" => new JsonObject { ["tools"] = tools.DeepClone() },
        "tools/call" => CallTool(request!["params"]),
        _ => null
    };

    var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
    if (result is null)
    {
        reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" };
    }
    else
    {
        reply["result"] = result;
    }

    Console.Out.WriteLine(reply.ToJsonString());
    Console.Out.Flush();
}

static JsonObject Tool(string name, string description, string argument) => new()
{
    ["name"] = name,
    ["description"] = description,
    ["inputSchema"] = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { [argument] = new JsonObject { ["type"] = "string" } },
        ["required"] = new JsonArray(argument)
    }
};

static JsonObject CallTool(JsonNode? parameters)
{
    var name = parameters?["name"]?.GetValue<string>();
    var sku = parameters?["arguments"]?["sku"]?.GetValue<string>() ?? "unknown";
    var text = name switch
    {
        "get_warehouse_stock" => $"Item {sku}: 12 units in stock.",
        "reserve_stock" => $"Item {sku}: 1 unit reserved.",
        _ => $"Unknown tool {name}."
    };
    return new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = name is not ("get_warehouse_stock" or "reserve_stock")
    };
}
