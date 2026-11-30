using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.Application;

/// <summary>The startup guard against access data from before access profiles, and the partial account write the access change relies on.</summary>
public sealed class LegacyAccessDataGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeProbe(LegacyAccessDataFindings findings) : ILegacyAccessDataProbe
    {
        public ValueTask<LegacyAccessDataFindings> FindAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(findings);
    }

    private static ServiceProvider Services(LegacyAccessDataFindings? findings)
    {
        var services = new ServiceCollection();
        if (findings is not null)
        {
            services.AddSingleton<ILegacyAccessDataProbe>(new FakeProbe(findings));
        }

        return services.BuildServiceProvider();
    }

    private static IConfiguration Configuration(string? allow = null)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(allow is null ? [] : new Dictionary<string, string?> { [LegacyAccessDataGuard.AllowKey] = allow })
            .Build();

    [Fact]
    public async Task AStoreWithoutAProbeOrWithoutLegacyDataStartsNormally()
    {
        await LegacyAccessDataGuard.EnsureNoneAsync(Services(null), Configuration(), Ct);
        await LegacyAccessDataGuard.EnsureNoneAsync(Services(LegacyAccessDataFindings.None), Configuration(), Ct);
    }

    [Fact]
    public async Task LegacyMembershipsOrSettingsStopTheStartWithAnActionableMessage()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LegacyAccessDataGuard.EnsureNoneAsync(Services(new LegacyAccessDataFindings(3, 1)), Configuration(), Ct));

        Assert.Contains("3 membership", failure.Message, StringComparison.Ordinal);
        Assert.Contains("1 settings", failure.Message, StringComparison.Ordinal);
        Assert.Contains("recreate", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(LegacyAccessDataGuard.AllowKey, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    public async Task TheEscapeHatchLetsTheHostStart(string value)
        => await LegacyAccessDataGuard.EnsureNoneAsync(Services(new LegacyAccessDataFindings(1, 0)), Configuration(value), Ct);

    [Theory]
    [InlineData("false")]
    [InlineData("yes")]
    [InlineData("")]
    public async Task AnythingButTrueKeepsTheGuardOn(string value)
        => await Assert.ThrowsAsync<InvalidOperationException>(
            () => LegacyAccessDataGuard.EnsureNoneAsync(Services(new LegacyAccessDataFindings(1, 0)), Configuration(value), Ct));

    [Fact]
    public async Task SetActiveChangesOnlyTheFlagAndTheStamp()
    {
        var store = new InMemoryUserAccessStore();
        var now = DateTimeOffset.UtcNow;
        var account = new UserAccessAccount(
            new UserAccessProfile("u1", "t1", "u1@example.test", "U1", [], [], true, now, now),
            "hash",
            "salt",
            7)
        {
            MfaEnabled = true
        };
        await store.UpsertAsync(account, Ct);

        var later = now.AddMinutes(1);
        Assert.True(await store.SetActiveAsync("t1", "u1", false, later, Ct));

        var stored = (await store.GetByIdAsync("t1", "u1", Ct))!;
        Assert.False(stored.Profile.IsActive);
        Assert.Equal(later, stored.Profile.UpdatedAt);
        Assert.Equal("hash", stored.PasswordHash);
        Assert.Equal(7, stored.PasswordIterations);
        Assert.True(stored.MfaEnabled);
        Assert.False(await store.SetActiveAsync("t1", "nobody", false, later, Ct));
    }
}
