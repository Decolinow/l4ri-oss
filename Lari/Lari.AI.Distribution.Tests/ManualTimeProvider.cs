namespace Lari.AI.Distribution.Tests;

/// <summary>Minimal controllable <see cref="TimeProvider"/> for deterministic expiry tests.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
