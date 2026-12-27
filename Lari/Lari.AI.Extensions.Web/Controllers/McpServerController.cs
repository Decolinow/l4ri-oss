using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.Protocols;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// A Model Context Protocol server over Streamable HTTP, answering with plain JSON. It serves revision <c>2026-07-28</c> (stateless,
/// per-request metadata) and the <c>initialize</c> revisions <c>2025-03-26</c> to <c>2025-11-25</c>. Each agent the caller may run is one
/// tool; <c>get_run</c> reads a run started earlier. Off unless <c>Lari:AgentProtocols:Mcp:Enabled</c> is true.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/mcp")]
public sealed class McpServerController : AgentProtocolController
{
    private const string ModernVersion = "2026-07-28";
    private const string LatestLegacyVersion = "2025-11-25";
    private const string VersionMetaKey = "io.modelcontextprotocol/protocolVersion";
    private const string CapabilitiesMetaKey = "io.modelcontextprotocol/clientCapabilities";
    private const string ServerInfoMetaKey = "io.modelcontextprotocol/serverInfo";
    private const string RunTool = "get_run";
    private const int HeaderMismatch = -32020;
    private const int UnsupportedVersion = -32022;
    private static readonly string[] LegacyVersions = [LatestLegacyVersion, "2025-06-18", "2025-03-26"];

    /// <summary>Creates the controller; the lock service, drain tracker and guardrail evaluator are optional.</summary>
    public McpServerController(
        IAgentRunOrchestrator orchestrator,
        IAgentRegistry agentRegistry,
        IRunStore runStore,
        IRunEventBus runEventBus,
        IAgentRunEventStore eventStore,
        IAgentRuntime agentRuntime,
        IRunCancellationStore cancellationStore,
        IConfiguration configuration,
        ILogger<McpServerController> logger,
        IDistributedLockService? locks = null,
        RunDrainTracker? drain = null,
        IGuardrailEvaluator? guardrails = null)
        : base(orchestrator, agentRegistry, runStore, runEventBus, eventStore, agentRuntime, cancellationStore, configuration, logger, locks, drain, guardrails)
    {
    }

    /// <summary>
    /// <c>POST api/lari/mcp</c>: one JSON-RPC message. 404 when the endpoint is off; 403 for a web origin that is not allowed or a caller
    /// without a personal access token holding <c>lari.runs.execute</c>; 202 for a notification.
    /// </summary>
    [HttpPost]
    [EnableRateLimiting(LariRateLimitPolicyNames.RunsPolicy)]
    [RequestSizeLimit(JsonRpc.MaxBodyBytes)]
    public async Task<IActionResult> Post()
    {
        var (refusal, caller) = Admit(Options.McpEnabled);
        if (refusal is not null) return refusal;

        var cancellationToken = HttpContext.RequestAborted;
        if (await JsonRpc.ReadAsync(Request, cancellationToken) is not { } message)
        {
            return JsonRpc.Error(null, JsonRpc.ParseError, "Parse error", statusCode: StatusCodes.Status400BadRequest);
        }

        if (message.ValueKind != JsonValueKind.Object)
        {
            return JsonRpc.Error(null, JsonRpc.InvalidRequest, "One JSON-RPC message per request.", statusCode: StatusCodes.Status400BadRequest);
        }

        var method = JsonRpc.Text(message, "method");
        if (method is null || !message.TryGetProperty("id", out _))
        {
            // A notification, or a response of a legacy client: nothing to answer.
            return Accepted();
        }

        var id = JsonRpc.Id(message);
        var parameters = JsonRpc.Object(message, "params");
        var meta = JsonRpc.Object(parameters, "_meta");
        var headerVersion = Request.Headers["MCP-Protocol-Version"].ToString();
        var metaVersion = JsonRpc.Text(meta, VersionMetaKey);
        var modern = metaVersion is not null || headerVersion == ModernVersion;

        if (modern)
        {
            if (CheckModern(id?.DeepClone(), method, parameters, meta, headerVersion, metaVersion) is { } invalid) return invalid;
        }
        else if (headerVersion.Length > 0 && !LegacyVersions.Contains(headerVersion))
        {
            return Unsupported(id, headerVersion);
        }

        switch (method)
        {
            case "server/discover" when modern:
                return JsonRpc.Result(id, Modern(new JsonObject
                {
                    ["supportedVersions"] = Versions(),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["ttlMs"] = 0,
                    ["cacheScope"] = "private"
                }));
            case "initialize" when !modern:
                var requested = JsonRpc.Text(parameters, "protocolVersion");
                return JsonRpc.Result(id, new JsonObject
                {
                    ["protocolVersion"] = requested is not null && LegacyVersions.Contains(requested) ? requested : LatestLegacyVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = ServerInfo()
                });
            case "ping" when !modern:
                return JsonRpc.Result(id, new JsonObject());
            case "tools/list":
                var list = new JsonObject { ["tools"] = await ToolsAsync(caller, cancellationToken) };
                if (modern)
                {
                    list["ttlMs"] = 0;
                    list["cacheScope"] = "private";
                    Modern(list);
                }

                return JsonRpc.Result(id, list);
            case "tools/call":
                return await CallAsync(caller, id, parameters, modern, cancellationToken);
            default:
                return JsonRpc.Error(
                    id, JsonRpc.MethodNotFound, "Method not found",
                    statusCode: modern ? StatusCodes.Status404NotFound : StatusCodes.Status200OK);
        }
    }

    /// <summary>Tool names: <c>agent_</c> and the agent name in the characters MCP allows; agents whose names collide also carry their id.</summary>
    internal static IReadOnlyList<(string Name, AgentDefinition Agent)> Named(IReadOnlyList<AgentDefinition> agents)
    {
        var slugs = agents.Select(agent => (Slug: Slug(agent.Name), Agent: agent)).ToArray();
        var repeated = slugs.GroupBy(entry => entry.Slug, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return slugs
            .Select(entry => (
                repeated.Contains(entry.Slug) ? $"{entry.Slug}_{entry.Agent.Id.Value:N}" : entry.Slug,
                entry.Agent))
            .ToArray();
    }

    private static string Slug(string name)
    {
        var characters = name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '_').Take(80).ToArray();
        return "agent_" + new string(characters);
    }

    private ContentResult? CheckModern(
        JsonNode? id, string method, JsonElement parameters, JsonElement meta, string headerVersion, string? metaVersion)
    {
        const int badRequest = StatusCodes.Status400BadRequest;
        if (metaVersion is null || headerVersion != metaVersion)
        {
            return JsonRpc.Error(id, HeaderMismatch, "MCP-Protocol-Version does not match the request body.", statusCode: badRequest);
        }

        if (metaVersion != ModernVersion)
        {
            return Unsupported(id, metaVersion);
        }

        if (Request.Headers["Mcp-Method"].ToString() != method)
        {
            return JsonRpc.Error(id, HeaderMismatch, "Mcp-Method does not match the request body.", statusCode: badRequest);
        }

        if (method == "tools/call" && DecodeHeader(Request.Headers["Mcp-Name"].ToString()) != JsonRpc.Text(parameters, "name"))
        {
            return JsonRpc.Error(id, HeaderMismatch, "Mcp-Name does not match the request body.", statusCode: badRequest);
        }

        return JsonRpc.Object(meta, CapabilitiesMetaKey).ValueKind == JsonValueKind.Object
            ? null
            : JsonRpc.Error(id, JsonRpc.InvalidParams, $"_meta is missing {CapabilitiesMetaKey}.", statusCode: badRequest);
    }

    private async Task<IActionResult> CallAsync(
        ProtocolCaller caller, JsonNode? id, JsonElement parameters, bool modern, CancellationToken cancellationToken)
    {
        var name = JsonRpc.Text(parameters, "name");
        var arguments = JsonRpc.Object(parameters, "arguments");
        if (name == RunTool)
        {
            var found = Guid.TryParse(JsonRpc.Text(arguments, "runId"), out var runId)
                ? await Runs.FindRunAsync(caller, runId, cancellationToken)
                : null;
            return JsonRpc.Result(id, found is null ? Failure("Run not found.", modern) : Describe(found, modern));
        }

        // Looked up among the agents this caller may run now: a name from an older list gives no access.
        var agent = Named(await Runs.ListAgentsAsync(caller, cancellationToken))
            .FirstOrDefault(entry => entry.Name == name).Agent;
        if (agent is null)
        {
            return JsonRpc.Error(id, JsonRpc.InvalidParams, $"Unknown tool: {name}");
        }

        if (Runs.IsDraining)
        {
            return JsonRpc.Result(id, Failure("The server is shutting down. Try again in a few seconds.", modern));
        }

        var started = await Runs.StartAsync(caller, agent, JsonRpc.Text(arguments, "message") ?? string.Empty, Options.Wait, cancellationToken);
        return JsonRpc.Result(id, started.Run is { } run ? Describe(run, modern) : Failure(started.Refusal!, modern));
    }

    private async Task<JsonArray> ToolsAsync(ProtocolCaller caller, CancellationToken cancellationToken)
    {
        var tools = new JsonArray();
        foreach (var (name, agent) in Named(await Runs.ListAgentsAsync(caller, cancellationToken)))
        {
            tools.Add((JsonNode)Tool(
                name,
                agent.Name,
                string.IsNullOrWhiteSpace(agent.Description) ? agent.Name : agent.Description,
                "message",
                "The request for the agent. Each call is independent: include all the context it needs."));
        }

        tools.Add((JsonNode)Tool(RunTool, "Get run", "Reads the state and the answer of a run started by an earlier call.", "runId", "The run id."));
        return tools;
    }

    private static JsonObject Tool(string name, string title, string description, string argument, string argumentDescription)
        => new()
        {
            ["name"] = name,
            ["title"] = title,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    [argument] = new JsonObject { ["type"] = "string", ["description"] = argumentDescription }
                },
                ["required"] = new JsonArray((JsonNode)argument),
                ["additionalProperties"] = false
            }
        };

    private JsonObject Describe(ExposedRun exposed, bool modern)
    {
        var run = exposed.Run;
        var runId = run.Id.Value.ToString();
        var structured = new JsonObject { ["runId"] = runId };
        string status, text;
        var isError = false;
        switch (run.State)
        {
            case AgentRunState.Completed:
                status = "completed";
                text = exposed.Output ?? string.Empty;
                break;
            case AgentRunState.WaitingForApproval:
                status = "awaiting_approval";
                var tool = exposed.PendingToolName is { } pending ? $" of the tool '{pending}'" : string.Empty;
                text = $"Not done: the run is waiting for a person to approve a call{tool}. Ask the user to decide at {ApprovalsUrl}, then call {RunTool} with runId {runId}.";
                structured["approvalUrl"] = ApprovalsUrl;
                break;
            case AgentRunState.WaitingForInput:
                status = "awaiting_input";
                text = "Not done: the run is waiting for an answer, which can only be given in the web app.";
                break;
            case AgentRunState.Failed or AgentRunState.TimedOut:
                status = "failed";
                text = "The run failed. Its history in the web app says why.";
                isError = true;
                break;
            case AgentRunState.Cancelled:
                status = "cancelled";
                text = "The run was cancelled.";
                isError = true;
                break;
            default:
                status = "working";
                text = $"The run is still working. Call {RunTool} with runId {runId} to read the answer.";
                break;
        }

        structured["status"] = status;
        var result = new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = text },
                new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString() }),
            ["structuredContent"] = structured,
            ["isError"] = isError
        };
        return modern ? Modern(result) : result;
    }

    private static JsonObject Failure(string message, bool modern)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
            ["isError"] = true
        };
        return modern ? Modern(result) : result;
    }

    private static JsonObject Modern(JsonObject result)
    {
        result["resultType"] = "complete";
        result["_meta"] = new JsonObject { [ServerInfoMetaKey] = ServerInfo() };
        return result;
    }

    private static JsonObject ServerInfo() => new()
    {
        ["name"] = "lari",
        ["version"] = typeof(McpServerController).Assembly.GetName().Version?.ToString() ?? "0"
    };

    private static JsonArray Versions()
        => new(LegacyVersions.Prepend(ModernVersion).Select(version => (JsonNode?)JsonValue.Create(version)).ToArray());

    private static ContentResult Unsupported(JsonNode? id, string requested)
        => JsonRpc.Error(
            id,
            UnsupportedVersion,
            "Unsupported protocol version",
            new JsonObject { ["supported"] = Versions(), ["requested"] = requested },
            StatusCodes.Status400BadRequest);

    private static string? DecodeHeader(string value)
    {
        const string prefix = "=?base64?";
        const string suffix = "?=";
        if (value.Length < prefix.Length + suffix.Length
            || !value.StartsWith(prefix, StringComparison.Ordinal)
            || !value.EndsWith(suffix, StringComparison.Ordinal))
        {
            return value;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value[prefix.Length..^suffix.Length]));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
