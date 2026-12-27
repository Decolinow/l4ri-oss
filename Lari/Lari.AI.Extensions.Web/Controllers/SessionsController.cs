using Lari.AI.Api.Hubs;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Paging;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Storage.Ports;
using System.Text.Json;
using System.Collections.Concurrent;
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

    /// <summary>The most messages one history request can ask for (<c>limit</c>), and the page size of a request with <c>after</c>.</summary>
    public const int MaxHistoryPage = 200;

    /// <summary>The number of conversations a list returns when the caller does not ask for a size (100, as before).</summary>
    public const int DefaultListPage = 100;

    /// <summary>The most conversations one list request may ask for.</summary>
    public const int MaxListPage = 500;

    /// <summary>The largest <c>offset</c> a list request may use; a deeper page is read with the <c>cursor</c>.</summary>
    public const int MaxListOffset = 10_000;

    /// <summary>The most answers one conversation can have rated.</summary>
    public const int MaxRatedAnswers = 500;

    private const string PinnedCursorPrefix = "p~";

    private readonly IChatSessionStore _sessionStore;
    private readonly IChatMessageStore _messageStore;
    private readonly IAgentRegistry _agentRegistry;
    private readonly IAgentRunEventStore _eventStore;
    private readonly Lari.AI.Runtime.Agents.Execution.Cli.CliSessionCleanup? _cliSessions;
    private readonly ILargeInputStore? _largeInputs;
    private readonly IUserMediaStore? _userMedia;
    private readonly IRunStore? _runStore;
    private readonly Lari.AI.Runtime.Runs.Application.RunSessionCleanup? _runCleanup;
    private readonly IDistributedLockService? _locks;
    private readonly ISecurityAuditStore? _audit;

    /// <summary>Builds the controller.</summary>
    /// <param name="sessionStore">Store of the conversations.</param>
    /// <param name="messageStore">Store of the messages, read for the history.</param>
    /// <param name="agentRegistry">Resolves agent names and checks the agent a conversation is created with.</param>
    /// <param name="eventStore">Store of the run events, read for the durable event history.</param>
    /// <param name="cliSessions">Optional cleanup of CLI agent sessions; when set, deleting a conversation also makes it forget the conversation.</param>
    /// <param name="largeInputs">Optional store of messages saved as files because they were too long; without it those routes answer 404 and deletes skip their cleanup.</param>
    /// <param name="userMedia">Optional user media store used to refresh attachment lifecycle states.</param>
    /// <param name="runStore">Optional run store; without it no conversation reads as having a run in progress.</param>
    /// <param name="runCleanup">Optional cleanup of the per-run records (steps, checkpoints, artifact records, events, runs) of a deleted conversation; without it only the events and the runs are removed.</param>
    /// <param name="locks">Optional lock across replicas, which keeps a discard and a new run of one conversation apart.</param>
    /// <param name="audit">Optional security audit store; a discard of history is recorded in it.</param>
    public SessionsController(
        IChatSessionStore sessionStore,
        IChatMessageStore messageStore,
        IAgentRegistry agentRegistry,
        IAgentRunEventStore eventStore,
        Lari.AI.Runtime.Agents.Execution.Cli.CliSessionCleanup? cliSessions = null,
        ILargeInputStore? largeInputs = null,
        IUserMediaStore? userMedia = null,
        IRunStore? runStore = null,
        Lari.AI.Runtime.Runs.Application.RunSessionCleanup? runCleanup = null,
        IDistributedLockService? locks = null,
        ISecurityAuditStore? audit = null)
    {
        _locks = locks;
        _audit = audit;
        _runCleanup = runCleanup;
        _runStore = runStore;
        _largeInputs = largeInputs;
        _userMedia = userMedia;
        _sessionStore = sessionStore;
        _messageStore = messageStore;
        _agentRegistry = agentRegistry;
        _eventStore = eventStore;
        _cliSessions = cliSessions;
    }

    /// <summary>
    /// <c>GET api/lari/sessions</c>: the caller's conversations in their tenant, the pinned ones first and then the others, each group
    /// newest first. Archived conversations are left out unless <paramref name="archived"/> asks for them.
    /// </summary>
    /// <param name="limit">Optional page size, 1 to <see cref="MaxListPage"/>; the default is <see cref="DefaultListPage"/>.</param>
    /// <param name="offset">How many conversations (newest first) to skip; 0 to <see cref="MaxListOffset"/>. Kept for older clients: a client that pages should send <paramref name="cursor"/>.</param>
    /// <param name="cursor">The opaque <c>X-Lari-Next-Cursor</c> of the previous page; cannot be combined with <paramref name="offset"/>.</param>
    /// <param name="archived"><c>true</c> lists only the archived conversations.</param>
    /// <returns>
    /// 200 with an array of <c>{ id, tenantId, createdAt, userId, title, pinnedAt, archivedAt, defaultAgentId, agentName, metadata, totalUsage, totalCost, currency, modelUsage,
    /// embeddingTokens, embeddingCost }</c>; <c>agentName</c> is set only when the default agent is visible to the tenant. The headers <c>X-Lari-Has-More</c>,
    /// <c>X-Lari-Next-Cursor</c> and <c>X-Lari-Next-Offset</c> say when more conversations exist and where the next page starts.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int? limit = null, [FromQuery] int offset = 0, [FromQuery] string? cursor = null, [FromQuery] bool archived = false)
    {
        if (limit is < 1 or > MaxListPage || offset < 0 || offset > MaxListOffset)
        {
            return BadRequest(new { message = $"The list limit must be between 1 and {MaxListPage} and the offset between 0 and {MaxListOffset}." });
        }

        UsagePageCursor? after = null;
        var afterPinned = false;
        if (cursor is not null)
        {
            // A cursor taken inside the pinned group says so, because that group comes before every other conversation.
            afterPinned = cursor.StartsWith(PinnedCursorPrefix, StringComparison.Ordinal);
            if (offset != 0 || !KeysetCursorToken.TryDecode(afterPinned ? cursor[PinnedCursorPrefix.Length..] : cursor, out after))
            {
                return BadRequest(new { message = "The cursor must be the X-Lari-Next-Cursor of a previous page, and cannot be combined with an offset." });
            }
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        // One conversation more than the page is read, only to know whether the list goes on.
        var pageSize = limit ?? DefaultListPage;
        // Every paging style reads the same order: pinned first, then (created, id) descending. An offset (older clients) reads and
        // drops the conversations before it, which is why it is bounded.
        var wanted = offset + pageSize + 1;
        var read = new List<ChatSession>();
        if (after is null || afterPinned)
        {
            read.AddRange(await _sessionStore.ListUserSectionPageAsync(
                tenantId, userId, pinned: true, archived, after, wanted, HttpContext.RequestAborted));
        }

        if (read.Count < wanted)
        {
            read.AddRange(await _sessionStore.ListUserSectionPageAsync(
                tenantId, userId, pinned: false, archived, afterPinned ? null : after, wanted - read.Count, HttpContext.RequestAborted));
        }

        read.RemoveRange(0, Math.Min(offset, read.Count));
        var listHasMore = read.Count > pageSize;
        IReadOnlyList<ChatSession> sessions = listHasMore ? read.Take(pageSize).ToArray() : read;
        Response.Headers["X-Lari-Has-More"] = listHasMore ? "true" : "false";
        if (listHasMore)
        {
            var last = sessions[^1];
            Response.Headers["X-Lari-Next-Cursor"] =
                (last.PinnedAt is null ? string.Empty : PinnedCursorPrefix) + KeysetCursorToken.Encode(last.CreatedAt, last.Id);
            if (cursor is null)
            {
                Response.Headers["X-Lari-Next-Offset"] = (offset + pageSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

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
            session.PinnedAt,
            session.ArchivedAt,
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
    /// Renames, pins or archives a conversation: the body names what to change. A title is trimmed and must be 1 to
    /// <see cref="MaxTitleLength"/> characters. Archiving unpins and pinning unarchives. Only the owner can change it; another
    /// user's or tenant's conversation answers 404, like the other session routes. 400 when the body changes nothing or asks to
    /// pin and archive at once.
    /// </summary>
    [HttpPatch("{id}")]
    public async Task<IActionResult> Rename(Guid id, [FromBody] RenameSessionRequest request)
    {
        var changesListState = request?.Pinned is not null || request?.Archived is not null;
        var title = request?.Title?.Trim();
        if ((request?.Title is not null || !changesListState) && string.IsNullOrEmpty(title))
        {
            return BadRequest(new { message = "The conversation name cannot be blank." });
        }

        if (title?.Length > MaxTitleLength)
        {
            return BadRequest(new { message = $"The conversation name can have at most {MaxTitleLength} characters." });
        }

        if (request is { Pinned: true, Archived: true })
        {
            return BadRequest(new { message = "A conversation cannot be pinned and archived at the same time." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        ChatSession? changed = session;
        if (changesListState)
        {
            changed = await _sessionStore.SetListStateAsync(id, tenantId, request!.Pinned, request.Archived, HttpContext.RequestAborted);
        }

        if (changed is not null && title is not null)
        {
            changed = await _sessionStore.RenameAsync(id, tenantId, title, HttpContext.RequestAborted);
        }

        return changed is null ? NotFound() : Ok(changed);
    }

    /// <summary>
    /// <c>PUT api/lari/sessions/{id}/runs/{runId}/feedback</c>: rates the answer a run gave in the conversation, or removes the
    /// rating. 204 on success; 400 for a rating that is not <c>up</c>, <c>down</c> or null; 404 when the conversation is not the
    /// caller's or the run is not one of it; 409 when the conversation already holds <see cref="MaxRatedAnswers"/> ratings.
    /// </summary>
    [HttpPut("{id}/runs/{runId:guid}/feedback")]
    public async Task<IActionResult> SetAnswerFeedback(Guid id, Guid runId, [FromBody] AnswerFeedbackRequest request)
    {
        var rating = request.Rating;
        if (rating is not (null or AnswerFeedback.Up or AnswerFeedback.Down))
        {
            return BadRequest(new { message = "The rating must be up, down or null." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        if (_runStore is not null)
        {
            var run = await _runStore.GetAsync(new Lari.AI.Core.Runs.Domain.AgentRunId(runId), tenantId, HttpContext.RequestAborted);
            if (run is null || !string.Equals(run.SessionId, id.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return NotFound();
            }
        }

        if (rating is not null && session.FeedbackFor(runId) is null && session.AnswerFeedback.Count >= MaxRatedAnswers)
        {
            return Conflict(new { message = $"A conversation can have at most {MaxRatedAnswers} rated answers." });
        }

        return await _sessionStore.SetAnswerFeedbackAsync(id, tenantId, runId, rating, HttpContext.RequestAborted)
            ? NoContent()
            : NotFound();
    }

    /// <summary>
    /// <c>GET api/lari/sessions/{id}/history</c>: the user and assistant messages of a conversation, in the order the message store returns them. Recalled-memory messages and
    /// empty messages are left out; an assistant message with no text is kept when it carries content parts (a pending approval) or media parts (a published result).
    /// </summary>
    /// <param name="id">Identifier of the conversation.</param>
    /// <param name="after">Optional cursor: only messages whose <c>sequence</c> is greater (0 or more; otherwise 400), oldest first, for polling.</param>
    /// <param name="before">Optional cursor: only messages whose <c>sequence</c> is less (1 or more; otherwise 400), the newest of them, oldest first; how a client loads the page before the one it holds.</param>
    /// <param name="limit">Optional page size, 1 to <see cref="MaxHistoryPage"/>; the default is 50 without <paramref name="after"/> (the newest messages) and <see cref="MaxHistoryPage"/> with it.</param>
    /// <returns>
    /// 200 with an array of <c>{ id, role, content, createdAt, runId, attachments, sequence, correlationId, mediaParts, largeInput }</c>. The attached-files manifest is stripped from a
    /// user message and returned as <c>attachments</c>; a message saved as a file shows its preview and a <c>largeInput</c> description. The headers <c>X-Lari-Has-More</c> (<c>true</c> when
    /// older messages than the page exist, or newer ones with <paramref name="after"/>) and <c>X-Lari-Next-Before</c> (the <c>sequence</c> to pass as <paramref name="before"/> for the previous page) say what the page leaves out. 404 when the conversation is not the caller's.
    /// </returns>
    [HttpGet("{id}/history")]
    public async Task<IActionResult> GetHistory(Guid id, [FromQuery] long? after = null, [FromQuery] int? limit = null, [FromQuery] long? before = null)
    {
        if (after is < 0)
        {
            return BadRequest(new { message = "The history cursor must be 0 or more." });
        }

        if (before is < 1)
        {
            return BadRequest(new { message = "The history cursor before must be 1 or more." });
        }

        if (after is not null && before is not null)
        {
            return BadRequest(new { message = "Use either after or before, not both." });
        }

        if (limit is < 1 or > MaxHistoryPage)
        {
            return BadRequest(new { message = $"The history limit must be between 1 and {MaxHistoryPage}." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        // One message more than the page is read, only to know whether the page leaves messages out.
        var pageSize = limit ?? (after is null ? 50 : MaxHistoryPage);
        var read = after is { } cursor
            ? await _messageStore.GetAfterAsync(id, tenantId, cursor, pageSize + 1, HttpContext.RequestAborted)
            : before is { } beforeCursor
                ? await _messageStore.GetBeforeAsync(id, tenantId, beforeCursor, pageSize + 1, HttpContext.RequestAborted)
                : await _messageStore.GetHistoryAsync(id, tenantId, pageSize + 1, HttpContext.RequestAborted);
        var hasMore = read.Count > pageSize;
        // Going forward the extra message is the last one; otherwise it is the oldest.
        IReadOnlyList<ChatMessageRecord> messages = !hasMore ? read : after is not null ? read.Take(pageSize).ToArray() : read.Skip(1).ToArray();
        Response.Headers["X-Lari-Has-More"] = hasMore ? "true" : "false";
        if (after is null && hasMore && messages.Count > 0)
        {
            Response.Headers["X-Lari-Next-Before"] = messages[0].Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var expiredFiles = await FindExpiredAsync(messages, id);
        var mediaStates = await FindMediaStatesAsync(messages, tenantId);
        var history = messages
            // An assistant message may have no text while it is waiting for approval, but its AIContents still contain the
            // FunctionCallContent required to render and resume that approval after a browser reload; a published result may have
            // only media. SessionHistory keeps both.
            .Where(SessionHistory.IsVisible)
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
                    // The owner's rating of the answer ("up" or "down"); null when it has none.
                    feedback = message.Role != ChatRole.User && message.RunId is { } ratedRun ? session.FeedbackFor(ratedRun) : null,
                    attachments = presentation.Attachments,
                    // The message's cursor in its conversation (a client polls with after={sequence}); an order, not a count.
                    sequence = message.Sequence,
                    // Set on a message a host module published (the job id); null otherwise.
                    correlationId = SessionMessageWire.CorrelationOf(message),
                    // The files a published message carries (never bytes); null when there are none. The rest of the metadata is not exposed.
                    mediaParts = HistoryMediaParts(message, mediaStates),
                    // Present when the message was too long for the model and was saved as a file; the content is then the
                    // preview, and the full text is read from GET {id}/large-inputs/{fileId} on demand.
                    largeInput = presentation.LargeInput,
                    // Set on a spoken message: it stays voice wherever it is shown or sent again.
                    inputOrigin = SessionMessageWire.InputOriginOf(message),
                    voiceAudioId = SessionMessageWire.VoiceAudioIdOf(message)
                };
            });
        return Ok(history);
    }

    private async Task<IReadOnlyDictionary<string, MediaPartState>> FindMediaStatesAsync(IReadOnlyList<ChatMessageRecord> messages, string tenantId)
    {
        var states = new ConcurrentDictionary<string, MediaPartState>(StringComparer.Ordinal);
        if (_userMedia is null) return states;
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var mediaIds = messages.Where(SessionHistory.IsVisible)
            .SelectMany(message => message.Metadata.TryGetValue(ChatMessageKinds.MediaPartsKey, out var value) ? MediaPart.Parse(value) : [])
            .Select(part => part.MediaId).Distinct(StringComparer.Ordinal);
        await Parallel.ForEachAsync(mediaIds, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = HttpContext.RequestAborted }, async (mediaId, cancellationToken) =>
        {
            var record = await _userMedia.GetRecordAsync(tenantId, userId, mediaId, cancellationToken);
            if (record is null) return;
            states[mediaId] = record.State switch
            {
                UserMediaState.Available => MediaPartState.Available,
                UserMediaState.Expired => MediaPartState.Expired,
                _ => MediaPartState.Deleted
            };
        });
        return states;
    }

    private JsonElement? HistoryMediaParts(ChatMessageRecord message, IReadOnlyDictionary<string, MediaPartState> states)
    {
        if (!message.Metadata.TryGetValue(ChatMessageKinds.MediaPartsKey, out var json)) return null;
        var parts = MediaPart.Parse(json);
        if (parts.Count == 0) return null;
        // Without a record the stored state stands, except past the expiry: a purged tombstone must not read as available again.
        var now = DateTimeOffset.UtcNow;
        return JsonSerializer.SerializeToElement(parts.Select(part => part with
        {
            State = states.TryGetValue(part.MediaId, out var state) ? state : part.ExpiresAt <= now ? MediaPartState.Expired : part.State
        }), MediaPart.JsonOptions);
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
        if (limit is < 1 or > 20_000)
        {
            return BadRequest(new { message = "History event limit must be between 1 and 20000." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        // The newest events are returned (a reloaded screen shows the end of the conversation); one more is read to know whether older ones exist.
        var newest = await _eventStore.GetBySessionNewestAsync(session.TenantId, id.ToString(), limit + 1, HttpContext.RequestAborted);
        var truncated = newest.Count > limit;
        var events = truncated ? newest.Skip(newest.Count - limit).ToArray() : newest;
        Response.Headers["X-Lari-Truncated"] = truncated ? "true" : "false";
        return Ok(Lari.AI.Api.Serialization.RunEventWireCasing.Normalize(events));
    }

    /// <summary>
    /// <c>GET api/lari/sessions/{id}/active-run</c>: the run that is answering the conversation right now, so a screen that was reloaded
    /// or opened later can follow it with <c>SubscribeRun</c>. A run that waits for a person is not one: the history shows it.
    /// </summary>
    /// <param name="id">Identifier of the conversation.</param>
    /// <returns>200 <c>{ runId, state, input, createdAt }</c>; 204 when no run is in progress; 404 when the conversation is not the caller's.</returns>
    [HttpGet("{id}/active-run")]
    public async Task<IActionResult> GetActiveRun(Guid id)
    {
        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var run = _runStore is null
            ? null
            : await SessionActivity.FindWorkingRunAsync(
                _runStore, _eventStore, User.FindFirstValue(LariClaimTypes.TenantId) ?? "default",
                User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty, id.ToString(), HttpContext.RequestAborted);
        return run is null
            ? NoContent()
            // A preview that begins with the attachment manifest holds nothing the person typed.
            : Ok(new
            {
                runId = run.Id.Value,
                state = run.State.ToString(),
                input = run.InputPreview is { } preview && !preview.StartsWith("--- ATTACHED FILES CONTEXT ---", StringComparison.Ordinal) ? preview : string.Empty,
                createdAt = run.CreatedAt
            });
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
    /// <c>DELETE api/lari/sessions/{id}</c>: deletes a conversation together with its runs, run events, run steps, checkpoints, artifact records, saved long messages and any CLI session state.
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

        // The runs and their events hold the answer text, the tool arguments and the tool results; the usage ledger keeps only the billing aggregates.
        if (_runCleanup is not null)
        {
            await _runCleanup.DeleteSessionAsync(tenantId, id.ToString(), HttpContext.RequestAborted);
        }
        else
        {
            await _eventStore.DeleteBySessionAsync(tenantId, id.ToString(), HttpContext.RequestAborted);
            if (_runStore is not null) await _runStore.DeleteBySessionAsync(tenantId, id.ToString(), HttpContext.RequestAborted);
        }

        if (_cliSessions is not null) await _cliSessions.ForgetAsync(tenantId, id.ToString(), HttpContext.RequestAborted);
        return NoContent();
    }

    /// <summary>
    /// <c>POST api/lari/sessions/{id}/history/discard</c>: discards the end of a conversation so that it can be asked again or changed.
    /// The body names a stored message (<c>messageId</c>) or a run (<c>runId</c>), not both. A user message or a run discards its whole turn
    /// and everything after it; an answer discards everything after the question it answers, which is kept. The records of the discarded
    /// runs, their saved long messages and ratings and any CLI session state go with the messages; usage totals stay. It cannot be undone.
    /// </summary>
    /// <param name="id">Identifier of the conversation.</param>
    /// <param name="request">The message or the run to discard from.</param>
    /// <returns>
    /// 200 <c>{ messages, runs }</c> with what was removed; 400 without exactly one of the two ids; 404 when the conversation is not the
    /// caller's or holds no such message or run; 409 (<c>conversation_busy</c>) while a run of it is working; 501 when the message store of
    /// the host cannot delete messages; 503 (<c>conversation_claim_unavailable</c>) when the conversation could not be reserved.
    /// </returns>
    [HttpPost("{id}/history/discard")]
    public async Task<IActionResult> DiscardHistory(Guid id, [FromBody] DiscardHistoryRequest request)
    {
        if (request.MessageId.HasValue == request.RunId.HasValue)
        {
            return BadRequest(new { message = "Give either messageId or runId." });
        }

        var session = await GetOwnedSessionAsync(id);
        if (session is null)
        {
            return NotFound();
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        // The same claim a new run takes, so no run can start while the history is being cut.
        await using var claim = await SessionActivity.ClaimAsync(_locks, session.TenantId, id, HttpContext.RequestAborted);
        if (claim is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                code = "conversation_claim_unavailable",
                message = "The conversation could not be reserved right now. Try again."
            });
        }

        if (_runStore is not null && await SessionActivity.FindWorkingRunAsync(
                _runStore, _eventStore, session.TenantId, userId, id.ToString(), HttpContext.RequestAborted) is { } busy)
        {
            return Conflict(new
            {
                code = "conversation_busy",
                message = "This conversation is still answering. Wait for it to finish or stop it.",
                runId = busy.Id.Value
            });
        }

        var discard = new Lari.AI.Runtime.Conversations.Application.ConversationHistoryDiscard(
            _sessionStore, _messageStore, _runStore, _runCleanup, _largeInputs, _cliSessions);
        Lari.AI.Runtime.Conversations.Application.ConversationDiscardResult? result;
        try
        {
            // Once it starts it runs to the end: a closed connection must not leave half a turn behind.
            result = await discard.DiscardAsync(session, request.MessageId, request.RunId, CancellationToken.None);
        }
        catch (NotSupportedException)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host cannot discard messages." });
        }

        if (result is null)
        {
            return NotFound();
        }

        if (_audit is not null)
        {
            await _audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(),
                    session.TenantId,
                    userId,
                    id.ToString(),
                    SecurityAuditAction.ConversationHistoryDiscarded,
                    JsonSerializer.Serialize(new { messages = result.Messages, runs = result.Runs }),
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        }

        return Ok(new { messages = result.Messages, runs = result.Runs });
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

/// <summary>Body of <c>PUT api/lari/sessions/{id}/runs/{runId}/feedback</c>.</summary>
/// <param name="Rating"><c>up</c>, <c>down</c> or <c>null</c> to remove the rating.</param>
public record AnswerFeedbackRequest(string? Rating);

/// <summary>Body of <c>PATCH api/lari/sessions/{id}</c>.</summary>
/// <param name="Title">New name; trimmed, 1 to <see cref="SessionsController.MaxTitleLength"/> characters. Omit to keep the name.</param>
/// <param name="Pinned">Pin or unpin; omit to keep it.</param>
/// <param name="Archived">Archive or restore; omit to keep it.</param>
public record RenameSessionRequest(string? Title, bool? Pinned = null, bool? Archived = null);

/// <summary>Body of <c>POST api/lari/sessions/{id}/history/discard</c>: a stored message or a run, not both.</summary>
/// <param name="MessageId">The stored message to discard from.</param>
/// <param name="RunId">The run whose turn, and everything after it, is discarded.</param>
public record DiscardHistoryRequest(Guid? MessageId = null, Guid? RunId = null);
