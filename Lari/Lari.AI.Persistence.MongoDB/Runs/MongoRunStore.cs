using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Identity;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Runs;

/// <summary>
/// The document stored in <c>agent_runs</c> for one run: the <see cref="AgentRun"/> fields plus the (unused by this store) <see cref="Steps"/> list,
/// converted with <see cref="FromAgentRun"/> and <see cref="ToAgentRun"/>. <c>Id</c> maps to <c>_id</c> by convention.
/// </summary>
/// <param name="Id">The run id.</param>
/// <param name="AgentId">The agent that runs.</param>
/// <param name="VersionId">The agent version the run was accepted with.</param>
/// <param name="State">The current lifecycle state.</param>
/// <param name="Input">The user input in the form the model receives.</param>
/// <param name="TenantId">The owning tenant; every query of the store is scoped by it.</param>
/// <param name="CreatedAt">When the run was created (UTC).</param>
// Document record to include Steps since AgentRun record is minimal
public sealed record MongoAgentRun(
    AgentRunId Id,
    AgentId AgentId,
    AgentVersionId VersionId,
    AgentRunState State,
    string Input,
    string TenantId,
    DateTimeOffset CreatedAt)
{
    /// <summary>Name of the agent when the run was created; <see langword="null"/> for runs created before the field existed.</summary>
    public string? AgentName { get; init; }
    /// <summary>First characters of the plain user message, used by the run history text search.</summary>
    public string? InputPreview { get; init; }
    /// <summary>Whether the run ever asked for a tool-call approval; stays true after the checkpoint is cleared.</summary>
    public bool HadApproval { get; init; }
    /// <summary>The brand the run was pinned to; <see langword="null"/> when none and for documents written before the field existed.</summary>
    public string? BrandId { get; init; }
    /// <summary>See <see cref="AgentRun.PermissionCeiling"/>.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }
    /// <summary>The chat session the run belongs to; <see langword="null"/> for a one-off run and for a delegated child.</summary>
    public string? SessionId { get; init; }
    /// <summary>The user the run acts for; empty for a run started by the system.</summary>
    public string UserId { get; init; } = string.Empty;
    /// <summary>See <see cref="AgentRun.UserName"/>.</summary>
    public string? UserName { get; init; }
    /// <summary>When execution began; <see langword="null"/> while the run is queued.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>When the run reached a terminal state; <see langword="null"/> while it is active.</summary>
    public DateTimeOffset? CompletedAt { get; init; }
    /// <summary>The failure message of a failed run; <see langword="null"/> otherwise.</summary>
    public string? ErrorMessage { get; init; }
    /// <summary>How the run executes; <c>Auto</c> by default.</summary>
    public AgentRunExecutionMode ExecutionMode { get; init; } = AgentRunExecutionMode.Auto;
    /// <summary>The chat client (provider module) resolved when the run was accepted; <see langword="null"/> when the host default applies.</summary>
    public string? ResolvedChatClientName { get; init; }
    /// <summary>The model id resolved together with <see cref="ResolvedChatClientName"/>.</summary>
    public string? ResolvedModelId { get; init; }
    /// <summary>The paused tool-call round, present while the run waits for an approval or a delegation.</summary>
    public ToolCallCheckpoint? ToolCallCheckpoint { get; init; }
    /// <summary>Last heartbeat of the worker that holds the run's lease; <see langword="null"/> when never processed under a lease.</summary>
    public DateTimeOffset? LastHeartbeatAt { get; init; }
    /// <summary>Ids of the files attached to an external CLI agent run; empty by default.</summary>
    public IReadOnlyList<string> AttachmentFileIds { get; init; } = [];
    /// <summary>The media attached by id (references, no bytes); empty by default and for documents written before the field existed.</summary>
    public IReadOnlyList<Lari.AI.Core.UserMedia.Domain.MediaReference> MediaReferences { get; init; } = [];
    /// <summary>Whether someone can answer the run's questions; false in documents written before the field existed.</summary>
    public bool AllowsUserQuestions { get; init; }
    /// <summary>The per-run temperature override; <see langword="null"/> when none.</summary>
    public float? TemperatureOverride { get; init; }
    /// <summary>Whether the run may use batch processing; false in documents written before the field existed.</summary>
    public bool BatchProcessing { get; init; }

    /// <summary>See <see cref="AgentRun.RequireApprovalForChanges"/>.</summary>
    public bool RequireApprovalForChanges { get; init; }
    /// <summary>See <see cref="AgentRun.InputOrigin"/>; typed in documents written before the field existed.</summary>
    public InputOrigin InputOrigin { get; init; }
    /// <summary>See <see cref="AgentRun.Channel"/>.</summary>
    public string? Channel { get; init; }
    /// <summary>See <see cref="AgentRun.VoiceAudioId"/>.</summary>
    public string? VoiceAudioId { get; init; }

    /// <summary>See <see cref="AgentRun.ModelContext"/>.</summary>
    public string? ModelContext { get; init; }
    /// <summary>The run that delegated to this one; <see langword="null"/> for a top-level run.</summary>
    public AgentRunId? ParentRunId { get; init; }
    /// <summary>The top-level run of the delegation tree; <see langword="null"/> for a top-level run.</summary>
    public AgentRunId? RootRunId { get; init; }
    /// <summary>Number of delegation hops from the root run; 0 for a top-level run.</summary>
    public int DelegationDepth { get; init; }
    /// <summary>Agent ids from the root run's agent down to this run's agent; empty for a top-level run.</summary>
    public IReadOnlyList<AgentId> DelegationChain { get; init; } = [];
    /// <summary>Chat client a delegated child inherited from its parent when its own agent defines none.</summary>
    public string? ParentChatClientName { get; init; }
    /// <summary>Model paired with <see cref="ParentChatClientName"/>.</summary>
    public string? ParentModelId { get; init; }
    /// <summary>Steps embedded in the run document. <see cref="FromAgentRun"/> does not populate it and <see cref="ToAgentRun"/> ignores it: <see cref="MongoRunStore.AppendStepAsync"/> stores steps in the separate <c>run_steps</c> collection.</summary>
    public List<RunStep> Steps { get; init; } = new();

    /// <summary>The highest fencing token recorded for the run; absent in documents written before fencing existed.</summary>
    public long FencingToken { get; init; }

    /// <summary>Builds the document from a run, copying every field (the <see cref="Steps"/> list stays empty).</summary>
    /// <param name="run">The run to convert.</param>
    /// <returns>The document form of <paramref name="run"/>.</returns>
    public static MongoAgentRun FromAgentRun(AgentRun run) => new(
        run.Id, run.AgentId, run.VersionId, run.State, run.Input, run.TenantId, run.CreatedAt)
    {
        AgentName = run.AgentName,
        InputPreview = run.InputPreview,
        HadApproval = run.HadApproval,
        BrandId = run.BrandId,
        PermissionCeiling = run.PermissionCeiling,
        SessionId = run.SessionId,
        UserId = run.UserId,
        UserName = run.UserName,
        StartedAt = run.StartedAt,
        CompletedAt = run.CompletedAt,
        ErrorMessage = run.ErrorMessage,
        ExecutionMode = run.ExecutionMode,
        ResolvedChatClientName = run.ResolvedChatClientName,
        ResolvedModelId = run.ResolvedModelId,
        ToolCallCheckpoint = run.ToolCallCheckpoint,
        LastHeartbeatAt = run.LastHeartbeatAt,
        AttachmentFileIds = run.AttachmentFileIds,
        MediaReferences = run.MediaReferences,
        AllowsUserQuestions = run.AllowsUserQuestions,
        TemperatureOverride = run.TemperatureOverride,
        BatchProcessing = run.BatchProcessing,
        RequireApprovalForChanges = run.RequireApprovalForChanges,
        InputOrigin = run.InputOrigin,
        Channel = run.Channel,
        VoiceAudioId = run.VoiceAudioId,
        ModelContext = run.ModelContext,
        ParentRunId = run.ParentRunId,
        RootRunId = run.RootRunId,
        DelegationDepth = run.DelegationDepth,
        DelegationChain = run.DelegationChain,
        ParentChatClientName = run.ParentChatClientName,
        ParentModelId = run.ParentModelId,
        FencingToken = run.FencingToken
    };

    /// <summary>Converts the document back to the domain record (the <see cref="Steps"/> list is not carried over).</summary>
    /// <returns>The run.</returns>
    public AgentRun ToAgentRun() => new(
        Id, AgentId, VersionId, State, Input, TenantId, CreatedAt)
    {
        AgentName = AgentName,
        InputPreview = InputPreview,
        HadApproval = HadApproval,
        BrandId = BrandId,
        PermissionCeiling = PermissionCeiling,
        SessionId = SessionId,
        UserId = UserId,
        UserName = UserName,
        StartedAt = StartedAt,
        CompletedAt = CompletedAt,
        ErrorMessage = ErrorMessage,
        ExecutionMode = ExecutionMode,
        ResolvedChatClientName = ResolvedChatClientName,
        ResolvedModelId = ResolvedModelId,
        ToolCallCheckpoint = ToolCallCheckpoint,
        LastHeartbeatAt = LastHeartbeatAt,
        AttachmentFileIds = AttachmentFileIds,
        MediaReferences = MediaReferences,
        AllowsUserQuestions = AllowsUserQuestions,
        TemperatureOverride = TemperatureOverride,
        BatchProcessing = BatchProcessing,
        RequireApprovalForChanges = RequireApprovalForChanges,
        InputOrigin = InputOrigin,
        Channel = Channel,
        VoiceAudioId = VoiceAudioId,
        ModelContext = ModelContext,
        ParentRunId = ParentRunId,
        RootRunId = RootRunId,
        DelegationDepth = DelegationDepth,
        DelegationChain = DelegationChain,
        ParentChatClientName = ParentChatClientName,
        ParentModelId = ParentModelId,
        FencingToken = FencingToken
    };
}

/// <summary>
/// MongoDB-backed <see cref="IRunStore"/>: runs live in <c>agent_runs</c> (as <see cref="MongoAgentRun"/>) and steps in <c>run_steps</c>.
/// Lifecycle changes are conditional updates validated against <c>AgentRunTransitions</c>, and fenced writes (heartbeat, completion)
/// are refused when a worker with a higher fencing token already wrote, so a replaced worker cannot overwrite a newer one.
/// The run history search is tenant-scoped and keyset paged.
/// </summary>
public sealed class MongoRunStore : IRunStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MongoAgentRun> _runs;
    private readonly IMongoCollection<RunStep> _steps;

    /// <summary>Binds the store to the <c>agent_runs</c> and <c>run_steps</c> collections of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoRunStore(IMongoDatabase database)
    {
        _runs = database.GetCollection<MongoAgentRun>("agent_runs");
        _steps = database.GetCollection<RunStep>("run_steps");
    }

    private readonly IUserAccessStore? _users;

    /// <summary>Binds the store so that each run also keeps the display name its user has in <paramref name="users"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    /// <param name="users">Where the display names are read from.</param>
    public MongoRunStore(IMongoDatabase database, IUserAccessStore users) : this(database) => _users = users;

    /// <inheritdoc/>
    public async ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var builder = Builders<MongoAgentRun>.Filter;
        var result = await _runs.UpdateManyAsync(
            builder.Eq(r => r.TenantId, tenantId) & builder.Eq(r => r.UserId, userId) & builder.Ne(r => r.UserName, null),
            Builders<MongoAgentRun>.Update.Set(r => r.UserName, null),
            cancellationToken: cancellationToken);
        return result.ModifiedCount;
    }

    /// <inheritdoc/>
    /// <remarks>Drops the two obsolete indexes <c>ix_agent_runs_tenant_created</c> and <c>ix_agent_runs_owner_recent</c> when present, then creates the state and (state, heartbeat) indexes and the tenant-led history indexes (<c>ix_agent_runs_tenant_created_id</c>, <c>_tenant_owner_created</c>, <c>_tenant_agent_created</c>, <c>_tenant_agentname_created</c>, <c>_tenant_state_created</c>, <c>_tenant_session</c>, <c>_tenant_parent</c>).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        // MongoDB always creates a unique _id index automatically for every
        // collection. `Id` maps to `_id` by convention, so creating another
        // explicit index for it is redundant and can fail on newer servers.

        // Keep a general state-prefix index. The abandoned-run reconciliation
        // query also filters by heartbeat, so it uses the composite index below.
        var stateIndexKeys = Builders<MongoAgentRun>.IndexKeys.Ascending(r => r.State);
        await _runs.Indexes.CreateOneAsync(
            new CreateIndexModel<MongoAgentRun>(stateIndexKeys),
            cancellationToken: cancellationToken);

        // Supports ListStaleByStateAsync, which filters by state and heartbeat on every sweep.
        var staleIndexKeys = Builders<MongoAgentRun>.IndexKeys
            .Ascending(r => r.State)
            .Ascending(r => r.LastHeartbeatAt);
        await _runs.Indexes.CreateOneAsync(
            new CreateIndexModel<MongoAgentRun>(staleIndexKeys),
            cancellationToken: cancellationToken);

        // The run history (SearchAsync) indexes, every one led by the tenant. The first also serves the per-tenant run count and growth of the
        // Storage and health view (it has the same prefix as the index it replaces). The list now includes delegated child runs by default, so the
        // old partial owner index (top-level runs only) is replaced by a full one. The two old indexes are dropped first: the partial one has
        // the key pattern of its replacement, and creating that while it exists is an index options conflict on a server that already has it.
        foreach (var obsolete in new[] { "ix_agent_runs_tenant_created", "ix_agent_runs_owner_recent" })
        {
            try
            {
                await _runs.Indexes.DropOneAsync(obsolete, cancellationToken);
            }
            catch (MongoCommandException exception) when (exception.CodeName == "IndexNotFound" || exception.Code == 27)
            {
                // Not there (a new database, or already dropped).
            }
        }
        var keys = Builders<MongoAgentRun>.IndexKeys;
        await _runs.Indexes.CreateManyAsync(
            [
                Index(keys.Ascending(r => r.TenantId).Descending(r => r.CreatedAt).Descending(r => r.Id), "ix_agent_runs_tenant_created_id"),
                Index(keys.Ascending(r => r.TenantId).Ascending(r => r.UserId).Descending(r => r.CreatedAt).Descending(r => r.Id), "ix_agent_runs_tenant_owner_created"),
                Index(keys.Ascending(r => r.TenantId).Ascending(r => r.AgentId).Descending(r => r.CreatedAt), "ix_agent_runs_tenant_agent_created"),
                Index(keys.Ascending(r => r.TenantId).Ascending(r => r.AgentName).Descending(r => r.CreatedAt), "ix_agent_runs_tenant_agentname_created"),
                Index(keys.Ascending(r => r.TenantId).Ascending(r => r.State).Descending(r => r.CreatedAt), "ix_agent_runs_tenant_state_created"),
                Index(keys.Ascending(r => r.TenantId).Ascending(r => r.SessionId), "ix_agent_runs_tenant_session"),
                // The grouped count of the children of a page of runs.
                Index(keys.Ascending(r => r.TenantId).Ascending(r => r.ParentRunId), "ix_agent_runs_tenant_parent")
            ],
            cancellationToken);
    }

    private static CreateIndexModel<MongoAgentRun> Index(IndexKeysDefinition<MongoAgentRun> keys, string name)
        => new(keys, new CreateIndexOptions { Name = name });

    /// <inheritdoc/>
    /// <remarks>Inserts the run as a new document; an existing id fails with the Mongo duplicate-key exception.</remarks>
    public async ValueTask CreateAsync(AgentRun run, CancellationToken cancellationToken)
    {
        run = run with { UserName = run.UserName ?? await ActorDisplayName.ResolveAsync(_users, run.TenantId, run.UserId, cancellationToken) };
        await _runs.InsertOneAsync(MongoAgentRun.FromAgentRun(run), null, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Scoped by tenant; the steps are not loaded.</remarks>
    public async ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken)
    {
        var run = await _runs.Find(r => r.Id == runId && r.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken);
        return run?.ToAgentRun();
    }

    /// <inheritdoc/>
    /// <remarks>Fetches one more row than the effective limit to know whether a next page exists; the duration sort is an aggregation, the other sorts use keyset cursors. The optional total is a tenant-scoped count that stops at the exact or estimate cap. Throws <see cref="ArgumentNullException"/> for a null query and whatever <c>RunSearchQuery.Validate</c> throws for an invalid one.</remarks>
    public async ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        var limit = query.EffectiveLimit;
        var take = limit + 1;
        List<MongoAgentRun> window;
        if (query.Sort == RunSearchSort.DurationDesc)
        {
            // The duration is computed, so this order is an aggregation: the filters narrow the set first (the indexes serve them).
            using var cursor = await _runs.AggregateAsync(
                MongoRunSearch.DurationPipeline(query, take), new AggregateOptions { AllowDiskUse = true }, cancellationToken);
            window = (await cursor.ToListAsync(cancellationToken))
                .Select(document => BsonSerializer.Deserialize<MongoAgentRun>(document)).ToList();
        }
        else
        {
            var filter = MongoRunSearch.Filter(query);
            if (query.Cursor is { } position) filter = Builders<MongoAgentRun>.Filter.And(filter, MongoRunSearch.CursorFilter(position));
            window = await _runs.Find(filter).Sort(MongoRunSearch.Sort(query.Sort)).Limit(take).ToListAsync(cancellationToken);
        }

        var more = window.Count > limit;
        var items = window.Take(limit).Select(run => run.ToAgentRun()).ToArray();
        var next = more ? RunSearchCursor.After(items[^1], query.Sort) : null;

        RunCount? count = null;
        if (query.Count != RunCountMode.None)
        {
            var cap = query.Count == RunCountMode.Exact ? RunSearchQuery.ExactCountCap : RunSearchQuery.EstimateCap;
            // A tenant-scoped count that stops at the cap: never the collection-wide estimate, which would leak other tenants' volume.
            var counted = await _runs.CountDocumentsAsync(
                MongoRunSearch.Filter(query), new CountOptions { Limit = cap }, cancellationToken);
            count = new RunCount(counted, counted >= cap, query.Count == RunCountMode.Estimate);
        }

        return new RunSearchPage(items, next, count);
    }

    /// <inheritdoc/>
    /// <remarks><c>Top</c> is clamped to 1 through 1000; the agent and owner choices are the most frequent ones of the tenant's runs with their run counts, and the result flags when more existed than were returned.</remarks>
    public async ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query, CancellationToken cancellationToken = default)
    {
        var top = Math.Clamp(query.Top, 1, 1000);

        using var agentCursor = await _runs.AggregateAsync(MongoRunSearch.ChoicesPipeline(query, agents: true, top), cancellationToken: cancellationToken);
        var agents = new List<RunAgentChoice>();
        foreach (var row in await agentCursor.ToListAsync(cancellationToken))
        {
            if (row["_id"] is not { IsBsonBinaryData: true } id) continue;
            var name = row.TryGetValue("Name", out var value) && value.IsString ? value.AsString : null;
            agents.Add(new RunAgentChoice(id.AsBsonBinaryData.ToGuid(GuidRepresentation.Standard), name, row["Runs"].ToInt64()));
        }

        using var ownerCursor = await _runs.AggregateAsync(MongoRunSearch.ChoicesPipeline(query, agents: false, top), cancellationToken: cancellationToken);
        var owners = new List<RunOwnerChoice>();
        foreach (var row in await ownerCursor.ToListAsync(cancellationToken))
        {
            if (row["_id"] is { IsString: true } id && id.AsString.Length > 0) owners.Add(new RunOwnerChoice(id.AsString, row["Runs"].ToInt64()));
        }

        return new RunFilterChoices(agents.Take(top).ToArray(), owners.Take(top).ToArray(), agents.Count > top, owners.Count > top);
    }

    /// <inheritdoc/>
    /// <remarks>One grouped query on the tenant's runs; parents without children are absent from the result, and an empty <paramref name="parentRunIds"/> returns an empty dictionary without querying.</remarks>
    public async ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(
        string tenantId,
        IReadOnlyCollection<AgentRunId> parentRunIds,
        CancellationToken cancellationToken = default)
    {
        var counts = new Dictionary<Guid, int>();
        if (parentRunIds.Count == 0) return counts;

        using var cursor = await _runs.AggregateAsync(MongoRunSearch.ChildCountPipeline(tenantId, parentRunIds), cancellationToken: cancellationToken);
        foreach (var row in await cursor.ToListAsync(cancellationToken))
        {
            if (row["_id"] is { IsBsonBinaryData: true } id) counts[id.AsBsonBinaryData.ToGuid(GuidRepresentation.Standard)] = row["Children"].ToInt32();
        }

        return counts;
    }

    /// <inheritdoc/>
    /// <remarks>Newest first by creation time, then id. Throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="limit"/> is not positive or <paramref name="offset"/> is negative.</remarks>
    public async ValueTask<IReadOnlyList<AgentRun>> ListByStateAsync(
        string tenantId,
        AgentRunState state,
        string? userId,
        int limit,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "limit must be greater than zero.");
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset), "offset must not be negative.");

        var filter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(run => run.TenantId, tenantId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.State, state));
        if (userId is not null)
        {
            filter = Builders<MongoAgentRun>.Filter.And(filter, Builders<MongoAgentRun>.Filter.Eq(run => run.UserId, userId));
        }

        var runs = await _runs.Find(filter)
            .SortByDescending(run => run.CreatedAt)
            .ThenByDescending(run => run.Id)
            .Skip(offset)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return runs.Select(run => run.ToAgentRun()).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Counts every tenant (the query is not tenant-scoped): runs created, queued, running, waiting for approval and waiting for input, plus the waiting runs whose tool-call approval is still undecided.</remarks>
    public async ValueTask<RunActivityCounts?> CountActivityAsync(CancellationToken cancellationToken = default)
    {
        async Task<long> CountAsync(AgentRunState state)
            => await _runs.CountDocumentsAsync(
                Builders<MongoAgentRun>.Filter.Eq(run => run.State, state), cancellationToken: cancellationToken);

        var pendingFilter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(run => run.State, AgentRunState.WaitingForApproval),
            Builders<MongoAgentRun>.Filter.Ne(run => run.ToolCallCheckpoint!.WaitingForApprovalCallId, null),
            Builders<MongoAgentRun>.Filter.Eq(run => run.ToolCallCheckpoint!.ApprovalGranted, null));
        return new RunActivityCounts(
            await CountAsync(AgentRunState.Created),
            await CountAsync(AgentRunState.Queued),
            await CountAsync(AgentRunState.Running),
            await CountAsync(AgentRunState.WaitingForApproval),
            await _runs.CountDocumentsAsync(pendingFilter, cancellationToken: cancellationToken))
        {
            WaitingForInput = await CountAsync(AgentRunState.WaitingForInput)
        };
    }

    /// <inheritdoc/>
    public bool SupportsUserQuestions => true;

    /// <inheritdoc/>
    /// <remarks>Compare-and-set in one update: the first response wins across replicas.</remarks>
    public async ValueTask<bool> TryRecordUserQuestionResponseAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        UserQuestionResponse response,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(run => run.Id, runId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.TenantId, tenantId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.State, AgentRunState.WaitingForInput),
            Builders<MongoAgentRun>.Filter.Eq(run => run.ToolCallCheckpoint!.UserQuestion!.CallId, toolCallId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.ToolCallCheckpoint!.UserQuestion!.Response, (UserQuestionResponse?)null));
        var update = Builders<MongoAgentRun>.Update
            .Set(run => run.ToolCallCheckpoint!.UserQuestion!.Response, response);
        var updated = await _runs.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<MongoAgentRun>
            {
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken);
        return updated is not null;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyDictionary<Guid, AgentRunUsage>?> SummarizeAgentUsageAsync(
        string tenantId, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var filters = Builders<MongoAgentRun>.Filter;
        var last = await _runs.Aggregate()
            .Match(filters.Eq(run => run.TenantId, tenantId))
            .Group(run => run.AgentId, group => new { group.Key, At = group.Max(run => run.CreatedAt) })
            .ToListAsync(cancellationToken);
        var recent = (await _runs.Aggregate()
            .Match(filters.And(filters.Eq(run => run.TenantId, tenantId), filters.Gte(run => run.CreatedAt, since)))
            .Group(run => run.AgentId, group => new { group.Key, Runs = group.Count() })
            .ToListAsync(cancellationToken)).ToDictionary(entry => entry.Key.Value, entry => entry.Runs);
        return last.ToDictionary(entry => entry.Key.Value, entry => new AgentRunUsage(entry.At, recent.GetValueOrDefault(entry.Key.Value)));
    }

    /// <inheritdoc/>
    /// <remarks>Counts the tenant's runs waiting for approval whose checkpoint names a waiting call that has no decision yet.</remarks>
    public async ValueTask<int> CountPendingApprovalsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        // The filter of the approvals inbox: waiting for approval, a call is waiting and it is not decided yet.
        var filter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(run => run.TenantId, tenantId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.State, AgentRunState.WaitingForApproval),
            Builders<MongoAgentRun>.Filter.Ne(run => run.ToolCallCheckpoint!.WaitingForApprovalCallId, null),
            Builders<MongoAgentRun>.Filter.Eq(run => run.ToolCallCheckpoint!.ApprovalGranted, null));
        return (int)await _runs.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Inserts the step into <c>run_steps</c>.</remarks>
    public async ValueTask AppendStepAsync(RunStep step, CancellationToken cancellationToken)
    {
        await _steps.InsertOneAsync(step, null, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Conditional update allowed only from the states that may legally move to <paramref name="state"/>, and (when given) only while the stored state equals <paramref name="expectedFrom"/>. A missing run or a run already in <paramref name="state"/> is a no-op; any other source state throws <see cref="InvalidOperationException"/>.</remarks>
    public async ValueTask UpdateStateAsync(
        AgentRunId runId,
        AgentRunState state,
        CancellationToken cancellationToken,
        AgentRunState? expectedFrom = null)
    {
        var update = Builders<MongoAgentRun>.Update
            .Set(r => r.State, state);

        await ApplyTransitionAsync(runId, state, update, cancellationToken, expectedFrom);
    }

    /// <inheritdoc/>
    /// <remarks>Overwrites the three fields on the run with that id (not tenant-scoped); a missing run is ignored.</remarks>
    public async ValueTask SetExecutionConfigurationAsync(
        AgentRunId runId,
        AgentRunExecutionMode executionMode,
        string? resolvedChatClientName,
        string? resolvedModelId,
        CancellationToken cancellationToken = default)
    {
        var update = Builders<MongoAgentRun>.Update
            .Set(r => r.ExecutionMode, executionMode)
            .Set(r => r.ResolvedChatClientName, resolvedChatClientName)
            .Set(r => r.ResolvedModelId, resolvedModelId);

        await _runs.UpdateOneAsync(r => r.Id == runId, update, null, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Sets the brand by run id; does nothing when the run does not exist.</remarks>
    public async ValueTask SetBrandAsync(AgentRunId runId, string brandId, CancellationToken cancellationToken = default)
        => await _runs.UpdateOneAsync(r => r.Id == runId, Builders<MongoAgentRun>.Update.Set(r => r.BrandId, brandId), null, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Sets or clears the checkpoint. A checkpoint that waits for or holds an approval decision also sets <c>HadApproval</c> permanently.</remarks>
    public async ValueTask SetToolCallCheckpointAsync(
        AgentRunId runId,
        ToolCallCheckpoint? checkpoint,
        CancellationToken cancellationToken = default)
    {
        var update = Builders<MongoAgentRun>.Update
            .Set(r => r.ToolCallCheckpoint, checkpoint);
        // A checkpoint that waits for or holds an approval decision marks the run for good (the history flags it after the checkpoint is cleared).
        if (RunLabels.IsApprovalCheckpoint(checkpoint)) update = update.Set(r => r.HadApproval, true);
        await _runs.UpdateOneAsync(r => r.Id == runId, update, null, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Compare-and-set on the stored ceiling, read again when another narrowing won.</remarks>
    public async ValueTask<bool> TryNarrowPermissionCeilingAsync(
        AgentRunId runId,
        string tenantId,
        IReadOnlyList<string> ceiling,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(run => run.Id, runId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.TenantId, tenantId));
        while (await _runs.Find(filter).FirstOrDefaultAsync(cancellationToken) is { } current)
        {
            var narrowed = Lari.AI.Core.Identity.Domain.PermissionCeilings.Narrow(current.PermissionCeiling, ceiling);
            var result = await _runs.UpdateOneAsync(
                Builders<MongoAgentRun>.Filter.And(filter, Builders<MongoAgentRun>.Filter.Eq(run => run.PermissionCeiling, current.PermissionCeiling)),
                Builders<MongoAgentRun>.Update.Set(run => run.PermissionCeiling, narrowed),
                null,
                cancellationToken);
            if (result.MatchedCount > 0) break;
        }

        return true;
    }

    /// <inheritdoc/>
    /// <remarks>Unfenced write of the heartbeat time; a missing run is ignored.</remarks>
    public async ValueTask RecordHeartbeatAsync(
        AgentRunId runId,
        DateTimeOffset heartbeatAt,
        CancellationToken cancellationToken = default)
    {
        var update = Builders<MongoAgentRun>.Update
            .Set(r => r.LastHeartbeatAt, (DateTimeOffset?)heartbeatAt);
        await _runs.UpdateOneAsync(r => r.Id == runId, update, null, cancellationToken);
    }

    /// <summary>
    /// The fencing filter: the stored token is not higher than <paramref name="fencingToken"/>. Written as a negated
    /// comparison so a document without the field (written before fencing existed) is admitted too.
    /// </summary>
    internal static FilterDefinition<MongoAgentRun> FenceAdmits(long fencingToken)
        => Builders<MongoAgentRun>.Filter.Not(Builders<MongoAgentRun>.Filter.Gt(r => r.FencingToken, fencingToken));

    /// <inheritdoc />
    public async ValueTask<bool> TryRecordHeartbeatAsync(
        AgentRunId runId,
        DateTimeOffset heartbeatAt,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        if (fencingToken == RunFencing.Unfenced)
        {
            await RecordHeartbeatAsync(runId, heartbeatAt, cancellationToken);
            return true;
        }

        // One conditional update: the heartbeat and the new token are written only while the stored token is not higher.
        var filter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(r => r.Id, runId),
            FenceAdmits(fencingToken));
        var update = Builders<MongoAgentRun>.Update
            .Set(r => r.LastHeartbeatAt, (DateTimeOffset?)heartbeatAt)
            .Max(r => r.FencingToken, fencingToken);
        var result = await _runs.UpdateOneAsync(filter, update, null, cancellationToken);
        if (result.MatchedCount > 0)
        {
            return true;
        }

        // Nothing matched: the run is missing (ignored, as a heartbeat always was) or holds a higher token.
        var stored = await _runs.Find(r => r.Id == runId)
            .Project(r => (long?)r.FencingToken)
            .FirstOrDefaultAsync(cancellationToken);
        return stored is not { } storedToken || !RunFencing.IsStale(storedToken, fencingToken);
    }

    /// <inheritdoc/>
    /// <remarks>Compare-and-set in one update: succeeds only while the run is in <c>WaitingForApproval</c>, the checkpoint waits for <paramref name="toolCallId"/> and has no decision yet, so a second decision loses. Returns whether this call recorded the decision.</remarks>
    public ValueTask<bool> TryDecideToolCallAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => TryDecideAsync(
            runId, tenantId, toolCallId,
            Builders<MongoAgentRun>.Update
                .Set(run => run.ToolCallCheckpoint!.ApprovalGranted, approved)
                .Set(run => run.ToolCallCheckpoint!.ApprovalReason, reason),
            cancellationToken);

    /// <inheritdoc/>
    /// <remarks>The compare-and-set of <see cref="TryDecideToolCallAsync"/>, writing the approver and the statements in the same update.</remarks>
    public ValueTask<bool> TryRecordToolCallDecisionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        ToolCallDecision decision,
        CancellationToken cancellationToken = default)
        => TryDecideAsync(runId, tenantId, toolCallId, BuildDecisionUpdate(decision), cancellationToken);

    /// <summary>The single update that records a decision with its approver and statements.</summary>
    internal static UpdateDefinition<MongoAgentRun> BuildDecisionUpdate(ToolCallDecision decision)
        => Builders<MongoAgentRun>.Update
            .Set(run => run.ToolCallCheckpoint!.ApprovalGranted, decision.Approved)
            .Set(run => run.ToolCallCheckpoint!.ApprovalReason, decision.Reason)
            .Set(run => run.ToolCallCheckpoint!.ApprovalDecidedBy, decision.DecidedBy)
            .Set(run => run.ToolCallCheckpoint!.ApprovalValues, decision.Values);

    private async ValueTask<bool> TryDecideAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        UpdateDefinition<MongoAgentRun> update,
        CancellationToken cancellationToken)
    {
        // The filter makes the transition compare-and-set: a second click,
        // another browser tab, or another API replica cannot overwrite the
        // first decision while the run is still waiting.
        var filter = Builders<MongoAgentRun>.Filter.And(
            Builders<MongoAgentRun>.Filter.Eq(run => run.Id, runId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.TenantId, tenantId),
            Builders<MongoAgentRun>.Filter.Eq(run => run.State, AgentRunState.WaitingForApproval),
            Builders<MongoAgentRun>.Filter.Eq(
                run => run.ToolCallCheckpoint!.WaitingForApprovalCallId,
                toolCallId),
            Builders<MongoAgentRun>.Filter.Eq(
                run => run.ToolCallCheckpoint!.ApprovalGranted,
                (bool?)null));
        var updated = await _runs.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<MongoAgentRun>
            {
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken);
        return updated is not null;
    }

    /// <inheritdoc/>
    /// <remarks>Same as <see cref="TryCompleteAsync"/>, ignoring whether the write was accepted.</remarks>
    public async ValueTask CompleteAsync(RunCompletion completion, CancellationToken cancellationToken)
        => await TryCompleteAsync(completion, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryCompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        if (!AgentRunTransitions.IsTerminal(completion.FinalState))
        {
            throw new InvalidOperationException(
                $"CompleteAsync requires a terminal state, but {completion.FinalState} was requested.");
        }

        var update = Builders<MongoAgentRun>.Update
            .Set(r => r.State, completion.FinalState)
            .Set(r => r.ErrorMessage, completion.ErrorMessage)
            .Set(r => r.CompletedAt, completion.CompletedAt);
        if (completion.FencingToken != RunFencing.Unfenced)
        {
            update = update.Max(r => r.FencingToken, completion.FencingToken);
        }

        return await ApplyTransitionAsync(
            completion.RunId, completion.FinalState, update, cancellationToken, fencingToken: completion.FencingToken);
    }

    /// <inheritdoc/>
    /// <remarks>Runs in <paramref name="state"/> whose last heartbeat is before <paramref name="heartbeatBefore"/>, or that never had a heartbeat and were created before it, ordered by run id ascending and starting after <paramref name="afterRunId"/>. Throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="limit"/> is not positive.</remarks>
    public async ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state,
        DateTimeOffset heartbeatBefore,
        AgentRunId? afterRunId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit must be greater than zero.");
        }

        var filters = Builders<MongoAgentRun>.Filter;
        var stale = filters.Or(
            filters.Lt(r => r.LastHeartbeatAt, (DateTimeOffset?)heartbeatBefore),
            filters.And(
                filters.Eq(r => r.LastHeartbeatAt, (DateTimeOffset?)null),
                filters.Lt(r => r.CreatedAt, heartbeatBefore)));

        var conditions = new List<FilterDefinition<MongoAgentRun>>
        {
            filters.Eq(r => r.State, state),
            stale
        };
        if (afterRunId is not null)
        {
            conditions.Add(filters.Gt(r => r.Id, afterRunId));
        }

        var matches = await _runs
            .Find(filters.And(conditions))
            .Sort(Builders<MongoAgentRun>.Sort.Ascending(r => r.Id))
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return matches.Select(r => r.ToAgentRun()).ToArray();
    }

    /// <summary>
    /// Applies a lifecycle transition as a conditional update whose precondition is the set of states
    /// that may legally move to <paramref name="next"/>. If the precondition does not hold, the stored
    /// state decides the outcome: a missing run is ignored, re-applying the current state is a no-op,
    /// and anything else is an invalid transition.
    /// </summary>
    private async ValueTask<bool> ApplyTransitionAsync(
        AgentRunId runId,
        AgentRunState next,
        UpdateDefinition<MongoAgentRun> update,
        CancellationToken cancellationToken,
        AgentRunState? expectedFrom = null,
        long fencingToken = RunFencing.Unfenced)
    {
        var conditions = new List<FilterDefinition<MongoAgentRun>>
        {
            Builders<MongoAgentRun>.Filter.Eq(r => r.Id, runId),
            Builders<MongoAgentRun>.Filter.In(r => r.State, AgentRunTransitions.SourcesOf(next))
        };
        if (fencingToken != RunFencing.Unfenced)
        {
            conditions.Add(FenceAdmits(fencingToken));
        }
        if (expectedFrom is { } expected)
        {
            conditions.Add(Builders<MongoAgentRun>.Filter.Eq(r => r.State, expected));
        }

        var result = await _runs.UpdateOneAsync(
            Builders<MongoAgentRun>.Filter.And(conditions), update, null, cancellationToken);
        if (result.MatchedCount > 0)
        {
            return true;
        }

        var existing = await _runs.Find(r => r.Id == runId).FirstOrDefaultAsync(cancellationToken);
        if (existing is null)
        {
            return true;
        }

        // The fence is judged first: a worker that was replaced is refused, whatever state the run is in.
        if (RunFencing.IsStale(existing.FencingToken, fencingToken))
        {
            return false;
        }

        if (expectedFrom is { } expectedState && existing.State != expectedState)
        {
            throw new InvalidOperationException(
                $"Run {runId.Value} is in {existing.State}, not in the expected {expectedState}; transition to {next} refused.");
        }

        if (existing.State == next)
        {
            return true;
        }

        throw new InvalidOperationException(
            $"Run {runId.Value} cannot transition from {existing.State} to {next}.");
    }

    /// <inheritdoc />
    /// <remarks>Removes the runs of the session and the delegated child runs whose parent is one of them.</remarks>
    public async ValueTask<int> DeleteBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        var sessionRunIds = await _runs
            .Find(r => r.TenantId == tenantId && r.SessionId == sessionId)
            .Project(r => r.Id)
            .ToListAsync(cancellationToken);
        if (sessionRunIds.Count == 0) return 0;
        var builder = Builders<MongoAgentRun>.Filter;
        var result = await _runs.DeleteManyAsync(
            builder.And(
                builder.Eq(r => r.TenantId, tenantId),
                builder.Or(
                    builder.In(r => r.Id, sessionRunIds),
                    builder.In(r => r.ParentRunId, sessionRunIds.Select(id => (AgentRunId?)id)))),
            cancellationToken);
        return (int)Math.Min(result.DeletedCount, int.MaxValue);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        var builder = Builders<MongoAgentRun>.Filter;
        var result = await _runs.DeleteManyAsync(
            builder.And(
                builder.Eq(r => r.TenantId, tenantId),
                builder.Or(
                    builder.In(r => r.Id, runIds),
                    builder.In(r => r.ParentRunId, runIds.Select(id => (AgentRunId?)id)))),
            cancellationToken);
        return (int)Math.Min(result.DeletedCount, int.MaxValue);
    }

    /// <inheritdoc />
    /// <remarks>Finds at most <paramref name="batchSize"/> terminal runs completed (or created, without a completion time) before the cutoff and removes them by id.</remarks>
    public async ValueTask<int> DeleteTerminalOlderThanAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        AgentRunState[] terminal = [AgentRunState.Completed, AgentRunState.Failed, AgentRunState.Cancelled, AgentRunState.TimedOut, AgentRunState.Capped];
        var ids = await _runs
            .Find(r => terminal.Contains(r.State) && ((r.CompletedAt != null && r.CompletedAt < cutoff) || (r.CompletedAt == null && r.CreatedAt < cutoff)))
            .Limit(batchSize)
            .Project(r => r.Id)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0) return 0;
        var result = await _runs.DeleteManyAsync(r => ids.Contains(r.Id), cancellationToken);
        return (int)Math.Min(result.DeletedCount, int.MaxValue);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteTerminalOlderThanAsync(string tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        AgentRunState[] terminal = [AgentRunState.Completed, AgentRunState.Failed, AgentRunState.Cancelled, AgentRunState.TimedOut, AgentRunState.Capped];
        var ids = await _runs
            .Find(r => r.TenantId == tenantId && terminal.Contains(r.State)
                && ((r.CompletedAt != null && r.CompletedAt < cutoff) || (r.CompletedAt == null && r.CreatedAt < cutoff)))
            .Limit(batchSize)
            .Project(r => r.Id)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0) return 0;
        var result = await _runs.DeleteManyAsync(r => r.TenantId == tenantId && ids.Contains(r.Id), cancellationToken);
        return (int)Math.Min(result.DeletedCount, int.MaxValue);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ExpiredRun>?> ListTerminalOlderThanAsync(string? tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        AgentRunState[] terminal = [AgentRunState.Completed, AgentRunState.Failed, AgentRunState.Cancelled, AgentRunState.TimedOut, AgentRunState.Capped];
        var builder = Builders<MongoAgentRun>.Filter;
        var filter = builder.Where(r => terminal.Contains(r.State)
            && ((r.CompletedAt != null && r.CompletedAt < cutoff) || (r.CompletedAt == null && r.CreatedAt < cutoff)));
        if (tenantId is not null) filter = builder.And(builder.Eq(r => r.TenantId, tenantId), filter);
        var found = await _runs
            .Find(filter)
            .Limit(batchSize)
            .Project(r => new { r.TenantId, r.Id })
            .ToListAsync(cancellationToken);
        return found.Select(r => new ExpiredRun(r.TenantId, r.Id)).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteTerminalByIdsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        AgentRunState[] terminal = [AgentRunState.Completed, AgentRunState.Failed, AgentRunState.Cancelled, AgentRunState.TimedOut, AgentRunState.Capped];
        var result = await _runs.DeleteManyAsync(
            r => r.TenantId == tenantId && runIds.Contains(r.Id) && terminal.Contains(r.State), cancellationToken);
        return (int)Math.Min(result.DeletedCount, int.MaxValue);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunId>> ListRunIdsBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        var sessionRunIds = await _runs
            .Find(r => r.TenantId == tenantId && r.SessionId == sessionId)
            .Project(r => r.Id)
            .ToListAsync(cancellationToken);
        if (sessionRunIds.Count == 0) return [];
        var children = await _runs
            .Find(Builders<MongoAgentRun>.Filter.And(
                Builders<MongoAgentRun>.Filter.Eq(r => r.TenantId, tenantId),
                Builders<MongoAgentRun>.Filter.In(r => r.ParentRunId, sessionRunIds.Select(id => (AgentRunId?)id))))
            .Project(r => r.Id)
            .ToListAsync(cancellationToken);
        return sessionRunIds.Concat(children).Distinct().ToArray();
    }
}
