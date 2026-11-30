using System.Globalization;
using System.Text.Json;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.Samples.Common;

namespace Lari.Samples.SocialPublisher;

/// <summary>Where a job stands. <see cref="Confirmed"/>, <see cref="Stopped"/>, <see cref="NeedsReview"/> and <see cref="Failed"/> are final.</summary>
public enum JobState
{
    /// <summary>Waiting for its due time or for its turn.</summary>
    Planned,

    /// <summary>Published and not yet confirmed by a status read.</summary>
    Published,

    /// <summary>Published and its status was read back as published (or processing finished).</summary>
    Confirmed,

    /// <summary>Stopped by an error that a retry cannot fix; no other job is affected.</summary>
    Stopped,

    /// <summary>The outcome is unknown and could not be reconciled; a person must look at the account. Never retried.</summary>
    NeedsReview,

    /// <summary>A retryable error persisted past the last attempt.</summary>
    Failed
}

/// <summary>One post for one network, with everything the runner decided about it.</summary>
public sealed class JobRecord
{
    /// <summary>Stable key: campaign, post and network. It is also the idempotency key sent with the post.</summary>
    public string JobKey { get; set; } = string.Empty;

    /// <summary>The post id from the campaign.</summary>
    public string PostId { get; set; } = string.Empty;

    /// <summary>The network.</summary>
    public string Network { get; set; } = string.Empty;

    /// <summary>The state.</summary>
    public JobState State { get; set; }

    /// <summary>When the runner may publish it (the runner's own schedule). A natively scheduled post is due at once.</summary>
    public DateTimeOffset DueAt { get; set; }

    /// <summary>The instant the platform publishes it when the network schedules natively; null otherwise.</summary>
    public DateTimeOffset? NativeAt { get; set; }

    /// <summary>The post id the network returned.</summary>
    public string? ExternalId { get; set; }

    /// <summary>Attempts made (including the first).</summary>
    public int Attempts { get; set; }

    /// <summary>The last error code, when there was one.</summary>
    public string? ErrorCode { get; set; }

    /// <summary>A short note: how the job ended.</summary>
    public string? Detail { get; set; }

    /// <summary>When the publish call succeeded, on the runner's clock.</summary>
    public DateTimeOffset? PublishedAt { get; set; }

    /// <summary>The last status read from the network.</summary>
    public string? RemoteStatus { get; set; }

    /// <summary>The permalink the network gave, or null. Never invented.</summary>
    public string? Permalink { get; set; }

    /// <summary>
    /// True when the id came from reconciliation and not from the publish call: the identifier the failed result carried
    /// (<see cref="PublishResult.ReconciliationId"/>) or, when it carried none, a post the locator found.
    /// </summary>
    public bool Reconciled { get; set; }
}

/// <summary>
/// The runner's own record of what it did, persisted as JSON so a restart does not publish a post twice. The adapters
/// keep no such record: they only forward the idempotency key.
/// </summary>
public sealed class PublishLedger
{
    private readonly string? _path;
    private readonly Dictionary<string, JobRecord> _records = new(StringComparer.Ordinal);

    /// <summary>Creates a ledger, loading <paramref name="path"/> when it exists. A null path keeps it in memory only.</summary>
    public PublishLedger(string? path)
    {
        _path = path;
        if (path is not null && File.Exists(path))
        {
            var loaded = JsonSerializer.Deserialize<List<JobRecord>>(File.ReadAllText(path)) ?? [];
            foreach (var record in loaded)
            {
                _records[record.JobKey] = record;
            }
        }
    }

    /// <summary>The records, in insertion order of the key.</summary>
    public IReadOnlyCollection<JobRecord> Records => _records.Values.OrderBy(r => r.JobKey, StringComparer.Ordinal).ToArray();

    /// <summary>The record of a job, or null.</summary>
    public JobRecord? Find(string jobKey) => _records.GetValueOrDefault(jobKey);

    /// <summary>Stores a record and writes the file.</summary>
    public void Save(JobRecord record)
    {
        _records[record.JobKey] = record;
        if (_path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_records.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}

/// <summary>
/// Finds a post on the network that the runner has no id for. The runner asks it only when a failed result left the outcome
/// unknown and carried no <see cref="PublishResult.ReconciliationId"/> (X, LinkedIn, a Facebook feed post and a YouTube
/// upload return no identifier before their final answer), because the status adapters need a post id. A person or another
/// system must supply it. Offline, this reads what the fake upstream created.
/// </summary>
public interface IPostLocator
{
    /// <summary>Returns the ids of posts on <paramref name="network"/> that the ledger does not know, newest last.</summary>
    Task<IReadOnlyList<string>> FindUnknownAsync(string network, IReadOnlySet<string> knownIds, CancellationToken cancellationToken);
}

/// <summary>Settings of the runner.</summary>
public sealed class RunnerOptions
{
    /// <summary>The campaign id (part of every idempotency key).</summary>
    public required string CampaignId { get; init; }

    /// <summary>The tenant sent with every post and status request.</summary>
    public string TenantId { get; init; } = SampleHostDefaults.TenantId;

    /// <summary>Attempts per job, including the first.</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>First backoff; it doubles after each retry. A <see cref="PublishResult.RetryAfter"/> from the platform replaces it.</summary>
    public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Status reads per job before it is left as published but unconfirmed.</summary>
    public int StatusPolls { get; init; } = 5;

    /// <summary>Time between status reads.</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Real mode: publish only what cannot be public (draft or private) and mark Facebook posts unpublished.</summary>
    public bool NonPublicOnly { get; init; }
}

/// <summary>
/// Publishes the approved proposals through <see cref="IContentPublisher"/>: a stable idempotency key per job, the
/// runner's own schedule for the networks that cannot schedule, retry of exactly what the result marks retryable (after the
/// wait the platform asked for), reconciliation of an unknown outcome before any retry, and status polling until a final
/// status. No network is assumed to deduplicate by the key: the ledger is what prevents a second post.
/// </summary>
public sealed class CampaignRunner(
    IContentPublisher publisher,
    IContentPublishingStatusResolver status,
    PublishLedger ledger,
    TimeProvider clock,
    Func<TimeSpan, Task> delay,
    IPostLocator? locator,
    SampleConsole console,
    RunnerOptions options)
{
    /// <summary>Called before each publish call of a job (a test or the scenario injects failures here).</summary>
    public Func<JobRecord, Task>? BeforePublish { get; set; }

    /// <summary>Called after a job was published, with its id.</summary>
    public Func<JobRecord, string, Task>? AfterPublish { get; set; }

    /// <summary>The idempotency key of a job: campaign, post and network, identical on every retry and every re-run.</summary>
    public static string KeyFor(string campaignId, string postId, string network)
        => string.Create(CultureInfo.InvariantCulture, $"{campaignId}.{postId}.{network}");

    /// <summary>Plans the jobs (new ones are added to the ledger), then runs them in due order.</summary>
    public async Task<IReadOnlyList<(JobRecord Record, PostProposal Proposal)>> RunAsync(
        IReadOnlyList<PostProposal> proposals, DateTimeOffset start, CancellationToken cancellationToken)
    {
        var jobs = new List<(JobRecord Record, PostProposal Proposal)>();
        foreach (var proposal in proposals)
        {
            var key = KeyFor(options.CampaignId, proposal.PostId, proposal.Network);
            var record = ledger.Find(key) ?? new JobRecord
            {
                JobKey = key,
                PostId = proposal.PostId,
                Network = proposal.Network,
                State = JobState.Planned,
                DueAt = proposal.Native ? start : proposal.ScheduleAt ?? start,
                NativeAt = proposal.Native ? proposal.ScheduleAt : null
            };
            ledger.Save(record);
            jobs.Add((record, proposal));
        }

        foreach (var (record, proposal) in jobs.OrderBy(j => j.Record.DueAt).ThenBy(j => Array.IndexOf(Networks.All, j.Record.Network)))
        {
            if (record.State is not JobState.Planned)
            {
                console.Line($"{Stamp(start)} {record.Network,-9} {record.PostId,-9} skipped: the ledger says {record.State} ({record.ExternalId ?? record.ErrorCode})");
                continue;
            }

            var wait = record.DueAt - clock.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                console.Line($"{Stamp(start)} waiting {FormatSpan(wait)} for the due time of {record.Network}/{record.PostId}");
                await delay(wait);
            }

            await PublishAsync(record, proposal, start, cancellationToken);
            if (record.State is JobState.Published)
            {
                await PollAsync(record, proposal, start, cancellationToken);
            }

            ledger.Save(record);
        }

        return jobs;
    }

    private async Task PublishAsync(JobRecord job, PostProposal proposal, DateTimeOffset start, CancellationToken ct)
    {
        var schedule = job.NativeAt is { } native
            ? $"native, the platform publishes at {Offset(start, native)}"
            : $"runner schedule, due {Offset(start, job.DueAt)}";
        console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} {schedule}");
        var content = BuildContent(job, proposal);

        while (job.Attempts < options.MaxAttempts)
        {
            job.Attempts++;
            if (BeforePublish is not null)
            {
                await BeforePublish(job);
            }

            var result = await publisher.PublishAsync(content, ct);
            if (result.IsSuccess)
            {
                job.State = JobState.Published;
                job.ExternalId = result.ExternalPostId;
                job.PublishedAt = clock.GetUtcNow();
                console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} attempt {job.Attempts}: published as {job.ExternalId}");
                if (AfterPublish is not null)
                {
                    await AfterPublish(job, job.ExternalId!);
                }

                return;
            }

            job.ErrorCode = result.ErrorCode;
            if (result.ReconciliationId is { } known)
            {
                console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} attempt {job.Attempts}: {result.ErrorCode}, the result carries an identifier");
                if (await AdoptByIdAsync(job, proposal, known, start, ct))
                {
                    return;
                }
            }

            var verdict = Classify(result);
            console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} attempt {job.Attempts}: {result.ErrorCode} -> {verdict}");
            switch (verdict)
            {
                case Verdict.Retry when job.Attempts < options.MaxAttempts:
                {
                    var wait = result.RetryAfter ?? TimeSpan.FromTicks(options.Backoff.Ticks << (job.Attempts - 1));
                    var source = result.RetryAfter is null ? "backoff" : "Retry-After";
                    console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} retrying in {FormatSpan(wait)} ({source}) with the same key");
                    await delay(wait);
                    continue;
                }

                case Verdict.Retry:
                    job.State = JobState.Failed;
                    job.Detail = "retries exhausted";
                    return;
                case Verdict.Unknown:
                    // The write may have been applied and no network deduplicates by the key: never retried blindly.
                    if (await ReconcileAsync(job, start, ct))
                    {
                        return;
                    }

                    job.State = JobState.NeedsReview;
                    job.Detail = "outcome unknown and nothing found; check the account before publishing again";
                    return;
                default:
                    job.State = JobState.Stopped;
                    job.Detail = $"not retried: {result.ErrorCode}";
                    return;
            }
        }
    }

    /// <summary>
    /// Reads the status of the identifier a failed result carried. A post the platform shows (published or still processing)
    /// is adopted without a retry; a post it does not know leaves the normal retry rules in charge.
    /// </summary>
    private async Task<bool> AdoptByIdAsync(JobRecord job, PostProposal proposal, string id, DateTimeOffset start, CancellationToken ct)
    {
        var snapshot = await status.GetStatusAsync(
            new PublishingStatusRequest(job.Network, id, AccountMetadata(proposal), options.TenantId), ct);
        if (snapshot.Status is not (PublishingRemoteStatus.Published or PublishingRemoteStatus.Processing))
        {
            console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} reconcile: the identifier {id} reads {snapshot.Status}; not adopted");
            return false;
        }

        job.ExternalId = id;
        job.Reconciled = true;
        job.State = JobState.Published;
        job.PublishedAt = clock.GetUtcNow();
        console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} reconcile: the failed result carried {id}, status {snapshot.Status}, adopted without a retry");
        return true;
    }

    /// <summary>The result had no identifier: ask the locator (a person, in real life) for a post the ledger does not know.</summary>
    private async Task<bool> ReconcileAsync(JobRecord job, DateTimeOffset start, CancellationToken ct)
    {
        if (locator is null)
        {
            console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} reconcile: the result carried no identifier and there is no locator");
            return false;
        }

        var known = ledger.Records.Where(r => r.Network == job.Network && r.ExternalId is not null)
            .Select(r => r.ExternalId!).ToHashSet(StringComparer.Ordinal);
        var found = await locator.FindUnknownAsync(job.Network, known, ct);
        if (found.Count != 1)
        {
            console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} reconcile: {found.Count} unknown posts on the account");
            return false;
        }

        job.ExternalId = found[0];
        job.Reconciled = true;
        job.State = JobState.Published;
        job.PublishedAt = clock.GetUtcNow();
        console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} reconcile: found {job.ExternalId} on the account, adopted without a retry");
        return true;
    }

    /// <summary>Reads the status of every job that was published and not confirmed yet (for example a natively scheduled post, once its time came).</summary>
    public async Task ConfirmPendingAsync(
        IReadOnlyList<(JobRecord Record, PostProposal Proposal)> jobs, DateTimeOffset start, CancellationToken cancellationToken)
    {
        foreach (var (record, proposal) in jobs.Where(j => j.Record.State is JobState.Published))
        {
            await PollAsync(record, proposal, start, cancellationToken);
            ledger.Save(record);
        }
    }

    private async Task PollAsync(JobRecord job, PostProposal proposal, DateTimeOffset start, CancellationToken ct)
    {
        var polls = job.NativeAt is not null ? 1 : options.StatusPolls;
        for (var poll = 1; poll <= polls; poll++)
        {
            var snapshot = await status.GetStatusAsync(
                new PublishingStatusRequest(
                    job.Network, job.ExternalId!, AccountMetadata(proposal), options.TenantId), ct);
            job.RemoteStatus = snapshot.Status.ToString();
            job.Permalink = snapshot.PermalinkUrl;
            console.Line($"{Stamp(start)} {job.Network,-9} {job.PostId,-9} status read {poll}: {snapshot.Status}, link: {snapshot.PermalinkUrl ?? "(none)"}");
            if (snapshot.Status is PublishingRemoteStatus.Published)
            {
                job.State = JobState.Confirmed;
                return;
            }

            if (snapshot.Status is PublishingRemoteStatus.Failed or PublishingRemoteStatus.NotFound)
            {
                job.State = JobState.Failed;
                job.Detail = $"status {snapshot.Status}: {snapshot.ErrorCode}";
                return;
            }

            if (poll < polls)
            {
                await delay(options.StatusInterval);
            }
        }

        job.Detail = "published, not yet confirmed";
    }

    private static Dictionary<string, string>? AccountMetadata(PostProposal proposal)
        => proposal.Account is null ? null : new Dictionary<string, string> { [PlatformMetadataKeys.AccountId] = proposal.Account };

    private PublishableContent BuildContent(JobRecord job, PostProposal proposal)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (job.Network)
        {
            case Networks.Facebook:
                if (proposal.Link is not null)
                {
                    metadata[PlatformMetadataKeys.Facebook.Format] = PlatformMetadataKeys.Facebook.FormatLink;
                    metadata[PlatformMetadataKeys.Facebook.Link] = proposal.Link;
                }

                if (job.NativeAt is { } native)
                {
                    metadata[PlatformMetadataKeys.Facebook.ScheduledPublishAt] = native.ToString("O", CultureInfo.InvariantCulture);
                }
                else if (options.NonPublicOnly)
                {
                    metadata[PlatformMetadataKeys.Facebook.PublishMode] = PlatformMetadataKeys.Facebook.ModeUnpublished;
                }

                break;
            case Networks.YouTube:
                metadata[PlatformMetadataKeys.YouTube.MadeForKids] = "false";
                break;
        }

        if (proposal.Account is not null)
        {
            metadata[PlatformMetadataKeys.AccountId] = proposal.Account;
        }

        return new PublishableContent(
            job.Network,
            proposal.Text,
            proposal.MediaKey is null ? [] : [proposal.MediaKey],
            ScheduledFor: null,
            PlatformMetadata: metadata,
            IdempotencyKey: job.JobKey,
            TenantId: options.TenantId);
    }

    private enum Verdict
    {
        Retry,
        Unknown,
        Stop
    }

    /// <summary>
    /// What the result says to do. <c>Retryable</c> is the adapter's own statement that repeating the publish with the same
    /// key cannot duplicate it. An unknown outcome or a server error that is not retryable may have been applied, so it is
    /// reconciled before anything else; every other failure is final.
    /// </summary>
    private static Verdict Classify(PublishResult result)
        => result.Retryable
            ? Verdict.Retry
            : result.ErrorKind is PublishErrorKinds.OutcomeUnknown or PublishErrorKinds.ServerError
                ? Verdict.Unknown
                : Verdict.Stop;

    private string Stamp(DateTimeOffset start) => $"[{Offset(start, clock.GetUtcNow())}]";

    private static string Offset(DateTimeOffset start, DateTimeOffset at)
    {
        var span = at - start;
        return string.Create(CultureInfo.InvariantCulture, $"t+{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}");
    }

    private static string FormatSpan(TimeSpan span)
        => span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}h{span.Minutes:D2}m")
            : span.TotalMinutes >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes}m{span.Seconds:D2}s")
                : string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalSeconds}s");
}
