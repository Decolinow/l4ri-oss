using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.LiveSuites;

/// <summary>The publisher, the status adapter and the header probe of one container built for a text-post suite.</summary>
internal sealed class LiveTextClients(
    ServiceProvider provider, IContentPublishingAdapter publisher, IContentPublishingStatusAdapter status, LiveHeaderLog probe) : IDisposable
{
    public ServiceProvider Provider => provider;

    public IContentPublishingAdapter Publisher { get; } = publisher;

    public IContentPublishingStatusAdapter Status { get; } = status;

    public LiveHeaderLog Probe { get; } = probe;

    public void Dispose() => provider.Dispose();
}

/// <summary>
/// The scenarios of the text-post suites (X and LinkedIn), shared by source. A post is visible on the
/// account, so every scenario that publishes needs the public-post confirmation (checked again in the scenario before any
/// client is built), is bounded by the action budget, carries text that starts with <c>l4ri live contract check</c> and ends
/// with a GUID (no links, no mentions), and deletes what it created in a <c>finally</c> through the test-only
/// <paramref name="delete"/> helper (the adapters have no delete) with its own deadline. What the provider does with a
/// repeated key or a repeated text is observed and recorded, never asserted.
/// </summary>
internal sealed class LiveTextPostScenarios(
    LiveSuite suite,
    LiveActionBudget budget,
    LiveReport report,
    string network,
    Func<string?, LiveTextClients> build,
    Func<string, CancellationToken, Task<(bool Gone, string Outcome)>> delete,
    IReadOnlyList<(string Name, string Value)>? facts = null)
{
    public const string TenantId = "live-test";
    public const string BadToken = "invalid-token-not-real-0123456789";

    private static int next;

    private static string Caption() => $"l4ri live contract check {Guid.NewGuid():N}";

    private static string Key() => $"l4ri-live-{Guid.NewGuid():N}";

    private PublishableContent Content(string text, string key) => new(network, text, [], IdempotencyKey: key, TenantId: TenantId);

    private sealed class Tracked
    {
        public bool Deleted { get; set; }
    }

    private Tracked Track(LiveScenario s, LiveCleanup cleanup, string step, PublishResult published)
    {
        var tracked = new Tracked();
        if (!published.IsSuccess || string.IsNullOrWhiteSpace(published.ExternalPostId)) return tracked;
        var id = published.ExternalPostId!;
        cleanup.Add($"<{network}-post-{Interlocked.Increment(ref next)}>", async ct =>
        {
            if (tracked.Deleted) return true;
            var (gone, outcome) = await delete(id, ct);
            report.Observe(s, step, "cleanup_delete", outcome);
            return gone;
        });
        return tracked;
    }

    private void ObservePublish(LiveScenario s, string step, string what, PublishResult r)
    {
        if (r.IsSuccess) report.Observe(s, step, what, $"accepted; id_length={r.ExternalPostId!.Length}");
        else report.ObserveFailure(s, step, what, r.ErrorCode, r.ErrorDescription);
    }

    private void ObserveHeaders(LiveScenario s, string step, LiveTextClients c)
    {
        report.Observe(s, step, "rate_limit_headers", c.Probe.Headers.Count == 0 ? "none seen" : string.Join(", ", c.Probe.Headers));
        report.Observe(s, step, "http_statuses", string.Join(",", c.Probe.Statuses));
    }

    private async Task WithCleanupAsync(LiveScenario s, Func<LiveCleanup, Task> body)
    {
        var cleanup = new LiveCleanup(budget);
        try
        {
            await body(cleanup);
        }
        finally
        {
            var leftovers = await cleanup.RunAsync(suite);
            s.Note(leftovers.Count == 0 ? "cleanup=complete" : $"cleanup=INCOMPLETE leftovers={leftovers.Count}");
            if (leftovers.Count > 0)
            {
                throw new LiveScenarioException(
                    $"{leftovers.Count} test post(s) could not be deleted ({string.Join(", ", leftovers)}). Delete them from the test account by hand.");
            }
        }
    }

    /// <summary>Publishes one short post, reads it through the status adapter, deletes it and reads it again.</summary>
    public async Task PostReadDeleteAsync(LiveScenario s, string step)
    {
        LivePublicPost.Enforce(suite);
        using var c = build(null);
        foreach (var (name, value) in facts ?? []) report.Observe(s, step, name, value);
        await WithCleanupAsync(s, async cleanup =>
        {
            var content = Content(Caption(), Key());
            var published = await c.Publisher.PublishAsync(content, s.Token);
            var tracked = Track(s, cleanup, step, published);
            Assert.True(published.IsSuccess, $"The post was refused: {published.ErrorCode}.");
            Assert.False(string.IsNullOrWhiteSpace(published.ExternalPostId));
            ObservePublish(s, step, "publish", published);

            var status = await c.Status.GetStatusAsync(new PublishingStatusRequest(network, published.ExternalPostId!, null, TenantId), s.Token);
            report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");

            var (gone, outcome) = await DeleteWithOwnDeadlineAsync(published.ExternalPostId!);
            tracked.Deleted = gone;
            report.Observe(s, step, "delete", outcome);
            var after = await c.Status.GetStatusAsync(new PublishingStatusRequest(network, published.ExternalPostId!, null, TenantId), s.Token);
            report.Observe(s, step, "status_after_delete", $"{after.Status}; code={after.ErrorCode ?? "none"}");
            ObserveHeaders(s, step, c);
        });
    }

    /// <summary>Publishes twice with the same key and records whether the provider returned the same post, a duplicate or an error.</summary>
    public async Task SameKeyTwiceAsync(LiveScenario s, string step)
    {
        LivePublicPost.Enforce(suite);
        using var c = build(null);
        await WithCleanupAsync(s, async cleanup =>
        {
            var content = Content(Caption(), Key());
            var first = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, step, first);
            Assert.True(first.IsSuccess, $"The first post was refused: {first.ErrorCode}.");
            ObservePublish(s, step, "first_publish", first);

            var second = await c.Publisher.PublishAsync(content, s.Token);
            if (second.IsSuccess && second.ExternalPostId != first.ExternalPostId) Track(s, cleanup, step, second);
            report.Observe(s, step, "same_key_second_publish",
                !second.IsSuccess ? $"rejected; code={second.ErrorCode}"
                : second.ExternalPostId == first.ExternalPostId ? "same post id (deduplicated)" : "different post id (duplicate created)");
            ObserveHeaders(s, step, c);
        });
    }

    /// <summary>Two keys with the same text: the adapter must forward both; the provider may reject the second as a duplicate (recorded).</summary>
    public async Task DifferentKeysSameTextAsync(LiveScenario s, string step)
    {
        LivePublicPost.Enforce(suite);
        using var c = build(null);
        await WithCleanupAsync(s, async cleanup =>
        {
            var text = Caption();
            var first = await c.Publisher.PublishAsync(Content(text, Key()), s.Token);
            Track(s, cleanup, step, first);
            Assert.True(first.IsSuccess, $"The first post was refused: {first.ErrorCode}.");
            ObservePublish(s, step, "first_key", first);

            var second = await c.Publisher.PublishAsync(Content(text, Key()), s.Token);
            if (second.IsSuccess) Track(s, cleanup, step, second);
            // The adapter must accept a different key for the same text; whether the provider accepts the duplicate is recorded.
            Assert.NotEqual("missing_idempotency_key", second.ErrorCode);
            ObservePublish(s, step, "second_key_same_text", second);
            ObserveHeaders(s, step, c);
        });
    }

    /// <summary>A deliberately invalid token must give a stable failure code and no token in the message. Nothing can be published with it.</summary>
    public async Task RejectsABadTokenAsync(LiveScenario s, string step)
    {
        using var c = build(BadToken);
        var result = await c.Publisher.PublishAsync(Content(Caption(), Key()), s.Token);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
        Assert.DoesNotContain(BadToken, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
        report.ObserveFailure(s, step, "bad_token_publish", result.ErrorCode, result.ErrorDescription);
        s.Note("token_not_in_message=true");
    }

    private async Task<(bool Gone, string Outcome)> DeleteWithOwnDeadlineAsync(string id)
    {
        using var exempt = budget.Exempt();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await delete(id, limit.Token);
    }
}
