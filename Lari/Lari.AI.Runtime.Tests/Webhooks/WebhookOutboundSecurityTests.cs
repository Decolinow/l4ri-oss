using System.Net;
using System.Net.Sockets;
using System.Text;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Security;
using Lari.AI.Runtime.Webhooks;
using Xunit;

namespace Lari.AI.Runtime.Tests.Webhooks;

/// <summary>
/// The path from <see cref="WebhookDispatcher"/> to the outbound client: internal addresses, redirects, a name that changes its
/// answer after it was saved, and another tenant reaching for a webhook. Nothing leaves the machine.
/// </summary>
public sealed class WebhookOutboundSecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly IPAddress PublicAddress = IPAddress.Parse("93.184.216.34");

    private readonly InMemoryWebhookStore _store = new();
    private readonly WebhookOptions _options = new() { RequestTimeout = TimeSpan.FromSeconds(5) };

    private WebhookService Service(Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
        => new(_store, new PlainEncryption(), new WebhookEndpointValidator(_options, resolver ?? ((_, _) => Task.FromResult(new[] { PublicAddress }))), options: _options);

    private async Task<WebhookSubscription> CreateAsync(string tenant = "tenant-1")
        => (await Service().CreateAsync(tenant, "admin", "https://hooks.example.test/in", ["*"], null, Ct)).Subscription!;

    private async Task<WebhookDelivery> QueueAsync(WebhookSubscription subscription, string url)
    {
        await _store.UpsertSubscriptionAsync(subscription with { Url = url }, Ct);
        await Service().PublishAsync(subscription.TenantId, "run.completed", null, null, Ct);
        return (await _store.ListDeliveriesAsync(subscription.TenantId, subscription.Id, null, 10, Ct)).Single();
    }

    private WebhookDispatcher Dispatcher(OutboundHttpClients clients) => new(_store, new PlainEncryption(), clients, _options, jitter: () => 0);

    [Theory]
    [InlineData("https://0.0.0.0/in")]
    [InlineData("https://2130706433/in")]
    [InlineData("https://[::ffff:127.0.0.1]/in")]
    [InlineData("https://[::ffff:169.254.169.254]/in")]
    [InlineData("https://[fd00::1]/in")]
    [InlineData("https://[fe80::1]/in")]
    [InlineData("https://100.100.100.200/in")]
    [InlineData("https://168.63.129.16/in")]
    [InlineData("https://metadata.google.internal/in")]
    [InlineData("https://api.default.svc.cluster.local/in")]
    public async Task AnInternalAddressIsRefusedOnCreationAndOnUpdate(string url)
    {
        var subscription = await CreateAsync();

        var created = await Service().CreateAsync("tenant-1", "admin", url, ["*"], null, Ct);
        var updated = await Service().UpdateAsync("tenant-1", "admin", subscription.Id, url, null, null, null, Ct);

        Assert.Null(created.Subscription);
        Assert.Null(updated.Subscription);
        Assert.Equal(subscription.Url, (await _store.GetSubscriptionAsync("tenant-1", subscription.Id, Ct))!.Url);
    }

    [Theory]
    [InlineData("https://127.0.0.1:9/in")]
    [InlineData("https://[::1]:9/in")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://10.0.0.5/in")]
    public async Task AStoredInternalAddressIsNotContacted(string url)
    {
        var delivery = await QueueAsync(await CreateAsync(), url);
        using var clients = new OutboundHttpClients();

        var result = await Dispatcher(clients).AttemptAsync(delivery, Ct);

        Assert.Equal(WebhookDeliveryStatus.Failed, result.Status);
        Assert.Contains("may not reach", result.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePrivateHostListOfTheApiToolsDoesNotOpenAnythingToWebhooks()
    {
        var delivery = await QueueAsync(await CreateAsync(), "https://127.0.0.1:9/in");
        using var clients = new OutboundHttpClients(new OutboundHttpOptions { AllowedPrivateHosts = ["127.0.0.1"] });

        var result = await Dispatcher(clients).AttemptAsync(delivery, Ct);

        Assert.Equal(WebhookDeliveryStatus.Failed, result.Status);
        Assert.Contains("may not reach", result.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANameThatTurnsInternalAfterItWasSavedIsRefusedAtConnectTime()
    {
        var delivery = await QueueAsync(await CreateAsync(), "https://rebind.example.test/in");
        using var http = new HttpClient(OutboundHttpPolicy.CreateSsrfSafeHandler([], (_, _) => Task.FromResult(new[] { PublicAddress, IPAddress.Parse("10.0.0.7") })));

        var result = await Dispatcher(OutboundHttpClients.FromUnguarded(http)).AttemptAsync(delivery, Ct);

        Assert.Equal(WebhookDeliveryStatus.Failed, result.Status);
        Assert.Contains("may not reach", result.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirectIsNotFollowedAndIsNotRetried()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var requests = new List<string>();
        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                var stream = client.GetStream();
                // The whole request is read first: closing with unread bytes would reset the connection.
                var request = await ReadRequestAsync(stream, stop.Token);
                lock (requests)
                {
                    requests.Add(request);
                }

                var answer = $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{port}/internal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop.Token);
            }
        }, stop.Token);

        // The loopback host is opened on purpose: the address check is not what is under test here.
        var delivery = await QueueAsync(await CreateAsync(), $"http://127.0.0.1:{port}/in");
        using var http = new HttpClient(OutboundHttpPolicy.CreateSsrfSafeHandler(["127.0.0.1"]));

        var result = await Dispatcher(OutboundHttpClients.FromUnguarded(http)).AttemptAsync(delivery, Ct);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);

        Assert.Equal(WebhookDeliveryStatus.Failed, result.Status);
        Assert.Equal(307, result.LastStatusCode);
        Assert.StartsWith("POST /in ", Assert.Single(requests), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherTenantCanNeitherSeeNorUseAWebhookOrItsDeliveries()
    {
        var subscription = await CreateAsync();
        var delivery = await QueueAsync(subscription, subscription.Url);
        var service = Service();

        Assert.Null(await service.GetAsync("tenant-2", subscription.Id, Ct));
        Assert.Null(await service.GetDeliveryAsync("tenant-2", delivery.Id, Ct));
        Assert.Empty(await service.ListDeliveriesAsync("tenant-2", subscription.Id, null, 10, Ct));
        Assert.True((await service.UpdateAsync("tenant-2", "mallory", subscription.Id, "https://evil.example.test/in", null, null, null, Ct)).NotFound);
        Assert.Null(await service.RotateSecretAsync("tenant-2", "mallory", subscription.Id, Ct));
        Assert.Null(await service.SendTestAsync("tenant-2", subscription.Id, Ct));
        Assert.Null(await service.ResendAsync("tenant-2", "mallory", delivery.Id, Ct));
        Assert.False(await service.DeleteAsync("tenant-2", "mallory", subscription.Id, Ct));
        Assert.Equal(subscription.Url, (await service.GetAsync("tenant-1", subscription.Id, Ct))!.Url);
    }

    private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            var request = text.ToString();
            var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var length = System.Text.RegularExpressions.Regex.Match(request, @"Content-Length: (\d+)");
            if (end >= 0 && length.Success && request.Length >= end + 4 + int.Parse(length.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            {
                break;
            }
        }

        return text.ToString();
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText)), "iv");

        public string Decrypt(string encryptedValue, string iv) => Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue));
    }
}
