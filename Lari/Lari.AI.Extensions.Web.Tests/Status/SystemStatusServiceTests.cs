using System.Diagnostics;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Extensions.Web.Status;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class SystemStatusServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Contributors_RunInParallel_AndAHangingOneBecomesUnavailableWithinTheTimeout()
    {
        var hanging = new FakeContributor("hang", StatusScope.Tenant, async (_, _) =>
        {
            // Ignores its token on purpose: the service must still return on time.
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            throw new InvalidOperationException("unreachable");
        });
        var slowA = new FakeContributor("a", StatusScope.Tenant, async (_, token) =>
        {
            await Task.Delay(700, token);
            return new StatusSection("a", StatusSeverity.Ok, null, new { }, []);
        });
        var slowB = new FakeContributor("b", StatusScope.Tenant, async (_, token) =>
        {
            await Task.Delay(700, token);
            return new StatusSection("b", StatusSeverity.Ok, null, new { }, []);
        });
        var broken = new FakeContributor("broken", StatusScope.Tenant, (_, _) => throw new InvalidOperationException("secret-host.internal exploded"));
        await using var provider = StatusTestHost.Build(
            [hanging, slowA, slowB, broken], new() { ["System:Status:ContributorTimeoutSeconds"] = "1" });
        var service = provider.GetRequiredService<SystemStatusService>();

        var clock = Stopwatch.StartNew();
        var report = await service.GetAsync("default", includeHost: false, Ct);
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"took {clock.Elapsed}");
        Assert.Contains(report.Unavailable, item => item.Key == "hang" && item.Reason.StartsWith("timed out after 1 second", StringComparison.Ordinal));
        var failed = Assert.Single(report.Unavailable, item => item.Key == "broken");
        Assert.DoesNotContain("secret-host", failed.Reason);
        var part = await service.GetTenantPartAsync("default", Ct);
        Assert.Contains("a", part.Sections.Keys);
        Assert.Contains("b", part.Sections.Keys);
        Assert.DoesNotContain("hang", part.Sections.Keys);
    }

    [Fact]
    public async Task TenantPartIsCachedPerTenant_AndHostPartSeparately()
    {
        var tenant = new FakeContributor("t", StatusScope.Tenant);
        var host = new FakeContributor("h", StatusScope.Host);
        await using var provider = StatusTestHost.Build([tenant, host]);
        var service = provider.GetRequiredService<SystemStatusService>();

        await service.GetAsync("one", includeHost: true, Ct);
        await service.GetAsync("one", includeHost: true, Ct);
        Assert.Equal(1, tenant.Calls);
        Assert.Equal(1, host.Calls);

        await service.GetAsync("two", includeHost: true, Ct);
        Assert.Equal(2, tenant.Calls);
        Assert.Equal(1, host.Calls);

        // A caller without the permission never reads, and never builds, the host part.
        await service.GetAsync("three", includeHost: false, Ct);
        Assert.Equal(3, tenant.Calls);
        Assert.Equal(1, host.Calls);
    }

    [Fact]
    public async Task HostPartIsNeverComposedForACallerWithoutThePermission()
    {
        var host = new FakeContributor("h", StatusScope.Host);
        await using var provider = StatusTestHost.Build([host]);
        var service = provider.GetRequiredService<SystemStatusService>();
        var seeded = await service.GetAsync("default", includeHost: true, Ct);
        Assert.NotNull(seeded.Host);

        var asTenantAdministrator = await service.GetAsync("default", includeHost: false, Ct);
        Assert.Null(asTenantAdministrator.Host);
        Assert.True(asTenantAdministrator.HostWithheld);
        Assert.Empty(asTenantAdministrator.Unavailable);

        // The same through the controller, with the host cache seeded.
        var controller = new SystemStatusController(service, provider.GetRequiredService<StorageStatusService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.Role, LariRoles.Administrator), new Claim(LariClaimTypes.TenantId, "default"),
                         new Claim(LariClaimTypes.Permission, LariPermissions.TenantsManage)], "TestAuth"))
                }
            }
        };
        var ok = Assert.IsType<OkObjectResult>(await controller.GetStatus(Ct));
        var report = Assert.IsType<SystemStatusReport>(ok.Value);
        Assert.Null(report.Host);
        Assert.True(report.HostWithheld);
    }

    [Fact]
    public async Task CacheExpires_AfterTheConfiguredSeconds()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero));
        var tenant = new FakeContributor("t", StatusScope.Tenant);
        var host = new FakeContributor("h", StatusScope.Host);
        await using var provider = StatusTestHost.Build([tenant, host], new() { ["System:Status:CacheSeconds"] = "15" }, clock);
        var service = provider.GetRequiredService<SystemStatusService>();

        await service.GetAsync("default", includeHost: true, Ct);
        clock.Advance(TimeSpan.FromSeconds(14));
        await service.GetAsync("default", includeHost: true, Ct);
        Assert.Equal(1, tenant.Calls);
        Assert.Equal(1, host.Calls);

        clock.Advance(TimeSpan.FromSeconds(2));
        var report = await service.GetAsync("default", includeHost: true, Ct);
        Assert.Equal(2, tenant.Calls);
        Assert.Equal(2, host.Calls);
        Assert.Equal(clock.GetUtcNow(), report.GeneratedAt);
    }

    [Fact]
    public async Task AFailedBuildIsNotCached()
    {
        var calls = 0;
        var flaky = new FakeContributor("flaky", StatusScope.Tenant, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(new StatusSection("flaky", StatusSeverity.Ok, null, new { }, []));
        });
        await using var provider = StatusTestHost.Build([flaky], more: services =>
            services.AddSingleton<Lari.AI.Core.Modules.Ports.IModuleEnablementStore>(new ThrowingEnablementStore()));
        var service = provider.GetRequiredService<SystemStatusService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAsync("default", includeHost: false, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAsync("default", includeHost: false, Ct));
        Assert.Equal(0, calls);
    }

    private sealed class ThrowingEnablementStore : Lari.AI.Core.Modules.Ports.IModuleEnablementStore
    {
        public ValueTask<Lari.AI.Core.Modules.Domain.ModuleEnablementRecord> GetAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<Lari.AI.Core.Modules.Domain.ModuleEnablementRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask UpsertAsync(Lari.AI.Core.Modules.Domain.ModuleEnablementRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");
    }
}
