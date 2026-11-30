using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>Keys of the extraction jobs: a hash of the memory text and a deterministic job id.</summary>
public static class MemoryGraphJobKeys
{
    /// <summary>Returns the first 16 lower-case hexadecimal characters of the SHA-256 of the content.</summary>
    public static string ContentHash(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant()[..16];

    /// <summary>
    /// Returns the id of the extraction job, derived from the tenant, memory, content hash and extractor version, so the same input gives the same job.
    /// </summary>
    public static string JobId(string tenantId, string memoryId, string contentHash, string extractorVersion)
        => "mgj_" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}\u001f{memoryId}\u001f{contentHash}\u001f{extractorVersion}")))
            .ToLowerInvariant()[..20];
}

/// <summary>
/// Queues the extraction of a saved memory. Registered only when <c>Memory:Graph:Enabled</c> is true, so with the switch off nothing
/// is queued and no model call is made. Queueing is cheap and writes one job document; the model call happens in the worker.
/// </summary>
public sealed class MemoryGraphSaveHook(
    IMemoryGraphJobQueue queue,
    IMemoryGraphExtractor extractor,
    TimeProvider? clock = null,
    IMemoryGraphSettingsResolver? settings = null)
    : IMemoryGraphSaveHook
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task OnMemorySavedAsync(UserMemory memory, string? agentId, string? agentName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(memory.Content) || string.IsNullOrWhiteSpace(memory.Id))
        {
            return;
        }

        // A tenant whose memory policy switches the extraction off queues nothing (the host switch is what registers this hook at all).
        if (settings is not null && !(await settings.GetAsync(memory.TenantId, cancellationToken)).Enabled)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var hash = MemoryGraphJobKeys.ContentHash(memory.Content);
        await queue.EnqueueAsync(
            new MemoryGraphJob(
                MemoryGraphJobKeys.JobId(memory.TenantId, memory.Id, hash, extractor.Version),
                memory.TenantId,
                memory.UserId,
                memory.Id,
                hash,
                extractor.Version,
                MemoryGraphJobState.Pending,
                Attempts: 0,
                NextAttemptAt: now,
                CreatedAt: now,
                UpdatedAt: now)
            {
                AgentId = agentId,
                AgentName = agentName,
                SessionId = string.IsNullOrWhiteSpace(memory.SessionId) ? null : memory.SessionId,
                RunId = string.IsNullOrWhiteSpace(memory.RunId) ? null : memory.RunId
            },
            cancellationToken);
    }
}

/// <summary>Removes the graph data and the jobs of a deleted memory or user. Part of the delete paths of the memory service.</summary>
public sealed class MemoryGraphErasure(
    IMemoryGraphJobStore jobs, IMemoryGraphStoreResolver stores, ILogger<MemoryGraphErasure>? logger = null)
    : IMemoryGraphErasure
{
    /// <inheritdoc />
    public async Task DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        await jobs.DeleteForMemoryAsync(tenantId, memoryId, cancellationToken);
        var handle = await ResolveAsync(tenantId, cancellationToken);
        if (handle is not null)
        {
            await handle.Store.DeleteMemoryAsync(tenantId, userId, memoryId, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        await jobs.DeleteForUserAsync(tenantId, userId, cancellationToken);
        var handle = await ResolveAsync(tenantId, cancellationToken);
        if (handle is not null)
        {
            await handle.Store.DeleteUserAsync(tenantId, userId, cancellationToken);
        }
    }

    private async Task<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            return await stores.ResolveAsync(tenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The job rows are already gone; the reconciliation removes what the unreachable store still holds.
            logger?.LogWarning(exception, "The memory graph store could not be reached while erasing; the reconciliation will finish it.");
            return null;
        }
    }
}
