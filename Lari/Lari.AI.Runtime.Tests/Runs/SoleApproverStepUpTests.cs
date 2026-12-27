using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tests.BackgroundActions;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs;

public sealed class SoleApproverStepUpTests
{
    private const string Tenant = "acme";
    private static readonly string Secret = Totp.GenerateSecret();

    [Fact]
    public async Task TheOnlyApprover_PassesOnce_WithTheCurrentCode()
    {
        var stepUp = await CreateAsync(others: false, enrolled: true);
        var code = Totp.ComputeCode(Secret, DateTimeOffset.UtcNow);

        Assert.Equal(SoleApproverCheck.Accepted, await stepUp.VerifyAsync(Tenant, "owner", code, "call-1", TestContext.Current.CancellationToken));
        Assert.Equal(SoleApproverCheck.WrongCode, await stepUp.VerifyAsync(Tenant, "owner", code, "call-2", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public async Task IsRefused_WithAnotherApprover_WithoutAnAuthenticator_OrUnderASecondPersonRule(bool others, bool enrolled, bool secondPerson)
    {
        var stepUp = await CreateAsync(others, enrolled, secondPerson);

        Assert.Equal(SoleApproverCheck.NotAllowed, await stepUp.VerifyAsync(Tenant, "owner", Totp.ComputeCode(Secret, DateTimeOffset.UtcNow), "call-1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WrongCodes_LockTheUserOut_EvenForTheRightOne()
    {
        var stepUp = await CreateAsync(others: false, enrolled: true);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await stepUp.VerifyAsync(Tenant, "owner", "000000x", "call-1", TestContext.Current.CancellationToken);
        }

        Assert.Equal(SoleApproverCheck.Locked, await stepUp.VerifyAsync(Tenant, "owner", Totp.ComputeCode(Secret, DateTimeOffset.UtcNow), "call-1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ABackgroundActionOfTheOnlyApprover_IsApprovedWithTheCodeAndAReason_AndNotWithout()
    {
        var harness = new BackgroundHarness();
        harness.AddTool("wipe", ToolRisk.Privileged);
        var (pending, _) = await harness.RequestAsync("wipe", """{"to":"x"}""", user: "owner", tenant: Tenant);
        var stepUp = await CreateAsync(others: false, enrolled: true);
        var code = Totp.ComputeCode(Secret, DateTimeOffset.UtcNow);

        var noReason = await stepUp.ApproveBackgroundAsync(harness.Service, pending, "owner", code, " ", TestContext.Current.CancellationToken);
        var approved = await stepUp.ApproveBackgroundAsync(harness.Service, pending, "owner", code, "I am at the door", TestContext.Current.CancellationToken);

        Assert.Equal(SoleApproverCheck.NotAllowed, noReason.Check);
        Assert.Equal(SoleApproverCheck.Accepted, approved.Check);
        Assert.True(approved.Result!.IsOk);
        Assert.Equal("I am at the door", approved.Result.Action!.DecisionReason);
    }

    [Fact]
    public async Task ABackup_DecidesForTheOnlyApprover_WithItsOwnCode_AndTheyCanNoLongerApproveThemselves()
    {
        var stepUp = await CreateAsync(others: false, enrolled: true, backup: "partner");
        var code = Totp.ComputeCode(Secret, DateTimeOffset.UtcNow);

        Assert.False(await stepUp.IsSoleApproverAsync(Tenant, "owner", TestContext.Current.CancellationToken));
        Assert.Equal(SoleApproverCheck.Accepted, await stepUp.VerifyBackupAsync(Tenant, "partner", "owner", code, "call-1", TestContext.Current.CancellationToken));
        Assert.Equal(SoleApproverCheck.WrongCode, await stepUp.VerifyBackupAsync(Tenant, "partner", "owner", code, "call-2", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("partner", "partner", true, false)] // their own request
    [InlineData("stranger", "owner", true, false)] // not the configured backup
    [InlineData("partner", "owner", false, false)] // no authenticator
    [InlineData("partner", "owner", true, true)] // a regular approver can still decide
    public async Task ABackup_IsRefused(string caller, string requester, bool enrolled, bool otherApprover)
    {
        var stepUp = await CreateAsync(others: otherApprover, enrolled, backup: "partner", otherApproverId: "second");

        Assert.Equal(
            SoleApproverCheck.NotAllowed,
            await stepUp.VerifyBackupAsync(Tenant, caller, requester, Totp.ComputeCode(Secret, DateTimeOffset.UtcNow), "call-1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ABackup_DoesNotDecide_ForARequesterWhoCouldNotApprove()
    {
        var stepUp = await CreateAsync(others: false, enrolled: true, backup: "partner");

        Assert.False(await stepUp.IsBackupApproverForAsync(Tenant, "partner", "member", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ABackup_StandsInForABackgroundAction_AndTheRequesterCanNoLongerApproveIt()
    {
        var (harness, pending) = await PendingAsync();
        var stepUp = await CreateAsync(others: false, enrolled: true, backup: "partner");
        var code = Totp.ComputeCode(Secret, DateTimeOffset.UtcNow);

        Assert.False(await stepUp.IsSoleBackgroundApproverAsync(Tenant, "owner", TestContext.Current.CancellationToken));
        var own = await stepUp.ApproveBackgroundAsync(harness.Service, pending, "owner", code, "I am at the door", TestContext.Current.CancellationToken);
        var approved = await stepUp.ApproveBackgroundAsBackupAsync(harness.Service, pending, "partner", code, "She is outside", TestContext.Current.CancellationToken);

        Assert.Equal(SoleApproverCheck.NotAllowed, own.Check);
        Assert.Equal(SoleApproverCheck.Accepted, approved.Check);
        Assert.Equal("partner", approved.Result!.Action!.DecidedBy);
        Assert.Equal("She is outside", approved.Result.Action.DecisionReason);
    }

    [Theory]
    [InlineData("owner", false, "why not")] // the requester, posing as backup
    [InlineData("stranger", false, "why not")] // not the configured backup
    [InlineData("partner", true, "why not")] // a third approver can decide
    [InlineData("partner", false, " ")] // no reason
    public async Task ABackup_DoesNotApproveABackgroundAction(string caller, bool thirdApprover, string reason)
    {
        var (harness, pending) = await PendingAsync();
        var stepUp = await CreateAsync(others: thirdApprover, enrolled: true, backup: "partner", otherApproverId: "second");

        var refused = await stepUp.ApproveBackgroundAsBackupAsync(
            harness.Service, pending, caller, Totp.ComputeCode(Secret, DateTimeOffset.UtcNow), reason, TestContext.Current.CancellationToken);

        Assert.Equal(SoleApproverCheck.NotAllowed, refused.Check);
        Assert.Null(refused.Result);
    }

    [Fact]
    public async Task WithoutABackup_TheRequesterStillApprovesTheirOwnBackgroundAction()
    {
        var stepUp = await CreateAsync(others: false, enrolled: true);

        Assert.True(await stepUp.IsSoleBackgroundApproverAsync(Tenant, "owner", TestContext.Current.CancellationToken));
    }

    private static async Task<(BackgroundHarness Harness, Lari.AI.Core.BackgroundActions.Domain.BackgroundAction Pending)> PendingAsync()
    {
        var harness = new BackgroundHarness();
        harness.AddTool("wipe", ToolRisk.Privileged);
        var (pending, _) = await harness.RequestAsync("wipe", """{"to":"x"}""", user: "owner", tenant: Tenant);
        return (harness, pending);
    }

    private static async Task<SoleApproverStepUp> CreateAsync(
        bool others, bool enrolled, bool secondPerson = false, string? backup = null, string otherApproverId = "partner")
    {
        var users = new InMemoryUserAccessStore();
        var now = DateTimeOffset.UtcNow;
        var approvers = others ? new[] { "owner", otherApproverId } : ["owner"];
        foreach (var id in backup is null || approvers.Contains(backup) ? approvers : [.. approvers, backup])
        {
            var profile = new UserAccessProfile(id, Tenant, $"{id}@example.test", id, [], [], true, now, now);
            await users.UpsertAsync(new UserAccessAccount(profile, "hash", "salt", 1)
            {
                MfaSecret = enrolled ? new EncryptedValue(Secret, "iv") : null
            }, TestContext.Current.CancellationToken);
        }

        var access = new Mock<IEffectiveAccessResolver>();
        access.Setup(resolver => resolver.ResolveAsync(Tenant, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string tenant, string user, CancellationToken _) => ValueTask.FromResult<EffectiveAccess?>(
                new EffectiveAccess(
                    user, tenant, "", "", "", [], [], [], approvers.Contains(user) ? [LariPermissions.ToolsPrivileged] : [])));
        var encryption = new Mock<ISecretEncryptionService>();
        encryption.Setup(service => service.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Returns((string cipher, string _) => cipher);
        return new SoleApproverStepUp(
            users, access.Object, encryption.Object, new InMemoryLoginAttemptStore(),
            new ToolApprovalOptions
            {
                SecondPersonTenants = secondPerson ? [Tenant] : [],
                BackupApprovers = backup is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [Tenant] = backup }
            });
    }
}
