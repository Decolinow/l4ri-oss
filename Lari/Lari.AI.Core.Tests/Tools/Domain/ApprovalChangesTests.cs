using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

public class ApprovalChangesTests
{
    private sealed record Id(Guid Value);

    private sealed record Record(string Name, decimal Budget, DateTimeOffset End, IReadOnlyList<string> Keywords, Id Product);

    private static readonly Guid ProductId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Record Stored = new("Old", 100m, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), ["a"], new Id(ProductId));

    [Fact]
    public void Compare_LeavesOutWhatTheCallDoesNotChange()
    {
        var changes = ApprovalChanges.Compare(Stored,
            $$"""{"name":"New","budget":100.0,"end":"2026-01-01","product":"{{ProductId}}"}""",
            ["name", "budget", "end", "keywordsJson", "product"]);

        Assert.Equal([new ApprovalChange("name", "Old", "New")], changes);
    }

    [Fact]
    public void Compare_ShowsAClearedValueWhenTheCallReplacesTheRecord()
    {
        var changes = ApprovalChanges.Compare(Stored, """{"name":"Old"}""", ["name", "keywordsJson"], replacesAll: true);

        Assert.Equal([new ApprovalChange("keywords", "a", null)], changes);
    }
}
