using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// <see cref="IRunMediaReferences"/> over the run store: returns the media references attached to the run (or its
/// delegation root for a delegated child) followed by references attached by the same owner in earlier top-level turns
/// of the same chat session, deduplicated newest-first. When a media index is registered, live media that tools produced
/// in that session for the same owner follows, including what was produced during the current turn.
/// </summary>
public sealed class RunStoreMediaReferences : IRunMediaReferences
{
    private const string UploadSource = "chat-upload";

    private readonly IRunStore _runs;
    private readonly IUserMediaRecordStore? _media;
    private readonly TimeProvider _time;

    /// <summary>Builds the service.</summary>
    /// <param name="runs">The run store.</param>
    /// <param name="media">The user media index; without it only attachments are returned.</param>
    /// <param name="time">The clock that decides whether a stored item is still live.</param>
    public RunStoreMediaReferences(IRunStore runs, IUserMediaRecordStore? media = null, TimeProvider? time = null)
    {
        _runs = runs;
        _media = media;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaReference>> ListAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, tenantId, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return [];
        }

        var rootRun = run.MediaReferences.Count == 0 && run.RootRunId is { } root && root != runId
            ? await _runs.GetAsync(root, tenantId, cancellationToken).ConfigureAwait(false) ?? run
            : run;

        if (string.IsNullOrWhiteSpace(rootRun.SessionId))
        {
            return rootRun.MediaReferences;
        }

        var history = await _runs.SearchAsync(
            new RunSearchQuery(tenantId)
            {
                SessionId = rootRun.SessionId,
                OwnerUserId = string.IsNullOrEmpty(rootRun.UserId) ? null : rootRun.UserId,
                IncludeChildren = false,
                Sort = RunSearchSort.CreatedDesc,
                Limit = RunSearchQuery.MaxLimit
            },
            cancellationToken).ConfigureAwait(false);

        var collected = new List<MediaReference>(rootRun.MediaReferences.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddDistinct(rootRun.MediaReferences, collected, seen);

        foreach (var candidate in history.Items)
        {
            if (candidate.Id == rootRun.Id
                || candidate.CreatedAt > rootRun.CreatedAt
                || !string.Equals(candidate.UserId, rootRun.UserId, StringComparison.Ordinal)
                || candidate.MediaReferences.Count == 0)
            {
                continue;
            }

            AddDistinct(candidate.MediaReferences, collected, seen);
        }

        await AddSessionOutputAsync(tenantId, rootRun, collected, seen, cancellationToken).ConfigureAwait(false);

        return collected;
    }

    private async Task AddSessionOutputAsync(
        string tenantId,
        AgentRun rootRun,
        List<MediaReference> destination,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        // A run without an owner must not match anyone's library.
        if (_media is null || string.IsNullOrEmpty(rootRun.UserId))
        {
            return;
        }

        var records = await _media.ListByOwnerAsync(tenantId, rootRun.UserId, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();

        // Uploads are excluded: the user chooses which of them a message carries.
        AddDistinct(
            records
                .Where(record => record.State == UserMediaState.Available
                    && record.ExpiresAt > now
                    && string.Equals(record.SessionId, rootRun.SessionId, StringComparison.Ordinal)
                    && !string.Equals(record.Source, UploadSource, StringComparison.Ordinal))
                .Select(MediaReference.From)
                .ToArray(),
            destination,
            seen);
    }

    private static void AddDistinct(
        IReadOnlyList<MediaReference> source,
        List<MediaReference> destination,
        HashSet<string> seen)
    {
        foreach (var reference in source)
        {
            if (seen.Add(reference.MediaId))
            {
                destination.Add(reference);
            }
        }
    }

    /// <inheritdoc />
    public async Task<MediaReference?> FindAsync(string tenantId, AgentRunId runId, string mediaId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(mediaId))
        {
            return null;
        }

        var references = await ListAsync(tenantId, runId, cancellationToken).ConfigureAwait(false);
        return references.FirstOrDefault(reference => string.Equals(reference.MediaId, mediaId, StringComparison.Ordinal));
    }
}
