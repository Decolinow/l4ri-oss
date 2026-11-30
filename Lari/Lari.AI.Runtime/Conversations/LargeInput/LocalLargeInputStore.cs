using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Shared.Files;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Conversations.LargeInput;

/// <summary>
/// <see cref="ILargeInputStore"/> on the agent workspace (the <c>agent-files</c> storage usage, which stays on local disk because
/// the file tools open files by path).
/// </summary>
/// <remarks>
/// One file holds the message: <c>tenants/{t}/users/{u}/sessions/{s}/chat-input/{name}.txt</c>, the directory <c>read_file</c>
/// resolves a relative path against. Its content is the user's text with line endings normalized and long lines wrapped. The
/// metadata (file id, name, sizes, creation time and the SHA-256 of the saved bytes) is kept outside the tool root in
/// <c>chat-inputs/{t}/{u}/{s}/{id}.meta.json</c>, next to <c>activity.json</c> (last use of the session and its raw ids). The counters
/// the caps are checked against belong to an <see cref="ILargeInputQuotaStore"/>: the in-process one caches them in <c>usage.json</c>
/// beside the metadata, the durable one of a replicated host keeps them in the database (the metadata files stay the authority and a
/// recount replaces the counters). The file is made read-only and the write tools refuse the folder; the recorded hash
/// still tells the chat when something changed it anyway. A message saved by an earlier version also has its untouched original as
/// <c>{id}.txt</c> beside the metadata; it is still served and removed with the rest. None of the names matches the upload sweep
/// (<c>*.lari.json</c>) or the tool-output sweep (<c>.lari-temp/tool-output</c>), so this store alone decides when a message expires.
/// </remarks>
public sealed class LocalLargeInputStore : ILargeInputStore
{
    /// <summary>Name of the directory of the agent workspace that holds the saved messages.</summary>
    public const string AgentDirectory = "chat-input";
    internal const string MetadataDirectory = "chat-inputs";
    internal const string MetaSuffix = ".meta.json";
    private const string ActivityFile = "activity.json";
    internal const string UsageFile = "usage.json";

    private readonly IAgentWorkspaceDirectory _workspace;
    private readonly ChatInputOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<LocalLargeInputStore>? _logger;

    // The counters the caps are checked against: this process's (usage.json cache) or the durable store shared by the replicas.
    private readonly ILargeInputQuotaStore _quota;
    private readonly LargeInputQuotaLimits _limits;

    /// <summary>Test hook: runs after the directories of a save exist and before anything is written to them.</summary>
    internal Action? AfterDirectoriesCreated { get; set; }

    /// <summary>Test hook: runs in the retention sweep after the session is judged idle, just before the last look at its activity.</summary>
    internal Action<string>? BeforeSessionDirectoryDeleted { get; set; }

    /// <summary>
    /// Creates the store in the agent workspace; the options default to <see cref="ChatInputOptions"/> defaults.
    /// </summary>
    public LocalLargeInputStore(
        IAgentWorkspaceDirectory workspace,
        ChatInputOptions? options = null,
        TimeProvider? clock = null,
        ILogger<LocalLargeInputStore>? logger = null,
        ILargeInputQuotaStore? quota = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _options = (options ?? new ChatInputOptions()).EnsureValid();
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _quota = quota ?? new LocalLargeInputQuotaStore(_workspace);
        _limits = new LargeInputQuotaLimits(_options.MaxLargeInputFilesPerSession, _options.MaxLargeInputBytesPerSession, _options.MaxLargeInputBytesPerUser);
    }

    /// <inheritdoc />
    public async Task<SavedLargeInput> SaveAsync(
        string text,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("A session id is required.", nameof(sessionId));

        var now = _clock.GetUtcNow();
        var fileId = Guid.CreateVersion7().ToString("N");
        var fileName = $"message-{now:yyyyMMdd-HHmmss}-{fileId[^8..]}.txt";
        var normalized = LargeInputText.Normalize(text, _options.MaxLineCharacters);
        var content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(normalized.Text);
        var sha256 = Convert.ToHexString(SHA256.HashData(content));

        var metadataDirectory = GetMetadataDirectory(tenantId, userId, sessionId);
        var reservation = await _quota.TryReserveAsync(tenantId, userId, sessionId, content.LongLength, _limits, cancellationToken).ConfigureAwait(false);
        if (!reservation.Accepted)
            throw new LargeInputQuotaExceededException(reservation.RefusedKey!, reservation.Limit, reservation.Current, content.LongLength);

        var agentDirectory = Path.Combine(_workspace.GetSessionDirectory(tenantId, userId, sessionId), AgentDirectory);
        var agentPath = Path.Combine(agentDirectory, fileName);
        var metaPath = Path.Combine(metadataDirectory, fileId + MetaSuffix);
        var saved = new SavedLargeInput(
            fileId,
            fileName,
            $"{AgentDirectory}/{fileName}",
            text.Length,
            normalized.Lines,
            content.LongLength,
            LargeInputText.ApproximateTokens(text.Length),
            normalized.LinesPerRead,
            normalized.Wrapped,
            now);
        var meta = new Meta(fileId, fileName, now, tenantId, userId, sessionId, sha256, content.LongLength, text.Length, normalized.Lines);

        var completed = false;
        try
        {
            Directory.CreateDirectory(agentDirectory);
            Directory.CreateDirectory(metadataDirectory);
            AfterDirectoriesCreated?.Invoke();
            // The session is marked in use before anything is written, so a sweep that runs now leaves its directory alone.
            await TouchAsync(metadataDirectory, now, tenantId, userId, sessionId, cancellationToken).ConfigureAwait(false);
            await WriteBytesAsync(agentPath, content, cancellationToken).ConfigureAwait(false);
            MakeReadOnly(agentPath);
            await WriteBytesAsync(metaPath, JsonSerializer.SerializeToUtf8Bytes(meta), cancellationToken).ConfigureAwait(false);
            await TouchAsync(metadataDirectory, now, tenantId, userId, sessionId, cancellationToken).ConfigureAwait(false);
            completed = true;
            return saved;
        }
        finally
        {
            if (!completed)
            {
                TryDelete(agentPath);
                TryDelete(metaPath);
                await _quota.ReleaseAsync(tenantId, userId, sessionId, content.LongLength, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<LargeInputContent?> ReadAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(fileId, out var parsed) || string.IsNullOrWhiteSpace(sessionId)) return null;
        var id = parsed.ToString("N");
        var directory = GetMetadataDirectory(tenantId, userId, sessionId);

        // A message saved before the original copy was dropped still has it, unmodified.
        var legacyPath = Path.Combine(directory, id + ".txt");
        if (File.Exists(legacyPath))
        {
            try
            {
                return new LargeInputContent(await File.ReadAllTextAsync(legacyPath, cancellationToken).ConfigureAwait(false), false);
            }
            catch (FileNotFoundException)
            {
                // Removed between the check and the read: fall through to the saved file.
            }
        }

        if (TryReadMeta(Path.Combine(directory, id + MetaSuffix)) is not { } meta) return null;
        var path = AgentPathOf(meta);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        var modified = meta.Sha256 is not null
            && !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), meta.Sha256, StringComparison.OrdinalIgnoreCase);
        return new LargeInputContent(new UTF8Encoding(false).GetString(bytes), modified);
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(fileId, out var parsed) || string.IsNullOrWhiteSpace(sessionId)) return Task.FromResult(false);
        var id = parsed.ToString("N");
        var directory = GetMetadataDirectory(tenantId, userId, sessionId);
        if (File.Exists(Path.Combine(directory, id + ".txt"))) return Task.FromResult(true);
        return Task.FromResult(TryReadMeta(Path.Combine(directory, id + MetaSuffix)) is { } meta && File.Exists(AgentPathOf(meta)));
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(fileId, out var parsed) || string.IsNullOrWhiteSpace(sessionId)) return false;
        var directory = GetMetadataDirectory(tenantId, userId, sessionId);
        if (TryReadMeta(Path.Combine(directory, parsed.ToString("N") + MetaSuffix)) is not { } meta) return false;
        Remove(directory, meta);
        await RebuildUsageAsync(directory, tenantId, userId, sessionId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task TouchSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
    {
        var directory = GetMetadataDirectory(tenantId, userId, sessionId);
        // A session without a saved message has nothing to keep alive.
        if (!Directory.Exists(directory)) return;
        await TouchAsync(directory, _clock.GetUtcNow(), tenantId, userId, sessionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
    {
        var directory = GetMetadataDirectory(tenantId, userId, sessionId);
        if (!Directory.Exists(directory)) return 0;
        var removed = 0;
        foreach (var metaPath in Directory.EnumerateFiles(directory, "*" + MetaSuffix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryReadMeta(metaPath) is { } meta)
            {
                Remove(directory, meta);
                removed++;
            }
        }

        await _quota.DeleteSessionAsync(tenantId, userId, sessionId, cancellationToken).ConfigureAwait(false);
        TryDelete(Path.Combine(directory, ActivityFile));
        TryDelete(Path.Combine(directory, UsageFile));
        SharedFolder.TryDeleteDirectory(directory, recursive: false);
        return removed;
    }

    /// <inheritdoc />
    public async Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        var root = Path.Combine(_workspace.RootDirectory, MetadataDirectory);
        if (!Directory.Exists(root)) return 0;

        var cutoff = _clock.GetUtcNow() - _options.LargeInputRetention;
        var deleted = 0;
        foreach (var directory in EnumerateSessionDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // A session that was used within the retention keeps every message, however old.
                if (ReadActivity(directory) is { } lastActivity && lastActivity > cutoff) continue;
                var removedHere = 0;
                Meta? lastSeen = null;
                foreach (var metaPath in Directory.EnumerateFiles(directory, "*" + MetaSuffix))
                {
                    if (TryReadMeta(metaPath) is not { } meta) continue;
                    lastSeen = meta;
                    if (meta.CreatedAt > cutoff) continue;
                    // Counted only when this sweep removed the message; one that another replica removed first is already gone.
                    if (Remove(directory, meta)) removedHere++;
                }

                deleted += removedHere;
                // The raw ids of the session: from its activity record, or from a message it held (the folder names are hashes).
                var identity = ReadIdentity(directory) ?? (lastSeen is null ? null : (lastSeen.TenantId, lastSeen.UserId, lastSeen.SessionId));
                if (removedHere > 0 && identity is var (tenant, user, session))
                    await RebuildUsageAsync(directory, tenant, user, session, cancellationToken).ConfigureAwait(false);

                if (Directory.EnumerateFileSystemEntries(directory).Any(entry => !IsBookkeeping(entry))) continue;

                // The session may have been used while the messages were removed: look again just before the directory goes.
                BeforeSessionDirectoryDeleted?.Invoke(directory);
                if (ReadActivity(directory) is { } latest && latest > cutoff) continue;
                if (identity is var (deletedTenant, deletedUser, deletedSession))
                    await _quota.DeleteSessionAsync(deletedTenant, deletedUser, deletedSession, cancellationToken).ConfigureAwait(false);
                TryDelete(Path.Combine(directory, ActivityFile));
                TryDelete(Path.Combine(directory, UsageFile));
                SharedFolder.TryDeleteDirectory(directory, recursive: false);
            }
            catch (Exception exception) when (SharedFolder.IsAlreadyGone(exception))
            {
                // Another replica's sweep removed the session or a message first: nothing to do, and the pass goes on.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(exception, "Could not remove expired saved chat messages in {Directory}.", directory);
            }
        }

        return deleted;
    }

    private static bool IsBookkeeping(string entry)
        => entry.EndsWith(ActivityFile, StringComparison.Ordinal) || entry.EndsWith(UsageFile, StringComparison.Ordinal);

    private string AgentPathOf(Meta meta) => Path.Combine(
        _workspace.GetSessionDirectory(meta.TenantId, meta.UserId, meta.SessionId),
        AgentDirectory,
        Path.GetFileName(meta.FileName));

    private bool Remove(string metadataDirectory, Meta meta)
    {
        TryDelete(AgentPathOf(meta));
        TryDelete(Path.Combine(metadataDirectory, meta.FileId + ".txt"));
        return SharedFolder.TryDelete(Path.Combine(metadataDirectory, meta.FileId + MetaSuffix));
    }

    // ---- files ----------------------------------------------------------------------------------------------------------

    private static IEnumerable<string> EnumerateSessionDirectories(string root)
    {
        foreach (var tenant in Directory.EnumerateDirectories(root))
        foreach (var user in Directory.EnumerateDirectories(tenant))
        foreach (var session in Directory.EnumerateDirectories(user))
            yield return session;
    }

    private string GetMetadataDirectory(string tenantId, string userId, string sessionId)
        => GetMetadataDirectory(_workspace, tenantId, userId, sessionId);

    internal static string GetMetadataDirectory(IAgentWorkspaceDirectory workspace, string tenantId, string userId, string sessionId)
    {
        return Path.Combine(
            workspace.RootDirectory,
            MetadataDirectory,
            LocalAgentWorkspaceDirectory.HashSegment(tenantId, "default-tenant"),
            LocalAgentWorkspaceDirectory.HashSegment(userId, "anonymous-user"),
            LocalAgentWorkspaceDirectory.HashSegment(sessionId, "sessionless"));
    }

    /// <summary>Recounts a session from its metadata files (the authority) and hands the result to the quota store.</summary>
    private async Task RebuildUsageAsync(string metadataDirectory, string tenantId, string userId, string sessionId, CancellationToken cancellationToken)
    {
        var (files, bytes) = CountMessages(metadataDirectory);
        await _quota.SetSessionUsageAsync(tenantId, userId, sessionId, files, bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The number of saved messages of a session folder and the bytes they store, counted from the metadata files.</summary>
    internal static (int Files, long Bytes) CountMessages(string metadataDirectory)
    {
        if (!Directory.Exists(metadataDirectory)) return (0, 0);
        var files = 0;
        var bytes = 0L;
        foreach (var metaPath in Directory.EnumerateFiles(metadataDirectory, "*" + MetaSuffix))
        {
            if (TryReadMeta(metaPath) is not { } meta) continue;
            files++;
            bytes += meta.StoredBytes;
        }

        return (files, bytes);
    }

    /// <summary>The raw ids recorded in the session's activity file, when it has them.</summary>
    private static (string TenantId, string UserId, string SessionId)? ReadIdentity(string directory)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, ActivityFile)));
            var root = document.RootElement;
            return root.TryGetProperty("tenantId", out var tenant) && root.TryGetProperty("userId", out var user) && root.TryGetProperty("sessionId", out var session)
                && tenant.GetString() is { } tenantId && user.GetString() is { } userId && session.GetString() is { } sessionId
                    ? (tenantId, userId, sessionId)
                    : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ReadActivity(string directory)
    {
        var path = Path.Combine(directory, ActivityFile);
        if (!File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.GetProperty("lastActivityAt").GetDateTimeOffset();
        }
        catch (Exception exception) when (exception is IOException or JsonException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    // Several sends of one session record their use at the same moment and replace the same file; on Windows a replace can fail
    // while another one has it open. The record is only a hint for the sweep (every send writes it again), so a lost update is
    // retried once and then ignored rather than failing a send.
    private static async Task TouchAsync(string directory, DateTimeOffset now, string tenantId, string userId, string sessionId, CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, ActivityFile);
        // The raw ids go with the time: the folder names are hashes, and a sweep that removes the session needs them for its counters.
        var content = JsonSerializer.SerializeToUtf8Bytes(new { lastActivityAt = now, tenantId, userId, sessionId });
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await WriteBytesAsync(path, content, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(10 * (attempt + 1), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static Meta? TryReadMeta(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Meta>(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes through a temporary file. When the directory is missing (a sweep removed an idle session's directory while this
    /// write was starting) it is created again and the write is tried once more.
    /// </summary>
    private static async Task WriteBytesAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, content, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (DirectoryNotFoundException) when (attempt == 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            finally
            {
                TryDelete(temporary);
            }
        }
    }

    private static void MakeReadOnly(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Best effort: the write tools refuse the folder and the recorded hash reports a change anyway.
        }
    }

    // Best effort: a file another replica removed first is already gone, and one that is busy is left for the next sweep.
    private static void TryDelete(string path) => SharedFolder.TryDelete(path);

    /// <summary>What is stored beside the saved file. The raw identifiers are needed to find it again (its path is hashed).</summary>
    internal sealed record Meta(
        string FileId,
        string FileName,
        DateTimeOffset CreatedAt,
        string TenantId,
        string UserId,
        string SessionId,
        string? Sha256 = null,
        long StoredBytes = 0,
        long Characters = 0,
        long Lines = 0);
}
