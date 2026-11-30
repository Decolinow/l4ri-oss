using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The export routes: administrator only, the caller's own tenant, 404 when the export is not configured, 403 for a tenant that did not enable
/// the module, 400 for bad bodies, 409 while a run is in progress, the audit entry of a manual run, and the status shape.
/// </summary>
public sealed class UsageExportEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static UsageExportOverview Overview(bool enabled = true, bool moduleEnabled = true)
        => new(
            new UsageExportStatus("tenant-a", Now, Now.AddDays(-1), null, 12, 3400),
            enabled, moduleEnabled, [UsageExportDataset.Ledger, UsageExportDataset.Rollup], enabled && moduleEnabled ? Now.AddDays(1) : null);

    private static UsageExportAdminController Create(Mock<IUsageExportService>? export, ISecurityAuditStore? audit = null)
    {
        var controller = new UsageExportAdminController(export?.Object, audit, new Clock());
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a"), new Claim(ClaimTypes.NameIdentifier, "admin-1")], "test");
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
        return controller;
    }

    private static Mock<IUsageExportService> Service(UsageExportOverview? overview = null, UsageExportResult? result = null)
    {
        var export = new Mock<IUsageExportService>();
        export.Setup(service => service.GetOverviewAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync(overview ?? Overview());
        export.Setup(service => service.RunAsync("tenant-a", It.IsAny<UsageExportRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result ?? new UsageExportResult(2, 5, 700, []));
        return export;
    }

    private static int Status(IActionResult result) => ((IStatusCodeActionResult)result).StatusCode!.Value;

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(((ObjectResult)result).Value);

    [Fact]
    public void TheRoutesAreForAdministratorsOnly_SoANonAdministratorGets403()
    {
        var authorize = typeof(UsageExportAdminController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal(LariPermissions.BillingManage, authorize!.Policy);
        Assert.Null(authorize.Roles);
        Assert.Equal("api/admin/analytics/usage/export", typeof(UsageExportAdminController).GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal("status", typeof(UsageExportAdminController).GetMethod(nameof(UsageExportAdminController.GetStatus))!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Null(typeof(UsageExportAdminController).GetMethod(nameof(UsageExportAdminController.Run))!.GetCustomAttribute<HttpPostAttribute>()!.Template);
    }

    [Fact]
    public async Task WithoutTheExportServiceEveryRouteAnswers404ExportNotConfigured()
    {
        var controller = Create(null);

        var status = await controller.GetStatus(Ct);
        var run = await controller.Run(new UsageExportAdminController.ExportRequestBody(), Ct);

        Assert.Equal((404, 404), (Status(status), Status(run)));
        Assert.Equal("export_not_configured", Json(run).GetProperty("error").GetString());
    }

    [Fact]
    public async Task TheStatusHoldsTheStatusTheSwitchesTheDatasetsAndTheNextRun()
    {
        var result = await Create(Service()).GetStatus(Ct);

        Assert.Equal(200, Status(result));
        var json = Json(result);
        Assert.Equal(
            ["lastRunAt", "lastSuccessAt", "lastError", "filesWritten", "rowsWritten", "enabled", "moduleEnabled", "datasets", "nextRunAt"],
            json.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal((12, 3400, true, true), (json.GetProperty("filesWritten").GetInt32(), json.GetProperty("rowsWritten").GetInt32(), json.GetProperty("enabled").GetBoolean(), json.GetProperty("moduleEnabled").GetBoolean()));
        Assert.Equal(["ledger", "rollup"], json.GetProperty("datasets").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lastError").ValueKind);
    }

    [Fact]
    public async Task ARunPassesTheBodyAndAnswersTheCounts_ForTheCallersTenant()
    {
        var export = Service();
        UsageExportRequest? seen = null;
        export.Setup(service => service.RunAsync("tenant-a", It.IsAny<UsageExportRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, UsageExportRequest, CancellationToken>((_, request, _) => seen = request)
            .ReturnsAsync(new UsageExportResult(2, 5, 700, ["boom"]));

        var result = await Create(export).Run(
            new UsageExportAdminController.ExportRequestBody(["Rollup", "ledger", "ledger"], new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 20), true), Ct);

        Assert.Equal(200, Status(result));
        var json = Json(result);
        Assert.Equal((2, 5, 700), (json.GetProperty("daysExported").GetInt32(), json.GetProperty("filesWritten").GetInt32(), json.GetProperty("rowsWritten").GetInt32()));
        Assert.Equal(["boom"], json.GetProperty("errors").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.NotNull(seen);
        Assert.Equal([UsageExportDataset.Rollup, UsageExportDataset.Ledger], seen!.Datasets);
        Assert.Equal((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 20), true), (seen.Since, seen.Until, seen.Force));
    }

    [Fact]
    public async Task ABodyWithoutDatasetsRunsTheConfiguredOnes()
    {
        var export = Service();
        UsageExportRequest? seen = null;
        export.Setup(service => service.RunAsync("tenant-a", It.IsAny<UsageExportRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, UsageExportRequest, CancellationToken>((_, request, _) => seen = request)
            .ReturnsAsync(new UsageExportResult(0, 0, 0, []));

        await Create(export).Run(null, Ct);

        Assert.Null(seen!.Datasets);
        Assert.False(seen.Force);
    }

    [Theory]
    [InlineData("sessions")]
    [InlineData("")]
    public async Task AnUnknownDatasetIs400(string name)
    {
        var export = Service();

        var result = await Create(export).Run(new UsageExportAdminController.ExportRequestBody([name]), Ct);

        Assert.Equal(400, Status(result));
        export.Verify(service => service.RunAsync(It.IsAny<string>(), It.IsAny<UsageExportRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnEmptyDatasetListIs400()
        => Assert.Equal(400, Status(await Create(Service()).Run(new UsageExportAdminController.ExportRequestBody([]), Ct)));

    [Theory]
    [InlineData("2026-03-10", "2026-03-09", 400)] // inverted
    [InlineData("2025-01-01", "2026-02-09", 400)] // 405 days
    [InlineData("2025-01-01", "2026-02-04", 200)] // 400 days
    [InlineData("2026-03-10", "2026-03-10", 200)]
    public async Task TheIntervalIsAtMost400Days(string since, string until, int expected)
    {
        var result = await Create(Service()).Run(
            new UsageExportAdminController.ExportRequestBody(null, DateOnly.Parse(since), DateOnly.Parse(until)), Ct);

        Assert.Equal(expected, Status(result));
    }

    [Fact]
    public async Task ATenantThatDidNotEnableTheModuleGets403_AndNothingRuns()
    {
        var export = Service(Overview(moduleEnabled: false));

        var result = await Create(export).Run(new UsageExportAdminController.ExportRequestBody(), Ct);

        Assert.Equal(403, Status(result));
        Assert.Equal("module_not_enabled", Json(result).GetProperty("error").GetString());
        export.Verify(service => service.RunAsync(It.IsAny<string>(), It.IsAny<UsageExportRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AHostWithTheSwitchOffAnswers404()
    {
        var result = await Create(Service(Overview(enabled: false))).Run(new UsageExportAdminController.ExportRequestBody(), Ct);

        Assert.Equal(404, Status(result));
    }

    [Fact]
    public async Task ARunWhileAnotherIsInProgressIs409_AndIsNotAudited()
    {
        var export = Service();
        export.Setup(service => service.RunAsync("tenant-a", It.IsAny<UsageExportRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UsageExportInProgressException("tenant-a"));
        var audit = new Mock<ISecurityAuditStore>();

        var result = await Create(export, audit.Object).Run(new UsageExportAdminController.ExportRequestBody(), Ct);

        Assert.Equal(409, Status(result));
        Assert.Equal("export_in_progress", Json(result).GetProperty("error").GetString());
        audit.Verify(store => store.RecordAsync(It.IsAny<SecurityAuditEntry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AManualRunIsAudited()
    {
        SecurityAuditEntry? entry = null;
        var audit = new Mock<ISecurityAuditStore>();
        audit.Setup(store => store.RecordAsync(It.IsAny<SecurityAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<SecurityAuditEntry, CancellationToken>((recorded, _) => entry = recorded)
            .Returns(ValueTask.CompletedTask);

        await Create(Service(), audit.Object).Run(
            new UsageExportAdminController.ExportRequestBody(["ledger"], new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 20), true), Ct);

        Assert.NotNull(entry);
        Assert.Equal(("tenant-a", "admin-1", "usage-export", SecurityAuditAction.UsageExportRun, Now), (entry!.TenantId, entry.UserId, entry.Identifier, entry.Action, entry.Timestamp));
        using var detail = JsonDocument.Parse(entry.Detail);
        Assert.Equal("2026-11-01", detail.RootElement.GetProperty("since").GetString());
        Assert.Equal((true, 2, 5, 700), (detail.RootElement.GetProperty("force").GetBoolean(), detail.RootElement.GetProperty("days").GetInt32(), detail.RootElement.GetProperty("files").GetInt32(), detail.RootElement.GetProperty("rows").GetInt32()));
        Assert.Equal(["ledger"], detail.RootElement.GetProperty("datasets").EnumerateArray().Select(item => item.GetString()).ToArray());
    }
}
