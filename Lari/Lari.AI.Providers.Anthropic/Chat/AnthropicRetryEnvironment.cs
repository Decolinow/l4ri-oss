namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>Time and randomness behind the retry policy, replaceable so tests do not sleep.</summary>
internal sealed class AnthropicRetryEnvironment(Func<TimeSpan, CancellationToken, Task>? delay = null, Func<double>? random = null, TimeProvider? time = null)
{
    public static AnthropicRetryEnvironment Default { get; } = new();

    /// <summary>Waits for the backoff delay; must honor the cancellation token.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; } = delay ?? ((wait, token) => Task.Delay(wait, token));

    /// <summary>The clock behind the stream idle timeout.</summary>
    public TimeProvider Time { get; } = time ?? TimeProvider.System;

    /// <summary>A value in [0, 1) used for full-jitter backoff.</summary>
    public Func<double> Random { get; } = random ?? (() => System.Random.Shared.NextDouble());
}
