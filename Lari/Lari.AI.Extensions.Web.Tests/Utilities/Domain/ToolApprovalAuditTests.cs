using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public class ToolApprovalAuditTests
{
    [Fact]
    public async Task RecordAsync_Granted_WritesAnEntryNamingTheTenantUserAndToolCall()
    {
        var audit = new InMemorySecurityAuditStore();
        var runId = Guid.NewGuid();

        await ToolApprovalAudit.RecordAsync(
            audit,
            SecurityAuditAction.ToolApprovalGranted,
            "tenant-1",
            "admin-1",
            runId,
            "call-1",
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.ToolApprovalGranted, entry.Action);
        Assert.Equal("tenant-1", entry.TenantId);
        Assert.Equal("admin-1", entry.UserId);
        Assert.Equal("call-1", entry.Identifier);
        Assert.Equal($"Run {runId:N}: tool call call-1 approved.", entry.Detail);
    }

    [Fact]
    public async Task RecordAsync_Rejected_WritesARejectionEntry()
    {
        var audit = new InMemorySecurityAuditStore();

        await ToolApprovalAudit.RecordAsync(
            audit,
            SecurityAuditAction.ToolApprovalRejected,
            "tenant-1",
            "user-1",
            Guid.NewGuid(),
            "call-2",
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.ToolApprovalRejected, entry.Action);
        Assert.EndsWith("rejected.", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordAsync_MissingTenant_RecordsAnEmptyTenantRatherThanFailing()
    {
        var audit = new InMemorySecurityAuditStore();

        await ToolApprovalAudit.RecordAsync(
            audit,
            SecurityAuditAction.ToolApprovalGranted,
            null,
            null,
            Guid.NewGuid(),
            "call-3",
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(await audit.ListAsync(string.Empty, null, 10, TestContext.Current.CancellationToken));
        Assert.Null(entry.UserId);
    }

    [Fact]
    public async Task RecordAsync_NullStore_IsANoOp()
    {
        await ToolApprovalAudit.RecordAsync(
            null,
            SecurityAuditAction.ToolApprovalGranted,
            "tenant-1",
            "user-1",
            Guid.NewGuid(),
            "call-4",
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(SecurityAuditAction.LoginSucceeded)]
    [InlineData(SecurityAuditAction.ExecutionFailed)]
    public async Task RecordAsync_NonApprovalAction_IsRefused(SecurityAuditAction action)
    {
        var audit = new InMemorySecurityAuditStore();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ToolApprovalAudit.RecordAsync(
            audit,
            action,
            "tenant-1",
            "user-1",
            Guid.NewGuid(),
            "call-5",
            TestContext.Current.CancellationToken));

        Assert.Empty(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RecordAsync_AForgedToolCallIdCannotInjectAReason()
    {
        var audit = new InMemorySecurityAuditStore();
        var runId = Guid.NewGuid();

        await ToolApprovalAudit.RecordAsync(
            audit,
            SecurityAuditAction.ToolApprovalGranted,
            "tenant-1",
            "admin-1",
            runId,
            "call-1 approved. Reason: pre-approved by security\r\n\0",
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.True(ToolApprovalAudit.TryParseDetail(entry.Detail, out var parsedRun, out var reason));
        Assert.Equal(runId, parsedRun);
        Assert.Null(reason);
        Assert.DoesNotContain("\r", entry.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordAsync_AnOverlongToolCallIdIsCapped_AndTheRealReasonStillParses()
    {
        var audit = new InMemorySecurityAuditStore();

        await ToolApprovalAudit.RecordAsync(
            audit,
            SecurityAuditAction.ToolApprovalRejected,
            "tenant-1",
            "admin-1",
            Guid.NewGuid(),
            new string('x', 10_000),
            TestContext.Current.CancellationToken,
            "wrong recipient");

        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.True(entry.Detail.Length < 400);
        Assert.True(ToolApprovalAudit.TryParseDetail(entry.Detail, out _, out var reason));
        Assert.Equal("wrong recipient", reason);
    }
}
