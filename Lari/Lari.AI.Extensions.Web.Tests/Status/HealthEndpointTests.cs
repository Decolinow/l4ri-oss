using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

/// <summary>The anonymous health endpoints against a real Kestrel on a free port: which checks each one runs.</summary>
public sealed class HealthEndpointTests : IAsyncLifetime
{
    private readonly List<string> _ran = [];
    private WebApplication? _app;
    private HttpClient? _client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddLariHealthChecks();
        builder.Services.AddHealthChecks()
            // Tagged "ready" and "status", like mongodb and postgresql.
            .AddCheck("both", () => Run("both", HealthCheckResult.Healthy("ok")), tags: ["ready", "status"])
            // A probe of the System status screen only: it must never run for an anonymous request.
            .AddCheck("statusonly", () =>
            {
                Run("statusonly", HealthCheckResult.Healthy());
                throw new InvalidOperationException("a status-only check ran");
            }, tags: ["status"])
            // An untagged check still runs for the overall endpoint, as before.
            .AddCheck("untagged", () => Run("untagged", HealthCheckResult.Healthy()));
        _app = builder.Build();
        _app.MapLariHealthChecks();
        await _app.StartAsync(Ct);
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private HealthCheckResult Run(string name, HealthCheckResult result)
    {
        lock (_ran)
        {
            _ran.Add(name);
        }

        return result;
    }

    private async Task<HttpStatusCode> GetAsync(string path)
    {
        using var response = await _client!.GetAsync(path, Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task Health_DoesNotRunStatusOnlyChecks()
    {
        var status = await GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("statusonly", _ran);
        Assert.Contains("both", _ran);
        Assert.Contains("untagged", _ran);
    }

    [Fact]
    public async Task HealthReady_ListsExactlyTheReadyChecks()
    {
        var status = await GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["both"], _ran.Order());
    }

    [Fact]
    public async Task HealthLive_RunsNoCheck()
    {
        var status = await GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(_ran);
    }
}
