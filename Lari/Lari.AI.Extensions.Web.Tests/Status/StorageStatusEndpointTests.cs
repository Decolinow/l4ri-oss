using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Extensions.Web.Status;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

/// <summary>GET/POST /api/admin/system/storage: the caches, the refresh limit, the permission split, the secret rule and the failing sources.</summary>
public sealed class StorageStatusEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A source whose answer a test sets and whose calls it counts, per context.</summary>
    private sealed class FakeSource(string sourceKey, Func<StorageStatisticsContext, CancellationToken, ValueTask<StorageSourceStatistics>>? collect = null)
        : IStorageStatisticsSource
    {
        private int _calls;

        public string Key => sourceKey;

        public string DisplayName => "Fake " + sourceKey;

        public int Calls => Volatile.Read(ref _calls);

        public List<StorageStatisticsContext> Contexts { get; } = [];

        public ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            lock (Contexts)
            {
                Contexts.Add(context);
            }

            return collect is null ? ValueTask.FromResult(Default(context)) : collect(context, cancellationToken);
        }

        private StorageSourceStatistics Default(StorageStatisticsContext context)
        {
            var totals = new List<StorageMetric>();
            if (context.IncludeTenant)
            {
                totals.Add(new StorageMetric("tenantRows", "Rows of " + context.TenantId, 5, StorageUnit.Count, StatusScope.Tenant));
            }

            if (context.IncludeHost)
            {
                totals.Add(new StorageMetric("hostBytes", "Whole database", 4096, StorageUnit.Bytes, StatusScope.Host));
            }

            return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, totals, null, [], null, 1);
        }
    }

    private static ServiceProvider Host(
        IEnumerable<IStorageStatisticsSource> sources,
        FakeClock? clock = null,
        Dictionary<string, string?>? configuration = null,
        bool inMemoryPersistence = false)
        => StatusTestHost.Build(
            [],
            configuration,
            clock ?? new FakeClock(Start),
            services =>
            {
                // The real local disk source comes with AddLariSystemStatus; a test sees only the sources it names.
                services.RemoveAll<IStorageStatisticsSource>();
                foreach (var source in sources)
                {
                    services.AddSingleton(source);
                }

                if (inMemoryPersistence)
                {
                    services.AddSingleton<IUserAccessStore, InMemoryUserAccessStore>();
                }
            });

    private static SystemStatusController Controller(ServiceProvider provider, bool platform, string tenant = "default")
    {
        var claims = new List<Claim> { new(ClaimTypes.Role, LariRoles.Administrator), new(LariClaimTypes.TenantId, tenant) };
        if (platform)
        {
            claims.Add(new Claim(LariClaimTypes.Permission, LariPermissions.PlatformView));
        }

        return new SystemStatusController(provider.GetRequiredService<SystemStatusService>(), provider.GetRequiredService<StorageStatusService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) }
            }
        };
    }

    private static StorageStatusReport Report(IActionResult result) => Assert.IsType<StorageStatusReport>(Assert.IsType<OkObjectResult>(result).Value);

    private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task TwoCallsWithinTheCacheCauseOneCollection()
    {
        var clock = new FakeClock(Start);
        var source = new FakeSource("mongodb");
        await using var provider = Host([source], clock);
        var controller = Controller(provider, platform: true);

        await controller.GetStorage(Ct);
        clock.Advance(TimeSpan.FromMinutes(5));
        await controller.GetStorage(Ct);

        // One call for the tenant part and one for the host part, each collected once.
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task TheCacheExpiresAfterTenMinutes()
    {
        var clock = new FakeClock(Start);
        var source = new FakeSource("mongodb");
        await using var provider = Host([source], clock);
        var controller = Controller(provider, platform: false);

        await controller.GetStorage(Ct);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await controller.GetStorage(Ct);

        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task RefreshIsLimitedToOnePerMinute()
    {
        var clock = new FakeClock(Start);
        var source = new FakeSource("mongodb");
        await using var provider = Host([source], clock);
        var controller = Controller(provider, platform: true);

        Assert.IsType<OkObjectResult>(await controller.RefreshStorage(Ct));
        clock.Advance(TimeSpan.FromSeconds(20));
        var limited = Assert.IsType<ObjectResult>(await controller.RefreshStorage(Ct));

        Assert.Equal(StatusCodes.Status429TooManyRequests, limited.StatusCode);
        Assert.Equal("40", controller.Response.Headers.RetryAfter.ToString());

        clock.Advance(TimeSpan.FromSeconds(41));
        Assert.IsType<OkObjectResult>(await controller.RefreshStorage(Ct));
    }

    [Fact]
    public async Task ARefreshCollectsAgain()
    {
        var source = new FakeSource("mongodb");
        await using var provider = Host([source]);
        var controller = Controller(provider, platform: false);
        await controller.GetStorage(Ct);

        await controller.RefreshStorage(Ct);

        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task TheRefreshAllowedTimeIsAMinuteAfterTheLastRefresh()
    {
        var clock = new FakeClock(Start);
        await using var provider = Host([new FakeSource("mongodb")], clock);
        var controller = Controller(provider, platform: false);

        var before = Report(await controller.GetStorage(Ct));
        var refreshed = Report(await controller.RefreshStorage(Ct));

        Assert.True(before.RefreshAllowedAt <= Start);
        Assert.Equal(Start.AddMinutes(1), refreshed.RefreshAllowedAt);
        Assert.Equal(600, refreshed.CacheSeconds);
    }

    [Fact]
    public async Task HostPartOnlyWithThePlatformPermission()
    {
        var source = new FakeSource("mongodb");
        await using var provider = Host([source]);

        var withPermission = Report(await Controller(provider, platform: true).GetStorage(Ct));
        var without = Report(await Controller(provider, platform: false).GetStorage(Ct));

        Assert.NotNull(withPermission.Host);
        Assert.False(withPermission.HostWithheld);
        Assert.Contains(withPermission.Host!.Sources, card => card.Totals.Any(metric => metric.Key == "hostBytes"));
        Assert.Null(without.Host);
        Assert.True(without.HostWithheld);
        Assert.DoesNotContain("hostBytes", Json(without), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWithoutThePermissionCallerNeverCollectsTheHostPart()
    {
        var source = new FakeSource("mongodb");
        await using var provider = Host([source]);

        await Controller(provider, platform: false).GetStorage(Ct);

        Assert.All(source.Contexts, context => Assert.False(context.IncludeHost));
    }

    [Fact]
    public async Task ARefreshWithoutThePermissionDoesNotCollectTheHostPart()
    {
        var source = new FakeSource("mongodb");
        await using var provider = Host([source]);

        await Controller(provider, platform: false).RefreshStorage(Ct);

        Assert.All(source.Contexts, context => Assert.False(context.IncludeHost));
    }

    [Fact]
    public async Task TenantPartHoldsNoInstallWideMetric()
    {
        // A source that emits a host metric even when it is not asked for the host part.
        var leaking = new FakeSource("redis", (context, _) => ValueTask.FromResult(new StorageSourceStatistics(
            "redis", "Redis", StorageSourceState.Ok, StatusSeverity.Ok,
            [
                new StorageMetric("usedMemory", "Memory", 1, StorageUnit.Bytes, StatusScope.Host),
                new StorageMetric("tenantFigure", "Mine", 2, StorageUnit.Count, StatusScope.Tenant)
            ],
            new StorageLimit("Memory", 1, 2, StorageUnit.Bytes),
            [new StorageTable("hostTable", "Host table", [], [], false, StatusScope.Host)],
            null, 1)));
        await using var provider = Host([leaking]);

        var report = Report(await Controller(provider, platform: true).GetStorage(Ct));

        var tenantCard = Assert.Single(report.Tenant.Sources);
        Assert.Equal(["tenantFigure"], tenantCard.Totals.Select(metric => metric.Key));
        Assert.Null(tenantCard.Limit);
        Assert.Empty(tenantCard.Tables);
        var hostCard = Assert.Single(report.Host!.Sources);
        Assert.Equal(["usedMemory"], hostCard.Totals.Select(metric => metric.Key));
        Assert.NotNull(hostCard.Limit);
    }

    [Fact]
    public async Task ASourceWithNothingInTheScopeIsLeftOutOfThePart()
    {
        var hostOnly = new FakeSource("redis", (context, _) => ValueTask.FromResult(new StorageSourceStatistics(
            "redis", "Redis", StorageSourceState.Ok, StatusSeverity.Ok,
            context.IncludeHost ? [new StorageMetric("usedMemory", "Memory", 1, StorageUnit.Bytes, StatusScope.Host)] : [],
            null, [], null, 1)));
        await using var provider = Host([hostOnly]);

        var report = Report(await Controller(provider, platform: true).GetStorage(Ct));

        Assert.Empty(report.Tenant.Sources);
        Assert.Single(report.Host!.Sources);
    }

    [Fact]
    public async Task TheTenantPartIsCollectedPerTenantAndNeverMixesTenants()
    {
        await using var provider = Host([new FakeSource("mongodb")]);

        var first = Report(await Controller(provider, platform: false, tenant: "acme").GetStorage(Ct));
        var second = Report(await Controller(provider, platform: false, tenant: "globex").GetStorage(Ct));

        Assert.Equal("Rows of acme", first.Tenant.Sources.Single().Totals.Single().Label);
        Assert.Equal("Rows of globex", second.Tenant.Sources.Single().Totals.Single().Label);
    }

    [Fact]
    public async Task NeverReturnsASecretOrAPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lari-secret-path-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "a.bin"), new byte[3]);
        try
        {
            var failing = new FakeSource("mongodb", (_, _) => throw new InvalidOperationException(
                "mongodb://admin:S3cretPassw0rd@db.internal:27017 and key sk-live-abc123 in " + directory));
            var disk = new DiskStorageStatisticsSource(() => [new("agent-files", directory, "workspace", [])], _ => new DriveSpace(1000, 900));
            await using var provider = Host(
                [failing, disk],
                configuration: new()
                {
                    ["ConnectionStrings:MongoDB"] = "mongodb://admin:S3cretPassw0rd@db.internal:27017",
                    ["Modules:anthropic:ApiKey"] = "sk-live-abc123",
                    ["Agent:WorkspaceDirectory"] = directory
                });

            var report = Report(await Controller(provider, platform: true).GetStorage(Ct));
            var json = Json(report);

            Assert.DoesNotContain("S3cretPassw0rd", json, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-live-abc123", json, StringComparison.Ordinal);
            Assert.DoesNotContain("db.internal", json, StringComparison.Ordinal);
            Assert.DoesNotContain(directory, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), json, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("agent-files", json, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AFailingSourceBecomesAnUnavailableCard()
    {
        var failing = new FakeSource("mongodb", (_, _) => throw new InvalidOperationException("boom"));
        var good = new FakeSource("postgresql");
        await using var provider = Host([failing, good]);

        var report = Report(await Controller(provider, platform: true).GetStorage(Ct));

        var card = report.Host!.Sources.Single(source => source.Key == "mongodb");
        Assert.Equal(StorageSourceState.Unavailable, card.State);
        Assert.Equal("red", card.Severity);
        Assert.DoesNotContain("boom", Json(card), StringComparison.Ordinal);
        Assert.Equal(StorageSourceState.Ok, report.Host.Sources.Single(source => source.Key == "postgresql").State);
    }

    [Fact]
    public async Task ASourceThatDoesNotAnswerInTimeBecomesAnUnavailableCardAndTheOthersStay()
    {
        var hanging = new FakeSource("qdrant", async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("never");
        });
        var good = new FakeSource("mongodb");
        await using var provider = Host([hanging, good], configuration: new() { ["System:Status:StorageSourceTimeoutSeconds"] = "1" });

        var report = Report(await Controller(provider, platform: true).GetStorage(Ct));

        Assert.Equal(StorageSourceState.Unavailable, report.Host!.Sources.Single(source => source.Key == "qdrant").State);
        Assert.Equal(StorageSourceState.Ok, report.Host.Sources.Single(source => source.Key == "mongodb").State);
    }

    [Fact]
    public async Task InMemoryPersistenceHasACardThatSaysSo()
    {
        await using var provider = Host([], inMemoryPersistence: true);

        var report = Report(await Controller(provider, platform: true).GetStorage(Ct));

        var card = report.Host!.Sources.Single(source => source.Key == "persistence");
        Assert.Equal(StorageSourceState.NotConfigured, card.State);
        Assert.Contains("in memory", card.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCardsKeepTheStoresFirst()
    {
        await using var provider = Host([new FakeSource("disk"), new FakeSource("redis"), new FakeSource("mongodb"), new FakeSource("zzz-new")]);

        var report = Report(await Controller(provider, platform: true).GetStorage(Ct));

        Assert.Equal(["mongodb", "redis", "disk", "zzz-new"], report.Host!.Sources.Select(source => source.Key));
    }

    [Fact]
    public async Task TheWireFormatUsesCamelCaseAndLowerCaseSeverity()
    {
        await using var provider = Host([new FakeSource("mongodb")]);

        var report = Report(await Controller(provider, platform: false).GetStorage(Ct));
        using var document = JsonDocument.Parse(Json(report));

        var card = document.RootElement.GetProperty("tenant").GetProperty("sources")[0];
        Assert.Equal("ok", card.GetProperty("severity").GetString());
        Assert.Equal("tenantRows", card.GetProperty("totals")[0].GetProperty("key").GetString());
        Assert.True(document.RootElement.GetProperty("hostWithheld").GetBoolean());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("host").ValueKind);
    }
}
