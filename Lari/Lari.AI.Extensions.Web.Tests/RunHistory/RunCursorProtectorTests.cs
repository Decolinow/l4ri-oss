using Lari.AI.Core.Runs.Domain;
using Lari.AI.Extensions.Web.RunHistory;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.RunHistory;

/// <summary>The cursor a client sees is bound to the tenant and the sort, and cannot be forged or edited, with and without a data protection ring.</summary>
public sealed class RunCursorProtectorTests
{
    private static readonly RunSearchCursor Position = new(RunSearchSort.CreatedDesc, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero).UtcTicks, Guid.NewGuid());

    public static TheoryData<string> Rings => new() { "process-key", "data-protection" };

    private static RunCursorProtector Make(string ring, IDataProtectionProvider? shared = null)
        => new(ring == "data-protection" ? shared ?? DataProtectionProvider.Create("run-cursor-tests") : null);

    [Theory]
    [MemberData(nameof(Rings))]
    public void ATokenRoundTripsForItsTenantAndSort(string ring)
    {
        var protector = Make(ring);

        var token = protector.Protect("tenant-a", Position);

        Assert.StartsWith("v1.", token);
        Assert.True(token.Length < 400);
        Assert.DoesNotContain("tenant-a", token);
        Assert.True(protector.TryUnprotect("tenant-a", token, RunSearchSort.CreatedDesc, out var read));
        Assert.Equal(Position, read);
    }

    [Theory]
    [MemberData(nameof(Rings))]
    public void ATokenOfOneTenantOrSortDoesNotVerifyForAnother(string ring)
    {
        var protector = Make(ring);
        var token = protector.Protect("tenant-a", Position);

        Assert.False(protector.TryUnprotect("tenant-b", token, RunSearchSort.CreatedDesc, out _));
        Assert.False(protector.TryUnprotect("tenant-a", token, RunSearchSort.CreatedAsc, out _));
        Assert.False(protector.TryUnprotect("tenant-a|x", token, RunSearchSort.CreatedDesc, out _));
    }

    [Theory]
    [MemberData(nameof(Rings))]
    public void AnEditedForgedOrEmptyTokenDoesNotVerify(string ring)
    {
        var protector = Make(ring);
        var token = protector.Protect("tenant-a", Position);
        var edited = token[..^3] + (token[^3] == 'A' ? "B" : "A") + token[^2..];

        foreach (var bad in new[] { edited, token[..^4], "v1.", "v1.AAAA", "v2." + token[3..], token[3..], "", null, new string('v', 500) })
        {
            Assert.False(protector.TryUnprotect("tenant-a", bad, RunSearchSort.CreatedDesc, out _));
        }
    }

    [Fact]
    public void ATokenSurvivesAnotherInstanceOfTheSameKeyRing()
    {
        var ring = DataProtectionProvider.Create("run-cursor-shared");
        var token = Make("data-protection", ring).Protect("tenant-a", Position);

        Assert.True(Make("data-protection", ring).TryUnprotect("tenant-a", token, RunSearchSort.CreatedDesc, out var read));
        Assert.Equal(Position, read);
        Assert.False(Make("data-protection", DataProtectionProvider.Create("another-ring")).TryUnprotect("tenant-a", token, RunSearchSort.CreatedDesc, out _));
    }
}
