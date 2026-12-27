using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Security;
using Lari.AI.Runtime.Webhooks;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Webhooks;

/// <summary>Outbound webhooks: subscriptions, signed delivery, retry with backoff, the address policy, the delivery log and manual resend.</summary>
public sealed class WebhookTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly IPAddress[] PublicAddress = [IPAddress.Parse("93.184.216.34")];

    private sealed class Harness
    {
        public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        public InMemoryWebhookStore Store { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public ReceiverHandler Receiver { get; } = new();
        public WebhookOptions Options { get; } = new();
        public WebhookService Service { get; }
        public WebhookDispatcher Dispatcher { get; }
        public WebhookDeliveryWorker Worker { get; }
        public Func<string, CancellationToken, Task<IPAddress[]>> Resolver { get; set; } = (_, _) => Task.FromResult(PublicAddress);

        public Harness()
        {
            var validator = new WebhookEndpointValidator(Options, (host, token) => Resolver(host, token));
            Service = new WebhookService(Store, new ReversingEncryption(), validator, Audit, Options, Clock);
            var clients = OutboundHttpClients.FromUnguarded(new HttpClient(Receiver));
            Dispatcher = new WebhookDispatcher(Store, new ReversingEncryption(), clients, Options, Clock, jitter: () => 0);
            Worker = new WebhookDeliveryWorker(Store, Dispatcher, Options, Clock);
        }

        public async Task<(WebhookSubscription Subscription, string Secret)> CreateAsync(params string[] events)
        {
            var result = await Service.CreateAsync("Tenant-1", "admin", "https://hooks.example.test/in", events.Length == 0 ? ["*"] : events, null, Ct);
            return (result.Subscription!, result.Secret!);
        }
    }

    [Fact]
    public async Task TheSecretIsShownOnceStoredEncryptedAndNeverListed()
    {
        var h = new Harness();

        var (subscription, secret) = await h.CreateAsync("run.*");

        Assert.StartsWith(WebhookService.SecretPrefix, secret, StringComparison.Ordinal);
        Assert.NotEqual(secret, subscription.EncryptedSecret);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(subscription with { EncryptedSecret = "x", SecretIv = "x" }), StringComparison.Ordinal);
        Assert.Equal(secret[^4..], subscription.SecretHint);
        Assert.Equal("tenant-1", subscription.TenantId);
        var rotated = await h.Service.RotateSecretAsync("tenant-1", "admin", subscription.Id, Ct);
        Assert.NotEqual(secret, rotated!.Secret);
        Assert.Equal(rotated.Secret![^4..], rotated.Subscription!.SecretHint);
    }

    [Theory]
    [InlineData("http://hooks.example.test/in")]
    [InlineData("https://user:pw@hooks.example.test/in")]
    [InlineData("https://localhost/in")]
    [InlineData("https://service.internal/in")]
    [InlineData("https://db/in")]
    [InlineData("https://127.0.0.1/in")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://10.0.0.5/in")]
    [InlineData("https://[::1]/in")]
    [InlineData("not a url")]
    public async Task AnInternalOrInsecureAddressIsRefusedAtCreation(string url)
    {
        var h = new Harness();

        var result = await h.Service.CreateAsync("t", "admin", url, ["*"], null, Ct);

        Assert.Null(result.Subscription);
        Assert.NotNull(result.Error);
        Assert.Empty(await h.Service.ListAsync("t", Ct));
    }

    [Fact]
    public async Task ANameThatResolvesToAPrivateAddressIsRefused_EvenWhenOtherAnswersArePublic()
    {
        var h = new Harness { Resolver = (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.1.10") }) };

        var result = await h.Service.CreateAsync("t", "admin", "https://rebind.example.test/in", ["*"], null, Ct);

        Assert.Null(result.Subscription);
        Assert.Contains("network address", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABadEventTypeListIsRefused_AndTheNumberOfWebhooksIsLimited()
    {
        var h = new Harness();
        h.Options.MaxSubscriptionsPerTenant = 1;

        Assert.Null((await h.Service.CreateAsync("t", "a", "https://h.example.test/x", ["Run Completed"], null, Ct)).Subscription);
        Assert.Null((await h.Service.CreateAsync("t", "a", "https://h.example.test/x", [], null, Ct)).Subscription);
        Assert.NotNull((await h.Service.CreateAsync("t", "a", "https://h.example.test/x", ["run.*"], null, Ct)).Subscription);
        Assert.Contains("at most 1", (await h.Service.CreateAsync("t", "a", "https://h.example.test/y", ["run.*"], null, Ct)).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishQueuesOneDeliveryPerMatchingEnabledSubscription_OfThatTenantOnly()
    {
        var h = new Harness();
        var (runs, _) = await h.CreateAsync("run.*");
        var (everything, _) = await h.CreateAsync("*");
        var (approvals, _) = await h.CreateAsync("approval.requested");
        await h.Service.UpdateAsync("tenant-1", "admin", everything.Id, null, null, enabled: false, null, Ct);
        await h.Service.CreateAsync("tenant-2", "admin", "https://h.example.test/x", ["*"], null, Ct);

        var queued = await h.Service.PublishAsync("Tenant-1", "run.completed", new { runId = "r1" }, "evt_a", Ct);

        Assert.Equal(1, queued);
        var delivery = Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
        Assert.Equal((runs.Id, "evt_a", "run.completed", WebhookDeliveryStatus.Pending), (delivery.SubscriptionId, delivery.EventId, delivery.EventType, delivery.Status));
        using var body = JsonDocument.Parse(delivery.Payload);
        Assert.Equal("r1", body.RootElement.GetProperty("data").GetProperty("runId").GetString());
        Assert.Equal("tenant-1", body.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal(0, await h.Service.PublishAsync("tenant-1", "billing.invoice", null, null, Ct));
        Assert.Empty(await h.Store.ListDeliveriesAsync("tenant-2", null, null, 10, Ct));
        _ = approvals;
    }

    [Fact]
    public async Task AnOversizedEventIsNotQueued_AndABadEventNameThrows()
    {
        var h = new Harness();
        h.Options.MaxPayloadBytes = 1024;
        await h.CreateAsync();

        Assert.Equal(0, await h.Service.PublishAsync("tenant-1", "run.completed", new { big = new string('x', 5000) }, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await h.Service.PublishAsync("tenant-1", "Not Valid", null, null, Ct));
    }

    [Fact]
    public async Task ASuccessfulDeliveryIsSignedWithTheSecretAndLogged()
    {
        var h = new Harness();
        var (subscription, secret) = await h.CreateAsync();
        await h.Service.PublishAsync("tenant-1", "run.completed", new { runId = "r1" }, "evt_a", Ct);

        var attempted = await h.Worker.RunOnceAsync(Ct);

        Assert.Equal(1, attempted);
        var request = Assert.Single(h.Receiver.Requests);
        Assert.Equal(subscription.Url, request.Url);
        Assert.Equal("evt_a", request.Headers[WebhookSigner.IdHeader]);
        Assert.Equal("run.completed", request.Headers[WebhookSigner.EventHeader]);
        // A receiver that knows the secret verifies the body it got, exactly.
        Assert.Equal(
            WebhookVerification.Valid,
            WebhookSigner.Verify(secret, request.Headers[WebhookSigner.TimestampHeader], request.Headers[WebhookSigner.SignatureHeader], request.Body, h.Clock.Now));
        Assert.Equal(
            WebhookVerification.InvalidSignature,
            WebhookSigner.Verify("whsec_wrong", request.Headers[WebhookSigner.TimestampHeader], request.Headers[WebhookSigner.SignatureHeader], request.Body, h.Clock.Now));
        var delivery = Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
        Assert.Equal(WebhookDeliveryStatus.Succeeded, delivery.Status);
        var attempt = Assert.Single(delivery.Attempts);
        Assert.Equal((1, 200, (string?)null), (attempt.Number, attempt.StatusCode, attempt.Error));
        Assert.Equal(0, await h.Worker.RunOnceAsync(Ct));
    }

    [Fact]
    public async Task AServerErrorIsRetriedWithBackoffUntilTheAttemptsRunOut_ThenFails()
    {
        var h = new Harness();
        h.Receiver.Status = HttpStatusCode.InternalServerError;
        await h.CreateAsync();
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);
        var waits = new List<TimeSpan>();

        for (var round = 0; round < h.Options.RetryPolicy.MaxAttempts; round++)
        {
            Assert.Equal(1, await h.Worker.RunOnceAsync(Ct));
            var delivery = Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
            if (delivery.Status == WebhookDeliveryStatus.Pending)
            {
                waits.Add(delivery.NextAttemptAt - h.Clock.Now);
                // Not due yet: nothing is attempted before the wait is over.
                Assert.Equal(0, await h.Worker.RunOnceAsync(Ct));
                h.Clock.Now = delivery.NextAttemptAt;
            }
        }

        var final = Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
        Assert.Equal(WebhookDeliveryStatus.Failed, final.Status);
        Assert.Equal(7, final.Attempts.Count);
        Assert.All(final.Attempts, a => Assert.Equal(500, a.StatusCode));
        Assert.Equal(WebhookRetryPolicy.Default.Delays, waits);
    }

    [Fact]
    public async Task ARefusalOfTheReceiverIsNotRetried_ButARecoveryAfterAFailureSucceeds()
    {
        var h = new Harness();
        await h.CreateAsync();
        h.Receiver.Status = HttpStatusCode.Gone;
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);
        await h.Worker.RunOnceAsync(Ct);
        Assert.Equal(WebhookDeliveryStatus.Failed, Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct)).Status);

        h.Receiver.Status = HttpStatusCode.ServiceUnavailable;
        await h.Service.PublishAsync("tenant-1", "run.failed", null, null, Ct);
        await h.Worker.RunOnceAsync(Ct);
        var retrying = (await h.Store.ListDeliveriesAsync("tenant-1", null, WebhookDeliveryStatus.Pending, 10, Ct)).Single();
        h.Receiver.Status = HttpStatusCode.OK;
        h.Clock.Now = retrying.NextAttemptAt;
        await h.Worker.RunOnceAsync(Ct);

        var done = await h.Store.GetDeliveryAsync("tenant-1", retrying.Id, Ct);
        Assert.Equal(WebhookDeliveryStatus.Succeeded, done!.Status);
        Assert.Equal([503, 200], done.Attempts.Select(a => a.StatusCode).ToArray());
    }

    [Fact]
    public async Task ATimeoutAndAConnectionErrorAreRetried_AndTheLogNeverHoldsTheResponseBody()
    {
        var h = new Harness();
        await h.CreateAsync();
        h.Receiver.Throw = new HttpRequestException("socket reset with secret-detail");
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);

        await h.Worker.RunOnceAsync(Ct);

        var delivery = Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
        Assert.Equal(WebhookDeliveryStatus.Pending, delivery.Status);
        Assert.Null(delivery.LastStatusCode);
        Assert.DoesNotContain("secret-detail", delivery.LastError, StringComparison.Ordinal);
        Assert.Null(delivery.LeasedUntil);
    }

    [Fact]
    public async Task TheGuardedClientRefusesAnInternalAddressAndTheDeliveryFailsWithoutRetry()
    {
        var h = new Harness();
        var (subscription, _) = await h.CreateAsync();
        // A stored address that points inside (it was public when saved, or the record was written by other means).
        await h.Store.UpsertSubscriptionAsync(subscription with { Url = "https://127.0.0.1:9/in" }, Ct);
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);
        var guarded = new WebhookDispatcher(h.Store, new ReversingEncryption(), new OutboundHttpClients(), h.Options, h.Clock, jitter: () => 0);
        var delivery = (await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct)).Single();

        var result = await guarded.AttemptAsync(delivery, Ct);

        Assert.Equal(WebhookDeliveryStatus.Failed, result.Status);
        Assert.Contains("may not reach", result.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADisabledSubscriptionFailsItsQueuedDeliveries()
    {
        var h = new Harness();
        var (subscription, _) = await h.CreateAsync();
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);
        await h.Service.UpdateAsync("tenant-1", "admin", subscription.Id, null, null, false, null, Ct);

        await h.Worker.RunOnceAsync(Ct);

        Assert.Empty(h.Receiver.Requests);
        Assert.Equal(WebhookDeliveryStatus.Failed, Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct)).Status);
    }

    [Fact]
    public async Task ADeliveryIsLeasedToOneWorkerAtATime()
    {
        var h = new Harness();
        await h.CreateAsync();
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);

        var first = await h.Store.ClaimDueAsync(h.Clock.Now, h.Clock.Now.AddMinutes(2), 10, Ct);
        var second = await h.Store.ClaimDueAsync(h.Clock.Now, h.Clock.Now.AddMinutes(2), 10, Ct);
        var afterLease = await h.Store.ClaimDueAsync(h.Clock.Now.AddMinutes(3), h.Clock.Now.AddMinutes(5), 10, Ct);

        Assert.Single(first);
        Assert.Empty(second);
        Assert.Single(afterLease);
    }

    [Fact]
    public async Task AManualResendQueuesANewDeliveryOfTheSameEvent_AndKeepsTheOriginalLog()
    {
        var h = new Harness();
        h.Receiver.Status = HttpStatusCode.BadRequest;
        await h.CreateAsync();
        await h.Service.PublishAsync("tenant-1", "run.completed", new { runId = "r1" }, "evt_a", Ct);
        await h.Worker.RunOnceAsync(Ct);
        var failed = (await h.Store.ListDeliveriesAsync("tenant-1", null, WebhookDeliveryStatus.Failed, 10, Ct)).Single();
        h.Receiver.Status = HttpStatusCode.OK;

        var copy = await h.Service.ResendAsync("tenant-1", "admin", failed.Id, Ct);
        await h.Worker.RunOnceAsync(Ct);

        Assert.NotNull(copy);
        Assert.NotEqual(failed.Id, copy.Id);
        Assert.Equal((failed.Id, failed.EventId, failed.Payload), (copy.ResendOf, copy.EventId, copy.Payload));
        Assert.Equal(WebhookDeliveryStatus.Succeeded, (await h.Store.GetDeliveryAsync("tenant-1", copy.Id, Ct))!.Status);
        Assert.Equal(WebhookDeliveryStatus.Failed, (await h.Store.GetDeliveryAsync("tenant-1", failed.Id, Ct))!.Status);
        Assert.Equal(["evt_a", "evt_a"], h.Receiver.Requests.Select(r => r.Headers[WebhookSigner.IdHeader]).ToArray());
        Assert.Null(await h.Service.ResendAsync("tenant-2", "admin", failed.Id, Ct));
    }

    [Fact]
    public async Task TheTestEventGoesToOneSubscriptionWhateverItsTypes()
    {
        var h = new Harness();
        var (subscription, _) = await h.CreateAsync("approval.requested");

        var id = await h.Service.SendTestAsync("tenant-1", subscription.Id, Ct);
        await h.Worker.RunOnceAsync(Ct);

        var delivery = await h.Store.GetDeliveryAsync("tenant-1", id!.Value, Ct);
        Assert.Equal((WebhookEventTypes.Test, WebhookDeliveryStatus.Succeeded), (delivery!.EventType, delivery.Status));
        Assert.Null(await h.Service.SendTestAsync("tenant-2", subscription.Id, Ct));
    }

    [Fact]
    public async Task ManagementIsAuditedWithoutTheSecret_AndDeletingRemovesTheLog()
    {
        var h = new Harness();
        var (subscription, secret) = await h.CreateAsync();
        await h.Service.UpdateAsync("tenant-1", "admin", subscription.Id, null, ["run.*"], null, "note", Ct);
        await h.Service.RotateSecretAsync("tenant-1", "admin", subscription.Id, Ct);
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);

        Assert.False(await h.Service.DeleteAsync("tenant-2", "admin", subscription.Id, Ct));
        Assert.True(await h.Service.DeleteAsync("tenant-1", "admin", subscription.Id, Ct));

        var entries = await h.Audit.ListAsync("tenant-1", null, 20, Ct);
        Assert.Equal(
            [SecurityAuditAction.WebhookCreated, SecurityAuditAction.WebhookChanged, SecurityAuditAction.WebhookSecretRotated, SecurityAuditAction.WebhookDeleted],
            entries.Select(e => e.Action).Order().ToArray());
        Assert.All(entries, e => Assert.DoesNotContain(secret, e.Detail, StringComparison.Ordinal));
        Assert.DoesNotContain("/in", entries.First(e => e.Action == SecurityAuditAction.WebhookCreated).Detail, StringComparison.Ordinal);
        Assert.Empty(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
    }

    [Fact]
    public async Task TheDeliveryLogKeepsOnlyTheMostRecentAttempts()
    {
        var h = new Harness();
        h.Options.MaxLoggedAttempts = 3;
        h.Options.RetryPolicy = new WebhookRetryPolicy(Enumerable.Repeat(TimeSpan.FromSeconds(1), 6).ToArray());
        h.Receiver.Status = HttpStatusCode.BadGateway;
        await h.CreateAsync();
        await h.Service.PublishAsync("tenant-1", "run.completed", null, null, Ct);

        for (var round = 0; round < 7; round++)
        {
            h.Clock.Now = h.Clock.Now.AddSeconds(5);
            await h.Worker.RunOnceAsync(Ct);
        }

        var delivery = Assert.Single(await h.Store.ListDeliveriesAsync("tenant-1", null, null, 10, Ct));
        Assert.Equal([5, 6, 7], delivery.Attempts.Select(a => a.Number).ToArray());
    }

    [Fact]
    public void TheOptionsAreReadFromConfigurationAndValidated()
    {
        var good = WebhookOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Webhooks:MaxSubscriptionsPerTenant"] = "5", ["Lari:Webhooks:RequestTimeoutSeconds"] = "3" })
            .Build());
        Assert.Equal((5, TimeSpan.FromSeconds(3), false), (good.MaxSubscriptionsPerTenant, good.RequestTimeout, good.AllowInsecureHttp));

        Assert.Throws<InvalidOperationException>(() => WebhookOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Webhooks:BatchSize"] = "0" }).Build()));
    }

    private sealed record Received(string Url, string Body, Dictionary<string, string> Headers);

    private sealed class ReceiverHandler : HttpMessageHandler
    {
        public List<Received> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Exception? Throw { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Throw is not null)
            {
                throw Throw;
            }

            var headers = request.Headers.ToDictionary(pair => pair.Key, pair => string.Join(",", pair.Value));
            Requests.Add(new Received(request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken), headers));
            return new HttpResponseMessage(Status) { Content = new StringContent("the receiver says no", Encoding.UTF8) };
        }
    }

    private sealed class ReversingEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(plainText.Reverse().ToArray()))), "iv");

        public string Decrypt(string encryptedValue, string iv) => new(Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue)).Reverse().ToArray());
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
