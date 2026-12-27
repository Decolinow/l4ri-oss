using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Placeholders.Application;

/// <summary>The <c>date</c>, <c>time</c> and <c>timeHour</c> placeholders read the clock in the tenant's time zone.</summary>
public sealed class DatePlaceholderTenantZoneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 02:41:09 UTC on 15 December is 23:41:09 on 14 December in Sao Paulo.
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 2, 41, 9, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<string> RenderAsync(string? zone, string tenant = "t1")
    {
        InMemorySystemSettingsStore? settings = null;
        if (zone is not null)
        {
            settings = new InMemorySystemSettingsStore();
            await settings.UpsertAsync(LariSystemSettings.CreateDefault("t1") with { Presentation = TenantPresentationSettings.Create(null, null, zone) }, Ct);
        }

        var service = DefaultPlaceholderTextSubstitutionService.CreateDefault(null, null, systemSettings: settings, clock: new FixedClock(Now));
        var context = new PlaceholderResolutionContext { RunId = AgentRunId.Create(), AgentId = new AgentId(Guid.NewGuid()), TenantId = tenant };
        return await service.SubstituteAsync("${{date}} ${{time}} ${{timeHour}} ${{utcNow}}", context, Ct);
    }

    [Fact]
    public async Task WithoutATenantZoneTheValuesAreUtc()
        => Assert.Equal("2026-12-15 02:41:09 02:00 " + Now.ToString("O"), await RenderAsync(null));

    [Fact]
    public async Task WithATenantZoneDateAndTimeAreLocalAndUtcNowIsNot()
        => Assert.Equal("2026-12-14 23:41:09 23:00 " + Now.ToString("O"), await RenderAsync("America/Sao_Paulo"));

    [Fact]
    public async Task ATenantWithoutSettingsFallsBackToUtc()
        => Assert.StartsWith("2026-12-15 02:41:09", await RenderAsync("America/Sao_Paulo", tenant: "other"));
}
