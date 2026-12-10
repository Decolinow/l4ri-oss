using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The caller's chat conversations (sessions). Requires an authenticated caller with a tenant claim (401 without it); every action is scoped to
/// the caller's tenant and, except where noted, to conversations the caller owns: someone else's (or another tenant's) conversation answers 404.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/[controller]")]
public sealed class SessionsController : ControllerBase
{
    /// <summary>The longest conversation name the rename route accepts.</summary>
    public const int MaxTitleLength = 120;

    private readonly IChatSessionStore _sessionStore;
    private readonly IChatMessageStore _messageStore;
    private readonly IAgentRegistry _agentRegistry;
    private readonly IAgentRunEventStore _eventStore;
    private readonly Lari.AI.Runtime.Agents.Execution.Cli.CliSessionCleanup? _cliSessions;
    private readonly ILargeInputStore? _largeInputs;

    /// <summary>Builds the controller.</summary>
    /// <param name="sessionStore">Store of the conversations.</param>
    /// <param name="messageStore">Store of the messages, read for the history.</param>
    /// <param name="agentRegistry">Resolves agent names and checks the agent a conversation is created with.</param>
    /// <param name="eventStore">Store of the run events, read for the durable event history.</param>
    /// <param name="cliSessions">Optional cleanup of CLI agent sessions; when set, deleting a conversation also makes it forget the conversation.</param>
    /// <param name="largeInputs">Optional store of messages saved as files because they were too long; without it those routes answer 404 and deletes skip their cleanup.</param>
    public SessionsController(
        IChatSessionStore sessionStore,
        IChatMessageStore messageStore,
        IAgentRegistry agentRegistry,
        IAgentRunEventStore eventStore,
        Lari.AI.Runtime.Agents.Execution.Cli.CliSessionCleanup? cliSessions = null,
        ILargeInputStore? largeInputs = null)
    {
        _largeInputs = largeInputs;
        _sessionStore = sessionStore;
        _messageStore = messageStore;
        _agentRegistry = agentRegistry;
        _eventStore = eventStore;
        _cliSessions = cliSessions;
    }

    /// <summary><c>GET api/lari/sessions</c>: the caller's conversations in their tenant.</summary>
    /// <returns>
    /// 200 with an array of <c>{ id, tenantId, createdAt, userId, title, defaultAgentId, agentName, metadata, totalUsage, totalCost, currency, modelUsage,
    /// embeddingTokens, embeddingCost }</c>; <c>agentName</c> is set only when the default agent is visible to the tenant.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> List()
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var sessions = await _sessionStore.ListAsync(
            tenantId,
            userId,
            cancellationToken: HttpContext.RequestAborted);

        var agentNames = new Dictionary<Guid, string>();
        foreach (var agentId in sessions
                     .Where(session => session.DefaultAgentId is not null)
                     .Select(session => session.DefaultAgentId!)
                     .Distinct())
        {
            var agent = await _agentRegistry.GetAsync(
                agentId,
                tenantId,
                cancellationToken: HttpContext.RequestAborted);
            if (agent is not null
                && (string.IsNullOrWhiteSpace(agent.TenantId)
                    || agent.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                agentNames[agentId.Value] = agent.Name;
            }
        }

        return Ok(sessions.Select(session => new
        {
            session.Id,
            session.TenantId,
            session.CreatedAt,
            session.UserId,
            session.Title,
            defaultAgentId = session.DefaultAgentId,
            agentName = session.DefaultAgentId is { } agentId
                && agentNames.TryGetValue(agentId.Value, out var agentName)
                    ? agentName
                    : null,
            session.Metadata,
            session.TotalUsage,
            session.TotalCost,
            session.Currency,
            session.ModelUsage,
            session.EmbeddingTokens,
            session.EmbeddingCost
        }));
    }

    /// <summary><c>POST api/lari/sessions</c>: creates a conversation for the caller, optionally with a default agent.</summary>
    /// <param name="request">Optional title and default agent. The tenant is always the caller's: <c>TenantId</c> in the body is not read.</param>
    /// <returns>
    /// 201 Created with the created session (the <c>Location</c> header points to <c>GET api/lari/sessions/{id}/history</c>); 404 <c>{ message }</c>
    /// when the agent does not exist or belongs to another tenant.
    /// </returns>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateSessionRequest request)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        if (request.AgentId is { } requestedAgentId)
        {
            var agent = await _agentRegistry.GetAsync(
                new AgentId(requestedAgentId),
                tenantId,
                cancellationToken: HttpContext.RequestAborted);
            if (agent is null
                || (!string.IsNullOrWhiteSpace(agent.TenantId)
                    && !agent.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                return NotFound(new { message = "Agent not found." });
            }
        }

        var session = new ChatSession(
            Guid.CreateVersion7(),
            tenantId,
            DateTimeOffset.UtcNow,
            userId)
        {
            Title = request.Title,
            DefaultAgentId = request.AgentId != null ? new AgentId(request.AgentId.Value) : null
        };

        await _sessionStore.UpsertAsync(session, HttpContext.RequestAborted);
        return Created($"/api/lari/sessions/{session.Id}/history", session);
    }

    /// <summary>
    /// Renames a conversation. The title is trimmed and must be 1 to <see cref="MaxTitleLength"/> characters. Only the owner can rename
    /// it; another user's or tenant's conversation answers 404, like the other session routes. Only the title changes.
    /// </summary>
    [HttpPatch("{id}")]
    public async Task<IActionResult> Rename(Guid id, [FromBody] RenameSessionRequest request)
    {
        var title = request?.Title?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            return BadRequest(new { message = "The conversation name cannot be blank." });
        }

        if (title.Length > MaxTitleLength)
        {
            return BadRequest(new { message = $"The conversation name can have at most {MaxTitleLength} characters." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var renamed = await _sessionStore.RenameAsync(id, tenantId, title, HttpContext.RequestAborted);
        return renamed is null ? NotFound() : Ok(renamed);
    }

    /// <summary>
    /// <c>GET api/lari/sessions/{id}/history</c>: the user and assistant messages of a conversation, in the order the message store returns them. Recalled-memory messages and
    /// empty messages are left out; an assistant message with no text is kept when it carries content parts (a pending approval).
    /// </summary>
    /// <param name="id">Identifier of the conversation.</param>
    /// <returns>
    /// 200 with an array of <c>{ id, role, content, createdAt, runId, attachments, largeInput }</c>. The attached-files manifest is stripped from a
    /// user message and returned as <c>attachments</c>; a message saved as a file shows its preview and a <c>largeInput</c> description. 404 when the conversation is not the caller's.
    /// </returns>
    [HttpGet("{id}/history")]
    public async Task<IActionResult> GetHistory(Guid id)
    {
        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var messages = await _messageStore.GetHistoryAsync(
            id,
            User.FindFirstValue(LariClaimTypes.TenantId) ?? "default",
            cancellationToken: HttpContext.RequestAborted);
        var expiredFiles = await FindExpiredAsync(messages, id);
        var history = messages
            .Where(message =>
                !ChatMessageKinds.IsRecalledMemory(message)
                && (message.Role == ChatRole.User || message.Role == ChatRole.Assistant)
                // An assistant message may have no text while it is waiting
                // for approval, but its AIContents still contain the
                // FunctionCallContent required to render and resume that
                // approval after a browser reload.
                && (message.Role == ChatRole.Assistant
                    ? (!string.IsNullOrWhiteSpace(message.Content) || message.AIContents.Count > 0)
                    : !string.IsNullOrWhiteSpace(message.Content)))
            .Select(message =>
            {
                var presentation = ToHistoryPresentation(message, expiredFiles);
                return new
                {
                    id = message.Id,
                    role = message.Role == ChatRole.User ? "user" : "assistant",
                    content = presentation.Content,
                    createdAt = message.CreatedAt,
                    // Restored (was previously dropped here even though
                    // ChatMessageRecord always carried it): without this, the
                    // client has no way to look up a past turn's tool-call/
                    // delegation trace at all -- see
                    
                    runId = message.RunId,
                    attachments = presentation.Attachments,
                    // Present when the message was too long for the model and was saved as a file; the content is then the
                    // preview, and the full text is read from GET {id}/large-inputs/{fileId} on demand.
                    largeInput = presentation.LargeInput
                };
            });
        return Ok(history);
    }

    /// <summary>
    /// Every AgentRunEvent for every run in this session, in one bounded
    /// request -- the durable-history counterpart to GetHistory's bare
    /// text-only projection. The frontend folds this through the same reducer it
    /// already uses for live SignalR events (runEventReducer.ts), so a
    /// reloaded conversation reconstructs the exact tool-call/delegation
    /// detail it showed live instead of just final answer text.
    /// </summary>
    [HttpGet("{id}/history/events")]
    public async Task<IActionResult> GetHistoryEvents(Guid id, [FromQuery] int limit = 5_000)
    {
        if (limit is < 1 or > 5_000)
        {
            return BadRequest(new { message = "History event limit must be between 1 and 5000." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var events = await _eventStore.GetBySessionAsync(id.ToString(), limit, HttpContext.RequestAborted);
        return Ok(Lari.AI.Api.Serialization.RunEventWireCasing.Normalize(events));
    }

    /// <summary>
    /// The full text of a message that was saved as a file because it was too long for the model: what the user wrote (line endings
    /// normalized, very long lines wrapped), read from the saved file. <c>modifiedSinceSent</c> is true when that file changed after it was
    /// saved. Only the session's owner can read it.
    /// </summary>
    [HttpGet("{id}/large-inputs/{fileId}")]
    public async Task<IActionResult> GetLargeInput(Guid id, string fileId)
    {
        var session = await GetOwnedSessionAsync(id);
        if (session is null || _largeInputs is null)
        {
            return NotFound();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var content = await _largeInputs.ReadAsync(fileId, tenantId, userId, id.ToString(), HttpContext.RequestAborted);
        return content is null
            ? NotFound(new { code = "large_input_not_found", message = "The saved message was not found; it may have expired." })
            : Ok(new { fileId, characters = content.Text.Length, text = content.Text, modifiedSinceSent = content.ModifiedSinceSent });
    }

    /// <summary>
    /// <c>DELETE api/lari/sessions/{id}</c>: deletes a conversation together with its saved long messages and any CLI session state.
    /// </summary>
    /// <param name="id">Identifier of the conversation.</param>
    /// <returns>204 on success; 404 when the conversation is not the caller's.</returns>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        await _sessionStore.DeleteAsync(id, tenantId, HttpContext.RequestAborted);
        if (_largeInputs is not null)
        {
            // The saved long messages of a deleted conversation go with it.
            await _largeInputs.DeleteSessionAsync(
                tenantId, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty, id.ToString(), HttpContext.RequestAborted);
        }

        if (_cliSessions is not null) await _cliSessions.ForgetAsync(tenantId, id.ToString(), HttpContext.RequestAborted);
        return NoContent();
    }

    private async ValueTask<ChatSession?> GetOwnedSessionAsync(Guid id)
    {
        var session = await _sessionStore.GetAsync(id, User.FindFirstValue(LariClaimTypes.TenantId) ?? "default", HttpContext.RequestAborted);
        if (session is null)
        {
            return null;
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        return session.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(session.UserId)
                || session.UserId.Equals(userId, StringComparison.Ordinal))
            ? session
            : null;
    }

    private static HistoryPresentation ToHistoryPresentation(ChatMessageRecord message, IReadOnlySet<string> expiredFiles)
    {
        var storedContent = message.Content ?? string.Empty;
        if (message.Role != ChatRole.User)
        {
            return new HistoryPresentation(storedContent, Array.Empty<HistoryAttachment>(), null);
        }

        const string manifestMarker = "--- ATTACHED FILES CONTEXT ---";
        const string userMessageMarker = "User Message:";
        var manifestStart = storedContent.IndexOf(manifestMarker, StringComparison.Ordinal);
        // The user's text is appended after the manifest and may itself
        // contain "User Message:". Locate the protocol marker immediately
        // after the final file block instead of taking the last textual match,
        // otherwise a reload could truncate or rewrite the user's message.
        var lastFileBlockEnd = storedContent.LastIndexOf(
            "--- END OF FILE ---",
            StringComparison.Ordinal);
        var userMessageStart = lastFileBlockEnd >= 0
            ? storedContent.IndexOf(userMessageMarker, lastFileBlockEnd, StringComparison.Ordinal)
            : -1;
        if (manifestStart < 0 || userMessageStart <= manifestStart)
        {
            return WithLargeInput(storedContent, Array.Empty<HistoryAttachment>(), message, expiredFiles);
        }

        // A long inline attachment text is a saved-as-file notice inside the manifest; its own File: and FileId: lines are not attachments.
        var manifest = LargeInputNotice.Strip(storedContent[manifestStart..userMessageStart]);
        var attachments = new List<HistoryAttachment>();
        string? fileName = null;
        string? fileId = null;
        string? contentType = null;
        long? sizeBytes = null;
        long? lineCount = null;

        void FlushAttachment()
        {
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                attachments.Add(new HistoryAttachment(fileName, fileId, sizeBytes, lineCount, contentType));
            }

            fileName = null;
            fileId = null;
            contentType = null;
            sizeBytes = null;
            lineCount = null;
        }

        foreach (var rawLine in manifest.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.StartsWith("File: ", StringComparison.Ordinal))
            {
                FlushAttachment();
                fileName = line[6..].Trim();
            }
            else if (line.StartsWith("FileId: ", StringComparison.Ordinal))
            {
                fileId = line[8..].Trim();
            }
            else if (line.StartsWith("ContentType: ", StringComparison.Ordinal))
            {
                contentType = line[13..].Trim();
            }
            else if (line.StartsWith("Size: ", StringComparison.Ordinal))
            {
                var value = line[6..].TrimEnd().Replace(" bytes", string.Empty, StringComparison.OrdinalIgnoreCase);
                if (long.TryParse(value, out var parsedSize)) sizeBytes = parsedSize;
            }
            else if (line.StartsWith("Lines: ", StringComparison.Ordinal)
                && long.TryParse(line[7..].Trim(), out var parsedLines))
            {
                lineCount = parsedLines;
            }
        }
        FlushAttachment();

        var visibleMessage = storedContent[(userMessageStart + userMessageMarker.Length)..]
            .TrimStart('\r', '\n');
        return WithLargeInput(visibleMessage, attachments, message, expiredFiles);
    }

    /// <summary>
    /// A message that is, as a whole, a saved-as-file notice is shown as its preview plus the facts about the file. A short message
    /// that merely quotes a notice somewhere in its text is an ordinary message. The delivery shown is the one the agent of that turn
    /// got (recorded with the message), and a file the retention removed is reported as expired.
    /// </summary>
    private static HistoryPresentation WithLargeInput(
        string content,
        IReadOnlyList<HistoryAttachment> attachments,
        ChatMessageRecord message,
        IReadOnlySet<string> expiredFiles)
    {
        if (!LargeInputNotice.TryParseAt(content, 0, out var notice, out var start, out var end)
            || start != 0
            || !string.IsNullOrWhiteSpace(content[end..]))
        {
            return new HistoryPresentation(content, attachments, null);
        }

        var expired = expiredFiles.Contains(notice.FileId);
        var delivery = message.Metadata.TryGetValue(LargeInputNotice.DeliveryMetadataKey, out var recorded)
            && Enum.TryParse<LargeInputDelivery>(recorded, out var recordedDelivery)
                ? recordedDelivery
                : notice.Delivery;
        return new HistoryPresentation(notice.Preview, attachments, new HistoryLargeInput(
            notice.FileId,
            notice.FileName,
            notice.Characters,
            notice.Lines,
            notice.ApproxTokens,
            notice.Preview.Length,
            (expired ? LargeInputDelivery.Expired : delivery).ToString(),
            expired));
    }

    /// <summary>The ids of the saved messages of this conversation whose file is gone (the retention removed it).</summary>
    private async Task<IReadOnlySet<string>> FindExpiredAsync(IEnumerable<ChatMessageRecord> messages, Guid sessionId)
    {
        var expired = new HashSet<string>(StringComparer.Ordinal);
        if (_largeInputs is null) return expired;
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        foreach (var message in messages.Where(message => message.Role == ChatRole.User))
        {
            foreach (var fileId in LargeInputNotice.FileIds(message.Content))
            {
                if (!await _largeInputs.ExistsAsync(fileId, tenantId, userId, sessionId.ToString(), HttpContext.RequestAborted))
                    expired.Add(fileId);
            }
        }

        return expired;
    }

    private sealed record HistoryPresentation(
        string Content,
        IReadOnlyList<HistoryAttachment> Attachments,
        HistoryLargeInput? LargeInput);

    private sealed record HistoryLargeInput(
        string FileId,
        string FileName,
        long Characters,
        long Lines,
        long ApproxTokens,
        int PreviewCharacters,
        string Delivery,
        bool Expired);

    private sealed record HistoryAttachment(
        string FileName,
        string? FileId,
        long? SizeBytes,
        long? LineCount,
        string? ContentType);
}

/// <summary>Body of <c>POST api/lari/sessions</c>.</summary>
/// <param name="Title">Optional conversation title.</param>
/// <param name="AgentId">Optional default agent; it must exist for the tenant.</param>
/// <param name="TenantId">Not used: the tenant always comes from the caller's claim.</param>
public record CreateSessionRequest(string? Title, Guid? AgentId, string? TenantId);

/// <summary>Body of <c>PATCH api/lari/sessions/{id}</c>.</summary>
/// <param name="Title">New name; trimmed, 1 to <see cref="SessionsController.MaxTitleLength"/> characters.</param>
public record RenameSessionRequest(string? Title);
