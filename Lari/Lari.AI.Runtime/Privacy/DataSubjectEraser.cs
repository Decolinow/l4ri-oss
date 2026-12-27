using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Privacy;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Privacy;

/// <summary>
/// <see cref="IDataSubjectEraser"/> over the stores the host has; every store is optional, and one that is missing is named in
/// <see cref="DataSubjectErasureResult.NotReached"/>.
/// </summary>
public sealed class DataSubjectEraser(
    IMemoryService? memory = null,
    IChatSessionStore? sessions = null,
    IRagCatalogStore? catalog = null,
    IRagManagementService? documents = null,
    RunSessionCleanup? runs = null,
    ILargeInputStore? largeInputs = null,
    CliSessionCleanup? cliSessions = null,
    ILogger<DataSubjectEraser>? logger = null,
    McpOAuthFlowService? mcpSignIns = null,
    IWorkPlanStore? plans = null,
    IDataSubjectMediaStore? media = null,
    IEnumerable<IDataSubjectParticipant>? participants = null,
    ISecurityAuditStore? securityAudit = null,
    IRunStore? runStore = null,
    IBackgroundActionStore? backgroundActions = null) : IDataSubjectEraser
{
    private const int PageSize = 100;
    private const string ErasedUser = "erased-user";

    /// <inheritdoc />
    public async Task<DataSubjectErasureResult> EraseAsync(DataSubjectErasureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UserId);
        var tenantId = request.TenantId.Trim();
        var userId = request.UserId.Trim();
        var failures = new List<string>();
        var notReached = new List<string>
        {
            "runs that belong to no conversation",
            "billing usage records and the security audit, whose events stay without the subject's name",
            "files that host modules keep in their own libraries, such as published assets or face references made from the subject's media",
            "what other users wrote or uploaded about the subject, unless its document is named"
        };
        var kept = new List<Guid>();

        var memories = 0;
        if (memory is null)
        {
            notReached.Add("memory: no memory service is configured");
        }
        else
        {
            await AttemptAsync("memory", async () => memories = await memory.DeleteAllForUserAsync(tenantId, userId, cancellationToken));
        }

        var conversations = 0;
        if (sessions is null)
        {
            notReached.Add("conversations: no conversation store is configured");
        }
        else
        {
            await AttemptAsync("conversations", async () =>
            {
                Lari.AI.Core.Billing.Domain.UsagePageCursor? after = null;
                while (true)
                {
                    var page = await sessions.ListUserPageAsync(tenantId, userId, after, PageSize, cancellationToken);
                    foreach (var session in page)
                    {
                        if (await AttemptAsync($"conversation {session.Id}", () => EraseConversationAsync(session, userId, cancellationToken)))
                        {
                            conversations++;
                        }
                    }

                    if (page.Count < PageSize) return;
                    after = new(page[^1].CreatedAt, page[^1].Id);
                }
            });
        }

        var mediaDeleted = 0;
        if (media is null)
        {
            notReached.Add("uploaded and generated media: no user media store is configured");
        }
        else
        {
            await AttemptAsync("media", async () => mediaDeleted = await media.DeleteAllForUserAsync(tenantId, userId, cancellationToken));
        }

        // Module data, such as the text and links of a channel.
        foreach (var participant in participants ?? [])
        {
            await AttemptAsync(participant.Area, () => participant.EraseAsync(request with { TenantId = tenantId, UserId = userId }, cancellationToken));
        }

        // The user's own sign-ins to MCP servers: their tokens act as the user at a third party.
        if (mcpSignIns is not null)
        {
            await AttemptAsync("MCP server sign-ins", () => mcpSignIns.CleanupUserAsync(tenantId, userId, cancellationToken));
        }

        // The audit events stay; the name copied into them does not.
        if (securityAudit is not null)
        {
            await AttemptAsync("security audit names", () => securityAudit.ForgetActorNameAsync(tenantId, userId, cancellationToken).AsTask());
        }

        // Runs and background actions that outlive the conversations keep no name either.
        if (runStore is not null)
        {
            await AttemptAsync("run names", () => runStore.ForgetActorNameAsync(tenantId, userId, cancellationToken).AsTask());
        }

        if (backgroundActions is not null)
        {
            await AttemptAsync("background action names", () => backgroundActions.ForgetActorNameAsync(tenantId, userId, cancellationToken).AsTask());
        }

        // Unfinished plans stop first (they act as the user), then the user id leaves every plan of the tenant.
        if (plans is not null)
        {
            await AttemptAsync("work plans", async () =>
            {
                await CancelPlansAsync(tenantId, userId, cancellationToken);
                await plans.AnonymizeUserAsync(tenantId, userId, ErasedUser, cancellationToken);
            });
        }

        var erasedDocuments = 0;
        if (catalog is null || documents is null)
        {
            notReached.Add("knowledge base documents: no knowledge base is configured");
        }
        else
        {
            var named = request.DocumentIds.Distinct().ToList();
            var targets = new HashSet<Guid>(named);
            await AttemptAsync("knowledge base listing", async () =>
            {
                foreach (var collection in await catalog.ListCollectionsAsync(tenantId, cancellationToken))
                {
                    foreach (var document in await catalog.ListDocumentSummariesAsync(collection.Id, tenantId, cancellationToken))
                    {
                        if (!string.Equals(document.RequestedByUserId, userId, StringComparison.Ordinal)) continue;
                        if (request.IncludeUploadedDocuments) targets.Add(document.Id);
                        else if (!named.Contains(document.Id)) kept.Add(document.Id);
                    }
                }
            });

            foreach (var id in targets)
            {
                await AttemptAsync($"document {id}", async () =>
                {
                    if (!await documents.DeleteDocumentAsync(id, tenantId, cancellationToken)) return;
                    // A delete that could not clean every store keeps the record, marked to be deleted again.
                    if (await catalog.GetDocumentAsync(id, tenantId, cancellationToken) is not null)
                    {
                        throw new InvalidOperationException("The document is still being deleted.");
                    }

                    erasedDocuments++;
                });
            }
        }

        return new DataSubjectErasureResult(memories, conversations, erasedDocuments, kept, failures, notReached) { MediaDeleted = mediaDeleted };

        async Task<bool> AttemptAsync(string what, Func<Task> action)
        {
            try
            {
                await action();
                return true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The message of a store error can carry personal data: only its type leaves this method.
                logger?.LogWarning(exception, "Data subject erasure could not clean the {What}.", what);
                failures.Add($"{what}: {exception.GetType().Name}");
                return false;
            }
        }
    }

    private async Task CancelPlansAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        for (var offset = 0; ; offset += WorkPlanQuery.MaxLimit)
        {
            var page = await plans!.ListAsync(
                new WorkPlanQuery(tenantId) { OwnerUserId = userId, Offset = offset, Limit = WorkPlanQuery.MaxLimit }, cancellationToken);
            foreach (var listed in page.Where(p => !p.IsTerminal))
            {
                var current = listed;
                for (var tries = 0; current is { IsTerminal: false }; tries++)
                {
                    if (await plans.TryUpdateAsync(current.Cancel("The user was erased.", DateTimeOffset.UtcNow), current.Version, cancellationToken)
                        is not null)
                    {
                        break;
                    }

                    if (tries >= 5) throw new InvalidOperationException("A work plan could not be cancelled.");
                    current = await plans.GetAsync(tenantId, listed.Id, cancellationToken);
                }
            }

            if (page.Count < WorkPlanQuery.MaxLimit) return;
        }
    }

    // The conversation record goes last: while it exists, a repeated erasure finds it again and retries what failed.
    private async Task EraseConversationAsync(ChatSession session, string userId, CancellationToken cancellationToken)
    {
        var key = session.Id.ToString();
        if (largeInputs is not null) await largeInputs.DeleteSessionAsync(session.TenantId, userId, key, cancellationToken);
        if (runs is not null) await runs.DeleteSessionAsync(session.TenantId, key, cancellationToken);
        if (cliSessions is not null) await cliSessions.ForgetAsync(session.TenantId, key, cancellationToken);
        await sessions!.DeleteAsync(session.Id, session.TenantId, cancellationToken);
    }
}
