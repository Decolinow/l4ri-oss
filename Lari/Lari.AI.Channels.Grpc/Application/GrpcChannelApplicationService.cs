using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Protos;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.Grpc.Application;

/// <summary>
/// Transport-agnostic channel host:
/// validates the RPC request, resolves the tenant server-side, resolves the
/// endpoint, builds a normalized plan, and maps runtime events onto unary or
/// streaming results. Never calls a provider SDK directly.
/// </summary>
public sealed class GrpcChannelApplicationService(
    IGrpcEndpointRegistry registry,
    IGrpcTenantResolver tenantResolver,
    GrpcChannelOptions options,
    IEnumerable<ISecurityAuditStore>? auditStores = null)
{
    /// <summary>Result status: the root run completed.</summary>
    public const string StatusCompleted = "Completed";
    /// <summary>Result status: the run failed or exceeded the context limit.</summary>
    public const string StatusFailed = "Failed";
    /// <summary>Result status: the run was cancelled.</summary>
    public const string StatusCancelled = "Cancelled";
    /// <summary>Result status: the run stopped because a budget was exceeded.</summary>
    public const string StatusBudgetExceeded = "BudgetExceeded";
    /// <summary>Result status: a tool call was denied by authorization.</summary>
    public const string StatusAuthorizationDenied = "AuthorizationDenied";
    /// <summary>Result status: the run is waiting for a human approval.</summary>
    public const string StatusApprovalRequired = "ApprovalRequired";

    private readonly IGrpcEndpointRegistry _registry = registry;
    private readonly IGrpcTenantResolver _tenantResolver = tenantResolver;
    private readonly GrpcChannelOptions _options = options;
    private readonly ISecurityAuditStore? _securityAudit = auditStores?.FirstOrDefault();

    /// <summary>
    /// Handles a unary call: authenticates, validates, plans, runs the endpoint to completion and folds the event stream into one response.
    /// </summary>
    /// <remarks>
    /// Output deltas are concatenated into <c>Output</c>; the last terminal event decides <c>Status</c> (see the <c>Status*</c> constants) and <c>ErrorMessage</c>.
    /// One security audit entry is recorded when an <see cref="ISecurityAuditStore"/> is wired. Only events of the root run (the run of the first event) feed <c>Output</c>, <c>RunId</c> and <c>Status</c>, like <see cref="ExecuteStreamAsync"/>; events of nested runs are ignored.
    /// </remarks>
    /// <param name="request">The RPC request.</param>
    /// <param name="context">The call context, used to authenticate the caller.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>The aggregated response.</returns>
    /// <exception cref="GrpcChannelException">The request is invalid or names an unknown endpoint.</exception>
    /// <exception cref="RpcException">The call carries no valid service token (<c>Unauthenticated</c>).</exception>
    public async Task<GrpcExecuteResponse> ExecuteAsync(
        GrpcExecuteRequest request,
        ServerCallContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var execution = await ResolveAsync(request, context, cancellationToken).ConfigureAwait(false);

        var runId = (AgentRunId?)null;
        var output = new StringBuilder();
        var status = StatusCompleted;
        var failure = (string?)null;

        await foreach (var agentEvent in execution.Endpoint.ExecuteAsync(
                           execution.Plan, cancellationToken).ConfigureAwait(false))
        {
            runId ??= NonEmpty(agentEvent.RunId);

            // The root run is the run of the first event; a nested run must not change the output, the run id or the status.
            if (runId != agentEvent.RunId)
            {
                continue;
            }

            switch (agentEvent.Type)
            {
                case AgentRunEventType.OutputDeltaProduced:
                    output.Append(agentEvent.Message);
                    break;
                case AgentRunEventType.RunCompleted:
                    runId = agentEvent.RunId;
                    status = StatusCompleted;
                    break;
                case AgentRunEventType.RunFailed:
                case AgentRunEventType.ContextLimitExceeded:
                    runId = agentEvent.RunId;
                    status = StatusFailed;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.RunCancelled:
                    runId = agentEvent.RunId;
                    status = StatusCancelled;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.BudgetExceeded:
                    runId = agentEvent.RunId;
                    status = StatusBudgetExceeded;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.ToolAuthorizationDenied:
                    runId = agentEvent.RunId;
                    status = StatusAuthorizationDenied;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.ApprovalRequested:
                    runId = agentEvent.RunId;
                    status = StatusApprovalRequired;
                    failure = agentEvent.Message;
                    break;
            }
        }

        await RecordAuditAsync(execution, runId, status, failure, cancellationToken).ConfigureAwait(false);

        return new GrpcExecuteResponse
        {
            EndpointName = execution.Normalized.EndpointName,
            CorrelationId = execution.Normalized.CorrelationId,
            ConversationKey = execution.Normalized.ConversationKey,
            SessionKey = execution.Normalized.SessionKey ?? string.Empty,
            RunId = runId?.Value.ToString() ?? string.Empty,
            Status = status,
            Output = output.ToString(),
            ErrorMessage = failure ?? string.Empty
        };
    }

    /// <summary>
    /// Handles a server-streaming call: authenticates, validates and plans like <see cref="ExecuteAsync"/>, then yields a meta event, one event per runtime event, and a final result event.
    /// </summary>
    /// <remarks>
    /// The meta event is sent before the first runtime event. Every runtime event is forwarded in <c>AgentEvent</c>; for the root run, output deltas are also projected onto the legacy <c>OutputDelta</c> field and terminal events decide the final status.
    /// Events of nested runs are forwarded but never change the result. The audit entry, when a store is wired, is recorded before the result event.
    /// </remarks>
    /// <param name="request">The RPC request.</param>
    /// <param name="context">The call context, used to authenticate the caller.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>The event stream.</returns>
    /// <exception cref="GrpcChannelException">The request is invalid, the endpoint is unknown, streaming is disabled (<c>streaming_disabled</c>) or the endpoint does not support streaming (<c>invalid_request</c>).</exception>
    /// <exception cref="RpcException">The call carries no valid service token (<c>Unauthenticated</c>).</exception>
    public async IAsyncEnumerable<GrpcStreamEvent> ExecuteStreamAsync(
        GrpcExecuteRequest request,
        ServerCallContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Authentication runs inside ResolveAsync, so it precedes this check.
        var execution = await ResolveAsync(request, context, cancellationToken).ConfigureAwait(false);

        if (!_options.EnableStreaming)
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.StreamingDisabled,
                "Server streaming execution is disabled for the gRPC channel.");
        }

        if (!execution.Endpoint.SupportsStreaming)
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                $"Endpoint '{execution.Normalized.EndpointName}' does not support streaming execution.");
        }

        var runId = (AgentRunId?)null;
        var output = new StringBuilder();
        var status = StatusCompleted;
        var failure = (string?)null;
        var metaSent = false;

        await foreach (var agentEvent in execution.Endpoint.ExecuteAsync(
                           execution.Plan, cancellationToken).ConfigureAwait(false))
        {
            runId ??= NonEmpty(agentEvent.RunId);

            if (!metaSent)
            {
                yield return new GrpcStreamEvent
                {
                    Meta = new GrpcStreamMeta
                    {
                        EndpointName = execution.Normalized.EndpointName,
                        CorrelationId = execution.Normalized.CorrelationId,
                        ConversationKey = execution.Normalized.ConversationKey,
                        SessionKey = execution.Normalized.SessionKey ?? string.Empty,
                        RunId = runId?.Value.ToString() ?? string.Empty
                    }
                };
                metaSent = true;
            }

            var streamEvent = new GrpcStreamEvent
            {
                AgentEvent = ToGrpcEvent(agentEvent)
            };
            var isRootRunEvent = runId == agentEvent.RunId;

            switch (agentEvent.Type)
            {
                case AgentRunEventType.OutputDeltaProduced:
                    if (isRootRunEvent)
                    {
                        output.Append(agentEvent.Message);
                        // Keep the legacy delta projection on the same
                        // transport message as the full root event, so old
                        // clients continue to receive live text while new
                        // clients get every native nested event as well.
                        streamEvent.OutputDelta = new GrpcStreamOutputDelta { Text = agentEvent.Message };
                    }
                    break;
                case AgentRunEventType.RunCompleted when isRootRunEvent:
                    runId = agentEvent.RunId;
                    status = StatusCompleted;
                    break;
                case AgentRunEventType.RunFailed when isRootRunEvent:
                case AgentRunEventType.ContextLimitExceeded when isRootRunEvent:
                    runId = agentEvent.RunId;
                    status = StatusFailed;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.RunCancelled when isRootRunEvent:
                    runId = agentEvent.RunId;
                    status = StatusCancelled;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.BudgetExceeded when isRootRunEvent:
                    runId = agentEvent.RunId;
                    status = StatusBudgetExceeded;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.ToolAuthorizationDenied when isRootRunEvent:
                    runId = agentEvent.RunId;
                    status = StatusAuthorizationDenied;
                    failure = agentEvent.Message;
                    break;
                case AgentRunEventType.ApprovalRequested when isRootRunEvent:
                    runId = agentEvent.RunId;
                    status = StatusApprovalRequired;
                    failure = agentEvent.Message;
                    break;
            }

            yield return streamEvent;
        }

        await RecordAuditAsync(execution, runId, status, failure, cancellationToken).ConfigureAwait(false);

        yield return new GrpcStreamEvent
        {
            Result = new GrpcStreamResult
            {
                RunId = runId?.Value.ToString() ?? string.Empty,
                Status = status,
                Output = output.ToString(),
                ErrorMessage = failure ?? string.Empty
            }
        };
    }

    private static GrpcAgentRunEvent ToGrpcEvent(AgentRunEvent agentEvent)
        => new()
        {
            EventId = agentEvent.EventId.ToString(),
            SchemaVersion = agentEvent.SchemaVersion,
            Type = agentEvent.Type.ToString(),
            Message = agentEvent.Message,
            Timestamp = agentEvent.Timestamp.ToString("O"),
            Sequence = agentEvent.Sequence,
            RunId = agentEvent.RunId.Value.ToString(),
            RootRunId = agentEvent.RootRunId?.Value.ToString() ?? string.Empty,
            ParentRunId = agentEvent.ParentRunId?.Value.ToString() ?? string.Empty,
            SourceRunId = agentEvent.SourceRunId?.Value.ToString() ?? string.Empty,
            AgentName = agentEvent.AgentName ?? string.Empty,
            TenantId = agentEvent.TenantId,
            SessionId = agentEvent.SessionId ?? string.Empty,
            DataJson = agentEvent.Data is null ? string.Empty : JsonSerializer.Serialize(agentEvent.Data)
        };

    /// <summary>Lists the registered endpoints, ordered by name; every endpoint is reported as supporting unary calls.</summary>
    /// <returns>The endpoint list response.</returns>
    public GrpcListEndpointsResponse ListEndpoints()
        => new()
        {
            Endpoints = { _registry.List().Select(ToInfo) }
        };

    /// <summary>Returns the description of one endpoint.</summary>
    /// <param name="endpointName">The endpoint name (case-insensitive).</param>
    /// <returns>The endpoint metadata response.</returns>
    /// <exception cref="GrpcChannelException"><paramref name="endpointName"/> is empty or no endpoint with that name is registered (<c>endpoint_not_found</c>).</exception>
    public GrpcEndpointMetadataResponse GetEndpointMetadata(string endpointName)
    {
        if (string.IsNullOrWhiteSpace(endpointName) || !_registry.TryGet(endpointName, out var endpoint))
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.EndpointNotFound,
                $"No gRPC endpoint named '{endpointName}' is registered.");
        }

        return new GrpcEndpointMetadataResponse { Endpoint = ToInfo(endpoint) };
    }

    /// <summary>
    /// Authenticates the call and returns the tenant bound to its service
    /// token. Throws an <see cref="RpcException"/> with
    /// <c>Unauthenticated</c> when the call carries no valid token.
    /// </summary>
    public Task<string> ResolveTenantAsync(ServerCallContext context, CancellationToken cancellationToken)
        => _tenantResolver.ResolveAsync(context, cancellationToken).AsTask();

    private async Task<ResolvedExecution> ResolveAsync(
        GrpcExecuteRequest request,
        ServerCallContext context,
        CancellationToken cancellationToken)
    {
        // Authenticate before validating the payload so unauthenticated callers
        // learn nothing about request validation.
        var tenantId = await ResolveTenantAsync(context, cancellationToken).ConfigureAwait(false);

        if (Encoding.UTF8.GetByteCount(request.Payload) > _options.MaxReceiveMessageSize)
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                $"The request 'payload' exceeds the configured maximum of {_options.MaxReceiveMessageSize} bytes.");
        }

        var normalized = Normalize(request);

        normalized = normalized with { TenantId = tenantId };

        if (!_registry.TryGet(normalized.EndpointName, out var endpoint))
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.EndpointNotFound,
                $"No gRPC endpoint named '{normalized.EndpointName}' is registered.");
        }

        var plan = await endpoint.BuildPlanAsync(
            new GrpcEndpointExecutionContext(
                normalized.TenantId,
                normalized.EndpointName,
                normalized.ConversationKey,
                normalized.SessionKey,
                normalized.CorrelationId,
                normalized.Payload,
                normalized.Metadata),
            cancellationToken).ConfigureAwait(false);

        return new ResolvedExecution(normalized, endpoint, plan);
    }

    private static GrpcChannelExecutionRequest Normalize(GrpcExecuteRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.EndpointName))
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                "A non-empty 'endpoint_name' is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ConversationKey))
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                "A non-empty 'conversation_key' is required.");
        }

        JsonNode? payload = null;
        if (!string.IsNullOrWhiteSpace(request.Payload))
        {
            try
            {
                payload = JsonNode.Parse(request.Payload);
            }
            catch (JsonException)
            {
                throw new GrpcChannelException(
                    GrpcChannelErrorCodes.InvalidRequest,
                    "The request 'payload' must be valid JSON.");
            }
        }

        JsonNode? metadata = null;
        if (request.Metadata.Count > 0)
        {
            var node = new JsonObject();
            foreach (var (key, value) in request.Metadata)
            {
                node[key] = value;
            }

            metadata = node;
        }

        var correlationId = string.IsNullOrWhiteSpace(request.CorrelationId)
            ? Guid.CreateVersion7().ToString("N")
            : request.CorrelationId;

        return new GrpcChannelExecutionRequest(
            TenantId: string.Empty,
            request.EndpointName,
            request.ConversationKey,
            string.IsNullOrWhiteSpace(request.SessionKey) ? null : request.SessionKey,
            correlationId,
            payload,
            metadata);
    }

    private static GrpcEndpointInfo ToInfo(IGrpcAgentExecutionEndpoint endpoint)
        => new()
        {
            Name = endpoint.Name,
            Description = endpoint.Description ?? string.Empty,
            SupportsUnary = true,
            SupportsStreaming = endpoint.SupportsStreaming
        };

    private static AgentRunId? NonEmpty(AgentRunId? runId)
        => runId is { } value && value != AgentRunId.Empty ? value : null;

    /// <summary>
    /// Records one audit entry per execution:
    /// endpoint name, tenant identifier, correlation ID, session key, run ID,
    /// execution outcome, and failure reason when applicable. Skipped when no
    /// <see cref="ISecurityAuditStore"/> is wired.
    /// </summary>
    private async ValueTask RecordAuditAsync(
        ResolvedExecution execution,
        AgentRunId? runId,
        string status,
        string? failure,
        CancellationToken cancellationToken)
    {
        if (_securityAudit is null)
        {
            return;
        }

        var entry = new SecurityAuditEntry(
            Guid.CreateVersion7(),
            execution.Normalized.TenantId,
            UserId: null,
            $"grpc:{execution.Normalized.EndpointName}",
            AuditActionFor(status),
            $"CorrelationId={execution.Normalized.CorrelationId};" +
            $"SessionKey={execution.Normalized.SessionKey ?? string.Empty};" +
            $"RunId={runId?.Value.ToString() ?? string.Empty};" +
            $"Status={status};" +
            $"Error={failure ?? string.Empty}",
            DateTimeOffset.UtcNow);

        await _securityAudit.RecordAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    private static SecurityAuditAction AuditActionFor(string status)
        => status switch
        {
            StatusCompleted => SecurityAuditAction.ExecutionSucceeded,
            StatusApprovalRequired => SecurityAuditAction.ExecutionIncomplete,
            _ => SecurityAuditAction.ExecutionFailed
        };

    private sealed record ResolvedExecution(
        GrpcChannelExecutionRequest Normalized,
        IGrpcAgentExecutionEndpoint Endpoint,
        GrpcEndpointExecutionPlan Plan);
}
