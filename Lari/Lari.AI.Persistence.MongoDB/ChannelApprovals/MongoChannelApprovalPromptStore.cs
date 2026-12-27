using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelApprovals;

/// <summary>
/// MongoDB-backed <see cref="IChannelApprovalPromptStore"/> over <c>channel_approval_prompts</c>. A partial unique index keeps one
/// open prompt per conversation and every change of state is one conditional update, so replicas decide a prompt once.
/// </summary>
public sealed class MongoChannelApprovalPromptStore(IMongoDatabase database) : IChannelApprovalPromptStore, IChannelApprovalPromptEraser, IMongoCollectionMigration
{
    /// <summary>Name of the index that allows one open prompt per conversation.</summary>
    public const string OpenIndexName = "ux_channel_prompt_open";

    private static readonly FilterDefinitionBuilder<ChannelApprovalPrompt> Filter = Builders<ChannelApprovalPrompt>.Filter;

    private readonly IMongoCollection<ChannelApprovalPrompt> _prompts =
        database.GetCollection<ChannelApprovalPrompt>("channel_approval_prompts");

    /// <summary>The indexes of the collection.</summary>
    public static IReadOnlyList<CreateIndexModel<ChannelApprovalPrompt>> IndexModels { get; } =
    [
        new(Builders<ChannelApprovalPrompt>.IndexKeys
                .Ascending(value => value.TenantId).Ascending(value => value.Channel)
                .Ascending(value => value.ChannelAccountId).Ascending(value => value.ExternalConversationId),
            new CreateIndexOptions<ChannelApprovalPrompt>
            {
                Name = OpenIndexName,
                Unique = true,
                PartialFilterExpression = Builders<ChannelApprovalPrompt>.Filter.Eq(value => value.State, ChannelApprovalPromptState.Open)
            }),
        new(Builders<ChannelApprovalPrompt>.IndexKeys
                .Ascending(value => value.TenantId).Ascending(value => value.ExternalConversationId).Descending(value => value.CreatedAt),
            new CreateIndexOptions { Name = "conversation_created" }),
        new(Builders<ChannelApprovalPrompt>.IndexKeys.Ascending(value => value.TargetRunId).Ascending(value => value.ToolCallId),
            new CreateIndexOptions { Name = "call" }),
        new(Builders<ChannelApprovalPrompt>.IndexKeys.Ascending(value => value.State).Ascending(value => value.ExpiresAt),
            new CreateIndexOptions { Name = "state_expires" })
    ];

    /// <inheritdoc />
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _prompts.Indexes.CreateManyAsync(IndexModels, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<(bool Opened, ChannelApprovalPrompt? Superseded)> TryOpenAsync(ChannelApprovalPrompt prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var superseded = await _prompts.FindOneAndUpdateAsync(
            Conversation(prompt.Conversation) & Filter.Eq(value => value.State, ChannelApprovalPromptState.Open),
            Builders<ChannelApprovalPrompt>.Update
                .Set(value => value.State, ChannelApprovalPromptState.Superseded)
                .Set(value => value.DecidedAt, prompt.CreatedAt),
            new FindOneAndUpdateOptions<ChannelApprovalPrompt> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
        try
        {
            await _prompts.InsertOneAsync(prompt, null, cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another replica opened one in between.
            return (false, superseded);
        }

        return (true, superseded);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelApprovalPrompt?> GetOpenAsync(ChannelConversationKey conversation, CancellationToken cancellationToken = default)
        => await _prompts.Find(Conversation(conversation) & Filter.Eq(value => value.State, ChannelApprovalPromptState.Open))
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<ChannelApprovalPrompt?> GetLatestAsync(ChannelConversationKey conversation, CancellationToken cancellationToken = default)
        => await _prompts.Find(Conversation(conversation)).SortByDescending(value => value.CreatedAt).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<ChannelApprovalPrompt?> GetByDecidingMessageAsync(
        ChannelConversationKey conversation, string inboundMessageId, CancellationToken cancellationToken = default)
        => await _prompts.Find(Conversation(conversation) & Filter.Eq(value => value.DecidingInboundMessageId, inboundMessageId))
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListByCallAsync(
        string tenantId, Guid targetRunId, string toolCallId, CancellationToken cancellationToken = default)
        => await _prompts.Find(
                Filter.Eq(value => value.TenantId, tenantId)
                & Filter.Eq(value => value.TargetRunId, targetRunId)
                & Filter.Eq(value => value.ToolCallId, toolCallId))
            .SortBy(value => value.CreatedAt)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListOpenByCallAsync(
        string tenantId, Guid targetRunId, string toolCallId, CancellationToken cancellationToken = default)
        => await _prompts.Find(
                Filter.Eq(value => value.TenantId, tenantId)
                & Filter.Eq(value => value.TargetRunId, targetRunId)
                & Filter.Eq(value => value.ToolCallId, toolCallId)
                & Filter.Eq(value => value.State, ChannelApprovalPromptState.Open))
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask SetOutboundMessageIdAsync(string tenantId, Guid id, string outboundMessageId, CancellationToken cancellationToken = default)
        => await _prompts.UpdateOneAsync(
            ById(tenantId, id),
            Builders<ChannelApprovalPrompt>.Update.Set(value => value.OutboundMessageId, outboundMessageId),
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryDecideAsync(
        string tenantId, Guid id, ChannelApprovalPromptState expected, ChannelApprovalPromptState next,
        string? inboundMessageId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var update = Builders<ChannelApprovalPrompt>.Update
            .Set(value => value.State, next)
            .Set(value => value.DecidedAt, at);
        if (inboundMessageId is not null)
        {
            update = update.Set(value => value.DecidingInboundMessageId, inboundMessageId);
        }

        var result = await _prompts.UpdateOneAsync(
            ById(tenantId, id) & Filter.Eq(value => value.State, expected), update, cancellationToken: cancellationToken);
        return result.ModifiedCount == 1;
    }

    /// <inheritdoc />
    public async ValueTask<int> RecordInvalidReplyAsync(string tenantId, Guid id, string inboundMessageId, CancellationToken cancellationToken = default)
    {
        await _prompts.UpdateOneAsync(
            ById(tenantId, id) & Filter.Ne(value => value.LastInvalidMessageId, inboundMessageId),
            Builders<ChannelApprovalPrompt>.Update
                .Inc(value => value.InvalidReplies, 1)
                .Set(value => value.LastInvalidMessageId, inboundMessageId),
            cancellationToken: cancellationToken);
        var prompt = await _prompts.Find(ById(tenantId, id)).FirstOrDefaultAsync(cancellationToken);
        return prompt?.InvalidReplies ?? 0;
    }

    /// <inheritdoc />
    public async ValueTask<int> ExpireDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var result = await _prompts.UpdateManyAsync(
            Filter.Eq(value => value.State, ChannelApprovalPromptState.Open) & Filter.Lte(value => value.ExpiresAt, now),
            Builders<ChannelApprovalPrompt>.Update
                .Set(value => value.State, ChannelApprovalPromptState.Expired)
                .Set(value => value.DecidedAt, now),
            cancellationToken: cancellationToken);
        return (int)result.ModifiedCount;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChannelApprovalPrompt>> ListByApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => await _prompts.Find(Approver(tenantId, userId)).ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<int> DeleteByApproverAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => (int)(await _prompts.DeleteManyAsync(Approver(tenantId, userId), cancellationToken)).DeletedCount;

    private static FilterDefinition<ChannelApprovalPrompt> Approver(string tenantId, string userId)
        => Filter.Eq(value => value.TenantId, tenantId) & Filter.Eq(value => value.ApproverUserId, userId);

    private static FilterDefinition<ChannelApprovalPrompt> ById(string tenantId, Guid id)
        => Filter.Eq(value => value.Id, id) & Filter.Eq(value => value.TenantId, tenantId);

    private static FilterDefinition<ChannelApprovalPrompt> Conversation(ChannelConversationKey key)
        => Filter.Eq(value => value.TenantId, key.TenantId)
            & Filter.Eq(value => value.Channel, key.Channel)
            & Filter.Eq(value => value.ChannelAccountId, key.ChannelAccountId)
            & Filter.Eq(value => value.ExternalConversationId, key.ExternalConversationId);
}
