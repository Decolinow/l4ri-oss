using Lari.AI.Core.Webhooks;
using Xunit;

namespace Lari.AI.Core.Tests.Webhooks;

/// <summary>The signature, the replay protection of a receiver, the retry policy and the event type rules of outbound webhooks.</summary>
public sealed class WebhookSigningTests
{
    private const string Secret = "whsec_test-secret";
    private const string Body = "{\"id\":\"evt_1\",\"type\":\"run.completed\"}";
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheSignatureIsTheHmacOfTimestampDotBodyAndIsStable()
    {
        var timestamp = Now.ToUnixTimeSeconds();

        var signature = WebhookSigner.Sign(Secret, timestamp, Body);

        Assert.StartsWith("v1=", signature, StringComparison.Ordinal);
        Assert.Equal(3 + 64, signature.Length);
        Assert.Equal(signature, WebhookSigner.Sign(Secret, timestamp, Body));
        Assert.NotEqual(signature, WebhookSigner.Sign(Secret, timestamp + 1, Body));
        Assert.NotEqual(signature, WebhookSigner.Sign("other", timestamp, Body));
        Assert.NotEqual(signature, WebhookSigner.Sign(Secret, timestamp, Body + " "));
    }

    [Fact]
    public void AValidSignatureInsideTheToleranceIsAccepted()
    {
        var timestamp = Now.ToUnixTimeSeconds();
        var header = WebhookSigner.Sign(Secret, timestamp, Body);

        Assert.Equal(WebhookVerification.Valid, WebhookSigner.Verify(Secret, timestamp.ToString(), header, Body, Now.AddMinutes(4)));
        Assert.Equal(WebhookVerification.Valid, WebhookSigner.Verify(Secret, timestamp.ToString(), "v1=bad " + header, Body, Now));
    }

    [Fact]
    public void ATamperedBodyOrAWrongSecretIsRefused()
    {
        var timestamp = Now.ToUnixTimeSeconds();
        var header = WebhookSigner.Sign(Secret, timestamp, Body);

        Assert.Equal(WebhookVerification.InvalidSignature, WebhookSigner.Verify(Secret, timestamp.ToString(), header, Body + "x", Now));
        Assert.Equal(WebhookVerification.InvalidSignature, WebhookSigner.Verify("whsec_other", timestamp.ToString(), header, Body, Now));
    }

    [Fact]
    public void ACapturedRequestIsRefusedOnceItsTimestampIsOld()
    {
        var timestamp = Now.ToUnixTimeSeconds();
        var header = WebhookSigner.Sign(Secret, timestamp, Body);

        Assert.Equal(WebhookVerification.StaleTimestamp, WebhookSigner.Verify(Secret, timestamp.ToString(), header, Body, Now.AddMinutes(6)));
        Assert.Equal(WebhookVerification.StaleTimestamp, WebhookSigner.Verify(Secret, timestamp.ToString(), header, Body, Now.AddMinutes(-6)));
        // Changing the timestamp header to look fresh breaks the signature, which covers it.
        var fresh = Now.AddMinutes(6).ToUnixTimeSeconds().ToString();
        Assert.Equal(WebhookVerification.InvalidSignature, WebhookSigner.Verify(Secret, fresh, header, Body, Now.AddMinutes(6)));
    }

    [Theory]
    [InlineData(null, "v1=abc")]
    [InlineData("12x", "v1=abc")]
    [InlineData("-5", "v1=abc")]
    [InlineData("1765886400", null)]
    [InlineData("1765886400", " ")]
    public void MissingOrMalformedHeadersAreMalformed(string? timestamp, string? signature)
        => Assert.Equal(WebhookVerification.Malformed, WebhookSigner.Verify(Secret, timestamp, signature, Body, Now));

    [Fact]
    public void TheReceiverAcceptsAnEventOnceAndRefusesItsReplay()
    {
        var clock = new FixedClock(Now);
        var receiver = new WebhookReceiver(Secret, timeProvider: clock);
        var timestamp = Now.ToUnixTimeSeconds();
        var header = WebhookSigner.Sign(Secret, timestamp, Body);

        Assert.Equal(WebhookReceiveResult.Accepted, receiver.Receive("evt_1", timestamp.ToString(), header, Body));
        // The exact same request again, even though its signature and timestamp are still valid.
        Assert.Equal(WebhookReceiveResult.Replay, receiver.Receive("evt_1", timestamp.ToString(), header, Body));
        // A retry of the same event is signed again with a new timestamp and is also ignored.
        clock.Now = Now.AddSeconds(30);
        var retry = WebhookSigner.Sign(Secret, clock.Now.ToUnixTimeSeconds(), Body);
        Assert.Equal(WebhookReceiveResult.Replay, receiver.Receive("evt_1", clock.Now.ToUnixTimeSeconds().ToString(), retry, Body));
        Assert.Equal(WebhookReceiveResult.Accepted, receiver.Receive("evt_2", clock.Now.ToUnixTimeSeconds().ToString(), retry, Body));
        Assert.Equal(WebhookReceiveResult.InvalidSignature, receiver.Receive("evt_3", timestamp.ToString(), "v1=00", Body));
        clock.Now = Now.AddMinutes(10);
        Assert.Equal(WebhookReceiveResult.Stale, receiver.Receive("evt_4", timestamp.ToString(), header, Body));
    }

    [Fact]
    public void TheRetryPolicyBacksOffAndStopsAfterTheLastDelay()
    {
        var policy = WebhookRetryPolicy.Default;

        Assert.Equal(7, policy.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(10), policy.NextDelay(1, 0));
        Assert.Equal(TimeSpan.FromSeconds(12), policy.NextDelay(1, 1));
        Assert.Equal(TimeSpan.FromMinutes(1), policy.NextDelay(2, 0));
        Assert.Equal(TimeSpan.FromHours(6), policy.NextDelay(6, 0));
        Assert.Null(policy.NextDelay(7, 0));
        Assert.Null(policy.NextDelay(0, 0));
        var delays = Enumerable.Range(1, 6).Select(n => policy.NextDelay(n, 0)!.Value).ToList();
        Assert.Equal(delays.Order(), delays);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(429, true)]
    [InlineData(408, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(404, false)]
    [InlineData(410, false)]
    [InlineData(301, false)]
    public void OnlyTransientAnswersAreRetried(int? status, bool retryable)
        => Assert.Equal(retryable, WebhookRetryPolicy.IsRetryable(status));

    [Theory]
    [InlineData("*", "run.completed", true)]
    [InlineData("run.completed", "run.completed", true)]
    [InlineData("run.*", "run.completed", true)]
    [InlineData("run.*", "run.failed.late", true)]
    [InlineData("run.*", "runs.completed", false)]
    [InlineData("run.completed", "run.failed", false)]
    public void EventTypePatternsMatch(string pattern, string eventType, bool expected)
        => Assert.Equal(expected, WebhookEventTypes.Matches(pattern, eventType));

    [Theory]
    [InlineData("run.completed", true)]
    [InlineData("a", true)]
    [InlineData("Run.Completed", false)]
    [InlineData("run..completed", false)]
    [InlineData("run.*", false)]
    [InlineData("", false)]
    public void EventTypeNamesAreValidated(string name, bool valid)
        => Assert.Equal(valid, WebhookEventTypes.IsValidName(name));

    [Theory]
    [InlineData("*", true)]
    [InlineData("run.*", true)]
    [InlineData("run.completed", true)]
    [InlineData("**", false)]
    [InlineData(".*", false)]
    [InlineData("run.*.x", false)]
    public void SubscriptionPatternsAreValidated(string pattern, bool valid)
        => Assert.Equal(valid, WebhookEventTypes.IsValidPattern(pattern));

    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
