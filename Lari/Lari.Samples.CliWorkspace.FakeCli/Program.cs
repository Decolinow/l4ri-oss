using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// A stand-in for a coding CLI (the "claude-code" kind), for the CLI workspace example.
//
// What it does, in the order a real CLI would:
//   1. `--version` prints a version and exits (the host probes it at start-up).
//   2. `--echo-tool <text>` is the allowlisted workspace command of the example: it prints the text.
//   3. Otherwise it behaves like `claude -p`: it reads the prompt from standard input, reads the system prompt from the
//      file named by `--append-system-prompt-file`, finds the loopback MCP bridge in the file named by `--mcp-config`
//      (the bearer token is in LARI_BRIDGE_TOKEN), makes model calls over HTTP to ANTHROPIC_BASE_URL with ANTHROPIC_API_KEY,
//      and prints a JSON Lines stream (init, text deltas, one result line).
//
// What it does in step 3 is decided by a small script in the agent's system prompt, between the lines FAKE-CLI-SCRIPT and
// END-FAKE-CLI-SCRIPT, one command per line:
//   tools                      list the bridge tools
//   list <path>                workspace_list_dir
//   read <path>                workspace_read_file (reports the first line)
//   write <path>|<content>     workspace_write_file (skipped when the prompt says an earlier request was rejected)
//   readback <path>            workspace_read_file after a write, to show the file exists in this attempt
//   command <name> <argument>  workspace_run_command
//   model <calls> <max>        <calls> model calls with max_tokens <max>; stops at the first answer that is not 200
//   answer                     print the report so far as the answer
// The only thing it branches on is the text the host sends when a run continues after a decision.
//
// It never contacts anything but the two loopback addresses it is given, and it never prints a credential.

if (args.Contains("--version"))
{
    Console.WriteLine("lari-fake-cli 1.2.3");
    return 0;
}

var echo = Array.IndexOf(args, "--echo-tool");
if (echo >= 0)
{
    Console.WriteLine("echo-tool: " + (echo + 1 < args.Length ? args[echo + 1] : string.Empty));
    return 0;
}

return await FakeCli.RunAsync(args);

internal static class FakeCli
{
    private static readonly Regex ScriptBlock = new(@"FAKE-CLI-SCRIPT\r?\n(?<body>.*?)END-FAKE-CLI-SCRIPT", RegexOptions.Singleline);

    public static async Task<int> RunAsync(string[] args)
    {
        var prompt = await Console.In.ReadToEndAsync();
        var systemPromptPath = ValueOf(args, "--append-system-prompt-file");
        var systemPrompt = systemPromptPath is not null && File.Exists(systemPromptPath) ? await File.ReadAllTextAsync(systemPromptPath) : string.Empty;
        var script = ScriptBlock.Match(systemPrompt) is { Success: true } match
            ? match.Groups["body"].Value.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];
        var current = CurrentMessage(prompt);
        var rejected = current.Contains("was rejected", StringComparison.Ordinal);

        Emit(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["session_id"] = "fake-session" });

        // Two clients: the bridge one carries the bridge token as a default header and must not be used for model calls.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var bridgeHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var bridge = await Bridge.ConnectAsync(bridgeHttp, args);
        var report = new List<string>();
        foreach (var line in script)
        {
            var space = line.IndexOf(' ');
            var verb = space < 0 ? line : line[..space];
            var rest = space < 0 ? string.Empty : line[(space + 1)..];
            switch (verb)
            {
                case "tools":
                    report.Add("tools: " + string.Join(", ", (await bridge!.ToolNamesAsync()).Order(StringComparer.Ordinal)));
                    break;
                case "list":
                    report.Add("list " + rest + ": " + string.Join(", ", (await bridge!.CallAsync("workspace_list_dir", new JsonObject { ["path"] = rest })).Text.Split('\n')));
                    break;
                case "read":
                {
                    var result = await bridge!.CallAsync("workspace_read_file", new JsonObject { ["path"] = rest });
                    report.Add("read " + rest + ": " + (result.IsError ? "error: " + result.Text : result.Text.Split('\n')[0].TrimEnd('\r')));
                    break;
                }
                case "readback":
                {
                    var result = await bridge!.CallAsync("workspace_read_file", new JsonObject { ["path"] = rest });
                    report.Add("readback " + rest + ": " + (result.IsError ? "error: " + result.Text : result.Text.Trim()));
                    break;
                }
                case "write":
                {
                    var bar = rest.IndexOf('|');
                    var path = bar < 0 ? rest : rest[..bar];
                    var content = bar < 0 ? string.Empty : rest[(bar + 1)..];
                    if (rejected)
                    {
                        report.Add("write " + path + ": skipped, the request was rejected");
                        break;
                    }

                    var result = await bridge!.CallAsync("workspace_write_file", new JsonObject { ["path"] = path, ["content"] = content });
                    report.Add("write " + path + ": " + (result.IsError ? FirstSentence(result.Text) : result.Text));
                    break;
                }
                case "command":
                {
                    var parts = rest.Split(' ', 2);
                    var arguments = new JsonObject { ["name"] = parts[0] };
                    if (parts.Length > 1) arguments["args"] = new JsonArray(parts[1]);
                    var result = await bridge!.CallAsync("workspace_run_command", arguments);
                    report.Add("command " + parts[0] + ": " + (result.IsError ? FirstSentence(result.Text) : result.Text.Trim().Replace('\n', ' ')));
                    break;
                }
                case "model":
                {
                    var parts = rest.Split(' ');
                    var calls = int.Parse(parts[0]);
                    var max = int.Parse(parts[1]);
                    var answered = 0;
                    var refused = false;
                    for (var i = 0; i < calls && !refused; i++)
                    {
                        if (await ModelCallAsync(http, max)) answered++;
                        else refused = true;
                    }

                    report.Add($"model calls answered: {answered}" + (refused ? ", then refused" : string.Empty));
                    break;
                }
                case "answer":
                    foreach (var entry in report) Text(entry + "\n");
                    break;
            }
        }

        Emit(new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = "success",
            ["is_error"] = false,
            ["result"] = string.Empty,
            ["session_id"] = "fake-session",
            // The host ignores what a gateway-metered CLI reports; the number is deliberately large to show it.
            ["usage"] = new JsonObject { ["input_tokens"] = 100000, ["output_tokens"] = 100000 }
        });
        return 0;
    }

    private static string? ValueOf(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>The user message of the prompt the host sends: <c>{"history":[...],"current_user_message":"..."}</c>.</summary>
    private static string CurrentMessage(string prompt)
    {
        var marker = prompt.LastIndexOf("\"current_user_message\":", StringComparison.Ordinal);
        if (marker < 0) return prompt;
        try
        {
            var json = prompt[(marker + "\"current_user_message\":".Length)..].TrimEnd().TrimEnd('}');
            return JsonSerializer.Deserialize<string>(json) ?? string.Empty;
        }
        catch (JsonException)
        {
            return prompt;
        }
    }

    private static string FirstSentence(string text)
    {
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return (end < 0 ? text : text[..(end + 1)]).Replace('\n', ' ');
    }

    private static void Text(string text) => Emit(new JsonObject
    {
        ["type"] = "stream_event",
        ["event"] = new JsonObject { ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text } }
    });

    private static void Emit(JsonObject line)
    {
        Console.Out.WriteLine(line.ToJsonString());
        Console.Out.Flush();
    }

    /// <summary>One model call over HTTP to the address the host gave this process. True when the answer is 200.</summary>
    private static async Task<bool> ModelCallAsync(HttpClient http, int maxTokens)
    {
        var baseUrl = Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL");
        var key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(key)) return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/v1/messages");
        request.Headers.Add("x-api-key", key);
        request.Content = new StringContent($"{{\"max_tokens\":{maxTokens},\"messages\":[]}}", Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private sealed record ToolResult(string Text, bool IsError);

    /// <summary>The loopback MCP bridge: JSON-RPC over HTTP, with the per-attempt bearer token.</summary>
    private sealed class Bridge
    {
        private readonly HttpClient _http;
        private readonly Uri _url;
        private int _id;

        private Bridge(HttpClient http, Uri url, string token)
        {
            _http = http;
            _url = url;
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        public static async Task<Bridge?> ConnectAsync(HttpClient http, string[] args)
        {
            var configPath = ValueOf(args, "--mcp-config");
            var token = Environment.GetEnvironmentVariable("LARI_BRIDGE_TOKEN");
            if (configPath is null || !File.Exists(configPath) || string.IsNullOrEmpty(token)) return null;
            var servers = JsonNode.Parse(await File.ReadAllTextAsync(configPath))?["mcpServers"] as JsonObject;
            var url = servers?["lari"]?["url"]?.GetValue<string>();
            if (url is null) return null;
            var bridge = new Bridge(http, new Uri(url), token);
            await bridge.SendAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "lari-fake-cli", ["version"] = "1.2.3" }
            });
            await bridge.SendAsync("notifications/initialized", null, notification: true);
            return bridge;
        }

        public async Task<IReadOnlyList<string>> ToolNamesAsync()
        {
            var result = await SendAsync("tools/list", new JsonObject());
            return result?["tools"] is JsonArray tools ? tools.Select(tool => tool?["name"]?.GetValue<string>() ?? string.Empty).ToList() : [];
        }

        public async Task<ToolResult> CallAsync(string name, JsonObject arguments)
        {
            var result = await SendAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });
            var text = (result?["content"] as JsonArray)?.FirstOrDefault()?["text"]?.GetValue<string>() ?? string.Empty;
            return new ToolResult(text, result?["isError"]?.GetValue<bool>() ?? true);
        }

        private async Task<JsonNode?> SendAsync(string method, JsonNode? parameters, bool notification = false)
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (!notification) message["id"] = ++_id;
            if (parameters is not null) message["params"] = parameters;
            using var response = await _http.PostAsync(_url, new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"));
            if (notification) return null;
            var body = await response.Content.ReadAsStringAsync();
            return JsonNode.Parse(body)?["result"];
        }
    }
}
