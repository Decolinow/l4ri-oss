using System.Text.Json.Nodes;

namespace Lari.AI.Core.Integrations.Mcp;

/// <summary>
/// Who makes one MCP <c>tools/call</c>: the identity a shared MCP server process needs to serve many tenants and users. It
/// travels in the <c>_meta</c> member of the request params under <see cref="MetaKey"/>. It never carries a secret or a token.
/// A host that implements an MCP server in C# reads it with <see cref="FromMeta"/>.
/// </summary>
/// <param name="TenantId">The tenant on whose behalf the call is made.</param>
/// <param name="UserId">The user of the run; empty when there is none.</param>
/// <param name="RunId">The run that makes the call; also the correlation id of the call.</param>
/// <param name="RootRunId">The root run of the delegation tree; empty outside delegation.</param>
/// <param name="SessionId">The chat session; empty when there is none.</param>
/// <param name="ToolUseId">The identifier of the call within the run.</param>
public sealed record McpCallIdentity(
    string TenantId,
    string UserId,
    string RunId,
    string RootRunId,
    string SessionId,
    string ToolUseId)
{
    /// <summary>The key of the identity inside <c>_meta</c>.</summary>
    public const string MetaKey = "lari.ai/identity";

    /// <summary>Whether a person approved this call.</summary>
    public bool ApprovalGranted { get; init; }

    /// <summary>
    /// The person who approved the call; empty unless <see cref="ApprovalGranted"/> is set. It is not the requester
    /// (<see cref="UserId"/>): a server that records an approval takes the approver from here only.
    /// </summary>
    public string ApprovedBy { get; init; } = string.Empty;

    /// <summary>The identity as the <c>_meta</c> object of a <c>tools/call</c> request. Empty values are left out.</summary>
    public JsonObject ToMeta()
    {
        var identity = new JsonObject { ["tenantId"] = TenantId };
        Add(identity, "userId", UserId);
        Add(identity, "runId", RunId);
        Add(identity, "rootRunId", RootRunId);
        Add(identity, "sessionId", SessionId);
        Add(identity, "toolUseId", ToolUseId);
        if (ApprovalGranted)
        {
            identity["approvalGranted"] = true;
            Add(identity, "approvedBy", ApprovedBy);
        }

        return new JsonObject { [MetaKey] = identity };
    }

    /// <summary>
    /// Reads the identity from the <c>_meta</c> object of a <c>tools/call</c> request. Returns <c>null</c> when the caller sent
    /// none (a client that does not send identity) or when it has no tenant.
    /// </summary>
    public static McpCallIdentity? FromMeta(JsonNode? meta)
    {
        if (meta is not JsonObject root || root[MetaKey] is not JsonObject identity)
        {
            return null;
        }

        var tenant = Read(identity, "tenantId");
        if (tenant.Length == 0)
        {
            return null;
        }

        // Only a JSON true is an approval; an approver without one is ignored.
        var granted = identity["approvalGranted"] is JsonValue approval && approval.TryGetValue<bool>(out var flag) && flag;
        return new McpCallIdentity(
            tenant,
            Read(identity, "userId"),
            Read(identity, "runId"),
            Read(identity, "rootRunId"),
            Read(identity, "sessionId"),
            Read(identity, "toolUseId"))
        {
            ApprovalGranted = granted,
            ApprovedBy = granted ? Read(identity, "approvedBy") : string.Empty
        };
    }

    private static void Add(JsonObject target, string name, string value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            target[name] = value;
        }
    }

    private static string Read(JsonObject source, string name)
        => source[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
}
