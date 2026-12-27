using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Extensions.Web.Status;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class StatusAttentionAndSupportReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SystemStatusHealthItem Probe(string name, string state, string severity, long? latencyMs = 12, DateTimeOffset? lastHealthy = null)
        => new(name, StatusProbeTracker.DisplayNameOf(name), state, severity, latencyMs, lastHealthy, Now, null);

    private static SystemStatusHost Host(
        SystemStatusHealthItem[]? probes = null, SystemStatusBackup? backup = null, StatusThresholds? thresholds = null)
        => new(
            new SystemStatusPersistence("mongodb", "MongoDB", true),
            EntityExtractionEnabled: true,
            new SystemStatusTelemetry(true, false, null, true, true, "loki"),
            "storage-local",
            new SystemStatusMcp(1, ["learn.microsoft.com"]),
            new SystemStatusBuild("0.1.0+abc1234", Now.AddHours(-2)))
        {
            Health = new SystemStatusHealth(15, true, probes ?? []),
            Backup = backup,
            Thresholds = thresholds ?? new StatusThresholds()
        };

    // ----- rules

    [Fact]
    public void AnUnhealthyProbeIsCritical()
    {
        var items = StatusAttentionRules.ForHost(Host([Probe("qdrant", "unhealthy", "red", 3000, Now.AddMinutes(-12))]), Now);

        var item = Assert.Single(items);
        Assert.Equal("critical", item.Severity);
        Assert.Equal("dependency-down", item.Code);
        Assert.Equal("Qdrant is not reachable", item.Title);
        Assert.Equal("Last healthy 12 minutes ago (since this process started).", item.Detail);
        Assert.Equal("storage", item.Link);
    }

    [Fact]
    public void AnUnhealthyProbeNeverSeenHealthyHasNoTime()
    {
        var item = Assert.Single(StatusAttentionRules.ForHost(Host([Probe("redis", "unhealthy", "red", null, null)]), Now));

        Assert.Equal("Not seen healthy since this process started.", item.Detail);
    }

    [Fact]
    public void ASlowProbeIsAWarning_AndADegradedOneToo_AndAnUnknownOneNothing()
    {
        var items = StatusAttentionRules.ForHost(Host(
        [
            Probe("neo4j", "healthy", "amber", 900),
            Probe("storage", "degraded", "amber", 20),
            Probe("redis", "unknown", "unknown", null),
            Probe("loki", "healthy", "ok", 30)
        ]), Now);

        Assert.Equal(["Neo4j is slow", "Object storage is degraded"], items.Select(item => item.Title));
        Assert.All(items, item =>
        {
            Assert.Equal("warning", item.Severity);
            Assert.Equal("dependency-degraded", item.Code);
        });
        Assert.Contains("900 ms (amber above 500 ms)", items[0].Detail);
    }

    [Theory]
    [InlineData(6, null)]
    [InlineData(24, null)]
    [InlineData(48, "backup-old")]
    [InlineData(168, "backup-old")]
    [InlineData(200, "backup-very-old")]
    public void AnOldBackupIsAWarningAndAVeryOldOneCritical(int ageHours, string? expectedCode)
    {
        var backup = new SystemStatusBackup(true, Now.AddHours(-ageHours), ageHours, 7, "ok");

        var items = StatusAttentionRules.ForHost(Host(backup: backup), Now);

        Assert.Equal(expectedCode, items.SingleOrDefault()?.Code);
        if (expectedCode is not null)
        {
            Assert.Equal(expectedCode == "backup-very-old" ? "critical" : "warning", items.Single().Severity);
        }
    }

    [Fact]
    public void ANotMonitoredBackupProducesNothing()
    {
        Assert.Empty(StatusAttentionRules.ForHost(Host(backup: new SystemStatusBackup(false, null, null, 0, "unknown")), Now));
        Assert.Empty(StatusAttentionRules.ForHost(Host(backup: new SystemStatusBackup(true, null, null, 0, "unknown")), Now));
    }

    [Fact]
    public async Task HostRulesNeverReachATenantAdministrator()
    {
        await using var provider = StatusTestHost.Build([], more: services => services.AddHealthChecks()
            .AddCheck("redis", () => HealthCheckResult.Unhealthy("down"), tags: ["status"]));
        provider.GetRequiredService<StatusProbeTracker>().Record(new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["redis"] = new(HealthStatus.Unhealthy, "Redis is not reachable", TimeSpan.FromMilliseconds(3000), null, null)
            }, TimeSpan.FromSeconds(3)));
        var service = provider.GetRequiredService<SystemStatusService>();

        var asHost = await service.GetAsync("default", includeHost: true, Ct);
        var asTenant = await service.GetAsync("default", includeHost: false, Ct);

        Assert.Contains(asHost.Attention, item => item.Code == "dependency-down" && item.Severity == "critical");
        Assert.DoesNotContain(asTenant.Attention, item => item.Code.StartsWith("dependency-", StringComparison.Ordinal));
        Assert.Null(asTenant.Host);
        Assert.Equal("critical", asHost.Attention[0].Severity);
    }

    private sealed class ReachesNothing : Lari.AI.Core.Tools.Ports.IApprovalAccessCheck
    {
        public ValueTask<bool> MayApproveAsync(Lari.AI.Core.Tools.Ports.ApprovalPreviewRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(false);
    }

    [Fact]
    public async Task ARestrictedReaderIsGivenNoApprovalCounts()
    {
        await using var provider = StatusTestHost.Build([]);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "limited"), new(LariClaimTypes.TenantId, "default") };
        var controller = new SystemStatusController(provider.GetRequiredService<SystemStatusService>(),
            provider.GetRequiredService<StorageStatusService>(), [new ReachesNothing()])
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) }
            }
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.GetStatus(Ct));

        Assert.Null(Assert.IsType<SystemStatusReport>(ok.Value).Approvals);
    }

    // ----- support report

    private const string ApiKey = "sk-super-secret-key-1234567890";
    private const string Password = "p4ssw0rd-do-not-leak";
    private const string Bearer = "bearer-token-abcdef123456";

    private static Dictionary<string, string?> SecretConfiguration() => new()
    {
        ["Modules:anthropic:ApiKey"] = ApiKey,
        ["ConnectionStrings:Mongo"] = "mongodb://root:" + Password + "@db:27017",
        ["Modules:qdrant:ApiKey"] = "qdrant-key-" + Password,
        ["Lari:Observability:Otlp:Endpoint"] = "https://user:" + Password + "@alloy.example.com:4317/v1?token=" + Bearer,
        ["Logging:Loki:Url"] = "https://loki-user:" + Password + "@loki.example.com/loki",
        ["Lari:Observability:Enabled"] = "true",
        ["Authentication:Bearer"] = Bearer,
    };

    private static async Task<string> ReportAsync(bool platform, Dictionary<string, string?>? configuration = null)
    {
        await using var provider = StatusTestHost.Build([], configuration ?? SecretConfiguration());
        var claims = new List<Claim> { new(ClaimTypes.Role, LariRoles.Administrator), new(LariClaimTypes.TenantId, "default") };
        if (platform)
        {
            claims.Add(new Claim(LariClaimTypes.Permission, LariPermissions.PlatformView));
        }

        var controller = new SystemStatusController(provider.GetRequiredService<SystemStatusService>(), provider.GetRequiredService<StorageStatusService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) }
            }
        };
        var content = Assert.IsType<ContentResult>(await controller.GetSupportReport(Ct));
        Assert.StartsWith("text/markdown", content.ContentType);
        return content.Content!;
    }

    [Fact]
    public async Task NeverContainsASecret()
    {
        var text = await ReportAsync(platform: true);

        Assert.DoesNotContain(ApiKey, text);
        Assert.DoesNotContain(Password, text);
        Assert.DoesNotContain(Bearer, text);
        Assert.DoesNotContain("mongodb://", text);
        Assert.DoesNotContain("token=", text);
        // The telemetry hosts are there, reduced to a host name.
        Assert.Contains("alloy.example.com", text);
        Assert.Contains("loki.example.com", text);
    }

    [Fact]
    public async Task ContainsTheCardValuesAndTheHealthRows()
    {
        await using var provider = StatusTestHost.Build([], more: services =>
        {
            services.AddSingleton(new Lari.AI.Runtime.Agents.Application.RuntimeToolRetentionOptions(TimeSpan.FromHours(24), TimeSpan.FromHours(24)));
            services.AddHealthChecks().AddCheck("qdrant", () => HealthCheckResult.Healthy("v1.20.2"), tags: ["status"]);
        });
        provider.GetRequiredService<StatusProbeTracker>().Record(new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["qdrant"] = new(HealthStatus.Healthy, "v1.20.2", TimeSpan.FromMilliseconds(12), null, null)
            }, TimeSpan.FromMilliseconds(12)));
        var report = await provider.GetRequiredService<SystemStatusService>().GetAsync("default", includeHost: true, Ct);

        var text = SupportReportBuilder.Build(report);

        Assert.Contains("# System status report", text);
        Assert.Contains("Build: ", text);
        Assert.Contains("## Providers", text);
        Assert.Contains("Pending approvals: 0", text);
        Assert.Contains("## Health", text);
        Assert.Contains("| Qdrant | healthy (ok) | 12 ms |", text);
        Assert.Contains("## Limits", text);
        Assert.Contains("## Retention", text);
        Assert.Contains("Uploaded agent files: 1 day (Runtime:Tools:UploadRetentionHours)", text);
        Assert.Contains("Backup amber above 24 hours, red above 168 hours", text);
        Assert.Contains("## Backup", text);
    }

    [Fact]
    public async Task HostSectionOnlyWithThePermission()
    {
        var withPermission = await ReportAsync(platform: true);
        var without = await ReportAsync(platform: false);

        Assert.Contains("## Health", withPermission);
        Assert.Contains("Persistence:", withPermission);
        Assert.DoesNotContain("## Health", without);
        Assert.DoesNotContain("Persistence:", without);
        Assert.DoesNotContain("alloy.example.com", without);
        Assert.Contains("Withheld", without);
        Assert.Contains("## Providers", without);
    }

    [Theory]
    [InlineData("connect with password=hunter2 now", "hunter2")]
    [InlineData("header Authorization: Bearer abcdef123456789", "abcdef123456789")]
    [InlineData("url mongodb://admin:s3cr3tpw@db.internal:27017/x", "s3cr3tpw")]
    [InlineData("config apikey: sk-abcdef1234567890zzz", "abcdef1234567890zzz")]
    [InlineData("a bare key sk-abcdef1234567890zzz in text", "abcdef1234567890zzz")]
    [InlineData("token=eyJhbGciOi.payload.sig", "eyJhbGciOi")]
    public void TheFinalPassReplacesAnythingThatLooksLikeACredential(string input, string leaked)
    {
        var redacted = SupportReportBuilder.Redact(input);

        Assert.DoesNotContain(leaked, redacted);
        Assert.Contains("[redacted]", redacted);
    }

    [Fact]
    public void ThePassLeavesOrdinaryTextAlone()
    {
        const string text = "Missing: ApiKey, Url. Anthropic is enabled without ApiKey. Last healthy 12 minutes ago.";

        Assert.Equal(text, SupportReportBuilder.Redact(text));
    }
}
