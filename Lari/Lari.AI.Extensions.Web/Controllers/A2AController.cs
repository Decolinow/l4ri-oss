using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.Protocols;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// An Agent2Agent (A2A) 1.0 server with the JSON-RPC binding, one interface per agent: an agent card, <c>SendMessage</c>,
/// <c>SendStreamingMessage</c>, <c>GetTask</c>, <c>ListTasks</c>, <c>SubscribeToTask</c> and <c>CancelTask</c>. A task is a run and
/// a context is a conversation; a run waiting for an approval is <c>TASK_STATE_AUTH_REQUIRED</c>. No push notifications, and a
/// task takes no further messages. Off unless <c>Lari:AgentProtocols:A2A:Enabled</c> is true.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/a2a/agents/{agentId:guid}")]
public sealed class A2AController : AgentProtocolController
{
    private const string ProtocolVersion = "1.0";
    private const int TaskNotFound = -32001;
    private const int TaskNotCancelable = -32002;
    private const int PushNotSupported = -32003;
    private const int Unsupported = -32004;
    private const int ContentTypeNotSupported = -32005;
    private const int VersionNotSupported = -32009;
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 100;

    private static readonly TimeSpan StreamPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StreamKeepAlive = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CompletionWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StreamRecheck = TimeSpan.FromSeconds(2);

    private static readonly string[] TaskStates =
    [
        "TASK_STATE_UNSPECIFIED", "TASK_STATE_SUBMITTED", "TASK_STATE_WORKING", "TASK_STATE_COMPLETED", "TASK_STATE_FAILED",
        "TASK_STATE_CANCELED", "TASK_STATE_INPUT_REQUIRED", "TASK_STATE_REJECTED", "TASK_STATE_AUTH_REQUIRED"
    ];

    private readonly IChatSessionStore _sessions;

    /// <summary>Creates the controller; the lock service, drain tracker and guardrail evaluator are optional.</summary>
    public A2AController(
        IAgentRunOrchestrator orchestrator,
        IAgentRegistry agentRegistry,
        IRunStore runStore,
        IRunEventBus runEventBus,
        IAgentRunEventStore eventStore,
        IAgentRuntime agentRuntime,
        IRunCancellationStore cancellationStore,
        IChatSessionStore sessionStore,
        IConfiguration configuration,
        ILogger<A2AController> logger,
        IDistributedLockService? locks = null,
        RunDrainTracker? drain = null,
        IGuardrailEvaluator? guardrails = null)
        : base(orchestrator, agentRegistry, runStore, runEventBus, eventStore, agentRuntime, cancellationStore, configuration, logger, locks, drain, guardrails)
    {
        _sessions = sessionStore;
    }

    /// <summary>
    /// <c>GET api/lari/a2a/agents/{agentId}/.well-known/agent-card.json</c>: the card of one agent the caller may run; 404 for any other.
    /// The card needs the token too, so no agent of a tenant is visible from outside.
    /// </summary>
    [HttpGet(".well-known/agent-card.json")]
    public async Task<IActionResult> Card(Guid agentId)
    {
        var options = Options;
        var (refusal, caller) = Admit(options.A2AEnabled);
        if (refusal is not null) return refusal;
        if (await Runs.FindAgentAsync(caller, agentId, HttpContext.RequestAborted) is not { } agent) return NotFound();

        var baseUrl = options.PublicBaseUrl ?? $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
        var description = string.IsNullOrWhiteSpace(agent.Description) ? agent.Name : agent.Description;
        var card = new JsonObject
        {
            ["name"] = agent.Name,
            ["description"] = description,
            ["supportedInterfaces"] = new JsonArray(new JsonObject
            {
                ["url"] = $"{baseUrl}/api/lari/a2a/agents/{agent.Id.Value}",
                ["protocolBinding"] = "JSONRPC",
                ["protocolVersion"] = ProtocolVersion
            }),
            ["version"] = agent.VersionId.Value.ToString(),
            ["capabilities"] = new JsonObject
            {
                ["streaming"] = true,
                ["pushNotifications"] = false,
                ["extendedAgentCard"] = false
            },
            ["securitySchemes"] = new JsonObject
            {
                ["personalToken"] = new JsonObject
                {
                    ["httpAuthSecurityScheme"] = new JsonObject
                    {
                        ["scheme"] = "Bearer",
                        ["description"] = "A personal access token with lari.runs.execute."
                    }
                }
            },
            ["securityRequirements"] = new JsonArray(new JsonObject
            {
                ["schemes"] = new JsonObject { ["personalToken"] = new JsonObject { ["list"] = new JsonArray() } }
            }),
            ["defaultInputModes"] = new JsonArray((JsonNode)"text/plain"),
            ["defaultOutputModes"] = new JsonArray((JsonNode)"text/plain"),
            ["skills"] = new JsonArray(new JsonObject
            {
                ["id"] = agent.Id.Value.ToString(),
                ["name"] = agent.Name,
                ["description"] = description,
                ["tags"] = new JsonArray((JsonNode)"lari")
            })
        };
        return Content(card.ToJsonString(), "application/json");
    }

    /// <summary><c>POST api/lari/a2a/agents/{agentId}</c>: one JSON-RPC request. Needs the <c>A2A-Version: 1.0</c> header.</summary>
    [HttpPost]
    [EnableRateLimiting(LariRateLimitPolicyNames.RunsPolicy)]
    [RequestSizeLimit(JsonRpc.MaxBodyBytes)]
    public async Task<IActionResult> Post(Guid agentId)
    {
        var (refusal, caller) = Admit(Options.A2AEnabled);
        if (refusal is not null) return refusal;

        var cancellationToken = HttpContext.RequestAborted;
        if (await JsonRpc.ReadAsync(Request, cancellationToken) is not { } message)
        {
            return JsonRpc.Error(null, JsonRpc.ParseError, "Invalid JSON payload");
        }

        if (JsonRpc.Text(message, "method") is not { } method || JsonRpc.Id(message) is not { } id)
        {
            return JsonRpc.Error(null, JsonRpc.InvalidRequest, "Request payload validation error");
        }

        var version = Request.Headers["A2A-Version"].ToString();
        if (version.Length == 0) version = Request.Query["A2A-Version"].ToString();
        if (version != ProtocolVersion)
        {
            // An absent version means 0.3, which is not served.
            return Error(id, VersionNotSupported, "VERSION_NOT_SUPPORTED", "Only A2A 1.0 is supported.");
        }

        if (await Runs.FindAgentAsync(caller, agentId, cancellationToken) is not { } agent)
        {
            return NotFound();
        }

        var parameters = JsonRpc.Object(message, "params");
        switch (method)
        {
            case "SendMessage":
                return await SendAsync(caller, agent, id, parameters, stream: false, cancellationToken);
            case "SendStreamingMessage":
                return await SendAsync(caller, agent, id, parameters, stream: true, cancellationToken);
            case "SubscribeToTask":
                return await SubscribeAsync(caller, agent, id, parameters, cancellationToken);
            case "ListTasks":
                return await ListAsync(caller, agent, id, parameters, cancellationToken);
            case "GetTask":
                return await FindTaskAsync(caller, agent, parameters, cancellationToken) is { } task
                    ? JsonRpc.Result(id, ToTask(task))
                    : Error(id, TaskNotFound, "TASK_NOT_FOUND", "Task not found");
            case "CancelTask":
                if (await FindTaskAsync(caller, agent, parameters, cancellationToken) is not { } target)
                {
                    return Error(id, TaskNotFound, "TASK_NOT_FOUND", "Task not found");
                }

                if (await Runs.CancelAsync(target.Run, cancellationToken) == ExposedCancel.NotCancelable)
                {
                    return Error(id, TaskNotCancelable, "TASK_NOT_CANCELABLE", "Task cannot be canceled");
                }

                // A run a worker is executing stops on its next check: the task returned shows the state it has now.
                return JsonRpc.Result(id, ToTask(await FindTaskAsync(caller, agent, parameters, cancellationToken) ?? target));
            case "GetExtendedAgentCard":
                return Error(id, Unsupported, "UNSUPPORTED_OPERATION", "This operation is not supported.");
            case "CreateTaskPushNotificationConfig" or "GetTaskPushNotificationConfig"
                or "ListTaskPushNotificationConfigs" or "DeleteTaskPushNotificationConfig":
                return Error(id, PushNotSupported, "PUSH_NOTIFICATION_NOT_SUPPORTED", "Push notifications are not supported.");
            default:
                return JsonRpc.Error(id, JsonRpc.MethodNotFound, "Method not found");
        }
    }

    private async Task<IActionResult> SendAsync(
        ProtocolCaller caller,
        AgentDefinition agent,
        JsonNode id,
        JsonElement parameters,
        bool stream,
        CancellationToken cancellationToken)
    {
        var message = JsonRpc.Object(parameters, "message");
        if (string.IsNullOrWhiteSpace(JsonRpc.Text(message, "messageId"))
            || JsonRpc.Text(message, "role") != "ROLE_USER"
            || !message.TryGetProperty("parts", out var parts)
            || parts.ValueKind != JsonValueKind.Array)
        {
            return JsonRpc.Error(id, JsonRpc.InvalidParams, "message needs messageId, role ROLE_USER and parts.");
        }

        var contextId = JsonRpc.Text(message, "contextId");
        if (string.IsNullOrEmpty(contextId)) contextId = null;
        if (JsonRpc.Text(message, "taskId") is { Length: > 0 } referenced)
        {
            // A message never decides an approval: the task is only looked up so the refusal is the right one.
            if (await FindTaskAsync(caller, agent, referenced, cancellationToken) is not { } earlier)
            {
                return Error(id, TaskNotFound, "TASK_NOT_FOUND", "Task not found");
            }

            if (contextId is not null && contextId != ContextIdOf(earlier.Run))
            {
                return JsonRpc.Error(id, JsonRpc.InvalidParams, "contextId does not match the task.");
            }

            return Error(
                id, Unsupported, "UNSUPPORTED_OPERATION",
                "A task takes no further messages. Send the message with its contextId and no taskId.");
        }

        var texts = new List<string>();
        foreach (var part in parts.EnumerateArray())
        {
            if (JsonRpc.Text(part, "text") is not { } text)
            {
                return Error(id, ContentTypeNotSupported, "CONTENT_TYPE_NOT_SUPPORTED", "Only text parts are accepted.");
            }

            texts.Add(text);
        }

        var configuration = JsonRpc.Object(parameters, "configuration");
        if (JsonRpc.Object(configuration, "taskPushNotificationConfig").ValueKind == JsonValueKind.Object)
        {
            return Error(id, PushNotSupported, "PUSH_NOTIFICATION_NOT_SUPPORTED", "Push notifications are not supported.");
        }

        if (Runs.IsDraining)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "The server is shutting down." });
        }

        var returnImmediately = stream
            || (configuration.ValueKind == JsonValueKind.Object
                && configuration.TryGetProperty("returnImmediately", out var flag)
                && flag.ValueKind == JsonValueKind.True);
        var started = await Runs.StartAsync(
            caller,
            agent,
            string.Join("\n", texts),
            returnImmediately ? TimeSpan.Zero : Options.Wait,
            cancellationToken,
            new ExposedConversation(_sessions, contextId));
        if (started.Run is not { } run)
        {
            return started.Busy
                ? Error(id, Unsupported, "UNSUPPORTED_OPERATION", started.Refusal!)
                : JsonRpc.Error(id, JsonRpc.InvalidParams, started.Refusal!);
        }

        // A stream reads the run's history from the beginning, so its first task carries no answer of its own.
        return stream
            ? await StreamAsync(caller, id, run with { Output = null }, 0, cancellationToken)
            : JsonRpc.Result(id, new JsonObject { ["task"] = ToTask(run) });
    }

    private async Task<IActionResult> SubscribeAsync(
        ProtocolCaller caller, AgentDefinition agent, JsonNode id, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (await FindTaskAsync(caller, agent, parameters, cancellationToken) is not { } task
            || await Runs.ReadProgressAsync(caller, task.Run.Id, 0, cancellationToken) is not { } progress)
        {
            return Error(id, TaskNotFound, "TASK_NOT_FOUND", "Task not found");
        }

        if (AgentRunTransitions.IsTerminal(progress.Run.Run.State))
        {
            return Error(id, Unsupported, "UNSUPPORTED_OPERATION", "The task has ended: read it with GetTask.");
        }

        var soFar = string.Concat(progress.Deltas);
        return await StreamAsync(
            caller, id, progress.Run with { Output = soFar.Length > 0 ? soFar : null }, progress.LastSequence, cancellationToken);
    }

    /// <summary>
    /// Server-sent events: the task, then its answer as it grows and its state as it changes. The stream ends when the task ends or
    /// asks for input, after <c>Lari:AgentProtocols:StreamSeconds</c>, or when the server stops; the run goes on regardless. The
    /// last artifact update of an ended task replaces the chunks with the whole stored answer.
    /// </summary>
    private async Task<IActionResult> StreamAsync(
        ProtocolCaller caller, JsonNode id, ExposedRun first, long afterSequence, CancellationToken cancellationToken)
    {
        var runId = first.Run.Id;
        var taskId = runId.Value.ToString();
        var contextId = ContextIdOf(first.Run);

        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        async Task WriteAsync(string frame)
        {
            await Response.WriteAsync(frame, cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }

        Task SendEventAsync(string kind, JsonNode payload)
            => WriteAsync("data: " + new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = new JsonObject { [kind] = payload }
            }.ToJsonString() + "\n\n");

        Task SendAnswerAsync(string text, bool append, bool lastChunk)
            => SendEventAsync("artifactUpdate", new JsonObject
            {
                ["taskId"] = taskId,
                ["contextId"] = contextId,
                ["artifact"] = Answer(taskId, text),
                ["append"] = append,
                ["lastChunk"] = lastChunk
            });

        Task SendStatusAsync(AgentRun run)
            => SendEventAsync("statusUpdate", new JsonObject { ["taskId"] = taskId, ["contextId"] = contextId, ["status"] = ToStatus(run) });

        try
        {
            await SendEventAsync("task", ToTask(first));

            var state = StateOf(first.Run.State);
            var sent = first.Output is not null;
            var completionStored = false;
            DateTimeOffset? endedAt = null;
            var started = DateTimeOffset.UtcNow;
            var written = started;
            var checkedAt = started;
            while (await Runs.ReadProgressAsync(caller, runId, afterSequence, cancellationToken) is { } progress)
            {
                if (DateTimeOffset.UtcNow - checkedAt >= StreamRecheck)
                {
                    // A stream outlives the request that was authorized: a revoked token or a disabled agent ends it.
                    if (!await StillAllowedAsync(caller, first.Run.AgentId.Value, cancellationToken))
                    {
                        break;
                    }

                    checkedAt = DateTimeOffset.UtcNow;
                }

                afterSequence = progress.LastSequence;
                completionStored |= progress.CompletionStored;
                foreach (var delta in progress.Deltas)
                {
                    await SendAnswerAsync(delta, append: sent, lastChunk: false);
                    sent = true;
                    written = DateTimeOffset.UtcNow;
                }

                var run = progress.Run.Run;
                if (AgentRunTransitions.IsTerminal(run.State))
                {
                    // The history can trail the run record: wait a little for the end of it.
                    endedAt ??= DateTimeOffset.UtcNow;
                    if (run.State != AgentRunState.Completed || completionStored || DateTimeOffset.UtcNow - endedAt >= CompletionWait)
                    {
                        if ((await Runs.FindRunAsync(caller, runId.Value, cancellationToken))?.Output is { Length: > 0 } output)
                        {
                            await SendAnswerAsync(output, append: false, lastChunk: true);
                        }

                        await SendStatusAsync(run);
                        break;
                    }
                }
                else
                {
                    if (StateOf(run.State) is var current && current != state)
                    {
                        state = current;
                        await SendStatusAsync(run);
                        written = DateTimeOffset.UtcNow;
                    }

                    if (run.State == AgentRunState.WaitingForInput
                        || Runs.IsDraining
                        || DateTimeOffset.UtcNow - started >= Options.StreamLimit)
                    {
                        break;
                    }
                }

                if (DateTimeOffset.UtcNow - written >= StreamKeepAlive)
                {
                    await WriteAsync(": keep-alive\n\n");
                    written = DateTimeOffset.UtcNow;
                }

                await Task.Delay(StreamPoll, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client left; the run does not depend on the stream.
        }

        return new EmptyResult();
    }

    private async Task<IActionResult> ListAsync(
        ProtocolCaller caller, AgentDefinition agent, JsonNode id, JsonElement parameters, CancellationToken cancellationToken)
    {
        ContentResult Invalid(string text) => JsonRpc.Error(id, JsonRpc.InvalidParams, text);

        JsonElement value = default;
        bool Has(string name)
            => parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty(name, out value)
                && value.ValueKind != JsonValueKind.Null;

        var pageSize = DefaultPageSize;
        if (Has("pageSize")
            && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out pageSize) || pageSize is < 1 or > MaxPageSize))
        {
            return Invalid($"pageSize must be between 1 and {MaxPageSize}.");
        }

        // No history is returned, so only the value's range is checked.
        if (Has("historyLength")
            && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var historyLength) || historyLength < 0))
        {
            return Invalid("historyLength must be a non-negative integer.");
        }

        var status = JsonRpc.Text(parameters, "status");
        if (Has("status") && (status is null || !TaskStates.Contains(status, StringComparer.Ordinal)))
        {
            return Invalid("status is not a task state.");
        }

        DateTimeOffset? after = null;
        if (Has("statusTimestampAfter"))
        {
            if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out var instant))
            {
                return Invalid("statusTimestampAfter must be an ISO 8601 timestamp.");
            }

            after = instant;
        }

        (long Ticks, Guid Id)? position = null;
        if (JsonRpc.Text(parameters, "pageToken") is { Length: > 0 } token)
        {
            if (!TryReadPageToken(token, out var read))
            {
                return Invalid("pageToken is not one of this server.");
            }

            position = read;
        }

        var includeArtifacts = Has("includeArtifacts") && value.ValueKind == JsonValueKind.True;
        var contextId = JsonRpc.Text(parameters, "contextId");
        var matching = (await Runs.ListRunsAsync(caller, agent.Id, cancellationToken))
            .Where(run => (string.IsNullOrEmpty(contextId) || ContextIdOf(run) == contextId)
                && (status is null or "TASK_STATE_UNSPECIFIED" || StateOf(run.State) == status)
                && (after is null || StatusTime(run) >= after))
            .OrderByDescending(run => StatusTime(run).UtcTicks)
            .ThenByDescending(run => run.Id.Value)
            .ToList();
        var rest = position is { } last
            ? matching.Where(run => StatusTime(run).UtcTicks < last.Ticks
                || (StatusTime(run).UtcTicks == last.Ticks && run.Id.Value.CompareTo(last.Id) < 0)).ToList()
            : matching;

        var tasks = new JsonArray();
        foreach (var run in rest.Take(pageSize))
        {
            var exposed = includeArtifacts ? await Runs.FindRunAsync(caller, run.Id.Value, cancellationToken) : null;
            tasks.Add((JsonNode)ToTask(exposed ?? new ExposedRun(run, null, null)));
        }

        return JsonRpc.Result(id, new JsonObject
        {
            ["tasks"] = tasks,
            ["nextPageToken"] = rest.Count > pageSize ? PageToken(rest[pageSize - 1]) : string.Empty,
            ["pageSize"] = pageSize,
            ["totalSize"] = matching.Count
        });
    }

    private static string PageToken(AgentRun run)
        => Convert.ToBase64String(Encoding.ASCII.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{StatusTime(run).UtcTicks}|{run.Id.Value:N}")));

    private static bool TryReadPageToken(string token, out (long Ticks, Guid Id) position)
    {
        position = default;
        var bytes = new byte[token.Length];
        if (!Convert.TryFromBase64String(token, bytes, out var length)) return false;
        var parts = Encoding.ASCII.GetString(bytes, 0, length).Split('|');
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !Guid.TryParseExact(parts[1], "N", out var runId))
        {
            return false;
        }

        position = (ticks, runId);
        return true;
    }

    private Task<ExposedRun?> FindTaskAsync(
        ProtocolCaller caller, AgentDefinition agent, JsonElement parameters, CancellationToken cancellationToken)
        => FindTaskAsync(caller, agent, JsonRpc.Text(parameters, "id"), cancellationToken);

    private async Task<ExposedRun?> FindTaskAsync(
        ProtocolCaller caller, AgentDefinition agent, string? taskId, CancellationToken cancellationToken)
    {
        var run = Guid.TryParse(taskId, out var runId)
            ? await Runs.FindRunAsync(caller, runId, cancellationToken)
            : null;
        return run is not null && run.Run.AgentId == agent.Id ? run : null;
    }

    /// <summary>A conversation is a context; a run without one is its own.</summary>
    private static string ContextIdOf(AgentRun run)
        => string.IsNullOrWhiteSpace(run.SessionId) ? run.Id.Value.ToString() : run.SessionId;

    private static DateTimeOffset StatusTime(AgentRun run) => run.CompletedAt ?? run.StartedAt ?? run.CreatedAt;

    private static string StateOf(AgentRunState state) => state switch
    {
        AgentRunState.Created or AgentRunState.Queued => "TASK_STATE_SUBMITTED",
        AgentRunState.Running => "TASK_STATE_WORKING",
        AgentRunState.WaitingForApproval => "TASK_STATE_AUTH_REQUIRED",
        AgentRunState.WaitingForInput => "TASK_STATE_INPUT_REQUIRED",
        AgentRunState.Completed => "TASK_STATE_COMPLETED",
        AgentRunState.Cancelled => "TASK_STATE_CANCELED",
        _ => "TASK_STATE_FAILED"
    };

    private JsonObject ToStatus(AgentRun run)
    {
        var state = StateOf(run.State);
        var note = state switch
        {
            "TASK_STATE_AUTH_REQUIRED" => $"A person must approve a tool call at {ApprovalsUrl}. Read the task again afterwards.",
            "TASK_STATE_INPUT_REQUIRED" => "The question can only be answered in the web app.",
            "TASK_STATE_FAILED" => "The run failed.",
            _ => null
        };
        var status = new JsonObject
        {
            ["state"] = state,
            ["timestamp"] = StatusTime(run).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
        };
        if (note is not null)
        {
            var taskId = run.Id.Value.ToString();
            status["message"] = new JsonObject
            {
                ["messageId"] = $"{taskId}-status",
                ["taskId"] = taskId,
                ["contextId"] = ContextIdOf(run),
                ["role"] = "ROLE_AGENT",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = note })
            };
        }

        return status;
    }

    private static JsonObject Answer(string taskId, string text)
        => new()
        {
            ["artifactId"] = $"{taskId}-answer",
            ["name"] = "answer",
            ["parts"] = new JsonArray(new JsonObject { ["text"] = text })
        };

    private JsonObject ToTask(ExposedRun exposed)
    {
        var run = exposed.Run;
        var taskId = run.Id.Value.ToString();
        var task = new JsonObject { ["id"] = taskId, ["contextId"] = ContextIdOf(run), ["status"] = ToStatus(run) };
        if (exposed.Output is { Length: > 0 } output)
        {
            task["artifacts"] = new JsonArray(Answer(taskId, output));
        }

        return task;
    }

    private static ContentResult Error(JsonNode id, int code, string reason, string message)
        => JsonRpc.Error(id, code, message, new JsonArray(new JsonObject
        {
            ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo",
            ["reason"] = reason,
            ["domain"] = "a2a-protocol.org"
        }));
}
