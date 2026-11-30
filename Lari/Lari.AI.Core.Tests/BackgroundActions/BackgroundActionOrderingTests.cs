using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.BackgroundActions;

/// <summary>The claim order and the tool-name filter that every store (in memory, MongoDB, PostgreSQL) applies the same way.</summary>
public sealed class BackgroundActionOrderingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static BackgroundAction Make(string id, DateTimeOffset requested, DateTimeOffset? decided = null, DateTimeOffset? next = null)
        => new(id, "t", "u", Guid.NewGuid(), Guid.NewGuid(), "c-" + id, "tool", ToolRisk.Write, BackgroundActionStatus.Approved, requested, requested.AddDays(1), "k-" + id)
        {
            DecidedAt = decided,
            NextAttemptAt = next
        };

    [Fact]
    public void DueAtIsTheRetryTime_ElseTheDecision_ElseTheRequest()
    {
        Assert.Equal(T0.AddMinutes(3), BackgroundActionOrdering.DueAt(Make("a", T0, T0.AddMinutes(2), T0.AddMinutes(3))));
        Assert.Equal(T0.AddMinutes(2), BackgroundActionOrdering.DueAt(Make("a", T0, T0.AddMinutes(2))));
        Assert.Equal(T0, BackgroundActionOrdering.DueAt(Make("a", T0)));
    }

    [Fact]
    public void ClaimOrderIsDueTimeThenOrdinalId()
    {
        var waited = Make("a", T0.AddHours(-1), T0.AddMinutes(-1));
        var early = Make("b", T0.AddMinutes(-30), T0.AddMinutes(-30));
        var tieHigh = Make("B2", T0.AddMinutes(-5), T0.AddMinutes(-5));
        var tieLow = Make("A2", T0.AddMinutes(-5), T0.AddMinutes(-5));
        var undecided = Make("c", T0.AddMinutes(-20));

        var ordered = BackgroundActionOrdering.ClaimOrder([waited, early, tieHigh, tieLow, undecided]).Select(a => a.Id).ToArray();

        // "A2" sorts before "B2" and before lowercase ids in ordinal order.
        Assert.Equal(["b", "c", "A2", "B2", "a"], ordered);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("  send_email\t", "send_email")]
    public void ToolNameFilterIsTrimmedAndNullWhenBlank(string? name, string? expected)
        => Assert.Equal(expected, new BackgroundActionQuery("t") { ToolName = name }.ToolNameFilter);
}
