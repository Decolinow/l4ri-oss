using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Security.Domain;

public sealed class AuthenticationPolicyTests
{
    private const string Password = "Valid-password-42!";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PasswordAuthenticationService Service(
        InMemoryAuthenticationSessionStore? sessions = null,
        LariAuthenticationOptions? rules = null)
        => new(
            new InMemoryUserAccessStore(),
            sessions ?? new InMemoryAuthenticationSessionStore(),
            new InMemoryLoginAttemptStore(),
            authenticationOptions: Microsoft.Extensions.Options.Options.Create(rules ?? new LariAuthenticationOptions()));

    [Theory]
    [InlineData("1234567890")]
    [InlineData("qwertyuiop")]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("Password123!")]
    [InlineData("P@ssw0rd2026")]
    [InlineData("Senha@123456")]
    [InlineData("Short!12")]
    public async Task ACommonOrShortPasswordIsRefused(string password)
        => await Assert.ThrowsAsync<ArgumentException>(async () => await Service().RegisterAsync(
            new RegisterUserCommand("tenant-1", "ana@example.test", "Ana", password), Ct));

    [Fact]
    public async Task APasswordOfTenCharactersThatIsNotCommonIsAccepted()
    {
        var profile = await Service().RegisterAsync(new RegisterUserCommand("tenant-1", "ana@example.test", "Ana", "tijolo-mar"), Ct);

        Assert.Equal("ana@example.test", profile.Email);
    }

    [Fact]
    public async Task ASessionEndsAfterTheIdleTimeAndUseMovesTheEndButNeverPastTheLifetime()
    {
        var sessions = new InMemoryAuthenticationSessionStore();
        var service = Service(sessions);
        await service.RegisterAsync(new RegisterUserCommand("tenant-1", "ana@example.test", "Ana", Password), Ct);
        var token = (await service.AuthenticateAsync("tenant-1", "ana@example.test", Password, Ct))!.Session!.AccessToken;
        var hash = PasswordAuthenticationService.HashToken(token);

        var issued = (await sessions.GetAsync(hash, Ct))!;
        Assert.InRange(issued.ExpiresAt - issued.CreatedAt, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));

        // Used after 50 minutes: the end moves forward.
        await sessions.SetAsync(issued with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) }, Ct);
        Assert.NotNull(await service.GetAccessProfileAsync(token, Ct));
        Assert.True((await sessions.GetAsync(hash, Ct))!.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(55));

        // Near the end of the 12 hours it does not move past them.
        var old = issued with { CreatedAt = DateTimeOffset.UtcNow.AddHours(-12).AddMinutes(20), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
        await sessions.SetAsync(old, Ct);
        Assert.NotNull(await service.GetAccessProfileAsync(token, Ct));
        Assert.True((await sessions.GetAsync(hash, Ct))!.ExpiresAt <= old.CreatedAt.AddHours(12));

        // Unused past the idle time: gone.
        await sessions.SetAsync(issued with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }, Ct);
        Assert.Null(await service.GetAccessProfileAsync(token, Ct));
    }

    [Fact]
    public async Task UseKeepsAliveASessionWithAnIdleTimeShorterThanTheUsualRefreshStep()
    {
        var sessions = new InMemoryAuthenticationSessionStore();
        var service = Service(sessions, new LariAuthenticationOptions { IdleTimeoutMinutes = 4 });
        await service.RegisterAsync(new RegisterUserCommand("tenant-1", "ana@example.test", "Ana", Password), Ct);
        var token = (await service.AuthenticateAsync("tenant-1", "ana@example.test", Password, Ct))!.Session!.AccessToken;
        var hash = PasswordAuthenticationService.HashToken(token);
        var issued = (await sessions.GetAsync(hash, Ct))!;

        await sessions.SetAsync(issued with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) }, Ct);
        Assert.NotNull(await service.GetAccessProfileAsync(token, Ct));

        Assert.True((await sessions.GetAsync(hash, Ct))!.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(3));
    }

    [Fact]
    public async Task MovingTheEndNeverBringsARevokedSessionBack()
    {
        var sessions = new InMemoryAuthenticationSessionStore();

        await sessions.TouchAsync("gone", DateTimeOffset.UtcNow.AddHours(1), Ct);

        Assert.Null(await sessions.GetAsync("gone", Ct));
    }

    [Fact]
    public async Task APersonWhoPassedTheChallengeIsNotLockedOutByStrangers()
    {
        var service = Service();
        await service.RegisterAsync(new RegisterUserCommand("tenant-1", "ana@example.test", "Ana", Password), Ct);
        Assert.False(await service.NeedsHumanChallengeAsync("tenant-1", "ana@example.test", 3, Ct));

        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.Null(await service.AuthenticateAsync("tenant-1", "ana@example.test", "wrong-guess-1", Ct));
        }

        Assert.True(await service.NeedsHumanChallengeAsync("tenant-1", "ana@example.test", 3, Ct));
        Assert.Null(await service.AuthenticateAsync("tenant-1", "ana@example.test", Password, Ct));
        Assert.NotNull(await service.AuthenticateHumanAsync("tenant-1", "ana@example.test", Password, Ct));
        Assert.False(await service.NeedsHumanChallengeAsync("tenant-1", "ana@example.test", 3, Ct));
    }

    [Fact]
    public async Task AnAdministratorIsAskedToEnrollOnlyWhenTheHostRequiresItAndCanEncryptTheSecret()
    {
        // Without an encryption service nobody can enroll, so nobody is held back.
        var service = Service(rules: new LariAuthenticationOptions { RequireMfaForAdministrators = true });
        await service.RegisterAsync(
            new RegisterUserCommand("tenant-1", "root@example.test", "Root", Password, [BuiltInAccessProfiles.AdministratorId]), Ct);

        var session = (await service.AuthenticateAsync("tenant-1", "root@example.test", Password, Ct))!.Session!;

        Assert.False(session.Profile.MfaRequired);
    }
}
