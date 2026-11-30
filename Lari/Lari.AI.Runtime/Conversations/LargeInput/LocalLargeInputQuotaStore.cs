using System.Text.Json;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Shared.Files;

namespace Lari.AI.Runtime.Conversations.LargeInput;

/// <summary>
/// <see cref="ILargeInputQuotaStore"/> of one process (the default without a durable provider): the counters of each session sit in a
/// dictionary behind a gate and are cached in <c>usage.json</c> next to the session's metadata files, which stay the authority. A start, or a
/// counter file that disagrees with the number of metadata files, recounts the session from them. The per-user cap sums the sibling session
/// directories of the user. Two processes over one folder do not share the gate: a replicated host uses the durable store instead.
/// </summary>
public sealed class LocalLargeInputQuotaStore(IAgentWorkspaceDirectory workspace) : ILargeInputQuotaStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Usage> _usage = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Usage(int Files, long Bytes);

    /// <inheritdoc />
    public async ValueTask<LargeInputQuotaResult> TryReserveAsync(
        string tenantId, string userId, string sessionId, long bytes, LargeInputQuotaLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var directory = LocalLargeInputStore.GetMetadataDirectory(workspace, tenantId, userId, sessionId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Load(directory);
            if (current.Files + 1 > limits.MaxFilesPerSession)
                return LargeInputQuotaResult.Refused(LargeInputQuotaKeys.FilesPerSession, limits.MaxFilesPerSession, current.Files);
            if (current.Bytes + bytes > limits.MaxBytesPerSession)
                return LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerSession, limits.MaxBytesPerSession, current.Bytes);

            var others = 0L;
            if (Directory.GetParent(directory) is { Exists: true } userDirectory)
            {
                foreach (var sibling in Directory.EnumerateDirectories(userDirectory.FullName))
                {
                    if (!string.Equals(Path.GetFullPath(sibling), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase))
                        others += Load(sibling).Bytes;
                }
            }

            if (others + current.Bytes + bytes > limits.MaxBytesPerUser)
                return LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerUser, limits.MaxBytesPerUser, others + current.Bytes);

            Store(directory, new Usage(current.Files + 1, current.Bytes + bytes), createDirectory: true);
            return LargeInputQuotaResult.Allowed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string tenantId, string userId, string sessionId, long bytes, CancellationToken cancellationToken = default)
    {
        var directory = LocalLargeInputStore.GetMetadataDirectory(workspace, tenantId, userId, sessionId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_usage.TryGetValue(directory, out var current))
                Store(directory, new Usage(Math.Max(0, current.Files - 1), Math.Max(0, current.Bytes - bytes)));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask SetSessionUsageAsync(
        string tenantId, string userId, string sessionId, int files, long bytes, CancellationToken cancellationToken = default)
    {
        var directory = LocalLargeInputStore.GetMetadataDirectory(workspace, tenantId, userId, sessionId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Store(directory, new Usage(Math.Max(0, files), Math.Max(0, bytes)));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
    {
        var directory = LocalLargeInputStore.GetMetadataDirectory(workspace, tenantId, userId, sessionId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _usage.Remove(directory);
            SharedFolder.TryDelete(Path.Combine(directory, LocalLargeInputStore.UsageFile));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Keeps the counters of a session in memory and in its <c>usage.json</c> (a cache: a failed write is recounted at the next start).</summary>
    private void Store(string directory, Usage usage, bool createDirectory = false)
    {
        _usage[directory] = usage;
        if (createDirectory) Directory.CreateDirectory(directory);
        if (!Directory.Exists(directory)) return;
        try
        {
            var path = Path.Combine(directory, LocalLargeInputStore.UsageFile);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new { files = usage.Files, bytes = usage.Bytes }));
            try { File.Move(temporary, path, overwrite: true); }
            finally { SharedFolder.TryDelete(temporary); }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The counter file is only a cache of the metadata files.
        }
    }

    private Usage Load(string directory)
    {
        if (_usage.TryGetValue(directory, out var cached)) return cached;
        Usage? stored = null;
        var usagePath = Path.Combine(directory, LocalLargeInputStore.UsageFile);
        if (File.Exists(usagePath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(usagePath));
                stored = new Usage(document.RootElement.GetProperty("files").GetInt32(), document.RootElement.GetProperty("bytes").GetInt64());
            }
            catch (Exception exception) when (exception is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                stored = null;
            }
        }

        // The counter file is a cache: when it is missing, unreadable or counts a different number of messages than there are metadata
        // files (a crash between the two writes), the metadata files decide.
        var files = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*" + LocalLargeInputStore.MetaSuffix).Count() : 0;
        var usage = stored is not null && stored.Files == files ? stored : Recount(directory);
        _usage[directory] = usage;
        return usage;
    }

    private static Usage Recount(string directory)
    {
        var (files, bytes) = LocalLargeInputStore.CountMessages(directory);
        return new Usage(files, bytes);
    }
}
