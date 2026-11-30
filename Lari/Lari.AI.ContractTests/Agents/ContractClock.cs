namespace Lari.AI.ContractTests.Agents;

/// <summary>A clock the contract suites advance by hand so expiry can be tested without waiting.</summary>
public sealed class ContractClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
